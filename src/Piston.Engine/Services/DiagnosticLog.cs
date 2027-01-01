// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Globalization;
using System.Text;
using Piston.Engine.Models;

namespace Piston.Engine.Services;

/// <summary>Turns on central diagnostics (see <see cref="DiagnosticLogLocation"/>) for one engine.</summary>
/// <param name="BaseDirectory">Absolute base directory, normally from <c>PISTON_LOG_DIRECTORY</c>.</param>
/// <param name="SolutionPath">The engine's solution, which decides the repository and worktree folders.</param>
internal sealed record CentralDiagnosticsTarget(string BaseDirectory, string SolutionPath);

/// <summary>
/// Lightweight append-only file logger that writes diagnostic entries to
/// <c>.piston/diagnostics.log</c> under the solution directory and, when central diagnostics are on, to a
/// per-process log and events file under the central directory (<see cref="CentralDiagnosticLog"/>).
/// Entries are buffered in memory until <see cref="Open"/> is called, which the engine does only once it
/// owns the worktree, so a process refused ownership never touches the live owner's log.
/// Thread-safe. All writes are best-effort — failures are silently swallowed
/// so diagnostics never break the running engine.
/// </summary>
internal sealed class DiagnosticLog : IDisposable
{
    private const int MaxBufferedEntries = 1000;
    internal const long DefaultMaxFileBytes = 10 * 1024 * 1024;

    private readonly Lock _lock = new();
    private readonly string _solutionDirectory;
    private readonly long _maxFileBytes;
    private readonly CentralDiagnosticsTarget? _central;
    private long _bytesWritten;
    private List<Entry>? _buffer = [];
    private StreamWriter? _writer;
    private CentralDiagnosticLog? _centralLog;
    private bool _disposed;

    internal DiagnosticLog(string solutionDirectory, long maxFileBytes = DefaultMaxFileBytes, CentralDiagnosticsTarget? central = null)
    {
        _solutionDirectory = solutionDirectory;
        _maxFileBytes = Math.Max(1, maxFileBytes);
        _central = central;
    }

    /// <summary>
    /// Shared singleton. Set via <see cref="Initialize"/> during engine startup.
    /// Components use <see cref="Instance"/> to log; if null, logging is silently skipped.
    /// </summary>
    internal static DiagnosticLog? Instance { get; private set; }

    /// <summary>Path of the log file once <see cref="Open"/> has succeeded; otherwise null.</summary>
    internal string? FilePath { get; private set; }

    /// <summary>The central per-process files once <see cref="Open"/> has created them; otherwise null.</summary>
    internal DiagnosticLogLocation? CentralLocation { get; private set; }

    /// <summary>
    /// Creates the diagnostic log for the given solution directory without touching the file system.
    /// Entries are buffered until <see cref="Open"/>.
    /// </summary>
    internal static DiagnosticLog Initialize(
        string solutionDirectory, long maxFileBytes = DefaultMaxFileBytes, CentralDiagnosticsTarget? central = null)
    {
        var log = new DiagnosticLog(solutionDirectory, maxFileBytes, central);
        Instance = log;
        return log;
    }

    /// <summary>
    /// Creates <c>.piston/diagnostics.log</c> (truncated) and the central files when they are on, then flushes
    /// buffered entries. Call only while holding worktree ownership. Idempotent.
    /// </summary>
    internal void Open()
    {
        lock (_lock)
        {
            if (_disposed || _buffer is null)
            {
                return;
            }

            var buffered = _buffer;
            _buffer = null;
            try
            {
                var pistonDir = Path.Combine(_solutionDirectory, ".piston");
                _ = Directory.CreateDirectory(pistonDir);
                var logPath = Path.Combine(pistonDir, "diagnostics.log");

                File.Delete(logPath + ".1");
                _writer = OpenWriter(logPath, FileMode.Create);
                _bytesWritten = 0;
                FilePath = logPath;
                WriteLineLocked(Format(DateTime.UtcNow, "DiagnosticLog", $"Initialized. Log path: {logPath}"));
            }
            catch
            {
                // Cannot open log file — run without local diagnostics.
                _writer?.Dispose();
                _writer = null;
            }

            OpenCentralLocked();
            foreach (var entry in buffered)
            {
                WriteEntryLocked(entry);
            }
        }
    }

    private void OpenCentralLocked()
    {
        if (_central is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var problems = new List<string>();
        try
        {
            var location = DiagnosticLogLocation.Resolve(_central.BaseDirectory, _central.SolutionPath, now, Environment.ProcessId);
            _centralLog = CentralDiagnosticLog.Open(location, _maxFileBytes, now, problems.Add);
            CentralLocation = location;
            WriteEntryLocked(new Entry(now, "DiagnosticLog", $"Central diagnostics: {location.LogPath}", null));
        }
        catch (Exception ex)
        {
            _centralLog?.Dispose();
            _centralLog = null;
            WriteEntryLocked(new Entry(now, "DiagnosticLog", $"Central diagnostics are off: {ex.Message}", null));
        }

        foreach (var problem in problems)
        {
            WriteEntryLocked(new Entry(now, "DiagnosticLog", problem, null));
        }
    }

    /// <summary>
    /// Writes a single timestamped log entry.
    /// </summary>
    internal void Write(string category, string message) => Add(new Entry(DateTime.UtcNow, category, message, null));

    /// <summary>
    /// Writes <paramref name="diagnosticEvent"/>'s message as a log entry and, when central diagnostics are on,
    /// records the event in the central events file.
    /// </summary>
    internal void Event(string category, DiagnosticEvent diagnosticEvent) =>
        Add(new Entry(DateTime.UtcNow, category, diagnosticEvent.Message, diagnosticEvent));

    private void Add(Entry entry)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            lock (_lock)
            {
                if (_buffer is not null)
                {
                    if (_buffer.Count < MaxBufferedEntries)
                    {
                        _buffer.Add(entry);
                    }
                    return;
                }

                WriteEntryLocked(entry);
            }
        }
        catch
        {
            // Best-effort — never throw from diagnostics.
        }
    }

    private void WriteEntryLocked(Entry entry)
    {
        try
        {
            WriteLineLocked(Format(entry.TimestampUtc, entry.Category, entry.Message));
        }
        catch
        {
            // Best-effort — the central files may still work.
        }

        if (_centralLog is null)
        {
            return;
        }

        try
        {
            _centralLog.WriteLine(FormatCentral(entry.TimestampUtc, entry.Category, entry.Message));
            if (entry.Event is { } diagnosticEvent)
            {
                _centralLog.WriteEvent(diagnosticEvent, entry.TimestampUtc);
            }
        }
        catch
        {
            // Best-effort — never throw from diagnostics.
        }
    }

    private void WriteLineLocked(string line)
    {
        if (_writer is null)
        {
            return;
        }

        line = RetentionLimits.TruncateHead(line, RetentionLimits.MaxDiagnosticLogLineLength)!;
        var lineBytes = Encoding.UTF8.GetByteCount(line) + Encoding.UTF8.GetByteCount(Environment.NewLine);
        if (_bytesWritten > 0 && _bytesWritten + lineBytes > _maxFileBytes)
        {
            RotateLocked();
        }

        if (_writer is not null)
        {
            _writer.WriteLine(line);
            _bytesWritten += lineBytes;
        }
    }

    private void RotateLocked()
    {
        if (FilePath is null || _writer is null)
        {
            return;
        }

        _writer.Flush();
        _writer.Dispose();
        _writer = null;
        try
        {
            File.Delete(FilePath + ".1");
            File.Move(FilePath, FilePath + ".1");
            _writer = OpenWriter(FilePath, FileMode.Create);
            _bytesWritten = 0;
            var rotatedLine = Format(DateTime.UtcNow, "DiagnosticLog", "Rotated diagnostics.log; previous log is diagnostics.log.1");
            _writer.WriteLine(rotatedLine);
            _bytesWritten = Encoding.UTF8.GetByteCount(rotatedLine) + Encoding.UTF8.GetByteCount(Environment.NewLine);
        }
        catch
        {
            _writer?.Dispose();
            _writer = null;
            try
            {
                _writer = OpenWriter(FilePath, FileMode.Append);
                _bytesWritten = new FileInfo(FilePath).Length;
            }
            catch
            {
                _writer = null;
                throw;
            }
        }
    }

    private static StreamWriter OpenWriter(string path, FileMode mode)
    {
        var stream = new FileStream(path, mode, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        return new StreamWriter(stream) { AutoFlush = true };
    }

    private static string Format(DateTime timestampUtc, string category, string message) =>
        RetentionLimits.TruncateHead(
            string.Create(CultureInfo.InvariantCulture, $"[{timestampUtc:HH:mm:ss.fff}] [{category}] {message}"),
            RetentionLimits.MaxDiagnosticLogLineLength)!;

    // Central logs outlive a day and a process, so their entries carry the full UTC date.
    private static string FormatCentral(DateTime timestampUtc, string category, string message) =>
        RetentionLimits.TruncateHead(
            string.Create(CultureInfo.InvariantCulture, $"[{timestampUtc:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}] [{category}] {message}"),
            RetentionLimits.MaxDiagnosticLogLineLength)!;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        lock (_lock)
        {
            _buffer = null;
            // Best-effort like every write: a failing flush must not stop the other writer closing or
            // keep the engine from releasing worktree ownership.
            try
            {
                _writer?.Dispose();
            }
            catch
            {
            }

            _writer = null;
            try
            {
                _centralLog?.Dispose();
            }
            catch
            {
            }

            _centralLog = null;
        }

        if (Instance == this)
        {
            Instance = null;
        }
    }

    private readonly record struct Entry(DateTime TimestampUtc, string Category, string Message, DiagnosticEvent? Event);
}
