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
        (scheduler.Snapshot.Paused).ShouldBeTrue();
        var automatic = scheduler.Submit(new WorkRequest(WorkKind.TestProject, WorkLane.Bulk, workspace,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask))
        { Automatic = true });
        var requested = scheduler.Submit(new WorkRequest(WorkKind.TestProject, WorkLane.Interactive, workspace,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));

        ((await requested.Completion.WaitAsync(Timeout, _ct)).State).ShouldBe(WorkState.Done);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        ((scheduler.Snapshot.Items).Where(item => item.Id == automatic.Id).ShouldHaveSingleItem().State).ShouldBe(WorkState.Held);
        (automatic.Completion.IsCompleted).ShouldBeFalse();

        orchestrator.Resume();
        ((await automatic.Completion.WaitAsync(Timeout, _ct)).State).ShouldBe(WorkState.Done);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        (scheduler.Snapshot.Paused).ShouldBeFalse();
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

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (scheduler.Snapshot.Paused).ShouldBeTrue();
        (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.Publish && item.Origin.RunId == run.RunId && item.State == WorkState.Done).ShouldBeTrue();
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
            (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.State == WorkState.Held).ShouldBeTrue();
        }

        (state.CurrentRun).ShouldBeNull();
        (state.RecentRuns).ShouldBeEmpty();
        orchestrator.Resume();

        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = (state.RecentRuns).ShouldHaveSingleItem();
        (state.IsPaused).ShouldBeFalse();
        (run.IsFullScope).ShouldBeTrue();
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

        var startup = (scheduler.Snapshot.Items).Where(item => item.Origin.Trigger == "Startup" && item.Kind == WorkKind.Plan).ShouldHaveSingleItem();
        (startup.State).ShouldBe(WorkState.Held);
        var drained = orchestrator.AwaitPipelinesDrainedAsync(_ct);
        (drained.IsCompleted).ShouldBeFalse();

        scheduler.SetPaused(false);
        await drained.WaitAsync(Timeout, _ct);
        (state.LastRun?.Status).ShouldBe(TestRunStatus.Completed);
        (state.LastRun?.Trigger).ShouldBe(TestRunTrigger.Startup);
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

        var startup = (state.RecentRuns).ShouldHaveSingleItem();
        (startup.Trigger).ShouldBe(TestRunTrigger.Startup);
        (startup.Status).ShouldBe(TestRunStatus.Cancelled);
        (state.CurrentRun).ShouldBeNull();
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
        var startup = (scheduler.Snapshot.Items).Where(item => item.Origin.Trigger == "Startup" && item.State == WorkState.Held).ShouldHaveSingleItem();

        (await scheduler.TryCancelAsync(startup.Id, origin: WorkCancellationOrigin.User).WaitAsync(Timeout, _ct)).ShouldBeTrue();
        orchestrator.Resume();
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        (state.RecentRuns).Any(run => run.Trigger == TestRunTrigger.Startup && run.Status == TestRunStatus.Completed).ShouldBeFalse();
        (scheduler.Snapshot.Items).Any(item => item.Id != startup.Id
            && item.Origin.Trigger == "Startup" && item.Kind == WorkKind.Plan
            && item.State is not (WorkState.Done or WorkState.Cancelled or WorkState.Superseded)).ShouldBeFalse();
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
        var startup = (scheduler.Snapshot.Items).Where(item => item.Origin.Trigger == "Startup" && item.State == WorkState.Held).ShouldHaveSingleItem();

        (await scheduler.TryRunNextAsync(startup.Id).WaitAsync(Timeout, _ct)).ShouldBeTrue();
        var run = await WaitForRunAsync(state,
            entry => entry.Trigger == TestRunTrigger.Startup && entry.Status == TestRunStatus.Completed);
        (state.IsPaused).ShouldBeTrue();
        (run.IsFullScope).ShouldBeTrue();
        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = (state.RecentRuns).ShouldHaveSingleItem();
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
        var startup = (scheduler.Snapshot.Items).Where(item => item.Origin.Trigger == "Startup" && item.State == WorkState.Held).ShouldHaveSingleItem();

        var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        (run!.Status).ShouldBe(TestRunStatus.Completed);
        ((scheduler.Snapshot.Items).Where(item => item.Id == startup.Id).ShouldHaveSingleItem().State).ShouldBe(WorkState.Cancelled);

        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        (state.RecentRuns).Any(entry => entry.Trigger == TestRunTrigger.Startup).ShouldBeFalse();
        (state.LastRun?.RunId).ShouldBe(run.RunId);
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

        (state.Phase).ShouldBe(PistonPhase.Idle);
        (state.RecentRuns).ShouldBe(runs);
        (state.CurrentRun).ShouldBeNull();
        (state.LastFileChangeTime).ShouldBeNull();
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

        (state.Phase).ShouldBe(PistonPhase.Idle);
        (state.CurrentRun).ShouldBeNull();
        (state.RecentRuns).ShouldBeEmpty();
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
            var admission = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.Origin.RunId is null).ShouldHaveSingleItem();
            var runId = state.CurrentRun!.RunId;
            orchestrator.Pause();
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Count(item =>
                item.Kind == (blockBuild ? WorkKind.Build : WorkKind.TestProject)
                && item.State == WorkState.Held) == (blockBuild ? 1 : projects.Length));
            (state.IsPaused).ShouldBeTrue();
            (state.CurrentRun?.RunId).ShouldBe(runId);
            (scheduler.Snapshot.Items).Any(item => item.Id == admission.Id && item.State == WorkState.Running).ShouldBeTrue();

            _ = gate.TrySetResult();
            if (runNext)
            {
                var heldProjects = scheduler.Snapshot.Items
                    .Where(item => item.Kind == WorkKind.TestProject && item.State == WorkState.Held).ToArray();
                (heldProjects.Length).ShouldBe(projects.Length);
                foreach (var item in heldProjects)
                {
                    (await scheduler.TryRunNextAsync(item.Id).WaitAsync(Timeout, _ct)).ShouldBeTrue();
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
            (state.IsPaused).ShouldBe(runNext);
            (run.Tests.Count()).ShouldBe(2);
            (strategy.Executed.TakeLast(projects.Length).Order(StringComparer.Ordinal)).ShouldBe(projects.Order(StringComparer.Ordinal));
            (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.Publish && item.Origin.RunId == run.RunId && item.State == WorkState.Done).ShouldBeTrue();
            (scheduler.Snapshot.Items).Any(item => item.Id == admission.Id && item.State == WorkState.Done).ShouldBeTrue();
            (state.RecentRuns).Any(r => r.Trigger == TestRunTrigger.Startup
                && r.Status == TestRunStatus.Cancelled).ShouldBeFalse();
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
            (state.ProjectStatuses[projects[0]]).ShouldBe(ProjectRunStatus.Completed);
            (state.ProjectStatuses[projects[1]]).ShouldBe(ProjectRunStatus.Pending);
            (strategy.Executed.Count(project => project == projects[0])).ShouldBe(1);

            _ = gate.TrySetResult();
            orchestrator.Resume();
            var run = await WaitForRunAsync(state, r => r.RunId == runId && r.Status == TestRunStatus.Completed);
            (run.Tests.Count()).ShouldBe(2);
            (strategy.Executed.Count(project => project == projects[0])).ShouldBe(1);
            (strategy.Executed.Count(project => project == projects[1])).ShouldBe(2);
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
            var coordinator = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.Origin.RunId is null).ShouldHaveSingleItem();

            (await scheduler.TryCancelAsync(coordinator.Id, origin: WorkCancellationOrigin.User)
                .WaitAsync(Timeout, _ct)).ShouldBeTrue();
            _ = await WaitForRunAsync(state, run => run.RunId == runId && run.Status == TestRunStatus.Cancelled);
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items
                .Where(item => item.Kind == WorkKind.TestProject && item.Origin.RunId == runId)
                .All(item => item.State is WorkState.Cancelled or WorkState.Superseded));
            orchestrator.Resume();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            (state.RecentRuns).Any(run => run.Trigger == TestRunTrigger.Startup
                && run.Status == TestRunStatus.Completed).ShouldBeFalse();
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
            (selected.Status).ShouldBe(TestRunStatus.Completed);
            (state.IsPaused).ShouldBeTrue();
            (state.CurrentRun?.RunId).ShouldBe(startupId);
            (build.Calls).ShouldBe(2);

            _ = gate.TrySetResult();
            orchestrator.Resume();
            _ = await WaitForRunAsync(state, run => run.RunId == startupId && run.Status == TestRunStatus.Completed);
            (build.Calls).ShouldBe(3);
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
        var admission = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan
            && item.Origin.Trigger == "File change" && item.Origin.RunId is null && item.State == WorkState.Running).ShouldHaveSingleItem();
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
            (state.IsPaused).ShouldBeTrue();
            (state.CurrentRun).ShouldBeNull();

            orchestrator.Resume();
            var resumed = await WaitForRunAsync(state, run => run.Trigger == TestRunTrigger.FileChange
                && run.Status == TestRunStatus.Completed && run.Sequence > interrupted.Sequence);
            (resumed.ChangedFiles.Order(StringComparer.Ordinal)).ShouldBe(laterChange ? ["/fake/A.cs", "/fake/B.cs"] : ["/fake/A.cs"]);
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
            (state.CurrentRun?.RunId).ShouldBe(activeId);
            (requested.IsCompleted).ShouldBeFalse();

            _ = runner.ReleaseBlocked.TrySetResult();
            var completed = (await requested.WaitAsync(Timeout, _ct))!;
            (completed.Status).ShouldBe(TestRunStatus.Incomplete);
            foreach (var project in completed.Projects)
{
    (project.Status).ShouldBe(ProjectRunStatus.Superseded);
};
            var change = await WaitForRunAsync(state, run => run.Trigger == TestRunTrigger.FileChange
                && run.Sequence > completed.Sequence && run.Status == TestRunStatus.Completed);
            (change.ChangedFiles).ShouldBe(["/fake/A.cs"]);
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

        (state.IsPaused).ShouldBeTrue();
        (state.PausedChangeCount).ShouldBe(2);
        (state.RecentRuns).Any(r => r.Trigger == TestRunTrigger.FileChange).ShouldBeFalse();
        (analyzer.Batches).ShouldBeEmpty();

        orchestrator.Resume();

        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.FileChange);
        (run.Status).ShouldBe(TestRunStatus.Completed);
        (state.IsPaused).ShouldBeFalse();
        (state.PausedChangeCount).ShouldBe(0);
        var batch = (analyzer.Batches).ShouldHaveSingleItem();
        (batch.Order(StringComparer.Ordinal)).ShouldBe(["/fake/A.cs", "/fake/B.cs"]);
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

        var item = (scheduler.Snapshot.Items).Where(item => item.Origin.Trigger == "File change" && item.State == WorkState.Held).ShouldHaveSingleItem();
        (item.Origin.ChangedFiles.Order(StringComparer.Ordinal)).ShouldBe(["/fake/A.cs", "/fake/B.cs"]);
        (state.PausedChangeCount).ShouldBe(2);
        (analyzer.Batches).ShouldBeEmpty();

        (await scheduler.TryRunNextAsync(item.Id).WaitAsync(Timeout, _ct)).ShouldBeTrue();
        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        (state.IsPaused).ShouldBeTrue();
        (state.PausedChangeCount).ShouldBe(0);
        (run.ChangedFiles.Order(StringComparer.Ordinal)).ShouldBe(["/fake/A.cs", "/fake/B.cs"]);
        _ = (analyzer.Batches).ShouldHaveSingleItem();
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
        var item = (scheduler.Snapshot.Items).Where(item => item.Origin.Trigger == "File change" && item.State == WorkState.Held).ShouldHaveSingleItem();

        (await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(Timeout, _ct)).ShouldBeTrue();
        orchestrator.Resume();
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);

        (state.PausedChangeCount).ShouldBe(0);
        (analyzer.Batches).ShouldBeEmpty();
        (scheduler.Snapshot.Items).Any(entry => entry.Origin.Trigger == "File change"
            && entry.Id != item.Id && entry.State is not (WorkState.Done or WorkState.Cancelled or WorkState.Superseded)).ShouldBeFalse();

        watcher.Raise("/fake/B.cs");
        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed);
        (run.ChangedFiles.Order(StringComparer.Ordinal)).ShouldBe(["/fake/A.cs", "/fake/B.cs"]);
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
        var item = (scheduler.Snapshot.Items).Where(item => item.Origin.Trigger == "File change" && item.State == WorkState.Held).ShouldHaveSingleItem();

        var run = await orchestrator.RequestRunAsync().WaitAsync(Timeout, _ct);
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (state.PausedChangeCount).ShouldBe(0);
        ((scheduler.Snapshot.Items).Where(entry => entry.Id == item.Id).ShouldHaveSingleItem().State).ShouldBe(WorkState.Cancelled);

        orchestrator.Resume();
        await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        (analyzer.Batches).ShouldBeEmpty();
        (state.RecentRuns).Any(entry => entry.Trigger == TestRunTrigger.FileChange).ShouldBeFalse();
        (state.LastRun?.RunId).ShouldBe(run.RunId);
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

        (state.CurrentRun?.Trigger).ShouldBe(TestRunTrigger.FileChange);
        (state.PausedChangeCount).ShouldBe(1);

        _ = runner.ReleaseBlocked.TrySetResult();
        var active = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Incomplete);
        foreach (var project in active.Projects)
{
    (project.Status).ShouldBe(ProjectRunStatus.Superseded);
};
        (analyzer.Batches[^1]).ShouldBe(["/fake/A.cs"]);

        orchestrator.Resume();

        var run = await WaitForRunAsync(state, r => r.Status == TestRunStatus.Completed && r.Sequence > active.Sequence);
        (run.Trigger).ShouldBe(TestRunTrigger.FileChange);
        (analyzer.Batches[^1]).ShouldBe(["/fake/A.cs", "/fake/B.cs"]);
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

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (state.IsPaused).ShouldBeTrue();
        (state.PausedChangeCount).ShouldBe(0);

        var runs = state.RecentRuns.Count;
        orchestrator.Resume();
        await Task.Delay(200, _ct);
        (state.RecentRuns.Count).ShouldBe(runs);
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
        (state.CurrentRun?.Trigger).ShouldBe(TestRunTrigger.Startup);
        _ = runner.ReleaseBlocked.TrySetResult();
        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);
        (state.IsPaused).ShouldBeTrue();
        (run.Trigger).ShouldBe(TestRunTrigger.Startup);
        _ = (state.TestSuites).ShouldHaveSingleItem();

        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = (state.RecentRuns).ShouldHaveSingleItem();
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
        (recovered.Scope).ShouldBe(TestRunScope.Full);
        (runner.Runs[^1]).ShouldBe(projects);
        (recovered.IsFiltered).ShouldBe(filtered);
        (recovered.ChangedFiles).ShouldBe(["/fake/A.cs", "/fake/B.cs"]);

        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        watcher.Raise("/fake/C.cs");
        var next = await WaitForRunAsync(state,
            run => run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed
                && run.Sequence > recovered.Sequence);
        (next.Scope).ShouldBe(TestRunScope.Selective);
        (runner.Runs[^1]).ShouldBe([projects[0]]);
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
        (run.IsFullScope).ShouldBeTrue();
        (run.IsFiltered).ShouldBeFalse();

        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = (state.RecentRuns).ShouldHaveSingleItem();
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

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (run.IsFullScope).ShouldBeFalse();
        (state.PausedChangeCount).ShouldBe(1);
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
        (run.IsFullScope).ShouldBeFalse();
        (state.PausedChangeCount).ShouldBe(1);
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
        (state.CurrentRun?.Trigger).ShouldBe(TestRunTrigger.Startup);
        (state.HasInterruptedRun).ShouldBeFalse();

        runner.ReleaseBlocked();
        var run = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Completed);
        (run.Trigger).ShouldBe(TestRunTrigger.Startup);
        (runner.Runs[^1]).ShouldBe(projects);
        foreach (var p in projects)
{
    (StatusOf(state, p)).ShouldBe(TestStatus.Passed);
};
        orchestrator.Resume();
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        _ = (runner.Runs).ShouldHaveSingleItem();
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
        (state.CurrentRun?.Trigger).ShouldBe(TestRunTrigger.Startup);
        (state.PausedChangeCount).ShouldBe(1);

        runner.ReleaseBlocked();
        var startup = await WaitForRunAsync(state, r => r.Trigger == TestRunTrigger.Startup && r.Status == TestRunStatus.Incomplete);
        foreach (var project in startup.Projects)
{
    (project.Status).ShouldBe(ProjectRunStatus.Superseded);
};
        var run = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed && r.Sequence > startup.Sequence);
        (run.Scope).ShouldBe(TestRunScope.Full);
        (run.ChangedFiles).ShouldBe(["/fake/A.cs"]);
        (runner.Runs[^1]).ShouldBe(projects);
        (state.HasInterruptedRun).ShouldBeFalse();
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
        foreach (var project in first.Projects)
{
    (project.Status).ShouldBe(ProjectRunStatus.Superseded);
};
        (first.ChangedFiles).ShouldBe(["/fake/A.cs"]);
        if (!resumeBeforeFinish)
        {
            (state.PausedChangeCount).ShouldBe(1);
            orchestrator.Resume();
        }

        var second = await WaitForRunAsync(state,
            r => r.Trigger == TestRunTrigger.FileChange && r.Status == TestRunStatus.Completed && r.Sequence > first.Sequence);
        (second.ChangedFiles).ShouldBe(["/fake/A.cs", "/fake/B.cs"]);
        (analyzer.Batches).ShouldBe([["/fake/A.cs"], ["/fake/A.cs", "/fake/B.cs"]]);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        (state.PausedChangeCount).ShouldBe(0);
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
        var superseded = (state.RecentRuns).Where(r => r.Trigger == TestRunTrigger.FileChange).ShouldHaveSingleItem();
        (superseded.Status).ShouldBe(TestRunStatus.Cancelled);
        (superseded.StartedAt).ShouldBeNull();
        (forced!.Status).ShouldBe(TestRunStatus.Completed);
        (superseded.Sequence < forced.Sequence).ShouldBeTrue();
        (state.LastRun!.RunId).ShouldBe(forced.RunId);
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
        (runner.Runs[^1]).ShouldBe(projects);
        (runner.Runs.Count).ShouldBe(2);
        (retry.Sequence > incomplete.Sequence).ShouldBeTrue();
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
        ((state.TestSuites).Where(s => s.Name == Path.GetFileNameWithoutExtension(project)).ShouldHaveSingleItem().Tests).ShouldHaveSingleItem().Status;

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
