// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Piston.Engine.Models;

namespace Piston.Engine.Services;

/// <summary>
/// The central, per-process diagnostics files of one engine (see <see cref="DiagnosticLogLocation"/>): a log that
/// mirrors <c>.piston/diagnostics.log</c> with full UTC timestamps, and a JSON-lines file of
/// <see cref="DiagnosticEvent"/>s. Not thread-safe: <see cref="DiagnosticLog"/> serialises all calls.
/// </summary>
internal sealed partial class CentralDiagnosticLog : IDisposable
{
    private readonly DiagnosticLogLocation _location;
    private readonly long _maxFileBytes;
    private StreamWriter? _log;
    private StreamWriter? _events;
    private long _logBytes;
    private int _rotations;

    private CentralDiagnosticLog(DiagnosticLogLocation location, long maxFileBytes, StreamWriter log, StreamWriter events)
    {
        _location = location;
        _maxFileBytes = Math.Max(1, maxFileBytes);
        _log = log;
        _events = events;
    }

    public DiagnosticLogLocation Location => _location;

    /// <summary>
    /// Prunes old files under the base directory, then creates this process's log and events files.
    /// Pruning problems are passed to <paramref name="report"/>; failing to create the files throws.
    /// </summary>
    public static CentralDiagnosticLog Open(
        DiagnosticLogLocation location,
        long maxFileBytes,
        DateTime nowUtc,
        Action<string> report,
        TimeSpan? maxAge = null,
        long maxTotalBytes = RetentionLimits.MaxCentralDiagnosticsBytes)
    {
        var relative = Path.GetRelativePath(location.WorktreePath, location.Directory);
        if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative))
        {
            // Inside the checkout, log writes would change the source fingerprint and trigger runs that log more.
            throw new InvalidOperationException($"Central diagnostics must be outside the worktree; {location.Directory} is inside {location.WorktreePath}.");
        }

        Prune(location.BaseDirectory, maxAge ?? RetentionLimits.MaxCentralDiagnosticsAge, maxTotalBytes, nowUtc, report);
        _ = Directory.CreateDirectory(location.Directory);
        WriteWorktreeInfo(location, report);

        var log = OpenWriter(location.LogPath);
        try
        {
            return new CentralDiagnosticLog(location, maxFileBytes, log, OpenWriter(location.EventsPath));
        }
        catch
        {
            log.Dispose();
            throw;
        }
    }

    public void WriteLine(string line)
    {
        if (_log is null)
        {
            return;
        }

        var lineBytes = Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
        if (_logBytes > 0 && _logBytes + lineBytes > _maxFileBytes)
        {
            Rotate();
        }

        if (_log is not null)
        {
            _log.WriteLine(line);
            _logBytes += lineBytes;
        }
    }

    public void WriteEvent(DiagnosticEvent diagnosticEvent, DateTime timestampUtc)
    {
        if (_events is null)
        {
            return;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", timestampUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            writer.WriteString("kind", diagnosticEvent.Kind);
            writer.WriteString("severity", diagnosticEvent.Severity.ToString().ToLowerInvariant());
            writer.WriteString("message", RetentionLimits.TruncateHead(diagnosticEvent.Message, RetentionLimits.MaxDiagnosticLogLineLength));
            WriteOptional(writer, "runId", diagnosticEvent.RunId);
            WriteOptional(writer, "project", diagnosticEvent.Project);
            WriteOptional(writer, "test", diagnosticEvent.Test);
            if (diagnosticEvent.Duration is { } duration)
            {
                writer.WriteNumber("durationMs", (long)duration.TotalMilliseconds);
            }

            writer.WriteNumber("pid", Environment.ProcessId);
            writer.WriteString("solution", _location.SolutionPath);
            writer.WriteString("worktree", _location.WorktreePath);
            writer.WriteString("log", Path.GetFileName(_location.LogPath));
            writer.WriteEndObject();
        }

        _events.WriteLine(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    // The live file keeps its name; earlier content moves to <stem>.1.log, <stem>.2.log, … in order.
    private void Rotate()
    {
        _log?.Dispose();
        _log = null;
        var rotated = Path.Combine(_location.Directory, $"{_location.FileStem}.{++_rotations}{DiagnosticLogLocation.LogExtension}");
        try
        {
            File.Move(_location.LogPath, rotated, overwrite: true);
            _log = OpenWriter(_location.LogPath);
            _logBytes = 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                _log = new StreamWriter(new FileStream(_location.LogPath, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
                _logBytes = new FileInfo(_location.LogPath).Length;
            }
            catch (Exception reopen) when (reopen is IOException or UnauthorizedAccessException)
            {
                _log = null;
            }
        }
    }

    /// <summary>
    /// Deletes this feature's files (never anything else) older than <paramref name="maxAge"/>, then the oldest
    /// until the rest fit in <paramref name="maxTotalBytes"/>, and removes worktree folders left without logs.
    /// Files a live engine holds open cannot be deleted on Windows and are skipped.
    /// </summary>
    internal static void Prune(string baseDirectory, TimeSpan maxAge, long maxTotalBytes, DateTime nowUtc, Action<string> report)
    {
        if (!Directory.Exists(baseDirectory))
        {
            return;
        }

        List<FileInfo> files;
        try
        {
            files = [.. new DirectoryInfo(baseDirectory)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(file => DiagnosticFileName().IsMatch(file.Name))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report($"Cannot prune central diagnostics in {baseDirectory}: {ex.Message}");
            return;
        }

        var cutoff = nowUtc - maxAge;
        var kept = new List<FileInfo>();
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc >= cutoff || !TryDelete(file, report))
            {
                kept.Add(file);
            }
        }

        var total = kept.Sum(file => file.Length);
        foreach (var file in kept.OrderBy(file => file.LastWriteTimeUtc))
        {
            if (total <= maxTotalBytes)
            {
                break;
            }

            var length = file.Length;
            if (TryDelete(file, report))
            {
                total -= length;
            }
        }

        RemoveEmptyWorktreeFolders(baseDirectory, report);
    }

    private static void RemoveEmptyWorktreeFolders(string baseDirectory, Action<string> report)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(baseDirectory, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length)
                         .ToList())
            {
                var entries = Directory.EnumerateFileSystemEntries(directory).ToList();
                if (entries.Count == 1 && Path.GetFileName(entries[0]) == DiagnosticLogLocation.WorktreeInfoFileName)
                {
                    File.Delete(entries[0]);
                    entries.Clear();
                }

                if (entries.Count == 0)
                {
                    Directory.Delete(directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report($"Cannot remove empty central diagnostics folders in {baseDirectory}: {ex.Message}");
        }
    }

    private static bool TryDelete(FileInfo file, Action<string> report)
    {
        try
        {
            file.Delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report($"Cannot delete old central diagnostics file {file.FullName}: {ex.Message}");
            return false;
        }
    }

    private static void WriteWorktreeInfo(DiagnosticLogLocation location, Action<string> report)
    {
        try
        {
            using var file = new FileStream(location.WorktreeInfoPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writer.WriteString("repository", location.RepositoryPath);
            writer.WriteString("worktree", location.WorktreePath);
            writer.WriteString("solution", location.SolutionPath);
            writer.WriteEndObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report($"Cannot write {location.WorktreeInfoPath}: {ex.Message}");
        }
    }

    // Read sharing lets scanners tail the files; no delete sharing, so another engine's pruning skips live files.
    private static StreamWriter OpenWriter(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };

    [GeneratedRegex(@"^\d{8}T\d{6}Z-\d+(\.\d+\.log|\.log|\.events\.jsonl)$", RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticFileName();

    public void Dispose()
    {
        _log?.Dispose();
        _log = null;
        _events?.Dispose();
        _events = null;
    }
}
