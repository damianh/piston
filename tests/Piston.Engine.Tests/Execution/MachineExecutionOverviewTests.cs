// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Xunit;

namespace Piston.Engine.Tests.Execution;

public sealed class MachineExecutionOverviewTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-overview-").FullName;
    private readonly ExecutionCoordinationDirectory _directory;

    public MachineExecutionOverviewTests()
    {
        _directory = new ExecutionCoordinationDirectory(Path.Combine(_root, "coordination"));
        _directory.EnsureReady();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task ReadAsync_ListsLiveWorktreeOwnersAcrossProcesses()
    {
        using var first = LeaseHolderProcess.Start(
            "own", _directory.BaseDirectory, CreateSolution("first"), "daemon", "http://localhost:5199");
        (first.WaitForLine("READY", "ERROR")).ShouldBe("READY");
        using var second = LeaseHolderProcess.Start(
            "own", _directory.BaseDirectory, CreateSolution("second"), "mcp", "-");
        (second.WaitForLine("READY", "ERROR")).ShouldBe("READY");

        var overview = await MachineExecutionOverviewReader.ReadAsync(_directory, _ct);

        (overview.Error).ShouldBeNull();
        (overview.OwnersAvailable).ShouldBeTrue();
        var owners = overview.Owners.Where(owner => owner.Liveness == OwnershipLiveness.Live).ToList();
        (owners.Count).ShouldBe(2);
        ((owners).Where(owner => owner.Owner!.Host == "daemon").ShouldHaveSingleItem().Owner!.ProcessId).ShouldBe(first.ProcessId);
        ((owners).Where(owner => owner.Owner!.Host == "daemon").ShouldHaveSingleItem().Owner!.DashboardUrl).ShouldBe("http://localhost:5199");
        ((owners).Where(owner => owner.Owner!.Host == "mcp").ShouldHaveSingleItem().Owner!.ProcessId).ShouldBe(second.ProcessId);
    }

    [Fact]
    public async Task ReadAsync_PrunesStaleOwnersAndPreservesLiveOnes()
    {
        var owner = WorktreeOwnership.Acquire(_directory, CreateSolution("stale"));
        var infoPath = Path.Combine(_directory.OwnersDirectory, owner.Worktree.Key + ".json");
        var metadata = await File.ReadAllTextAsync(infoPath, _ct);
        owner.Dispose();
        await File.WriteAllTextAsync(infoPath, metadata, _ct);
        using var live = WorktreeOwnership.Acquire(_directory, CreateSolution("live"));

        var overview = await MachineExecutionOverviewReader.ReadAsync(_directory, _ct);

        ((overview.Owners).ShouldHaveSingleItem().Owner).ShouldBe(live.Owner);
        (File.Exists(infoPath)).ShouldBeFalse();
        var refreshed = await MachineExecutionOverviewReader.ReadAsync(_directory, _ct);
        ((refreshed.Owners).ShouldHaveSingleItem().Owner).ShouldBe(live.Owner);
    }

    [Fact]
    public async Task ReadAsync_PruneFailureReportsError()
    {
        var owner = WorktreeOwnership.Acquire(_directory, CreateSolution("blocked"));
        var infoPath = Path.Combine(_directory.OwnersDirectory, owner.Worktree.Key + ".json");
        owner.Dispose();
        _ = Directory.CreateDirectory(infoPath);

        var overview = await MachineExecutionOverviewReader.ReadAsync(_directory, _ct);

        (overview.OwnersAvailable).ShouldBeFalse();
        (overview.Error).ShouldContain("Could not read worktree ownership");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_InaccessibleOwnershipReportsError(bool blockLock)
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        using var owner = WorktreeOwnership.Acquire(_directory, CreateSolution("owned"));
        var path = blockLock
            ? Path.Combine(_directory.OwnersDirectory, owner.Worktree.Key + ".lock")
            : _directory.OwnersDirectory;
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            var overview = await MachineExecutionOverviewReader.ReadAsync(_directory, _ct);
            (overview.OwnersAvailable).ShouldBeFalse();
            (overview.Owners).ShouldBeEmpty();
            (overview.Error).Contains("Could not read worktree ownership", StringComparison.Ordinal).ShouldBeTrue();
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    [Fact]
    public async Task ReadAsync_NonDirectoryOwnershipPathIsAnError()
    {
        var savedPath = _directory.OwnersDirectory + ".saved";
        Directory.Move(_directory.OwnersDirectory, savedPath);
        await File.WriteAllTextAsync(_directory.OwnersDirectory, "", _ct);
        try
        {
            var overview = await MachineExecutionOverviewReader.ReadAsync(_directory, _ct);
            (overview.OwnersAvailable).ShouldBeFalse();
            (overview.Error).Contains("Could not read worktree ownership", StringComparison.Ordinal).ShouldBeTrue();
        }
        finally
        {
            File.Delete(_directory.OwnersDirectory);
            Directory.Move(savedPath, _directory.OwnersDirectory);
        }
    }

    [Fact]
    public async Task ReadAsync_IgnoresLegacyBudgetAndAdmissionFiles()
    {
        using var owner = WorktreeOwnership.Acquire(_directory, CreateSolution("owned"));
        var queue = Path.Combine(_directory.StateDirectory, "queue");
        _ = Directory.CreateDirectory(queue);
        var ticket = Path.Combine(queue, "old.ticket");
        await File.WriteAllTextAsync(ticket, "old", _ct);
        await File.WriteAllTextAsync(_directory.LegacyBudgetPath, "{ invalid", _ct);
        using var held = ExclusiveFileLock.TryAcquire(ticket, FileMode.Open);
        (held).ShouldNotBeNull();

        var overview = await MachineExecutionOverviewReader.ReadAsync(_directory, _ct);

        (overview.Error).ShouldBeNull();
        ((overview.Owners).ShouldHaveSingleItem().Liveness).ShouldBe(OwnershipLiveness.Live);
        (File.Exists(ticket)).ShouldBeTrue();
        (File.Exists(_directory.LegacyBudgetPath)).ShouldBeTrue();
    }

    [Fact]
    public async Task ReadAsync_DoesNotCreateMissingCoordinationDirectory()
    {
        var missing = new ExecutionCoordinationDirectory(Path.Combine(_root, "missing"));
        var overview = await MachineExecutionOverviewReader.ReadAsync(missing, _ct);

        (overview.Owners).ShouldBeEmpty();
        (overview.Error).ShouldBeNull();
        (Directory.Exists(missing.BaseDirectory)).ShouldBeFalse();
    }

    private string CreateSolution(string name)
    {
        var worktree = Path.Combine(_root, name);
        _ = Directory.CreateDirectory(Path.Combine(worktree, ".git"));
        var solution = Path.Combine(worktree, "App.slnx");
        File.WriteAllText(solution, "<Solution />");
        return solution;
    }
}
