// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorResetTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private const string Solution = "/fake/solution.slnx";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly string[] Projects = ["a.csproj"];

    [Fact]
    public async Task StartupGraphLoadIsScheduledAndRetriesAfterCancellation()
    {
        var state = new PistonState();
        var analyzer = new CancelledStartupGraphAnalyzer();
        await using var scheduler = new EngineScheduler();
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await analyzer.Started.Task.WaitAsync(Timeout, _ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(_ct);
            var graph = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.LoadGraph);
            Assert.Equal(WorkState.Running, graph.State);
            Assert.Equal(WorkLane.Bulk, graph.Lane);
            Assert.Equal("Startup", graph.Origin.Trigger);
            Assert.Equal(0, graph.Worker);
            Assert.True(await scheduler.TryCancelAsync(graph.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct));
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Cancelled, state.LastRun?.Status);

            var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, run!.Status);
            Assert.Equal(2, analyzer.InitializeCount);
        }
        finally
        {
            _ = analyzer.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task ResetCancelsStartupGraphBeforeReloadingIt()
    {
        var state = new PistonState();
        var analyzer = new CancelledStartupGraphAnalyzer();
        await using var scheduler = new EngineScheduler();
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await analyzer.Started.Task.WaitAsync(Timeout, _ct);
        try
        {
            await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.Equal(2, analyzer.InitializeCount);
            Assert.False(analyzer.InvalidatedDuringLoad);
            Assert.Equal(TestRunStatus.Completed, state.LastRun?.Status);
        }
        finally
        {
            _ = analyzer.Release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingOrDisposingCancelsAnInProgressGraphLoad(bool dispose)
    {
        var state = new PistonState();
        var analyzer = new CancelledStartupGraphAnalyzer();
        await using var scheduler = new EngineScheduler();
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(Solution);
            await analyzer.Started.Task.WaitAsync(Timeout, _ct);
            if (dispose)
            {
                await orchestrator.DisposeAsync().AsTask().WaitAsync(Timeout, _ct);
            }
            else
            {
                orchestrator.Stop();
                await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
                await scheduler.WhenDrainedAsync().WaitAsync(Timeout, _ct);
            }

            var graph = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.LoadGraph);
            Assert.Equal(WorkState.Cancelled, graph.State);
            Assert.Equal(TestRunStatus.Cancelled, state.LastRun?.Status);
            Assert.Null(state.LastBuild);
        }
        finally
        {
            _ = analyzer.Release.TrySetResult();
            await orchestrator.DisposeAsync();
        }
    }

    [Fact]
    public async Task ScheduledAnalysisIsVisibleAndCancellingItStopsTheRun()
    {
        var state = new PistonState();
        using var release = new ManualResetEventSlim();
        var analyzer = new BlockingImpactAnalyzer(release, _ct);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        try
        {
            await analyzer.Started.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var item = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Plan && item.Origin.RunId is not null);
            Assert.Equal(WorkState.Running, item.State);
            Assert.Equal(0, scheduler.Snapshot.Workers.Busy);
            Assert.Equal("Startup", item.Origin.Trigger);
            Assert.Equal(state.CurrentRun?.RunId, item.Origin.RunId);
            Assert.True(await scheduler.TryCancelAsync(item.Id).WaitAsync(_ct));
        }
        finally
        {
            release.Set();
        }

        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        Assert.Equal(TestRunStatus.Cancelled, state.LastRun?.Status);
        Assert.Null(state.LastBuild);
        _ = Assert.Single(state.RecentRuns);
    }

    [Fact]
    public async Task AnalysisFailureFaultsTheRun()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler();
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            new CountingImpactAnalyzer { FailAnalysis = true }, state, null, null, false,
            NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        Assert.Equal(TestRunStatus.Faulted, state.LastRun?.Status);
        Assert.Contains("Analysis failed", state.LastRun?.StatusReason);
        Assert.Equal(PistonPhase.Error, state.Phase);
        Assert.Null(state.CurrentRun);
        _ = Assert.Single(state.RecentRuns);
        Assert.Null(state.LastBuild);
    }

    [Fact]
    public async Task ScheduledPublicationCanBeCancelledBeforeItPublishes()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.Submit(new WorkRequest(WorkKind.Publish, WorkLane.Bulk, workspace,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            }))
        {
            NeedsWorker = false,
            Claims = [new ResourceClaim(ResourceKey.CoverageStore(workspace), ResourceMode.Exclusive)],
        });
        await started.Task.WaitAsync(Timeout, _ct);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            new CountingImpactAnalyzer(), state, null, null, false,
            NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(Solution);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            timeout.CancelAfter(Timeout);
            while (!scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.Publish && item.Id != blocker.Id && item.State == WorkState.WaitingForResource))
            {
                await Task.Delay(10, timeout.Token);
            }

            var item = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Publish && item.Id != blocker.Id);
            Assert.Equal(0, scheduler.Snapshot.Workers.Busy);
            Assert.Equal("Startup", item.Origin.Trigger);
            Assert.Equal(state.CurrentRun?.RunId, item.Origin.RunId);
            Assert.True(await scheduler.TryCancelAsync(item.Id).WaitAsync(timeout.Token));
            await orchestrator.AwaitPipelinesDrainedAsync(timeout.Token);
            Assert.Equal(TestRunStatus.Cancelled, state.LastRun?.Status);
            Assert.Empty(state.TestSuites);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(WorkState.Done, (await blocker.Completion.WaitAsync(Timeout, _ct)).State);
    }

    [Fact]
    public async Task ScheduledPublicationCompletesTheRun()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            new CountingImpactAnalyzer(), state, null, null, false,
            NullActivityEventSink.Instance, scheduler, workspace);

        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(_ct);

        var item = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Publish);
        Assert.Equal(WorkState.Done, item.State);
        Assert.Equal(TestRunStatus.Completed, state.LastRun?.Status);
        Assert.Equal(state.LastRun?.RunId, item.Origin.RunId);
        Assert.Null(state.CurrentRun);
    }

    [Fact]
    public async Task UserCancelledDiscoveryLeavesRunIncompleteAndKeepsTestResults()
    {
        var state = new PistonState();
        var strategy = new BlockingDiscoveryStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), runner, new CountingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        var snapshots = new System.Collections.Concurrent.ConcurrentQueue<EngineSnapshot>();
        string? activeRunId = null;
        try
        {
            await strategy.DiscoveryStarted.Task.WaitAsync(Timeout, _ct);
            await strategy.TestStarted.Task.WaitAsync(Timeout, _ct);
            activeRunId = state.CurrentRun?.RunId;
            Assert.NotNull(activeRunId);
            state.StateChanged += () => snapshots.Enqueue(state.Snapshot);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var discovery = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Discover && item.State == WorkState.Running);
            Assert.True(await scheduler.TryCancelAsync(
                discovery.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct));
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        Assert.Equal(TestRunStatus.Incomplete, state.LastRun?.Status);
        Assert.Equal(ProjectRunStatus.Cancelled, Assert.Single(state.LastRun!.Projects).Status);
        Assert.False(state.LastRun.IsCurrentFullResult);
        Assert.Equal(PistonPhase.Watching, state.Phase);
        Assert.Contains(state.TestSuites.SelectMany(suite => suite.Tests), test => test.FullyQualifiedName == "Test1");
        Assert.DoesNotContain(snapshots, snapshot =>
            snapshot.Phase == PistonPhase.Watching && snapshot.CurrentRun?.RunId == activeRunId);
        Assert.Contains(snapshots, snapshot =>
            snapshot.Phase == PistonPhase.Watching && snapshot.CurrentRun is null
            && snapshot.LastRun?.RunId == activeRunId);
    }

    [Fact]
    public async Task Reset_ClearsResults_ReloadsGraph_RestartsWatcher_AndRunsAllTests()
    {
        var state = new PistonState();
        var watcher = new CountingFileWatcher();
        var analyzer = new CountingImpactAnalyzer();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero), analyzer, state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);
        _ = Assert.Single(state.TestSuites);

        var clearedSnapshots = new System.Collections.Concurrent.ConcurrentQueue<EngineSnapshot>();
        state.StateChanged += () =>
        {
            var snapshot = state.Snapshot;
            if (snapshot.TestSuites.Count == 0)
            {
                clearedSnapshots.Enqueue(snapshot);
            }
        };
        await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);

        var run = await WaitForRunAsync(state, TestRunTrigger.Forced);
        Assert.True(clearedSnapshots.TryPeek(out var cleared));
        Assert.Null(cleared.LastBuild);
        Assert.Null(cleared.LastBuildDuration);
        Assert.Null(cleared.LastTestDuration);
        Assert.Equal(0, cleared.TotalTestProjects);
        Assert.Equal(TestRunStatus.Completed, run.Status);
        _ = Assert.Single(state.TestSuites);
        Assert.Equal(2, analyzer.InitializeCount);
        Assert.Equal(1, analyzer.InvalidateCount);
        Assert.Equal(2, watcher.StartCount);
        Assert.Contains(state.RecentRuns, r => r.Trigger == TestRunTrigger.Startup);
    }

    [Fact]
    public async Task Reset_CancelsActiveRun_AndStartsAFreshRun()
    {
        var state = new PistonState();
        var runner = new RunBlocksUntilCancelledRunner();
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), runner, new CountingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        await runner.Blocked.Task.WaitAsync(Timeout, _ct);

        await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);

        var run = await WaitForRunAsync(state, TestRunTrigger.Forced);
        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.True(runner.WasCancelled);
        _ = Assert.Single(state.TestSuites);
    }

    [Fact]
    public async Task Reset_SupersedesScheduledWorkAndAdvancesQueueEpoch()
    {
        var state = new PistonState();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            new CountingImpactAnalyzer(), state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var ticket = scheduler.Submit(new WorkRequest(
            WorkKind.MapCoverage, WorkLane.Background, workspace,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);
            })));
        await started.Task.WaitAsync(Timeout, _ct);
        var epoch = scheduler.Snapshot.Epoch;

        await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);
        var completion = await ticket.Completion.WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(_ct);

        Assert.Equal(WorkState.Superseded, completion.State);
        Assert.Equal(epoch + 1, scheduler.Snapshot.Epoch);
        Assert.Equal(TestRunStatus.Completed, (await WaitForRunAsync(state, TestRunTrigger.Forced)).Status);
    }

    [Fact]
    public async Task ResetGraphReloadAppearsAsControlWorkAndCanBeCancelled()
    {
        var state = new PistonState();
        var analyzer = new ResetBarrierAnalyzer();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            var forced = orchestrator.RequestRunAsync();
            await scheduler.SettledAsync().WaitAsync(_ct);
            var item = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.LoadGraph && item.State == WorkState.Running);
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.Equal(0, item.Worker);
            Assert.Equal("Reset", item.Origin.Trigger);
            Assert.Equal(0, scheduler.Snapshot.Workers.Busy);
            Assert.True(await scheduler.TryCancelAsync(item.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct));

            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reset.WaitAsync(Timeout, _ct));
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => forced.WaitAsync(Timeout, _ct));
            Assert.Equal(TestRunStatus.Completed, (await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct))?.Status);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Fact]
    public async Task ResetPreventsOldSecondaryWorkFromRestoringClearedResourceState()
    {
        var state = new PistonState();
        var analyzer = new ResetBarrierAnalyzer();
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        using var secondary = new SecondaryResourceState(state);
        using var work = secondary.StartRun();
        work.Update(Projects[0], null, ProjectRunStatus.Running);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            Assert.Empty(state.ProjectStatuses);
            work.Update(Projects[0], null, ProjectRunStatus.Running);
            work.Dispose();
            secondary.Dispose();
            Assert.Empty(state.ProjectStatuses);
            Assert.Empty(state.ProjectResourceWaits);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
        await reset.WaitAsync(Timeout, _ct);
    }

    [Fact]
    public async Task Reset_ReloadsChangedGraphAndReplaysRequestsAfterBarrier()
    {
        var state = new PistonState();
        var watcher = new CountingFileWatcher();
        var analyzer = new ResetBarrierAnalyzer();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero), analyzer, state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);
        var scope = SourceInputScope.ForDirectory("/fake");
        analyzer.PublishScope(scope);
        Assert.Same(scope, watcher.LastScope);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            Assert.Null(watcher.LastScope);
            analyzer.PublishScope(scope);
            Assert.Null(watcher.LastScope);
            var forced = orchestrator.RequestRunAsync();
            var firstSelected = orchestrator.RunSelectedAsync(new TestSelection(Projects));
            var secondSelected = orchestrator.RunSelectedAsync(new TestSelection(Projects));
            var differentSelection = orchestrator.RunSelectedAsync(new TestSelection(Projects, ["Example.Test"]));
            await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);
            watcher.Raise("/fake/a.csproj");

            Assert.False(reset.IsCompleted);
            Assert.False(forced.IsCompleted);
            Assert.False(firstSelected.IsCompleted);
            Assert.False(secondSelected.IsCompleted);
            Assert.False(differentSelection.IsCompleted);
            _ = analyzer.ReleaseResetLoad.TrySetResult();

            await reset.WaitAsync(Timeout, _ct);
            var forcedRun = await forced.WaitAsync(Timeout, _ct);
            var firstRun = await firstSelected.WaitAsync(Timeout, _ct);
            var secondRun = await secondSelected.WaitAsync(Timeout, _ct);
            var differentRun = await differentSelection.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunTrigger.Forced, forcedRun?.Trigger);
            Assert.Equal(TestRunStatus.Completed, forcedRun?.Status);
            Assert.Equal(TestRunTrigger.Targeted, firstRun.Trigger);
            Assert.Equal(TestRunStatus.Completed, firstRun.Status);
            Assert.Equal(TestRunStatus.Completed, secondRun.Status);
            Assert.Same(firstRun, secondRun);
            Assert.Equal(TestRunStatus.Completed, differentRun.Status);
            Assert.True(firstRun.Sequence < differentRun.Sequence);
            Assert.Equal(3, analyzer.InitializeCount);
            Assert.Equal(2, analyzer.InvalidateCount);
            Assert.Equal(2, watcher.StartCount);
            Assert.Same(scope, watcher.LastScope);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Fact]
    public async Task ResetSelectionsAreVisibleCancellableAndCanBeRequestedAgain()
    {
        var state = new PistonState();
        var analyzer = new ResetBarrierAnalyzer();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            var selection = new TestSelection(Projects);
            var first = orchestrator.RunSelectedAsync(selection);
            Assert.Same(first, orchestrator.RunSelectedAsync(selection));
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var item = Assert.Single(scheduler.Snapshot.Items,
                work => work.Kind == WorkKind.Plan && work.Origin.Trigger == "Targeted");
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.NotEqual(WorkState.Running, item.State);
            Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(Timeout, _ct));
            var again = orchestrator.RunSelectedAsync(selection);
            Assert.NotSame(first, again);
            Assert.Equal(TestRunStatus.Cancelled, (await first.WaitAsync(Timeout, _ct)).Status);
            _ = analyzer.ReleaseResetLoad.TrySetResult();
            await reset.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, (await again.WaitAsync(Timeout, _ct)).Status);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Fact]
    public async Task RunNextReordersSelectionsWaitingForReset()
    {
        var state = new PistonState();
        var analyzer = new ResetBarrierAnalyzer();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            var first = orchestrator.RunSelectedAsync(new TestSelection(Projects));
            var second = orchestrator.RunSelectedAsync(new TestSelection(Projects, ["Example.Test"]));
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var item = Assert.Single(scheduler.Snapshot.Items,
                work => work.Kind == WorkKind.Plan && work.Origin.Trigger == "Targeted" && work.Scope == "Example.Test");
            Assert.True(await scheduler.TryRunNextAsync(item.Id).WaitAsync(Timeout, _ct));

            _ = analyzer.ReleaseResetLoad.TrySetResult();
            await reset.WaitAsync(Timeout, _ct);
            var secondRun = await second.WaitAsync(Timeout, _ct);
            var firstRun = await first.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, firstRun.Status);
            Assert.Equal(TestRunStatus.Completed, secondRun.Status);
            Assert.True(secondRun.Sequence < firstRun.Sequence);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Fact]
    public async Task StopDuringResetCancelsDeferredRequestsWithoutStartingAnotherRun()
    {
        var state = new PistonState();
        var analyzer = new ResetBarrierAnalyzer();
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            var forced = orchestrator.RequestRunAsync();
            var selected = orchestrator.RunSelectedAsync(new TestSelection(Projects));
            orchestrator.Stop();
            _ = analyzer.ReleaseResetLoad.TrySetResult();

            await reset.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Cancelled, (await forced.WaitAsync(Timeout, _ct))?.Status);
            Assert.Equal(TestRunStatus.Cancelled, (await selected.WaitAsync(Timeout, _ct)).Status);
            Assert.Equal(PistonPhase.Idle, state.Phase);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewResetSupersedesSelectionDeferredByAnEarlierReset(bool scheduled)
    {
        var state = new PistonState();
        var analyzer = new ResetBarrierAnalyzer();
        var runner = new RunBlocksUntilCancelledRunner(blockCall: 2);
        await using var scheduler = scheduled ? new EngineScheduler() : null;
        var workspace = scheduled ? new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0) : null;
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), runner, analyzer, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var firstReset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            var selected = orchestrator.RunSelectedAsync(new TestSelection(Projects));
            _ = analyzer.ReleaseResetLoad.TrySetResult();
            await firstReset.WaitAsync(Timeout, _ct);
            await runner.Blocked.Task.WaitAsync(Timeout, _ct);

            await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);
            var result = await selected.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Cancelled, result.Status);
            Assert.Null(result.StartedAt);
            Assert.Contains("newer reset", result.StatusReason);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidDeferredSelectionDoesNotPreventLaterSelection(bool scheduled)
    {
        var state = new PistonState();
        var analyzer = new ResetBarrierAnalyzer();
        await using var scheduler = scheduled ? new EngineScheduler() : null;
        var workspace = scheduled ? new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0) : null;
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            analyzer, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            var invalid = orchestrator.RunSelectedAsync(new TestSelection(["missing.csproj"]));
            var valid = orchestrator.RunSelectedAsync(new TestSelection(Projects));
            _ = analyzer.ReleaseResetLoad.TrySetResult();

            await reset.WaitAsync(Timeout, _ct);
            _ = await Assert.ThrowsAsync<ArgumentException>(() => invalid.WaitAsync(Timeout, _ct));
            Assert.Equal(TestRunStatus.Completed, (await valid.WaitAsync(Timeout, _ct)).Status);
        }
        finally
        {
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatcherScopeFailureCompletesDeferredRequests(bool scheduled)
    {
        var watcher = new CountingFileWatcher();
        var analyzer = new ResetBarrierAnalyzer();
        var state = new PistonState();
        await using var scheduler = scheduled ? new EngineScheduler() : null;
        var workspace = scheduled ? new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0) : null;
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero), analyzer, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);

        var reset = orchestrator.ResetAsync();
        try
        {
            await analyzer.ResetLoadStarted.Task.WaitAsync(Timeout, _ct);
            var forced = orchestrator.RequestRunAsync();
            var selected = orchestrator.RunSelectedAsync(new TestSelection(Projects));
            watcher.FailScopeUpdates = true;
            _ = analyzer.ReleaseResetLoad.TrySetResult();

            var failure = await Assert.ThrowsAsync<AggregateException>(() => reset.WaitAsync(Timeout, _ct));
            Assert.Equal(2, failure.InnerExceptions.Count);
            _ = await Assert.ThrowsAsync<AggregateException>(() => forced.WaitAsync(Timeout, _ct));
            _ = await Assert.ThrowsAsync<AggregateException>(() => selected.WaitAsync(Timeout, _ct));
        }
        finally
        {
            watcher.FailScopeUpdates = false;
            _ = analyzer.ReleaseResetLoad.TrySetResult();
        }
    }

    [Fact]
    public async Task Reset_AfterStop_RearmsTheEngine()
    {
        var state = new PistonState();
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            new CountingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, TestRunTrigger.Startup);
        orchestrator.Stop();

        await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);

        var run = await WaitForRunAsync(state, TestRunTrigger.Forced);
        Assert.Equal(TestRunStatus.Completed, run.Status);
    }

    [Fact]
    public async Task Reset_BeforeStart_Throws()
    {
        await using var orchestrator = new PistonOrchestrator(
            new CountingFileWatcher(), new StubBuildService(), new StubTestRunnerService(Projects, TimeSpan.Zero),
            new CountingImpactAnalyzer(), new PistonState());

        _ = await Assert.ThrowsAsync<InvalidOperationException>(orchestrator.ResetAsync);
    }

    private static async Task<TestRunRecord> WaitForRunAsync(PistonState state, TestRunTrigger trigger)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (state.LastRun is not { Status: TestRunStatus.Completed } run || run.Trigger != trigger)
        {
            await Task.Delay(10, timeout.Token);
        }
        return state.LastRun;
    }

    private sealed class CountingFileWatcher : IFileWatcherService
    {
        private int _startCount;

        public event Action<FileChangeBatch>? FileChanged;

        public int StartCount => Volatile.Read(ref _startCount);
        public SourceInputScope? LastScope { get; private set; }
        public bool FailScopeUpdates { get; set; }

        public void Start(string directory) => _ = Interlocked.Increment(ref _startCount);
        public void Stop() { }
        public void Dispose() { }
        public void UpdateScope(SourceInputScope? scope)
        {
            if (FailScopeUpdates)
            {
                throw new InvalidOperationException("Watcher scope failed.");
            }
            LastScope = scope;
        }
        public void Raise(string path)
        {
            var now = DateTimeOffset.UtcNow;
            FileChanged?.Invoke(new FileChangeBatch([new FileChangeEvent(path, WatcherChangeTypes.Changed, now)], now));
        }
    }

    private sealed class ResetBarrierAnalyzer : IImpactAnalyzer
    {
        private int _initializeCount;
        private int _invalidateCount;
        public int InitializeCount => Volatile.Read(ref _initializeCount);
        public int InvalidateCount => Volatile.Read(ref _invalidateCount);
        public TaskCompletionSource ResetLoadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseResetLoad { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SourceInputScope? SourceScope { get; private set; }
        public event Action<SourceInputScope?>? SourceScopeChanged;
        public void PublishScope(SourceInputScope? scope)
        {
            SourceScope = scope;
            SourceScopeChanged?.Invoke(scope);
        }

        public async Task InitializeAsync(string solutionPath, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _initializeCount) == 2)
            {
                _ = ResetLoadStarted.TrySetResult();
                await ReleaseResetLoad.Task.WaitAsync(ct);
            }
        }

        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) => AnalyzeFullRun();
        public ImpactAnalysisResult AnalyzeFullRun() => new(Projects, Projects, RequiresGraphRebuild: false, IsFullRun: true);
        public void InvalidateGraph() => Interlocked.Increment(ref _invalidateCount);
        public IReadOnlyList<string> GetAllTestProjectPaths() => Projects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => null;
    }

    private sealed class CancelledStartupGraphAnalyzer : IImpactAnalyzer
    {
        private int _initializeCount;
        private int _loading;
        public int InitializeCount => Volatile.Read(ref _initializeCount);
        public bool InvalidatedDuringLoad { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task InitializeAsync(string solutionPath, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _initializeCount) != 1)
            {
                return;
            }

            _ = Interlocked.Exchange(ref _loading, 1);
            try
            {
                _ = Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            finally
            {
                _ = Interlocked.Exchange(ref _loading, 0);
            }
        }

        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) => AnalyzeFullRun();
        public ImpactAnalysisResult AnalyzeFullRun() => new(Projects, Projects, RequiresGraphRebuild: false, IsFullRun: true);
        public void InvalidateGraph() => InvalidatedDuringLoad = Volatile.Read(ref _loading) != 0;
        public IReadOnlyList<string> GetAllTestProjectPaths() => Projects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => null;
    }

    private sealed class CountingImpactAnalyzer : IImpactAnalyzer
    {
        private int _initializeCount;
        private int _invalidateCount;

        public int InitializeCount => Volatile.Read(ref _initializeCount);
        public int InvalidateCount => Volatile.Read(ref _invalidateCount);
        public bool FailAnalysis { get; init; }

        public Task InitializeAsync(string solutionPath, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _initializeCount);
            return Task.CompletedTask;
        }

        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) => AnalyzeFullRun();
        public ImpactAnalysisResult AnalyzeFullRun() => FailAnalysis
            ? throw new InvalidOperationException("Analysis failed")
            : new(Projects, Projects, RequiresGraphRebuild: false, IsFullRun: true);
        public void InvalidateGraph() => _ = Interlocked.Increment(ref _invalidateCount);
        public IReadOnlyList<string> GetAllTestProjectPaths() => Projects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => null;
    }

    private sealed class BlockingImpactAnalyzer(ManualResetEventSlim release, CancellationToken ct) : IImpactAnalyzer
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(string solutionPath, CancellationToken cancellationToken) => Task.CompletedTask;
        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) => AnalyzeFullRun();
        public ImpactAnalysisResult AnalyzeFullRun()
        {
            _ = Started.TrySetResult();
            if (!release.Wait(Timeout, ct))
            {
                throw new TimeoutException("Analysis was not released.");
            }
            return new ImpactAnalysisResult(Projects, Projects, RequiresGraphRebuild: false, IsFullRun: true);
        }
        public void InvalidateGraph() { }
        public IReadOnlyList<string> GetAllTestProjectPaths() => Projects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => null;
    }

    private sealed class BlockingDiscoveryStrategy : ITestExecutionStrategy
    {
        public TaskCompletionSource DiscoveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            _ = TestStarted.TrySetResult();
            await Release.Task.WaitAsync(ct);
            var test = new TestResult("Test1", "Test1", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
            var suite = new TestSuite("tests", [test], DateTimeOffset.UtcNow, TimeSpan.Zero);
            return new ProjectTestResult(request.ProjectPath, [suite], null, [], Crashed: false);
        }

        public async Task<IReadOnlyList<TestResult>> DiscoverAsync(
            string projectPath, string? filter, Action<IReadOnlyList<TestResult>>? onPartial, CancellationToken ct)
        {
            _ = DiscoveryStarted.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return [];
        }
    }

    private sealed class RunBlocksUntilCancelledRunner(int blockCall = 1) : ITestRunnerService
    {
        private readonly StubTestRunnerService _inner = new(Projects, TimeSpan.Zero);
        private int _calls;

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasCancelled { get; private set; }

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, string? filter, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            RunTestsAsync(solutionPath, null, filter, false, onProgress, null, ct);

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            RunTestsAsync(solutionPath, testProjectPaths, filter, collectCoverage, onProgress, null, ct);

        public async Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, Action<ProjectTestResult>? onProjectCompleted,
            CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == blockCall)
            {
                _ = Blocked.TrySetResult();
                try
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    WasCancelled = true;
                    throw;
                }
            }

            return await _inner.RunTestsAsync(
                solutionPath, testProjectPaths, filter, collectCoverage, onProgress, onProjectCompleted, ct);
        }
    }
}
