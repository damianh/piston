// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorPauseTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private const string Solution = "/fake/solution.slnx";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly string[] Projects = ["a.csproj"];

    [Fact]
    public async Task PauseGatesAutomaticSchedulerWorkButNotExplicitWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            new PistonState(), null, null, false, NullActivityEventSink.Instance, scheduler, workspace);

        orchestrator.Pause();
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        Assert.True(scheduler.Snapshot.Paused);
        var automatic = scheduler.Submit(new WorkRequest(WorkKind.TestProject, WorkLane.Bulk, workspace,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask))
        { Automatic = true });
        var requested = scheduler.Submit(new WorkRequest(WorkKind.TestProject, WorkLane.Interactive, workspace,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));

        Assert.Equal(WorkState.Done, (await requested.Completion.WaitAsync(Timeout, _ct)).State);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        Assert.Equal(WorkState.Held, Assert.Single(scheduler.Snapshot.Items, item => item.Id == automatic.Id).State);
        Assert.False(automatic.Completion.IsCompleted);

        orchestrator.Resume();
        Assert.Equal(WorkState.Done, (await automatic.Completion.WaitAsync(Timeout, _ct)).State);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        Assert.False(scheduler.Snapshot.Paused);
    }

    [Fact]
    public async Task RequestedPipelineCompletesWhileSchedulerIsPaused()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        orchestrator.Pause();
        var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);

        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.True(scheduler.Snapshot.Paused);
        Assert.Contains(scheduler.Snapshot.Items,
            item => item.Kind == WorkKind.Publish && item.Origin.RunId == run.RunId && item.State == WorkState.Done);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupRequestedWhilePausedWaitsUntilResume(bool scheduled)
    {
        var state = new PistonState();
        await using var scheduler = scheduled ? new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0)) : null;
        var workspace = scheduled ? new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0) : null;
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);

        orchestrator.Pause();
        await orchestrator.StartAsync(Solution);
        if (scheduler is not null)
        {
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.State == WorkState.Held);
        }

        Assert.Null(state.CurrentRun);
        Assert.Empty(state.RecentRuns);
        orchestrator.Resume();

        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = Assert.Single(state.RecentRuns);
        Assert.False(state.IsPaused);
        Assert.True(run.IsFullScope);
    }

    [Fact]
    public async Task PendingStartupIsIncludedWhenWaitingForPipelinesToDrain()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        scheduler.SetPaused(true);
        await orchestrator.StartAsync(Solution);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);

        var startup = Assert.Single(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "Startup" && item.Kind == WorkKind.Plan);
        Assert.Equal(WorkState.Held, startup.State);
        var drained = orchestrator.AwaitPipelinesDrainedAsync(_ct);
        Assert.False(drained.IsCompleted);

        scheduler.SetPaused(false);
        await drained.WaitAsync(Timeout, _ct);
        Assert.Equal(TestRunStatus.Completed, state.LastRun?.Status);
        Assert.Equal(TestRunTrigger.Startup, state.LastRun?.Trigger);
    }

    [Fact]
    public async Task DisposeWaitsForCancelledPendingStartup()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        orchestrator.Pause();
        await orchestrator.StartAsync(Solution);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);

        await orchestrator.DisposeAsync().AsTask().WaitAsync(Timeout, _ct);

        var startup = Assert.Single(state.RecentRuns);
        Assert.Equal(TestRunTrigger.Startup, startup.Trigger);
        Assert.Equal(TestRunStatus.Cancelled, startup.Status);
        Assert.Null(state.CurrentRun);
    }

    [Fact]
    public async Task CancelledPausedStartupIsNotRestartedOnResume()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        orchestrator.Pause();
        await orchestrator.StartAsync(Solution);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        var startup = Assert.Single(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "Startup" && item.State == WorkState.Held);

        Assert.True(await scheduler.TryCancelAsync(startup.Id, origin: WorkCancellationOrigin.User).WaitAsync(Timeout, _ct));
        orchestrator.Resume();
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        Assert.DoesNotContain(state.RecentRuns,
            run => run.Trigger == TestRunTrigger.Startup && run.Status == TestRunStatus.Completed);
        Assert.DoesNotContain(scheduler.Snapshot.Items, item => item.Id != startup.Id
            && item.Origin.Trigger == "Startup" && item.Kind == WorkKind.Plan
            && item.State is not (WorkState.Done or WorkState.Cancelled or WorkState.Superseded));
    }

    [Fact]
    public async Task PausedStartupCanRunNext()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        orchestrator.Pause();
        await orchestrator.StartAsync(Solution);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        var startup = Assert.Single(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "Startup" && item.State == WorkState.Held);

        Assert.True(await scheduler.TryRunNextAsync(startup.Id).WaitAsync(Timeout, _ct));
        var run = await WaitForRunAsync(state,
            entry => entry.Trigger == TestRunTrigger.Startup && entry.Status == TestRunStatus.Completed);
        Assert.True(state.IsPaused);
        Assert.True(run.IsFullScope);
        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = Assert.Single(state.RecentRuns);
    }

    [Fact]
    public async Task FullRunWhilePausedCoversQueuedStartup()
    {
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        orchestrator.Pause();
        await orchestrator.StartAsync(Solution);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        var startup = Assert.Single(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "Startup" && item.State == WorkState.Held);

        var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.Equal(WorkState.Cancelled,
            Assert.Single(scheduler.Snapshot.Items, item => item.Id == startup.Id).State);

        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        Assert.DoesNotContain(state.RecentRuns, entry => entry.Trigger == TestRunTrigger.Startup);
        Assert.Equal(run.RunId, state.LastRun?.RunId);
    }

    [Fact]
    public async Task FullRunWhilePausedCoversInterruptedStartup()
    {
        var state = new PistonState();
        var runner = new BlockingRunner();
        runner.BlockNext();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), runner, new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await runner.Blocked.Task.WaitAsync(Timeout, _ct);
        var startupId = state.CurrentRun!.RunId;
        try
        {
            orchestrator.Pause();
            _ = await WaitForRunAsync(state, run => run.RunId == startupId && run.Status == TestRunStatus.Cancelled);
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Startup" && item.State == WorkState.Held));

            var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, run!.Status);
            Assert.DoesNotContain(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.State == WorkState.Held);

            orchestrator.Resume();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            _ = Assert.Single(state.RecentRuns, entry => entry.Trigger == TestRunTrigger.Startup);
        }
        finally
        {
            _ = runner.ReleaseBlocked.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Fact]
    public async Task FileChangeDeliveredAfterStopDoesNotStartAnotherRun()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        var runs = state.RecentRuns.ToArray();

        orchestrator.Stop();
        watcher.Raise("/fake/A.cs");
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        Assert.Equal(PistonPhase.Idle, state.Phase);
        Assert.Equal(runs, state.RecentRuns);
        Assert.Null(state.CurrentRun);
        Assert.Null(state.LastFileChangeTime);
    }

    [Fact]
    public async Task ResumeAfterStopDoesNotStartDeferredStartup()
    {
        var state = new PistonState();
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(), state);
        orchestrator.Pause();
        await orchestrator.StartAsync(Solution);

        orchestrator.Stop();
        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        Assert.Equal(PistonPhase.Idle, state.Phase);
        Assert.Null(state.CurrentRun);
        Assert.Empty(state.RecentRuns);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task PauseRequeuesAutomaticStagesWithoutRestartingTheRun(bool blockBuild, bool runNext)
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj"];
        var state = new PistonState();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var build = new GatedBuildService(blockBuild ? started : null, gate);
        var strategy = new GatedStrategy(blockBuild ? null : started, gate);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new ScheduledBuildService(build, scheduler, workspace), runner,
            new RecordingImpactAnalyzer(projects), state, null, null, false,
            NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        try
        {
            await started.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var admission = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.Origin.RunId is null);
            var runId = state.CurrentRun!.RunId;
            orchestrator.Pause();
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Count(item =>
                item.Kind == (blockBuild ? WorkKind.Build : WorkKind.TestProject)
                && item.State == WorkState.Held) == (blockBuild ? 1 : projects.Length));
            Assert.True(state.IsPaused);
            Assert.Equal(runId, state.CurrentRun?.RunId);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Id == admission.Id && item.State == WorkState.Running);

            _ = gate.TrySetResult();
            if (runNext)
            {
                var heldProjects = scheduler.Snapshot.Items
                    .Where(item => item.Kind == WorkKind.TestProject && item.State == WorkState.Held).ToArray();
                Assert.Equal(projects.Length, heldProjects.Length);
                foreach (var item in heldProjects)
                {
                    Assert.True(await scheduler.TryRunNextAsync(item.Id).WaitAsync(Timeout, _ct));
                }
            }
            else
            {
                orchestrator.Resume();
            }

            var run = await WaitForRunAsync(state,
                r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed
                    && r.RunId == runId);
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Id == admission.Id && item.State == WorkState.Done));
            Assert.Equal(runNext, state.IsPaused);
            Assert.Equal(2, run.Tests.Count());
            Assert.Equal(projects.Order(StringComparer.Ordinal),
                strategy.Executed.TakeLast(projects.Length).Order(StringComparer.Ordinal));
            Assert.Contains(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Publish && item.Origin.RunId == run.RunId && item.State == WorkState.Done);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Id == admission.Id && item.State == WorkState.Done);
            Assert.DoesNotContain(state.RecentRuns, r => r.Trigger == TestRunTrigger.Startup
                && r.Status == TestRunStatus.Cancelled);
        }
        finally
        {
            _ = gate.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Fact]
    public async Task PauseDoesNotRepeatProjectsThatHaveAlreadyFinished()
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj"];
        var state = new PistonState();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var strategy = new PartiallyCompletedStrategy(projects[1], started, gate);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new ScheduledBuildService(new StubBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            new RecordingImpactAnalyzer(projects), state, null, null, false,
            NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(Solution);
            await started.Task.WaitAsync(Timeout, _ct);
            var runId = state.CurrentRun!.RunId;
            orchestrator.Pause();
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Kind == WorkKind.TestProject && item.Project == projects[1] && item.State == WorkState.Held));
            await WaitForProjectStatusAsync(state, projects[0], ProjectRunStatus.Completed);
            Assert.Equal(ProjectRunStatus.Completed, state.ProjectStatuses[projects[0]]);
            Assert.Equal(ProjectRunStatus.Pending, state.ProjectStatuses[projects[1]]);
            Assert.Equal(1, strategy.Executed.Count(project => project == projects[0]));

            _ = gate.TrySetResult();
            orchestrator.Resume();
            var run = await WaitForRunAsync(state, r => r.RunId == runId && r.Status == TestRunStatus.Completed);
            Assert.Equal(2, run.Tests.Count());
            Assert.Equal(1, strategy.Executed.Count(project => project == projects[0]));
            Assert.Equal(2, strategy.Executed.Count(project => project == projects[1]));
        }
        finally
        {
            _ = gate.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Fact]
    public async Task CancellingAPausedCoordinatorCancelsItsHeldProjects()
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj"];
        var state = new PistonState();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var strategy = new GatedStrategy(started, gate);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new ScheduledBuildService(new StubBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            new RecordingImpactAnalyzer(projects), state, null, null, false,
            NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(Solution);
            await started.Task.WaitAsync(Timeout, _ct);
            var runId = state.CurrentRun!.RunId;
            orchestrator.Pause();
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Count(item =>
                item.Kind == WorkKind.TestProject && item.State == WorkState.Held) == projects.Length);
            var coordinator = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.Origin.RunId is null);

            Assert.True(await scheduler.TryCancelAsync(coordinator.Id, origin: WorkCancellationOrigin.User)
                .WaitAsync(Timeout, _ct));
            _ = await WaitForRunAsync(state, run => run.RunId == runId && run.Status == TestRunStatus.Cancelled);
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items
                .Where(item => item.Kind == WorkKind.TestProject && item.Origin.RunId == runId)
                .All(item => item.State is WorkState.Cancelled or WorkState.Superseded));
            orchestrator.Resume();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.DoesNotContain(state.RecentRuns, run => run.Trigger == TestRunTrigger.Startup
                && run.Status == TestRunStatus.Completed);
        }
        finally
        {
            _ = gate.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Fact]
    public async Task ExplicitSelectionCanRunWhileAnAutomaticBuildIsPaused()
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj"];
        var state = new PistonState();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var build = new FirstBuildGates(started, gate);
        var strategy = new GatedStrategy(null, gate);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            new RecordingImpactAnalyzer(projects), state, null, null, false,
            NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(Solution);
            await started.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            orchestrator.Pause();
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Kind == WorkKind.Build && item.State == WorkState.Held));

            var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(Solution))!;
            var selected = await orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(solutionDirectory, projects[0])])).WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, selected.Status);
            Assert.True(state.IsPaused);
            Assert.Equal(startupId, state.CurrentRun?.RunId);
            Assert.Equal(2, build.Calls);

            _ = gate.TrySetResult();
            orchestrator.Resume();
            _ = await WaitForRunAsync(state, run => run.RunId == startupId && run.Status == TestRunStatus.Completed);
            Assert.Equal(3, build.Calls);
        }
        finally
        {
            _ = gate.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedFileChangeRequeuesAndMergesLaterChanges(bool laterChange)
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer();
        var runner = new BlockingRunner();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), runner, analyzer, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        runner.BlockNext();
        watcher.Raise("/fake/A.cs");
        await runner.Blocked.Task.WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        var admission = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Plan
            && item.Origin.Trigger == "File change" && item.Origin.RunId is null && item.State == WorkState.Running);
        var interruptedId = state.CurrentRun!.RunId;
        try
        {
            orchestrator.Pause();
            if (laterChange)
            {
                watcher.Raise("/fake/B.cs");
            }

            var interrupted = await WaitForRunAsync(state, run => run.RunId == interruptedId
                && run.Status == TestRunStatus.Cancelled);
            await WaitForQueueAsync(scheduler, snapshot =>
            {
                var held = snapshot.Items.Where(item => item.Kind == WorkKind.Plan
                    && item.Origin.Trigger == "File change" && item.State == WorkState.Held).ToArray();
                return held.Length == 1 && held[0].Origin.ChangedFiles.Contains("/fake/A.cs")
                    && (!laterChange && held[0].Id == admission.Id
                        || laterChange && held[0].Origin.ChangedFiles.Contains("/fake/B.cs")
                            && (held[0].Id == admission.Id
                                || snapshot.Items.Any(item => item.Id == admission.Id && item.State == WorkState.Cancelled)));
            });
            Assert.True(state.IsPaused);
            Assert.Null(state.CurrentRun);

            orchestrator.Resume();
            var resumed = await WaitForRunAsync(state, run => run.Trigger == TestRunTrigger.FileChange
                && run.Status == TestRunStatus.Completed && run.Sequence > interrupted.Sequence);
            Assert.Equal(laterChange ? ["/fake/A.cs", "/fake/B.cs"] : ["/fake/A.cs"],
                resumed.ChangedFiles.Order(StringComparer.Ordinal));
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        }
        finally
        {
            _ = runner.ReleaseBlocked.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseAndResumeKeepAnActiveRequestedRun(bool fullRun)
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var runner = new BlockingRunner();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), runner, new RecordingImpactAnalyzer(),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        var blocked = runner.BlockNextRun();
        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(Solution))!;
        async Task<TestRunRecord?> RequestAsync() => fullRun
            ? await orchestrator.RequestRunAsync()
            : await orchestrator.RunSelectedAsync(new TestSelection([TestProjectNames.ProjectId(solutionDirectory, Projects[0])]));
        var requested = RequestAsync();
        await blocked.WaitAsync(Timeout, _ct);
        var activeId = state.CurrentRun!.RunId;
        try
        {
            orchestrator.Pause();
            watcher.Raise("/fake/A.cs");
            orchestrator.Resume();
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.Equal(activeId, state.CurrentRun?.RunId);
            Assert.False(requested.IsCompleted);

            _ = runner.ReleaseBlocked.TrySetResult();
            var completed = (await requested.WaitAsync(Timeout, _ct))!;
            Assert.Equal(TestRunStatus.Incomplete, completed.Status);
            Assert.All(completed.Projects, project => Assert.Equal(ProjectRunStatus.Superseded, project.Status));
            var change = await WaitForRunAsync(state, run => run.Trigger == TestRunTrigger.FileChange
                && run.Sequence > completed.Sequence && run.Status == TestRunStatus.Completed);
            Assert.Equal(["/fake/A.cs"], change.ChangedFiles);
        }
        finally
        {
            _ = runner.ReleaseBlocked.TrySetResult();
        }
    }

    [Fact]
    public async Task FileChangesWhilePaused_AreQueued_AndResumeRunsOnceForAllOfThem()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), analyzer, state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        watcher.Raise("/fake/B.cs");
        watcher.Raise("/fake/A.cs");
        await Task.Delay(200, _ct);

        Assert.True(state.IsPaused);
        Assert.Equal(2, state.PausedChangeCount);
        Assert.DoesNotContain(state.RecentRuns, r => r.Trigger == TestRunTrigger.FileChange);
        Assert.Empty(analyzer.Batches);

        orchestrator.Resume();

        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.FileChange);
        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.False(state.IsPaused);
        Assert.Equal(0, state.PausedChangeCount);
        var batch = Assert.Single(analyzer.Batches);
        Assert.Equal(["/fake/A.cs", "/fake/B.cs"], batch.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task PausedFileChangesAppearInTheQueueAndCanRunNext()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), analyzer, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        watcher.Raise("/fake/B.cs");
        watcher.Raise("/fake/A.cs");
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);

        var item = Assert.Single(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "File change" && item.State == WorkState.Held);
        Assert.Equal(["/fake/A.cs", "/fake/B.cs"], item.Origin.ChangedFiles.Order(StringComparer.Ordinal));
        Assert.Equal(2, state.PausedChangeCount);
        Assert.Empty(analyzer.Batches);

        Assert.True(await scheduler.TryRunNextAsync(item.Id).WaitAsync(Timeout, _ct));
        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        Assert.True(state.IsPaused);
        Assert.Equal(0, state.PausedChangeCount);
        Assert.Equal(["/fake/A.cs", "/fake/B.cs"], run.ChangedFiles.Order(StringComparer.Ordinal));
        _ = Assert.Single(analyzer.Batches);
    }

    [Fact]
    public async Task CancellingPausedFileChangesDoesNotRequeueThemOnImmediateResume()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), analyzer, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        var item = Assert.Single(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "File change" && item.State == WorkState.Held);

        Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(Timeout, _ct));
        orchestrator.Resume();
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        Assert.Equal(0, state.PausedChangeCount);
        Assert.Empty(analyzer.Batches);
        Assert.DoesNotContain(scheduler.Snapshot.Items, entry => entry.Origin.Trigger == "File change"
            && entry.Id != item.Id && entry.State is not (WorkState.Done or WorkState.Cancelled or WorkState.Superseded));

        watcher.Raise("/fake/B.cs");
        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed);
        Assert.Equal(["/fake/A.cs", "/fake/B.cs"], run.ChangedFiles.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task FullRunWhilePausedCancelsTheCoveredQueuedFileChanges()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), analyzer, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(Solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        var item = Assert.Single(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "File change" && item.State == WorkState.Held);

        var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.Equal(0, state.PausedChangeCount);
        Assert.Equal(WorkState.Cancelled, Assert.Single(scheduler.Snapshot.Items, entry => entry.Id == item.Id).State);

        orchestrator.Resume();
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        Assert.Empty(analyzer.Batches);
        Assert.DoesNotContain(state.RecentRuns, entry => entry.Trigger == TestRunTrigger.FileChange);
        Assert.Equal(run.RunId, state.LastRun?.RunId);
    }

    [Fact]
    public async Task PauseLetsActiveAutomaticRunFinish_AndQueuesLaterChanges()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer();
        var runner = new BlockingRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), runner, analyzer, state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);

        runner.BlockNext();
        watcher.Raise("/fake/A.cs");
        await runner.Blocked.Task.WaitAsync(Timeout, _ct);
        orchestrator.Pause();
        watcher.Raise("/fake/B.cs");

        Assert.Equal(TestRunTrigger.FileChange, state.CurrentRun?.Trigger);
        Assert.Equal(1, state.PausedChangeCount);

        _ = runner.ReleaseBlocked.TrySetResult();
        var active = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Incomplete);
        Assert.All(active.Projects, project => Assert.Equal(ProjectRunStatus.Superseded, project.Status));
        Assert.Equal(["/fake/A.cs"], analyzer.Batches[^1]);

        orchestrator.Resume();

        var run = await WaitForRunAsync(state, r => r.Status == TestRunStatus.Completed && r.Sequence > active.Sequence);
        Assert.Equal(TestRunTrigger.FileChange, run.Trigger);
        Assert.Equal(["/fake/A.cs", "/fake/B.cs"], analyzer.Batches[^1]);
    }

    [Fact]
    public async Task RequestedRunWhilePaused_Runs_AndCoversTheQueuedChanges()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);

        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.True(state.IsPaused);
        Assert.Equal(0, state.PausedChangeCount);

        var runs = state.RecentRuns.Count;
        orchestrator.Resume();
        await Task.Delay(200, _ct);
        Assert.Equal(runs, state.RecentRuns.Count);
    }

    [Fact]
    public async Task PausingTheStartupRun_AllowsItToFinishWithoutRestarting()
    {
        var state = new PistonState();
        var runner = new BlockingRunner();
        runner.BlockNext();
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), runner, new RecordingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        await runner.Blocked.Task.WaitAsync(Timeout, _ct);

        orchestrator.Pause();
        Assert.Equal(TestRunTrigger.Startup, state.CurrentRun?.Trigger);
        _ = runner.ReleaseBlocked.TrySetResult();
        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);
        Assert.True(state.IsPaused);
        Assert.Equal(TestRunTrigger.Startup, run.Trigger);
        _ = Assert.Single(state.TestSuites);

        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = Assert.Single(state.RecentRuns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileChangesDuringStartupKeepItsUnfinishedProjects(bool filtered)
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj", "/fake/C.csproj"];
        var state = new PistonState { TestFilter = filtered ? "FullyQualifiedName~Test1" : null };
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer(projects) { SelectFirstProject = true };
        var runner = new ProjectByProjectRunner();
        var blocked = runner.BlockAt("/fake/B.csproj");
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), runner, analyzer, state);
        await orchestrator.StartAsync(Solution);
        await blocked.WaitAsync(Timeout, _ct);

        blocked = runner.BlockAt("/fake/B.csproj");
        watcher.Raise("/fake/A.cs");
        await blocked.WaitAsync(Timeout, _ct);
        watcher.Raise("/fake/B.cs");

        var recovered = await WaitForRunAsync(state,
            run => run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed);
        Assert.Equal(TestRunScope.Full, recovered.Scope);
        Assert.Equal(projects, runner.Runs[^1]);
        Assert.Equal(filtered, recovered.IsFiltered);
        Assert.Equal(["/fake/A.cs", "/fake/B.cs"], recovered.ChangedFiles);

        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        watcher.Raise("/fake/C.cs");
        var next = await WaitForRunAsync(state,
            run => run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed
                && run.Sequence > recovered.Sequence);
        Assert.Equal(TestRunScope.Selective, next.Scope);
        Assert.Equal([projects[0]], runner.Runs[^1]);
    }

    [Fact]
    public async Task ChangingFilterWhilePausedDoesNotRestartActiveStartupRun()
    {
        var state = new PistonState();
        var runner = new BlockingRunner();
        runner.BlockNext();
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), runner, new RecordingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        await runner.Blocked.Task.WaitAsync(Timeout, _ct);
        orchestrator.Pause();
        state.TestFilter = "FullyQualifiedName~Some";
        _ = runner.ReleaseBlocked.TrySetResult();
        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);
        Assert.True(run.IsFullScope);
        Assert.False(run.IsFiltered);

        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = Assert.Single(state.RecentRuns);
    }

    [Fact]
    public async Task FilteredRequestedRunWhilePaused_KeepsTheQueuedChanges()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        state.TestFilter = "FullyQualifiedName~Some";
        var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);

        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.False(run.IsFullScope);
        Assert.Equal(1, state.PausedChangeCount);
    }

    [Fact]
    public async Task FilteredResetWhilePaused_KeepsTheQueuedChanges()
    {
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new BlockingRunner(), new RecordingImpactAnalyzer(), state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        state.TestFilter = "FullyQualifiedName~Some";
        await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);

        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Forced && r.Status == TestRunStatus.Completed);
        Assert.False(run.IsFullScope);
        Assert.Equal(1, state.PausedChangeCount);
    }

    [Fact]
    public async Task PausingDuringTests_AllowsTheActiveRunToComplete()
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj", "/fake/C.csproj"];
        var state = new PistonState();
        var runner = new ProjectByProjectRunner();
        var blocked = runner.BlockAt("/fake/B.csproj");
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), runner, new RecordingImpactAnalyzer(projects), state);
        await orchestrator.StartAsync(Solution);
        await blocked.WaitAsync(Timeout, _ct);

        orchestrator.Pause();
        Assert.Equal(TestRunTrigger.Startup, state.CurrentRun?.Trigger);
        Assert.False(state.HasInterruptedRun);

        runner.ReleaseBlocked();
        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);
        Assert.Equal(TestRunTrigger.Startup, run.Trigger);
        Assert.Equal(projects, runner.Runs[^1]);
        Assert.All(projects, p => Assert.Equal(TestStatus.Passed, StatusOf(state, p)));
        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = Assert.Single(runner.Runs);
    }

    [Fact]
    public async Task ChangesWhilePaused_RunAfterActiveStartupDrainsAndPreserveItsScope()
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj"];
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var runner = new ProjectByProjectRunner();
        var blocked = runner.BlockAt("/fake/B.csproj");
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), runner, new RecordingImpactAnalyzer(projects), state);
        await orchestrator.StartAsync(Solution);
        await blocked.WaitAsync(Timeout, _ct);
        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");
        orchestrator.Resume();
        Assert.Equal(TestRunTrigger.Startup, state.CurrentRun?.Trigger);
        Assert.Equal(1, state.PausedChangeCount);

        runner.ReleaseBlocked();
        var startup = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Incomplete);
        Assert.All(startup.Projects, project => Assert.Equal(ProjectRunStatus.Superseded, project.Status));
        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed && r.Sequence > startup.Sequence);
        Assert.Equal(TestRunScope.Full, run.Scope);
        Assert.Equal(["/fake/A.cs"], run.ChangedFiles);
        Assert.Equal(projects, runner.Runs[^1]);
        Assert.False(state.HasInterruptedRun);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangesDuringPausedFileChangeRunAreProcessedAfterItCompletes(bool resumeBeforeFinish)
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj"];
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var analyzer = new RecordingImpactAnalyzer(projects);
        var runner = new ProjectByProjectRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), runner, analyzer, state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup);

        var blocked = runner.BlockAt("/fake/B.csproj");
        watcher.Raise("/fake/A.cs");
        await blocked.WaitAsync(Timeout, _ct);
        var activeRunId = state.CurrentRun!.RunId;
        orchestrator.Pause();
        watcher.Raise("/fake/B.cs");
        if (resumeBeforeFinish)
        {
            orchestrator.Resume();
        }

        runner.ReleaseBlocked();
        var first = await WaitForRunAsync(state,
            r => r.RunId == activeRunId && r.Status == TestRunStatus.Incomplete);
        Assert.All(first.Projects, project => Assert.Equal(ProjectRunStatus.Superseded, project.Status));
        Assert.Equal(["/fake/A.cs"], first.ChangedFiles);
        if (!resumeBeforeFinish)
        {
            Assert.Equal(1, state.PausedChangeCount);
            orchestrator.Resume();
        }

        var second = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed && r.Sequence > first.Sequence);
        Assert.Equal(["/fake/A.cs", "/fake/B.cs"], second.ChangedFiles);
        Assert.Equal([["/fake/A.cs"], ["/fake/A.cs", "/fake/B.cs"]], analyzer.Batches);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        Assert.Equal(0, state.PausedChangeCount);
    }

    [Fact]
    public async Task PausedFileChangeSupersededBeforeItsPipelineStarts_DoesNotReplaceTheNewerResult()
    {
        const string project = "/fake/A.csproj";
        var state = new PistonState();
        var watcher = new RaisingFileWatcher();
        var runner = new ProjectByProjectRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), runner, new RecordingImpactAnalyzer([project]), state);
        await orchestrator.StartAsync(Solution);
        _ = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        orchestrator.Pause();
        watcher.Raise("/fake/A.cs");

        // Resume notifies after admitting the queued file-change run but before starting its pipeline.
        Task<TestRunRecord?>? newer = null;
        void Supersede()
        {
            state.StateChanged -= Supersede;
            newer = orchestrator.RequestRunAsync();
        }
        state.StateChanged += Supersede;
        orchestrator.Resume();

        var forced = await newer!.WaitAsync(Timeout, _ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var superseded = Assert.Single(state.RecentRuns, r => r.Trigger == TestRunTrigger.FileChange);
        Assert.Equal(TestRunStatus.Cancelled, superseded.Status);
        Assert.Null(superseded.StartedAt);
        Assert.Equal(TestRunStatus.Completed, forced!.Status);
        Assert.True(superseded.Sequence < forced.Sequence);
        Assert.Equal(forced.RunId, state.LastRun!.RunId);
    }

    [Fact]
    public async Task PausingAfterAProjectReportedNoTests_RetriesIncompleteStartupOnResume()
    {
        string[] projects = ["/fake/A.csproj", "/fake/B.csproj"];
        var state = new PistonState();
        var runner = new ProjectByProjectRunner();
        _ = runner.Empty.TryAdd("/fake/A.csproj", 0);
        var blocked = runner.BlockAt("/fake/B.csproj");
        await using var orchestrator = new PistonOrchestrator(
            new RaisingFileWatcher(), new StubBuildService(), runner, new RecordingImpactAnalyzer(projects), state);
        await orchestrator.StartAsync(Solution);
        await blocked.WaitAsync(Timeout, _ct);
        orchestrator.Pause();
        runner.ReleaseBlocked();
        var incomplete = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Incomplete);
        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        var retry = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Incomplete && r.Sequence > incomplete.Sequence);
        Assert.Equal(projects, runner.Runs[^1]);
        Assert.Equal(2, runner.Runs.Count);
        Assert.True(retry.Sequence > incomplete.Sequence);
    }

    private static async Task<TestRunRecord> WaitForRunAsync(PistonState state, Func<TestRunRecord, bool> match)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        TestRunRecord? found;
        while ((found = state.RecentRuns.FirstOrDefault(match)) is null)
        {
            await Task.Delay(10, timeout.Token);
        }

        return found;
    }

    private async Task WaitForQueueAsync(EngineScheduler scheduler, Func<QueueSnapshot, bool> match)
    {
        var matched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(QueueSnapshot snapshot)
        {
            if (match(snapshot))
            {
                _ = matched.TrySetResult();
            }
        }

        scheduler.Changed += Check;
        try
        {
            Check(scheduler.Snapshot);
            await matched.Task.WaitAsync(Timeout, _ct);
        }
        finally
        {
            scheduler.Changed -= Check;
        }
    }

    private async Task WaitForProjectStatusAsync(PistonState state, string project, ProjectRunStatus status)
    {
        var matched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (state.ProjectStatuses.TryGetValue(project, out var actual) && actual == status)
            {
                _ = matched.TrySetResult();
            }
        }

        state.StateChanged += Check;
        try
        {
            Check();
            await matched.Task.WaitAsync(Timeout, _ct);
        }
        finally
        {
            state.StateChanged -= Check;
        }
    }

    private static TestStatus StatusOf(PistonState state, string project) =>
        Assert.Single(Assert.Single(state.TestSuites, s => s.Name == Path.GetFileNameWithoutExtension(project)).Tests).Status;

    private sealed class GatedBuildService(TaskCompletionSource? started, TaskCompletionSource gate) : IBuildService
    {
        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, ct);

        public async Task<BuildResult> BuildAsync(
            string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct)
        {
            if (started is not null)
            {
                _ = started.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            return new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.Zero);
        }
    }

    private sealed class FirstBuildGates(TaskCompletionSource started, TaskCompletionSource gate) : IBuildService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, ct);

        public async Task<BuildResult> BuildAsync(
            string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _ = started.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            return new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.Zero);
        }
    }

    private sealed class PartiallyCompletedStrategy(
        string blockedProject, TaskCompletionSource started, TaskCompletionSource gate) : ITestExecutionStrategy
    {
        private readonly ConcurrentQueue<string> _executed = new();
        private int _blocked;

        public IReadOnlyList<string> Executed => [.. _executed];

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            _executed.Enqueue(request.ProjectPath);
            if (request.ProjectPath == blockedProject && Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                _ = started.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var test = new TestResult(name + ".Test1", "Test1", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
            return new ProjectTestResult(request.ProjectPath,
                [new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero)], null, [], false);
        }
    }

    private sealed class GatedStrategy(TaskCompletionSource? started, TaskCompletionSource gate) : ITestExecutionStrategy
    {
        private readonly ConcurrentQueue<string> _executed = new();
        private int _first;

        public IReadOnlyList<string> Executed => [.. _executed];

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            _executed.Enqueue(request.ProjectPath);
            if (started is not null && Interlocked.Exchange(ref _first, 1) == 0)
            {
                _ = started.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var test = new TestResult(name + ".Test1", "Test1", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
            var suite = new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero);
            return new ProjectTestResult(request.ProjectPath, [suite], null, [], false);
        }
    }

    // Runs projects one by one, reporting each on completion; can block a project until the run is cancelled.
    private sealed class ProjectByProjectRunner : ITestRunnerService
    {
        private readonly ConcurrentQueue<IReadOnlyList<string>> _runs = new();
        private string? _blockAt;
        private TaskCompletionSource? _cancellationHold;
        private TaskCompletionSource? _releaseBlocked;

        public IReadOnlyList<IReadOnlyList<string>> Runs => [.. _runs];

        // Projects that report no tests when run.
        public ConcurrentDictionary<string, byte> Empty { get; } = new();

        // Keeps a blocked run from finishing after it is cancelled until the returned source completes.
        public TaskCompletionSource HoldCancellation()
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _cancellationHold, hold);
            return hold;
        }

        public TaskCompletionSource Blocked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Blocks the next run when it reaches the project; the returned task completes once it is blocked.
        public Task BlockAt(string project)
        {
            Blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _releaseBlocked, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref _blockAt, project);
            return Blocked.Task;
        }

        public void ReleaseBlocked() => Volatile.Read(ref _releaseBlocked)?.TrySetResult();

        public Task DiscoverTestsAsync(
            IReadOnlyList<string> testProjectPaths, string? filter, Action<string, IReadOnlyList<TestResult>> onDiscovered,
            CancellationToken ct)
        {
            foreach (var project in testProjectPaths)
            {
                onDiscovered(project, [Test(project, TestStatus.NotRun)]);
            }

            return Task.CompletedTask;
        }

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, string? filter, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, Action<ProjectTestResult>? onProjectCompleted,
            CancellationToken ct)
        {
            var projects = testProjectPaths ?? [];
            _runs.Enqueue(projects);
            var suites = new List<TestSuite>();
            var results = new List<ProjectTestResult>();
            foreach (var project in projects)
            {
                if (Interlocked.CompareExchange(ref _blockAt, null, project) == project)
                {
                    _ = Blocked.TrySetResult();
                    try
                    {
                        await Volatile.Read(ref _releaseBlocked)!.Task.WaitAsync(ct);
                    }
                    catch (OperationCanceledException) when (Volatile.Read(ref _cancellationHold) is { } hold)
                    {
                        await hold.Task;
                        throw;
                    }
                }

                var suite = new TestSuite(Path.GetFileNameWithoutExtension(project),
                    Empty.ContainsKey(project) ? [] : [Test(project, TestStatus.Passed)],
                    DateTimeOffset.UtcNow, TimeSpan.Zero);
                suites.Add(suite);
                var result = new ProjectTestResult(project, [suite], null, [], false);
                results.Add(result);
                onProjectCompleted?.Invoke(result);
            }

            return new TestRunResult(suites, null, []) { Projects = results };
        }

        private static TestResult Test(string project, TestStatus status) =>
            new(Path.GetFileNameWithoutExtension(project) + ".Test1", "Test1", status, TimeSpan.Zero, null, null, null, null);
    }

    private sealed class RaisingFileWatcher : IFileWatcherService
    {
        public event Action<FileChangeBatch>? FileChanged;

        public void Raise(string path)
        {
            var now = DateTimeOffset.UtcNow;
            FileChanged?.Invoke(new FileChangeBatch([new FileChangeEvent(path, WatcherChangeTypes.Changed, now)], now));
        }

        public void Start(string directory) { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class RecordingImpactAnalyzer(string[]? projects = null) : IImpactAnalyzer
    {
        private readonly string[] _projects = projects ?? Projects;
        private readonly ConcurrentQueue<IReadOnlyList<string>> _batches = new();

        public IReadOnlyList<IReadOnlyList<string>> Batches => [.. _batches];
        public bool SelectFirstProject { get; init; }

        public Task InitializeAsync(string solutionPath, CancellationToken ct) => Task.CompletedTask;

        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes)
        {
            _batches.Enqueue([.. changes.Select(c => c.FilePath)]);
            return SelectFirstProject
                ? new ImpactAnalysisResult([_projects[0]], [_projects[0]], RequiresGraphRebuild: false, IsFullRun: false)
                : AnalyzeFullRun();
        }

        public ImpactAnalysisResult AnalyzeFullRun() => new(_projects, _projects, RequiresGraphRebuild: false, IsFullRun: true);
        public void InvalidateGraph() { }
        public IReadOnlyList<string> GetAllTestProjectPaths() => _projects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => null;
    }

    private sealed class BlockingRunner : ITestRunnerService
    {
        private readonly StubTestRunnerService _inner = new(Projects, TimeSpan.Zero);
        private int _blockNext;
        private TaskCompletionSource _nextBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void BlockNext() => Volatile.Write(ref _blockNext, 1);

        // Blocks the next test execution until cancelled; the returned task completes once it is blocked.
        public Task BlockNextRun()
        {
            _nextBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            BlockNext();
            return _nextBlocked.Task;
        }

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
            if (Interlocked.Exchange(ref _blockNext, 0) == 1)
            {
                _ = Blocked.TrySetResult();
                _ = _nextBlocked.TrySetResult();
                await ReleaseBlocked.Task.WaitAsync(ct);
            }

            return await _inner.RunTestsAsync(
                solutionPath, testProjectPaths, filter, collectCoverage, onProgress, onProjectCompleted, ct);
        }
    }
}
