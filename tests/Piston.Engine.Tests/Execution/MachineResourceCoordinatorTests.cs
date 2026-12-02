// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.Execution;

public sealed class MachineResourceCoordinatorTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-test-resources-{Guid.NewGuid():N}");
    private readonly ExecutionCoordinationDirectory _directory;

    public MachineResourceCoordinatorTests()
    {
        _directory = new ExecutionCoordinationDirectory(_root);
        _directory.EnsureReady();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private MachineResourceCoordinator Coordinator(string worktree = "/wt/a", Func<int, bool>? isPortInUse = null) =>
        new(_directory, TestResourceNeeds.None, worktree, Poll, isPortInUse ?? (_ => false));

    private static TestResourceNeeds Needs(string project, bool containers = false, params string[] keys) =>
        new(project, keys, containers, []);

    private sealed class WaitLog
    {
        private readonly ConcurrentQueue<TestResourceWait> _items = new();
        public void Add(TestResourceWait status) => _items.Enqueue(status);
        public TestResourceWait? Last => _items.LastOrDefault();
        public IReadOnlyList<TestResourceWait> All => [.. _items];
    }

    private static async Task WaitForAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(because);
            }

            await Task.Delay(10);
        }
    }

    private int Files(string directory) => Directory.GetFiles(directory).Length;

    [Fact]
    public async Task EmptyNeeds_AreNotCoordinated()
    {
        using var lease = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj"), _ => { }, _ct);

        (lease.Status).ShouldBeNull();
        (Files(_directory.ResourceLeasesDirectory)).ShouldBe(0);
        (Files(_directory.ResourceQueueDirectory)).ShouldBe(0);
    }

    [Fact]
    public async Task FreeResources_AreAcquiredImmediately_AndReleasedOnDispose()
    {
        var log = new WaitLog();

        var lease = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "port:5432"), log.Add, _ct);

        (log.All).ShouldBeEmpty();
        var status = lease.Status!;
        (status.State).ShouldBe(TestResourceWaitState.Acquired);
        (status.Keys).ShouldBe(["port:5432"]);
        (status.BlockedBy).ShouldBeEmpty();
        _ = (status.AcquiredAt).ShouldNotBeNull();
        (Files(_directory.ResourceLeasesDirectory)).ShouldBe(2); // lease and sidecar
        (Files(_directory.ResourceQueueDirectory)).ShouldBe(0);

        lease.Dispose();
        lease.Dispose();
        (Files(_directory.ResourceLeasesDirectory)).ShouldBe(0);
    }

    [Fact]
    public async Task SharedKey_Waits_ReportingTheHolder_UntilReleased()
    {
        var holder = await Coordinator("/wt/a").AcquireAsync(Needs("/wt/a/Db.Tests.csproj", true, "port:5432"), _ => { }, _ct);
        var log = new WaitLog();
        try
        {
            var waiting = Coordinator("/wt/b").AcquireAsync(Needs("/wt/b/Db.Tests.csproj", true, "port:5432", "container:db"), log.Add, _ct);
            await WaitForAsync(() => log.Last is not null, "the second run did not report waiting");
            await Task.Delay(100, _ct);
            (waiting.IsCompleted).ShouldBeFalse();

            var wait = log.Last!;
            (wait.State).ShouldBe(TestResourceWaitState.Waiting);
            var blocker = (wait.BlockedBy).ShouldHaveSingleItem();
            ((blocker.Resource, blocker.Kind)).ShouldBe(("port:5432", TestResourceBlockerKind.Held));
            ((blocker.Worktree, blocker.Project, blocker.ProcessId)).ShouldBe(("/wt/a", "/wt/a/Db.Tests.csproj", Environment.ProcessId));
            _ = (log.All).ShouldHaveSingleItem(); // unchanged status is not republished

            holder.Dispose();
            using var acquired = await waiting.WaitAsync(Timeout, _ct);
            (acquired.Status!.State).ShouldBe(TestResourceWaitState.Acquired);
            (acquired.Status.Waited > TimeSpan.Zero).ShouldBeTrue();
        }
        finally
        {
            holder.Dispose();
        }
    }

    [Fact]
    public async Task DisjointKeys_RunConcurrently()
    {
        using var a = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "port:1"), _ => { }, _ct);
        using var b = await Coordinator().AcquireAsync(Needs("/wt/a/B.csproj", false, "port:2"), _ => { }, _ct)
            .WaitAsync(Timeout, _ct);

        (b.Status!.State).ShouldBe(TestResourceWaitState.Acquired);
    }

    [Fact]
    public async Task EarlierQueuedRun_GoesFirst_EvenWhenALaterRunsResourcesAreFree()
    {
        var holder = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "resource:one"), _ => { }, _ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        try
        {
            var firstLog = new WaitLog();
            var first = Coordinator().AcquireAsync(Needs("/wt/a/B.csproj", false, "resource:one", "resource:two"), firstLog.Add, cancel.Token);
            await WaitForAsync(() => firstLog.Last is not null, "the first queued run did not wait");

            var secondLog = new WaitLog();
            var second = Coordinator().AcquireAsync(Needs("/wt/a/C.csproj", false, "resource:two"), secondLog.Add, cancel.Token);
            await WaitForAsync(() => secondLog.Last is not null, "the second queued run did not wait");

            var blocker = (secondLog.Last!.BlockedBy).ShouldHaveSingleItem();
            ((blocker.Resource, blocker.Kind, blocker.Project)).ShouldBe(("resource:two", TestResourceBlockerKind.Queued, "/wt/a/B.csproj"));
            (secondLog.Last.QueuedAhead).ShouldBe(1);

            holder.Dispose();
            var firstLease = await first.WaitAsync(Timeout, _ct);
            await Task.Delay(100, _ct);
            (second.IsCompleted).ShouldBeFalse();

            firstLease.Dispose();
            using var secondLease = await second.WaitAsync(Timeout, _ct);
            (secondLease.Status!.State).ShouldBe(TestResourceWaitState.Acquired);
        }
        finally
        {
            await cancel.CancelAsync();
            holder.Dispose();
        }
    }

    [Fact]
    public async Task ContainerProjects_WithDisjointKeys_RunConcurrently()
    {
        using var holder = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", true, "project:r/A.csproj"), _ => { }, _ct);
        var log = new WaitLog();

        using var other = await Coordinator().AcquireAsync(Needs("/wt/a/B.csproj", true, "project:r/B.csproj"), log.Add, _ct)
            .WaitAsync(Timeout, _ct);

        (other.Status!.State).ShouldBe(TestResourceWaitState.Acquired);
        (log.All).ShouldBeEmpty();
    }

    [Fact]
    public async Task ContainerProject_WithoutExclusiveKeys_DoesNotCoordinate()
    {
        using var holder = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", true, "project:r/A.csproj"), _ => { }, _ct);
        var log = new WaitLog();

        using var other = await Coordinator().AcquireAsync(Needs("/wt/a/B.csproj", true), log.Add, _ct)
            .WaitAsync(Timeout, _ct);

        (other.Needs.UsesContainers).ShouldBeTrue();
        (other.Status).ShouldBeNull();
        (log.All).ShouldBeEmpty();
        (Files(_directory.ResourceLeasesDirectory)).ShouldBe(2);
        (Files(_directory.ResourceQueueDirectory)).ShouldBe(0);
    }

    [Fact]
    public async Task Cancellation_WhileWaiting_RemovesTheTicket()
    {
        using var holder = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "port:1"), _ => { }, _ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var log = new WaitLog();
        var waiting = Coordinator().AcquireAsync(Needs("/wt/a/B.csproj", false, "port:1"), log.Add, cancel.Token);
        await WaitForAsync(() => log.Last is not null, "the run did not wait");
        (Files(_directory.ResourceQueueDirectory)).ShouldBe(2);

        await cancel.CancelAsync();

        _ = await (() => waiting.WaitAsync(Timeout, _ct)).ShouldThrowAsync<OperationCanceledException>();
        (Files(_directory.ResourceQueueDirectory)).ShouldBe(0);
    }

    [Fact]
    public async Task CrashedHolder_IsRecovered_AndItsEntriesRemoved()
    {
        using var holder = LeaseHolderProcess.Start("resource", _root, "port:4444", "1");
        (holder.WaitForLine("READY", "ERROR")).ShouldBe("READY");
        var log = new WaitLog();
        var waiting = Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "port:4444"), log.Add, _ct);
        await WaitForAsync(() => log.Last is not null, "the run did not wait for the other process");
        var blocker = (log.Last!.BlockedBy).ShouldHaveSingleItem();
        ((blocker.ProcessId, blocker.Worktree, blocker.Project)).ShouldBe((holder.ProcessId, "holder-worktree", "Holder.csproj"));

        holder.Kill();

        using var lease = await waiting.WaitAsync(Timeout, _ct);
        (lease.Status!.State).ShouldBe(TestResourceWaitState.Acquired);
        (Directory.GetFiles(_directory.ResourceLeasesDirectory)).Any(f => Path.GetFileName(f).Contains($"_{holder.ProcessId}_", StringComparison.Ordinal)).ShouldBeFalse();
    }

    [Fact]
    public async Task AnotherProcess_WaitsForThisProcess()
    {
        var lease = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "container:db"), _ => { }, _ct);
        using var holder = LeaseHolderProcess.Start("resource", _root, "container:db", "0");
        try
        {
            (holder.WaitForLine("WAITING", "READY", "ERROR")).StartsWith("WAITING 1", StringComparison.Ordinal).ShouldBeTrue();
        }
        finally
        {
            lease.Dispose();
        }

        (holder.WaitForLine("READY", "ERROR")).ShouldBe("READY");
    }

    [Fact]
    public async Task OrphanSidecars_AreRemoved()
    {
        var orphan = Path.Combine(_directory.ResourceQueueDirectory, "00000000000000000001_1_dead.json");
        File.WriteAllText(orphan, "{}");

        using var lease = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "port:1"), _ => { }, _ct);

        (File.Exists(orphan)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid-json")]
    [InlineData("invalid-schema")]
    [InlineData("null-key")]
    public async Task UnreadableHeldLease_FailsClosed_WithoutGrantingResources(string corruption)
    {
        using var holder = await Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", true, "port:4444"), _ => { }, _ct);
        var sidecar = (Directory.GetFiles(_directory.ResourceLeasesDirectory, "*.json")).ShouldHaveSingleItem();
        if (corruption == "missing")
        {
            File.Delete(sidecar);
        }
        else
        {
            File.WriteAllText(sidecar, corruption switch
            {
                "invalid-json" => "{",
                "null-key" => File.ReadAllText(sidecar).Replace("\"port:4444\"", "null", StringComparison.Ordinal),
                _ => "{}",
            });
        }

        var error = await (() =>
            Coordinator().AcquireAsync(Needs("/wt/b/B.csproj", true, "port:4444"), _ => { }, _ct)).ShouldThrowExactlyAsync<ExecutionCoordinationException>();

        (error.Message).Contains("Cannot interpret held test resource entry", StringComparison.Ordinal).ShouldBeTrue();
        _ = (Directory.GetFiles(_directory.ResourceLeasesDirectory, "*.lease")).ShouldHaveSingleItem();
        (Directory.GetFiles(_directory.ResourceQueueDirectory)).ShouldBeEmpty();
    }

    [Fact]
    public async Task UnparseableHeldFilename_FailsClosed()
    {
        var path = Path.Combine(_directory.ResourceLeasesDirectory, "invalid.lease");
        using var held = ExclusiveFileLock.TryAcquire(path, FileMode.CreateNew);
        (held).ShouldNotBeNull();

        _ = await (() =>
            Coordinator().AcquireAsync(Needs("/wt/a/A.csproj", false, "port:4444"), _ => { }, _ct)).ShouldThrowExactlyAsync<ExecutionCoordinationException>();
        (File.Exists(path)).ShouldBeTrue();
    }

    [Fact]
    public async Task DeclaredPortInUseOutsidePiston_IsAWarning()
    {
        using var lease = await Coordinator(isPortInUse: port => port == 5432)
            .AcquireAsync(Needs("/wt/a/A.csproj", false, "port:5432", "port:6000", "container:db"), _ => { }, _ct);

        var warning = (lease.Warnings).ShouldHaveSingleItem();
        (warning).Contains("5432", StringComparison.Ordinal).ShouldBeTrue();
        (lease.Resources.Warnings).ShouldBe(lease.Warnings);
    }

    [Fact]
    public void IsPortInUse_DetectsABoundListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            (MachineResourceCoordinator.IsPortInUse(port)).ShouldBeTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

}
