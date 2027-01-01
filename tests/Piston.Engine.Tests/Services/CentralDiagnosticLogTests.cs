// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class CentralDiagnosticLogTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    private const string Repo = "repo-0123456789abcdef";
    private const string Worktree = "wt-0123456789abcdef";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("piston-central-diagnostics-test-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void ConfiguredBaseDirectory_IsOffUnlessSetToAnAbsolutePath()
    {
        Assert.Null(DiagnosticLogLocation.ConfiguredBaseDirectory(_ => null));
        Assert.Null(DiagnosticLogLocation.ConfiguredBaseDirectory(_ => ""));
        Assert.Equal(_root.FullName, DiagnosticLogLocation.ConfiguredBaseDirectory(_ => _root.FullName));
        var ex = Assert.Throws<InvalidOperationException>(() => DiagnosticLogLocation.ConfiguredBaseDirectory(_ => "relative"));
        Assert.Contains(DiagnosticLogLocation.EnvironmentVariable, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_GivesEachProcessItsOwnFiles()
    {
        var solution = Path.Combine(_root.FullName, "worktree", "app.slnx");
        var first = DiagnosticLogLocation.Resolve(_root.FullName, solution, Now, 10);
        var second = DiagnosticLogLocation.Resolve(_root.FullName, solution, Now, 11);

        Assert.Equal(first.Directory, second.Directory);
        Assert.Equal("20261231T120000000Z-10.log", Path.GetFileName(first.LogPath));
        Assert.Equal("20261231T120000000Z-10.events.jsonl", Path.GetFileName(first.EventsPath));
        Assert.NotEqual(first.LogPath, second.LogPath);
    }

    [Fact]
    public void Prune_DeletesOldThenOldestOwnFiles_AndLeavesOtherFiles()
    {
        var worktree = Directory.CreateDirectory(Path.Combine(_root.FullName, Repo, Worktree)).FullName;
        var expired = Create(worktree, "20261201T000000000Z-1.log", 10, Now.AddDays(-15));
        var oldest = Create(worktree, "20261220T000000000Z-2.events.jsonl", 60, Now.AddDays(-5));
        var newer = Create(worktree, "20261230T000000000Z-3.1.log", 60, Now.AddDays(-1));
        var foreign = Create(worktree, "notes.log", 10, Now.AddDays(-30));

        CentralDiagnosticLog.Prune(_root.FullName, TimeSpan.FromDays(14), maxTotalBytes: 100, Now, _ => { });

        Assert.False(File.Exists(expired));
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(newer));
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public void Prune_RemovesWorktreeFoldersLeftWithOnlyTheirInfoFile()
    {
        var worktree = Directory.CreateDirectory(Path.Combine(_root.FullName, Repo, Worktree)).FullName;
        _ = Create(worktree, DiagnosticLogLocation.WorktreeInfoFileName, 2, Now);
        _ = Create(worktree, "20261201T000000000Z-1.log", 10, Now.AddDays(-15));

        CentralDiagnosticLog.Prune(_root.FullName, TimeSpan.FromDays(14), long.MaxValue, Now, _ => { });

        Assert.False(Directory.Exists(Path.Combine(_root.FullName, Repo)));
        Assert.True(Directory.Exists(_root.FullName));
    }

    [Fact]
    public void WriteLine_RotatesIntoNumberedFiles()
    {
        var location = DiagnosticLogLocation.Resolve(
            Path.Combine(_root.FullName, "logs"), Path.Combine(_root.FullName, "worktree", "app.slnx"), Now, 7);
        using (var log = CentralDiagnosticLog.Open(location, maxFileBytes: 200, Now, _ => { }))
        {
            for (var i = 0; i < 10; i++)
            {
                log.WriteLine($"entry-{i} {new string('x', 60)}");
            }
        }

        Assert.Contains("entry-0", File.ReadAllText(location.LogPath), StringComparison.Ordinal);
        Assert.DoesNotContain("entry-9", File.ReadAllText(location.LogPath), StringComparison.Ordinal);
        Assert.Contains("entry-9", File.ReadAllText(Directory.GetFiles(location.Directory, location.FileStem + ".*.log").OrderBy(f => f.Length).ThenBy(f => f, StringComparer.Ordinal).Last()), StringComparison.Ordinal);
    }

    [Fact]
    public void WriteEvent_NamesTheLogChunkWrittenAtTheTime()
    {
        var location = DiagnosticLogLocation.Resolve(
            Path.Combine(_root.FullName, "logs"), Path.Combine(_root.FullName, "worktree", "app.slnx"), Now, 7);
        using (var log = CentralDiagnosticLog.Open(location, maxFileBytes: 100, Now, _ => { }))
        {
            log.WriteLine(new string('x', 80));
            log.WriteEvent(new DiagnosticEvent("first", DiagnosticSeverity.Info, "first"), Now);
            log.WriteLine(new string('y', 80));
            log.WriteEvent(new DiagnosticEvent("second", DiagnosticSeverity.Info, "second"), Now);
        }

        var logs = File.ReadAllLines(location.EventsPath)
            .Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement.GetProperty("log").GetString())
            .ToList();
        Assert.Equal([Path.GetFileName(location.LogPath), location.FileStem + ".1.log"], logs);
        Assert.Contains("yyyy", File.ReadAllText(Path.Combine(location.Directory, logs[1]!)), StringComparison.Ordinal);
    }

    [Fact]
    public void Open_NeverOverwritesAnEarlierEnginesFiles()
    {
        var location = DiagnosticLogLocation.Resolve(
            Path.Combine(_root.FullName, "logs"), Path.Combine(_root.FullName, "worktree", "app.slnx"), Now, 7);
        using (var first = CentralDiagnosticLog.Open(location, 1024, Now, _ => { }))
        {
            first.WriteLine("first engine");
        }

        _ = Assert.Throws<IOException>(() => CentralDiagnosticLog.Open(location, 1024, Now, _ => { }));

        Assert.Contains("first engine", File.ReadAllText(location.LogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Prune_SkipsFilesALiveEngineHoldsOpen()
    {
        var worktree = Directory.CreateDirectory(Path.Combine(_root.FullName, Repo, Worktree)).FullName;
        var live = Create(worktree, "20261201T000000000Z-1.events.jsonl", 10, Now.AddDays(-15));

        using (new FileStream(live, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            CentralDiagnosticLog.Prune(_root.FullName, TimeSpan.FromDays(14), maxTotalBytes: 0, Now, _ => { });
        }

        Assert.True(File.Exists(live));
    }

    [Fact]
    public void Prune_LeavesFoldersItDoesNotOwn()
    {
        var unrelated = Directory.CreateDirectory(Path.Combine(_root.FullName, "unrelated", "empty")).FullName;
        var lookalike = Directory.CreateDirectory(Path.Combine(_root.FullName, "other", Worktree)).FullName;
        var info = Create(lookalike, DiagnosticLogLocation.WorktreeInfoFileName, 2, Now);
        var oldLog = Create(lookalike, "20261201T000000000Z-1.log", 10, Now.AddDays(-15));

        CentralDiagnosticLog.Prune(_root.FullName, TimeSpan.FromDays(14), long.MaxValue, Now, _ => { });

        Assert.True(Directory.Exists(unrelated));
        Assert.True(File.Exists(info));
        Assert.True(File.Exists(oldLog));
    }

    [Fact]
    public void Open_RefusesADirectoryInsideTheWorktree()
    {
        var worktree = Directory.CreateDirectory(Path.Combine(_root.FullName, "worktree")).FullName;
        var location = DiagnosticLogLocation.Resolve(Path.Combine(worktree, "logs"), Path.Combine(worktree, "app.slnx"), Now, 7);

        var ex = Assert.Throws<InvalidOperationException>(() => CentralDiagnosticLog.Open(location, 1024, Now, _ => { }));

        Assert.Contains("outside the worktree", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(location.Directory));
    }

    private static string Create(string directory, string name, int bytes, DateTime lastWriteUtc)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, new string('x', bytes));
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }
}
