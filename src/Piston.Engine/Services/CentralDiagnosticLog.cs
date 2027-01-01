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
    private string _currentLogPath;

    private CentralDiagnosticLog(DiagnosticLogLocation location, long maxFileBytes, StreamWriter log, StreamWriter events)
    {
        _location = location;
        _maxFileBytes = Math.Max(1, maxFileBytes);
        _log = log;
        _events = events;
        _currentLogPath = location.LogPath;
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
        // Canonical, so a link from outside into the worktree cannot slip past the check.
        var relative = Path.GetRelativePath(
            Execution.WorktreeIdentity.CanonicalizePath(location.WorktreePath),
            Execution.WorktreeIdentity.CanonicalizePath(location.Directory));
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
            writer.WriteString("log", Path.GetFileName(_currentLogPath));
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

    // Each chunk keeps the name it was written under (<stem>.log, then <stem>.1.log, <stem>.2.log, …), so the
    // log file an event names still holds that event's context after later rotations.
    private void Rotate()
    {
        _log?.Dispose();
        _log = null;
        var next = Path.Combine(_location.Directory, $"{_location.FileStem}.{++_rotations}{DiagnosticLogLocation.LogExtension}");
        try
        {
            _log = OpenWriter(next);
            _currentLogPath = next;
            _logBytes = 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                _log = new StreamWriter(new FileStream(_currentLogPath, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
                _logBytes = new FileInfo(_currentLogPath).Length;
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
    /// Only <c>&lt;repository&gt;-&lt;hash&gt;/&lt;worktree&gt;-&lt;hash&gt;</c> folders are touched, so other
    /// content in the base directory is left alone. Files a live engine holds open cannot be deleted on Windows
    /// and are skipped.
    /// </summary>
    internal static void Prune(string baseDirectory, TimeSpan maxAge, long maxTotalBytes, DateTime nowUtc, Action<string> report)
    {
        if (!Directory.Exists(baseDirectory))
        {
            return;
        }

        List<DirectoryInfo> worktrees;
        List<FileInfo> files;
        try
        {
            worktrees = [.. OwnedFolders(new DirectoryInfo(baseDirectory)).SelectMany(OwnedFolders)];
            files = [.. worktrees
                .SelectMany(worktree => worktree.EnumerateFiles())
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

        RemoveEmptyWorktreeFolders(worktrees, report);
    }

    // Links are skipped, so pruning never follows one to delete files outside the base directory.
    private static IEnumerable<DirectoryInfo> OwnedFolders(DirectoryInfo parent) =>
        parent.EnumerateDirectories().Where(directory =>
            OwnedFolderName().IsMatch(directory.Name) && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint));

    // A worktree folder holding only its worktree.json goes, then its repository folder if nothing else is left.
    private static void RemoveEmptyWorktreeFolders(List<DirectoryInfo> worktrees, Action<string> report)
    {
        foreach (var worktree in worktrees)
        {
            try
            {
                var entries = worktree.EnumerateFileSystemInfos().ToList();
                if (entries is not ([] or [FileInfo { Name: DiagnosticLogLocation.WorktreeInfoFileName }]))
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    entry.Delete();
                }

                worktree.Delete();
                if (worktree.Parent is { } repository && !repository.EnumerateFileSystemInfos().Any())
                {
                    repository.Delete();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report($"Cannot remove empty central diagnostics folder {worktree.FullName}: {ex.Message}");
            }
        }
    }

    // Only deletes a file no engine holds open: live writers keep a lock (a sharing lock on Windows, a shared
    // flock on Unix, where an unlocked delete would silently unlink a live engine's file).
    private static bool TryDelete(FileInfo file, Action<string> report)
    {
        try
        {
            if (Execution.ExclusiveFileLock.TryRemoveUnheld(file.FullName))
            {
                return true;
            }

            report($"Skipped central diagnostics file {file.FullName}: a running engine holds it open.");
            return false;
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
    // CreateNew, so an earlier engine's files are never overwritten, even one that started in the same millisecond.
    private static StreamWriter OpenWriter(string path) =>
        new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };

    [GeneratedRegex(@"^\d{8}T\d{9}Z-\d+(\.\d+\.log|\.log|\.events\.jsonl)$", RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticFileName();

    // Folder names from HistoryLocation: a sanitised label and a 16-hex-digit hash.
    [GeneratedRegex(@"^.+-[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnedFolderName();

    public void Dispose()
    {
        try
        {
            _log?.Dispose();
        }
        finally
        {
            _log = null;
            _events?.Dispose();
            _events = null;
        }
    }
}
