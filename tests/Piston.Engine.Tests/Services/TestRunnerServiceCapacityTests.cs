// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestRunnerServiceCapacityTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly List<string> _inputDirectories = [];

    public void Dispose()
    {
        foreach (var directory in _inputDirectories.Where(Directory.Exists))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private string CreateInputDirectory()
    {
        var directory = Directory.CreateTempSubdirectory("piston-scheduled-input-").FullName;
        _inputDirectories.Add(directory);
        return directory;
    }

    [Fact]
    public async Task DirectSolutionRun_ReportsProjectCompleted()
    {
        var strategy = new GatedStrategy();
        strategy.ReleaseDiscovery();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var completed = new List<ProjectTestResult>();

        var result = await sut.RunTestsAsync(
            "/w/App.slnx",
            testProjectPaths: null,
            filter: null,
            collectCoverage: false,
            new TestRunCallbacks { OnProjectCompleted = completed.Add },
            CancellationToken.None);

        var single = Assert.Single(completed);
        Assert.Equal("/w/App.slnx", single.ProjectPath);
        _ = Assert.Single(result.Suites);
    }

    [Fact]
    public async Task ScheduledDiscoverySharesCapacityWithExecution()
    {
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);

        await AssertExecutionWaitsForDiscoveryAsync(sut, strategy);
    }

    [Fact]
    public async Task EquivalentDiscoveryPromotesSharedWorkAndSurvivesOneRequesterCancelling()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered] };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var firstResults = new List<TestResult>();
        var secondResults = new List<TestResult>();
        var inputs = new Dictionary<string, WorkInputStamp> { [project] = stamp };
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(ct);
        var first = sut.DiscoverTestsAsync([project], null, (_, tests) => firstResults.AddRange(tests),
            new TestRunCallbacks { Automatic = true, Lane = WorkLane.Bulk, ProjectInputStamps = inputs },
            firstCancellation.Token);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            Assert.Equal(WorkState.Held, Assert.Single(scheduler.Snapshot.Items).State);
            var second = sut.DiscoverTestsAsync([project], null, (_, tests) => secondResults.AddRange(tests),
                new TestRunCallbacks { Lane = WorkLane.Interactive, ProjectInputStamps = inputs }, ct);
            await strategy.DiscoveryStarted.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var item = Assert.Single(scheduler.Snapshot.Items);
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.Equal(WorkState.Running, item.State);

            await firstCancellation.CancelAsync();
            await first.WaitAsync(ct);
            strategy.ReleaseDiscovery();
            await second.WaitAsync(ct);

            _ = Assert.Single(strategy.DiscoveryRequests);
            Assert.Empty(firstResults);
            Assert.Equal([discovered], secondResults);
        }
        finally
        {
            strategy.ReleaseDiscovery();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task SharedDiscoveryStreamsAndReplaysProgressAfterItsFirstRequesterLeaves()
    {
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var one = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var two = new TestResult("A.Tests.Two", "Two", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new StreamingDiscoveryStrategy([one, two]);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var firstSnapshots = new ConcurrentQueue<IReadOnlyList<TestResult>>();
        var secondSnapshots = new ConcurrentQueue<IReadOnlyList<TestResult>>();
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = sut.DiscoverTestsAsync([project], null, (_, tests) => firstSnapshots.Enqueue(tests),
            callbacks, firstCancellation.Token);
        try
        {
            await strategy.Started.Task.WaitAsync(_ct);
            var second = sut.DiscoverTestsAsync([project], null, (_, tests) => secondSnapshots.Enqueue(tests), callbacks, _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            strategy.Publish([one]);
            Assert.Equal([one], Assert.Single(firstSnapshots));
            Assert.Equal([one], Assert.Single(secondSnapshots));

            await firstCancellation.CancelAsync();
            await first.WaitAsync(_ct);
            strategy.Publish([one, two]);
            _ = Assert.Single(firstSnapshots);
            Assert.Equal([one, two], secondSnapshots.Last());
            Assert.False(second.IsCompleted);

            var third = sut.DiscoverTestsAsync([project], null, (projectPath, tests) =>
            {
                Assert.Equal([one, two], tests);
                _ = replayed.TrySetResult();
                throw new InvalidOperationException("late callback");
            }, callbacks, _ct);
            await replayed.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
            _ = strategy.Release.TrySetResult();
            await second.WaitAsync(_ct);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => third.WaitAsync(_ct));
            Assert.Equal("late callback", error.Message);
            Assert.Equal(1, strategy.Calls);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task WithdrawingExplicitDiscoveryDemandRestoresAutomaticPause()
    {
        var ct = _ct;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var inputs = new Dictionary<string, WorkInputStamp> { [project] = stamp };
        using var explicitCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scheduler.SetPaused(true);
        var automatic = sut.DiscoverTestsAsync([project], null, (_, _) => { },
            new TestRunCallbacks { Automatic = true, Lane = WorkLane.Bulk, ProjectInputStamps = inputs }, ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            var heldAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Changed += snapshot =>
            {
                if (snapshot.Items.Any(item => item.Kind == WorkKind.Discover && item.State == WorkState.Held))
                {
                    _ = heldAgain.TrySetResult();
                }
            };
            var explicitRun = sut.DiscoverTestsAsync([project], null, (_, _) => { },
                new TestRunCallbacks { Lane = WorkLane.Interactive, ProjectInputStamps = inputs },
                explicitCancellation.Token);
            await strategy.DiscoveryStarted.WaitAsync(ct);
            await explicitCancellation.CancelAsync();
            await explicitRun.WaitAsync(ct);
            await heldAgain.Task.WaitAsync(ct);

            var item = Assert.Single(scheduler.Snapshot.Items);
            Assert.Equal(WorkLane.Bulk, item.Lane);
            Assert.Equal(WorkState.Held, item.State);
            Assert.False(automatic.IsCompleted);

            scheduler.SetPaused(false);
            strategy.ReleaseDiscovery();
            await automatic.WaitAsync(ct);
        }
        finally
        {
            strategy.ReleaseDiscovery();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task DiscoveryWithDifferentFiltersDoesNotShareWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], "first", (_, _) => { }, callbacks, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        var second = sut.DiscoverTestsAsync([project], "second", (_, _) => { }, callbacks, ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            Assert.Equal(2, scheduler.Snapshot.Items.Count(item => item.Kind == WorkKind.Discover));
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }
        await Task.WhenAll(first, second).WaitAsync(ct);
        Assert.Equal(2, strategy.DiscoveryRequests.Count);
    }

    [Fact]
    public async Task DiscoveryAfterResetDoesNotAttachToOldEpochWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered], IgnoreDiscoveryCancellation = true };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var oldResults = new List<TestResult>();
        var newResults = new List<TestResult>();
        var first = sut.DiscoverTestsAsync([project], null, (_, tests) => oldResults.AddRange(tests), callbacks, ct);
        try
        {
            await strategy.DiscoveryStarted.WaitAsync(ct);
            scheduler.Reset();
            await scheduler.SettledAsync().WaitAsync(ct);
            var second = sut.DiscoverTestsAsync([project], null, (_, tests) => newResults.AddRange(tests), callbacks, ct);
            await strategy.SecondDiscoveryStarted.WaitAsync(ct);
            strategy.ReleaseDiscovery();
            await Task.WhenAll(first, second).WaitAsync(ct);

            Assert.Empty(oldResults);
            Assert.Equal([discovered], newResults);
            Assert.Equal(2, strategy.DiscoveryRequests.Count);
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }
    }

    [Fact]
    public async Task WithdrawingDiscoveryDuringSchedulerShutdownDoesNotThrow()
    {
        var ct = _ct;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var strategy = new GatedStrategy { IgnoreDiscoveryCancellation = true };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, firstCancellation.Token);
        try
        {
            await strategy.DiscoveryStarted.WaitAsync(ct);
            var second = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var stopping = scheduler.DisposeAsync().AsTask();

            await firstCancellation.CancelAsync();
            await first.WaitAsync(ct);
            strategy.ReleaseDiscovery();
            await Task.WhenAll(second, stopping).WaitAsync(ct);
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }
    }

    [Fact]
    public async Task DiscoveryCallbackFailureDoesNotFailAnotherRequester()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered] };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => throw new InvalidOperationException("callback"),
            callbacks, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        var results = new List<TestResult>();
        var second = sut.DiscoverTestsAsync([project], null, (_, tests) => results.AddRange(tests), callbacks, ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        strategy.ReleaseDiscovery();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(ct));
        await second.WaitAsync(ct);
        Assert.Equal("callback", error.Message);
        Assert.Equal([discovered], results);
        _ = Assert.Single(strategy.DiscoveryRequests);
    }

    [Fact]
    public async Task CancellingLastDiscoveryRequesterCancelsQueuedWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scheduler.SetPaused(true);
        var discovery = sut.DiscoverTestsAsync([project], null, (_, _) => { },
            new TestRunCallbacks
            {
                Automatic = true,
                ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
            }, request.Token);
        await scheduler.SettledAsync().WaitAsync(ct);
        await request.CancelAsync();
        await discovery.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);

        Assert.Equal(WorkState.Cancelled, Assert.Single(scheduler.Snapshot.Items).State);
        Assert.Empty(strategy.DiscoveryRequests);
    }

    [Fact]
    public async Task CancellingSharedDiscoveryFromQueueCancelsEveryRequester()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        var second = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = Assert.Single(scheduler.Snapshot.Items);
        Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct));

        var firstError = await Assert.ThrowsAsync<ScheduledDiscoveryCancelledException>(() => first.WaitAsync(ct));
        var secondError = await Assert.ThrowsAsync<ScheduledDiscoveryCancelledException>(() => second.WaitAsync(ct));
        Assert.Equal([project], firstError.Projects);
        Assert.Equal([project], secondError.Projects);
        _ = Assert.Single(strategy.DiscoveryRequests);
    }

    [Fact]
    public async Task QueueCancellationWinsAgainstConcurrentDiscoveryAttachment()
    {
        var ct = _ct;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
        using var releaseLoop = new ManualResetEventSlim();
        var blockedLoop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await strategy.DiscoveryStarted.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var item = Assert.Single(scheduler.Snapshot.Items);
            var armed = 1;
            scheduler.Changed += snapshot =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    _ = blockedLoop.TrySetResult();
                    releaseLoop.Wait(ct);
                }
            };
            scheduler.Note(item.Id, "Hold scheduler for cancellation race.");
            await blockedLoop.Task.WaitAsync(ct);

            var cancellation = scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User);
            var second = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
            releaseLoop.Set();

            Assert.True(await cancellation.WaitAsync(ct));
            _ = await Assert.ThrowsAsync<ScheduledDiscoveryCancelledException>(() => first.WaitAsync(ct));
            _ = await Assert.ThrowsAsync<ScheduledDiscoveryCancelledException>(() => second.WaitAsync(ct));
            _ = Assert.Single(strategy.DiscoveryRequests);
        }
        finally
        {
            releaseLoop.Set();
            strategy.ReleaseDiscovery();
        }
    }

    [Fact]
    public async Task DiscoveryDoesNotPublishResultsWhenItsInputsChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var file = Path.Combine(root, "Code.cs");
        File.WriteAllText(file, "class Before {}");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered], ReportPartialDiscovery = true };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var results = new List<TestResult>();
        var discovery = sut.DiscoverTestsAsync([project], null, (_, tests) => results.AddRange(tests),
            new TestRunCallbacks { ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp } }, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        File.WriteAllText(file, "class After {}");
        strategy.ReleaseDiscovery();
        await discovery.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);

        Assert.Empty(results);
        Assert.Equal(WorkState.Superseded, Assert.Single(scheduler.Snapshot.Items).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingDiscoveryReportsOnlyTheCancelledProject(bool cancelRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var discovery = sut.DiscoverTestsAsync([@"C:\repo\A.csproj", @"C:\repo\B.csproj"], null, (_, _) => { }, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        string cancelled;
        try
        {
            var item = Assert.Single(scheduler.Snapshot.Items,
                item => item.State == (cancelRunning ? WorkState.Running : WorkState.Ready));
            cancelled = Assert.IsType<string>(item.Project);
            Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct));
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }

        var error = await Assert.ThrowsAsync<ScheduledDiscoveryCancelledException>(() => discovery.WaitAsync(ct));
        Assert.Equal([cancelled], error.Projects);
        Assert.Contains(strategy.DiscoveryRequests, project => project != cancelled);
    }

    [Fact]
    public async Task ScheduledDiscoveryInheritsRunPriorityAndOrigin()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(ct);
        var discovery = sut.DiscoverTestsAsync([@"C:\repo\A.csproj", @"C:\repo\B.csproj"], null, (_, _) => { },
            new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                Automatic = true,
                Origin = new WorkOrigin("FileChange", [@"C:\repo\A.cs"], "run-1"),
                FailedProjects = new HashSet<string>(StringComparer.Ordinal) { @"C:\repo\B.csproj" },
            }, ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            var items = scheduler.Snapshot.Items.Where(item => item.Kind == WorkKind.Discover).ToArray();
            Assert.Equal(2, items.Length);
            Assert.All(items, item =>
            {
                Assert.Equal(WorkState.Held, item.State);
                Assert.Equal(WorkLane.Interactive, item.Lane);
                Assert.Equal("run-1", item.Origin.RunId);
                Assert.Equal("FileChange", item.Origin.Trigger);
                Assert.Equal([@"C:\repo\A.cs"], item.Origin.ChangedFiles);
            });
            scheduler.SetPaused(false);
            await strategy.DiscoveryStarted.WaitAsync(ct);
            Assert.Equal(@"C:\repo\B.csproj", Assert.Single(strategy.DiscoveryRequests));
        }
        finally
        {
            strategy.ReleaseDiscovery();
            scheduler.SetPaused(false);
        }
        await discovery.WaitAsync(ct);
    }

    [Fact]
    public async Task ScheduledDiscoverySubmitsPreviouslyFailedProjectsFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var projects = new GatedDiscoveryProjects();
        var discovery = Task.Run(() => sut.DiscoverTestsAsync(projects, null, (_, _) => { },
            new TestRunCallbacks
            {
                FailedProjects = new HashSet<string>(StringComparer.Ordinal) { @"C:\repo\B.csproj" },
            }, ct), ct);

        try
        {
            await projects.EnumeratingSecond.Task.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            Assert.DoesNotContain(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Discover);
            _ = projects.Release.TrySetResult();
            await strategy.DiscoveryStarted.WaitAsync(ct);
            Assert.Equal(@"C:\repo\B.csproj", Assert.Single(strategy.DiscoveryRequests));
        }
        finally
        {
            _ = projects.Release.TrySetResult();
            strategy.ReleaseDiscovery();
        }

        await discovery.WaitAsync(ct);
    }

    [Fact]
    public async Task ScheduledRunsExposeOneItemPerProject()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        var scope = SourceInputScope.ForDirectory(CreateInputDirectory());
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 9);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var origin = new WorkOrigin("FileChange", [@"C:\repo\A.cs"], "run-1");
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                Origin = origin,
                Attempt = 2,
                FailedProjects = new HashSet<string>(StringComparer.Ordinal) { @"C:\repo\B.csproj" },
                ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [@"C:\repo\B.csproj"] = stamp },
            }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        try
        {
            var items = scheduler.Snapshot.Items.Where(item => item.Kind == WorkKind.TestProject).ToArray();
            Assert.Equal(2, items.Length);
            Assert.Equal(@"C:\repo\B.csproj", Assert.Single(items, item => item.State == WorkState.Running).Project);
            _ = Assert.Single(items, item => item.State != WorkState.Running);
            Assert.Equal(stamp, Assert.Single(items, item => item.Project == @"C:\repo\B.csproj").InputStamp);
            Assert.Null(Assert.Single(items, item => item.Project == @"C:\repo\A.csproj").InputStamp);
            Assert.All(items, item =>
            {
                Assert.Equal(WorkLane.Interactive, item.Lane);
                Assert.Equal("run-1", item.Origin.RunId);
                Assert.Equal("FileChange", item.Origin.Trigger);
                Assert.Equal([@"C:\repo\A.cs"], item.Origin.ChangedFiles);
                Assert.Equal(2, item.Attempt);
            });
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        Assert.Equal(2, result.Projects.Count);
        Assert.Equal([@"C:\repo\A.csproj", @"C:\repo\B.csproj"], result.Projects.Select(project => project.ProjectPath));
        Assert.All(result.Projects, project => Assert.False(project.Crashed));
        Assert.All(result.Projects, project => Assert.False(project.Superseded));
    }

    [Fact]
    public async Task ConcurrentRequestsForSameProjectSerializeWithoutBlockingOtherProjects()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        _ = Directory.CreateDirectory(Path.Combine(root, "A"));
        var project = Path.Combine(root, "A", "A.csproj");
        var alias = Path.Combine(root, "A", "..", "A", "A.csproj");
        var other = Path.Combine(root, "B.csproj");
        var strategy = new ProjectBlockingStrategy(project, other);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "test.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        Task<TestRunResult> Run(string target) =>
            sut.RunTestsAsync(workspace.SolutionPath, [target], null, false, new TestRunCallbacks(), ct);

        var first = Run(project);
        await strategy.FirstStarted.Task.WaitAsync(ct);
        var same = Run(alias);
        var independent = Run(other);
        try
        {
            await strategy.OtherStarted.Task.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var blocked = Assert.Single(scheduler.Snapshot.Items, item => item.Project == alias);
            Assert.Equal(WorkState.WaitingForResource, blocked.State);
            Assert.Equal(2, strategy.Requests.Count);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        _ = await Task.WhenAll(first, same, independent).WaitAsync(ct);
        Assert.Equal(3, strategy.Requests.Count);
    }

    [Theory]
    [InlineData("unchanged", false, false)]
    [InlineData("changed", true, false)]
    [InlineData("unreadable", true, false)]
    [InlineData("changed", true, true)]
    public async Task ScheduledProjectRejectsChangedOrUnverifiableInputs(string change, bool superseded, bool mapping)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = CreateInputDirectory();
        var source = Path.Combine(directory, "Test.cs");
        await File.WriteAllTextAsync(source, "original", ct);
        var scope = SourceInputScope.ForDirectory(directory);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 1);
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), directory, Path.Combine(directory, "test.slnx"), "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        const string project = @"C:\repo\A.csproj";
        ProjectTestResult? discarded = null;
        var kind = mapping ? WorkKind.MapCoverage : WorkKind.TestProject;
        var run = sut.RunTestsAsync(workspace.SolutionPath, [project], null, false,
            new TestRunCallbacks
            {
                Kind = kind,
                ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
                OnDiscardedProjectResult = result => discarded = result,
            }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        try
        {
            if (change == "changed")
            {
                await File.WriteAllTextAsync(source, "changed", ct);
            }
            else if (change == "unreadable")
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        Assert.Equal(superseded, Assert.Single(result.Projects).Superseded);
        Assert.Equal(superseded, discarded is not null);
        Assert.Equal(superseded ? WorkState.Superseded : WorkState.Done,
            Assert.Single(scheduler.Snapshot.Items, item => item.Kind == kind).State);
    }

    [Fact]
    public async Task StaleQueuedProjectIsSupersededBeforeExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var directoryA = CreateInputDirectory();
        var directoryB = CreateInputDirectory();
        var sourceB = Path.Combine(directoryB, "Test.cs");
        await File.WriteAllTextAsync(sourceB, "original", ct);
        var scopeA = SourceInputScope.ForDirectory(directoryA);
        var scopeB = SourceInputScope.ForDirectory(directoryB);
        const string projectA = @"C:\repo\A.csproj";
        const string projectB = @"C:\repo\B.csproj";
        var stamps = new Dictionary<string, WorkInputStamp>
        {
            [projectA] = new(scopeA, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scopeA)), 1),
            [projectB] = new(scopeB, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scopeB)), 1),
        };
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), directoryA, Path.Combine(directoryA, "test.slnx"), "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [projectA, projectB], null, false,
            new TestRunCallbacks { ProjectInputStamps = stamps }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        try
        {
            Assert.Equal(WorkState.Ready, Assert.Single(scheduler.Snapshot.Items, item => item.Project == projectB).State);
            await File.WriteAllTextAsync(sourceB, "changed", ct);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        Assert.False(Assert.Single(result.Projects, project => project.ProjectPath == projectA).Superseded);
        Assert.True(Assert.Single(result.Projects, project => project.ProjectPath == projectB).Superseded);
        Assert.Equal([projectA], strategy.Requests);
    }

    [Fact]
    public async Task ChangedGenerationSupersedesUnstampedProjectBeforeExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler();
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), root, Path.Combine(root, "test.slnx"), "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        scheduler.InvalidateInputs(workspace, 2, [Path.Combine(root, "changed.cs")]);

        var run = await sut.RunTestsAsync(workspace.SolutionPath, [Path.Combine(root, "A.csproj")], null, false,
            new TestRunCallbacks { InputGeneration = 1 }, ct).WaitAsync(ct);

        Assert.True(Assert.Single(run.Projects).Superseded);
        Assert.Empty(strategy.Requests);
    }

    [Fact]
    public async Task CancellingScheduledProjectDoesNotProduceSuccessfulResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj"],
            null, false, new TestRunCallbacks(), ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = Assert.Single(scheduler.Snapshot.Items, item => item.State == WorkState.Running);
        scheduler.Cancel(item.Id, "Cancelled by user.");

        var result = await run.WaitAsync(ct);
        var project = Assert.Single(result.Projects);
        Assert.True(project.Cancelled);
        Assert.False(project.Crashed);
        Assert.Empty(project.Suites);
        Assert.Null(result.RunnerError);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task InterruptingOneProjectPreservesTheOtherProject(bool supersede, bool interruptRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var completed = new ConcurrentQueue<ProjectTestResult>();
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks { OnProjectCompleted = completed.Enqueue }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        string interrupted;
        try
        {
            var item = Assert.Single(scheduler.Snapshot.Items,
                item => item.State == (interruptRunning ? WorkState.Running : WorkState.Ready));
            interrupted = Assert.IsType<string>(item.Project);
            if (supersede)
            {
                scheduler.Supersede(item.Id);
            }
            else
            {
                Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct));
            }
            await scheduler.SettledAsync().WaitAsync(ct);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        Assert.Null(result.RunnerError);
        var discarded = Assert.Single(result.Projects, project => project.ProjectPath == interrupted);
        Assert.Equal(supersede, discarded.Superseded);
        Assert.Equal(!supersede, discarded.Cancelled);
        Assert.False(discarded.Crashed);
        Assert.Empty(discarded.Suites);
        var unaffected = Assert.Single(result.Projects, project => project.ProjectPath != interrupted);
        Assert.False(unaffected.Superseded);
        Assert.False(unaffected.Cancelled);
        Assert.False(unaffected.Crashed);
        Assert.Equal(2, completed.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedProjectDiscardsLateRunnerArtifacts(bool supersede)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new CancelledResultStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        ProjectTestResult? abandoned = null;
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"], null, false,
            new TestRunCallbacks { OnDiscardedProjectResult = result => abandoned = result }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = Assert.Single(scheduler.Snapshot.Items, item => item.State == WorkState.Running);
        if (supersede)
        {
            scheduler.Supersede(item.Id);
        }
        else
        {
            Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct));
        }

        var result = await run.WaitAsync(ct);
        Assert.Same(strategy.Result, abandoned);
        var project = Assert.Single(result.Projects);
        Assert.Equal(supersede, project.Superseded);
        Assert.Equal(!supersede, project.Cancelled);
        Assert.Empty(result.Suites);
        Assert.Empty(result.CoverageReportPaths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingScheduledRetryLeavesOtherProjectsRunning(bool cancelRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks { Attempt = 1 }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        string cancelled;
        try
        {
            var item = Assert.Single(scheduler.Snapshot.Items,
                item => item.State == (cancelRunning ? WorkState.Running : WorkState.Ready));
            cancelled = Assert.IsType<string>(item.Project);
            Assert.True(await scheduler.TryCancelAsync(item.Id).WaitAsync(ct));
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        Assert.True(Assert.Single(result.Projects, project => project.ProjectPath == cancelled).Cancelled);
        Assert.False(Assert.Single(result.Projects, project => project.ProjectPath != cancelled).Cancelled);
    }

    [Fact]
    public async Task UserCancelledCoverageMappingIsNotReportedAsACrashedProject()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"],
            "class", true, new TestRunCallbacks { Kind = WorkKind.MapCoverage, Lane = WorkLane.Background }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = Assert.Single(scheduler.Snapshot.Items, item => item.State == WorkState.Running);
        Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct));

        _ = await Assert.ThrowsAsync<ScheduledMapCoverageCancelledException>(() => run.WaitAsync(ct));
    }

    [Fact]
    public async Task UserCancelledMappingPreservesLateRunnerArtifactsForCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new CancelledResultStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"],
            "class", true, new TestRunCallbacks { Kind = WorkKind.MapCoverage, Lane = WorkLane.Background }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = Assert.Single(scheduler.Snapshot.Items, item => item.State == WorkState.Running);
        Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct));

        var error = await Assert.ThrowsAsync<ScheduledMapCoverageCancelledException>(() => run.WaitAsync(ct));
        Assert.Same(strategy.Result, error.PartialResult);
    }

    [Fact]
    public async Task PreemptedMappingReleasesLateArtifactsBeforeRestarting()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new CancelledResultStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var abandoned = new TaskCompletionSource<ProjectTestResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"], "class", true,
            new TestRunCallbacks
            {
                Kind = WorkKind.MapCoverage,
                Lane = WorkLane.Background,
                OnDiscardedProjectResult = result => abandoned.TrySetResult(result),
                OnProjectInterrupted = project => interrupted.TrySetResult(project),
            }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.MapCoverage);
        try
        {
            var foreground = scheduler.Submit(new WorkRequest(WorkKind.Plan, WorkLane.Interactive, workspace,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
            Assert.Equal(WorkState.Done, (await foreground.Completion.WaitAsync(ct)).State);
            Assert.Equal(@"C:\repo\A.csproj", await interrupted.Task.WaitAsync(ct));
            Assert.Same(strategy.Result, await abandoned.Task.WaitAsync(ct));
        }
        finally
        {
            _ = await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User);
        }

        _ = await Assert.ThrowsAsync<ScheduledMapCoverageCancelledException>(() => run.WaitAsync(ct));
    }

    [Fact]
    public async Task FailedResourceReleaseDiscardsTheCompletedMappingResult()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(new GatedStrategy(), scheduler, workspace, new FailingReleaseGate());
        ProjectTestResult? discarded = null;
        var result = await sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"], "class", true,
            new TestRunCallbacks
            {
                Kind = WorkKind.MapCoverage,
                Lane = WorkLane.Background,
                OnDiscardedProjectResult = project => discarded = project,
            }, ct).WaitAsync(ct);

        Assert.NotNull(discarded);
        Assert.Equal(@"C:\repo\A.csproj", discarded.ProjectPath);
        Assert.True(Assert.Single(result.Projects).Crashed);
        Assert.Contains("Could not release external resources", result.RunnerError);
    }

    [Fact]
    public async Task ScheduledMachineResourceWaitLeavesWorkerFree()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        var resources = new BlockingResourceGate();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources);
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks(), ct);
        await resources.Waiting.Task.WaitAsync(ct);
        try
        {
            await strategy.ExecutionStarted.WaitAsync(ct);
            Assert.Equal(@"C:\repo\B.csproj", Assert.Single(strategy.Requests).ProjectPath);
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        Assert.Equal(2, result.Projects.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RunTestsAsync_ForwardsDiscoveryReuseToEveryRequest(int projects)
    {
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var targets = projects == 0 ? null : Enumerable.Range(0, projects).Select(index => $"/w/{index}.csproj").ToArray();

        _ = await sut.RunTestsAsync(
            "/w/App.slnx", targets, filter: "Name=Test", collectCoverage: true,
            new TestRunCallbacks { ReuseDiscovery = true }, TestContext.Current.CancellationToken);

        Assert.Equal(Math.Max(1, projects), strategy.Requests.Count);
        Assert.All(strategy.Requests, request => Assert.True(request.ReuseDiscovery));
    }

    [Fact]
    public async Task ScheduledProjectsIsolateExceptionsAndReportProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        var events = new ConcurrentQueue<string>();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(new ReportingStrategy(), scheduler, workspace, resources: null);
        var result = await sut.RunTestsAsync(workspace.SolutionPath, ["bad.csproj", "good.csproj"], null, false,
            new TestRunCallbacks
            {
                OnProjectStarted = project => events.Enqueue($"start {project}"),
                OnProjectProgress = (project, _) => events.Enqueue($"progress {project}"),
                OnProjectCompleted = project => events.Enqueue($"done {project.ProjectPath}"),
            }, ct);

        var bad = Assert.Single(result.Projects, project => project.ProjectPath == "bad.csproj");
        Assert.True(bad.Crashed);
        Assert.Contains("project crash", bad.RunnerError);
        Assert.False(Assert.Single(result.Projects, project => project.ProjectPath == "good.csproj").Crashed);
        var observed = events.ToList();
        Assert.Contains("start good.csproj", observed);
        Assert.Contains("progress good.csproj", observed);
        Assert.Contains("done good.csproj", observed);
        Assert.True(observed.IndexOf("start good.csproj") < observed.IndexOf("progress good.csproj"));
        Assert.True(observed.IndexOf("progress good.csproj") < observed.IndexOf("done good.csproj"));
        Assert.Contains("done bad.csproj", observed);
    }

    private static async Task AssertExecutionWaitsForDiscoveryAsync(ITestRunnerService sut, GatedStrategy strategy)
    {
        var discovery = sut.DiscoverTestsAsync(["/w/A.csproj"], null, (_, _) => { }, CancellationToken.None);
        await strategy.DiscoveryStarted.WaitAsync(TimeSpan.FromSeconds(10));

        var run = sut.RunTestsAsync(
            "/w/App.slnx",
            ["/w/B.csproj"],
            filter: null,
            collectCoverage: false,
            new TestRunCallbacks(),
            CancellationToken.None);

        var early = await Task.WhenAny(strategy.ExecutionStarted, Task.Delay(TimeSpan.FromMilliseconds(200)));
        Assert.NotSame(strategy.ExecutionStarted, early);

        strategy.ReleaseDiscovery();
        await discovery.WaitAsync(TimeSpan.FromSeconds(10));
        _ = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, strategy.MaxConcurrency);
    }

    private sealed class GatedDiscoveryProjects : IReadOnlyList<string>
    {
        public TaskCompletionSource EnumeratingSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count => 2;
        public string this[int index] => index switch
        {
            0 => @"C:\repo\A.csproj",
            1 => @"C:\repo\B.csproj",
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };

        public IEnumerator<string> GetEnumerator()
        {
            yield return this[0];
            _ = EnumeratingSecond.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            yield return this[1];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class BlockingStrategy : ITestExecutionStrategy
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Requests { get; } = new();

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            Requests.Enqueue(request.ProjectPath);
            _ = Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false);
        }
    }

    private sealed class ProjectBlockingStrategy(string first, string other) : ITestExecutionStrategy
    {
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OtherStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Requests { get; } = new();

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            Requests.Enqueue(request.ProjectPath);
            if (request.ProjectPath == first)
            {
                _ = FirstStarted.TrySetResult();
            }
            else if (request.ProjectPath == other)
            {
                _ = OtherStarted.TrySetResult();
            }

            await Release.Task.WaitAsync(ct);
            return new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false);
        }
    }

    private sealed class ReportingStrategy : ITestExecutionStrategy
    {
        public bool CanExecute(string projectPath) => true;

        public Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            if (request.ProjectPath == "bad.csproj")
            {
                throw new InvalidOperationException("project crash");
            }

            onProgress?.Invoke([new TestSuite("live", [], DateTimeOffset.UnixEpoch, TimeSpan.Zero)]);
            return Task.FromResult(new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false));
        }
    }

    private sealed class CancelledResultStrategy : ITestExecutionStrategy
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProjectTestResult Result { get; } = new(@"C:\repo\A.csproj", [], null, [], Crashed: false)
        {
            TemporaryDirectories = [@"C:\temp\piston-cancelled"],
        };

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            _ = Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                return Result;
            }

            throw new InvalidOperationException("The delay should only complete through cancellation.");
        }
    }

    private sealed class FailingReleaseGate : ITestResourceGate
    {
        public TestResourceNeeds Resolve(string projectPath) => TestResourceNeeds.None(projectPath);

        public Task<TestResourceLease> AcquireAsync(
            TestResourceNeeds needs, Action<TestResourceWait> onWaiting, CancellationToken ct) =>
            Task.FromResult(new TestResourceLease(needs, null, [], () => throw new InvalidOperationException("Release failed.")));
    }

    private sealed class BlockingResourceGate : ITestResourceGate
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TestResourceNeeds Resolve(string projectPath) => TestResourceNeeds.None(projectPath);

        public async Task<TestResourceLease> AcquireAsync(
            TestResourceNeeds needs, Action<TestResourceWait> onWaiting, CancellationToken ct)
        {
            if (needs.ProjectPath.EndsWith(@"A.csproj", StringComparison.Ordinal))
            {
                _ = Waiting.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }

            return TestResourceLease.Uncoordinated(needs);
        }
    }

    private sealed class StreamingDiscoveryStrategy(IReadOnlyList<TestResult> results) : ITestExecutionStrategy
    {
        private Action<IReadOnlyList<TestResult>>? _onPartial;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        public bool CanExecute(string projectPath) => true;

        public Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<IReadOnlyList<TestResult>> DiscoverAsync(
            string projectPath, string? filter, Action<IReadOnlyList<TestResult>>? onPartial, CancellationToken ct)
        {
            Calls++;
            _onPartial = onPartial;
            _ = Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return results;
        }

        public void Publish(IReadOnlyList<TestResult> tests) => _onPartial?.Invoke(tests);
    }

    private sealed class GatedStrategy : ITestExecutionStrategy
    {
        private readonly TaskCompletionSource _discoveryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondDiscoveryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _discoveryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _executionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _maxConcurrency;

        public Task DiscoveryStarted => _discoveryStarted.Task;

        public Task SecondDiscoveryStarted => _secondDiscoveryStarted.Task;

        public Task ExecutionStarted => _executionStarted.Task;

        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public ConcurrentQueue<ProjectTestRequest> Requests { get; } = new();
        public ConcurrentQueue<string> DiscoveryRequests { get; } = new();
        public IReadOnlyList<TestResult> DiscoveredResults { get; init; } = [];
        public bool ReportPartialDiscovery { get; init; }
        public bool IgnoreDiscoveryCancellation { get; init; }

        public void ReleaseDiscovery() => _discoveryGate.TrySetResult();

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request,
            Action<IReadOnlyList<TestSuite>>? onProgress,
            CancellationToken ct)
        {
            Enter();
            try
            {
                Requests.Enqueue(request);
                _ = _executionStarted.TrySetResult();
                await Task.Yield();
                var suite = new TestSuite(request.ProjectPath, [], DateTimeOffset.UtcNow, TimeSpan.Zero);
                return new ProjectTestResult(request.ProjectPath, [suite], null, [], Crashed: false);
            }
            finally
            {
                _ = Interlocked.Decrement(ref _active);
            }
        }

        public async Task<IReadOnlyList<TestResult>> DiscoverAsync(
            string projectPath,
            string? filter,
            Action<IReadOnlyList<TestResult>>? onPartial,
            CancellationToken ct)
        {
            Enter();
            try
            {
                DiscoveryRequests.Enqueue(projectPath);
                _ = _discoveryStarted.TrySetResult();
                if (DiscoveryRequests.Count > 1)
                {
                    _ = _secondDiscoveryStarted.TrySetResult();
                }
                await _discoveryGate.Task.WaitAsync(IgnoreDiscoveryCancellation ? CancellationToken.None : ct);
                if (ReportPartialDiscovery)
                {
                    onPartial?.Invoke(DiscoveredResults);
                }
                return DiscoveredResults;
            }
            finally
            {
                _ = Interlocked.Decrement(ref _active);
            }
        }

        private void Enter()
        {
            var active = Interlocked.Increment(ref _active);
            int seen;
            while (active > (seen = Volatile.Read(ref _maxConcurrency))
                && Interlocked.CompareExchange(ref _maxConcurrency, active, seen) != seen)
            {
            }
        }
    }
}
