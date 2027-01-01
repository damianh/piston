// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.History;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Piston.Engine.Verification;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorConcurrentRunTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-concurrent-runs-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InteractiveSelectionRunsInExpressSlotAndOlderBulkResultsDoNotOverwriteIt(bool wholeProject)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProject);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            var startup = orchestrator.AwaitRunAsync(startupId, _ct);

            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], wholeProject ? null : ["B.Tests.Test1"]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            await WaitForAsync(() => state.InProgressSuites.SelectMany(suite => suite.Tests)
                .Count(test => test.Status == TestStatus.Running) == 2);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);

            Assert.False(startup.IsCompleted);
            Assert.NotEqual(startupId, state.CurrentRun!.RunId);
            Assert.Equal(startupId, state.FindRun(startupId)!.RunId);
            Assert.Equal(2, state.Snapshot.ActiveRuns.Count);
            Assert.Equal(ProjectRunStatus.Running, state.ProjectStatuses[projectA]);
            Assert.Equal(ProjectRunStatus.Running, state.ProjectStatuses[projectB]);
            Assert.Equal(2, state.TotalExpectedTests);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Kind == WorkKind.TestProject
                && item.Project == projectB && item.Lane == WorkLane.Interactive && item.State == WorkState.Running);

            _ = strategy.ReleaseSelected.TrySetResult();
            var selectedRun = await selected.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, selectedRun.Status);
            Assert.Equal(BuildStatus.Skipped, selectedRun.Build!.Status);
            Assert.Equal(startupId, state.CurrentRun!.RunId);
            Assert.False(startup.IsCompleted);

            _ = strategy.ReleasePrimary.TrySetResult();
            var bulk = await startup.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, bulk!.Status);
            Assert.Equal(1, build.Calls);
            var results = state.TestSuites.Where(suite => suite.Key == TestProjectNames.ProjectId(_root, projectB))
                .SelectMany(suite => suite.Tests).ToArray();
            Assert.Equal(TestStatus.Failed, Assert.Single(results, test => test.FullyQualifiedName == "B.Tests.Test1").Status);
            if (wholeProject)
            {
                Assert.DoesNotContain(results, test => test.FullyQualifiedName == "B.Tests.Other");
            }
            else
            {
                Assert.Equal(TestStatus.Passed, Assert.Single(results, test => test.FullyQualifiedName == "B.Tests.Other").Status);
            }
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task Late_filtered_startup_outcome_reconciles_newer_run_and_timeline(
        bool historyEnabled, bool olderPasses, bool clearDuringStartup)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB,
            primaryOutcome: olderPasses ? TestStatus.Passed : TestStatus.Failed,
            selectedOutcome: olderPasses ? TestStatus.Failed : TestStatus.Passed);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        using var history = historyEnabled ? RunHistoryStore.Open(_root + "-history", solution) : null;
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        orchestrator.RunHistory = history;

        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            var startup = orchestrator.AwaitRunAsync(startupId, _ct);
            if (clearDuringStartup)
            {
                orchestrator.ClearResults(_root);
            }

            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], ["B.Tests.Test1"]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            _ = strategy.ReleaseSelected.TrySetResult();
            var newer = await selected.WaitAsync(Timeout, _ct);
            Assert.True(newer.NoEarlierResults);

            _ = strategy.ReleasePrimary.TrySetResult();
            var older = Assert.IsType<TestRunRecord>(await startup.WaitAsync(Timeout, _ct));
            Assert.True(older.NoEarlierResults);
            Assert.Empty(older.NewlyFailingTests);
            Assert.Empty(older.FixedTests);

            var retainedNewer = Assert.Single(state.RecentRuns, run => run.RunId == newer.RunId);
            var timelineNewer = Assert.Single(state.SessionTimeline, entry => entry.RunId == newer.RunId);
            var expectedTest = new TestOutcomeReference("B.Tests", "B.Tests.Test1")
            {
                ProjectId = TestProjectNames.ProjectId(_root, projectB),
            };
            Assert.False(retainedNewer.NoEarlierResults);
            Assert.Equal(olderPasses ? [expectedTest] : [], retainedNewer.NewlyFailingTests);
            Assert.Equal(olderPasses ? [] : [expectedTest], retainedNewer.FixedTests);
            Assert.False(timelineNewer.NoEarlierResults);
            Assert.Equal(retainedNewer.NewlyFailingTests, timelineNewer.NewlyFailingTests);
            Assert.Equal(retainedNewer.FixedTests, timelineNewer.FixedTests);

            if (historyEnabled && olderPasses)
            {
                Assert.Equal(FailureKind.Unknown, Assert.Single(newer.FailureClassifications).Kind);
                Assert.Equal(FailureKind.Flaky, Assert.Single(retainedNewer.FailureClassifications).Kind);
                Assert.Equal(retainedNewer.FailureClassifications, timelineNewer.FailureClassifications);
                Assert.Equal(FailureKind.Flaky, Assert.Single(history!.GetLatestFailures()).Kind);
            }
            else
            {
                Assert.Empty(retainedNewer.FailureClassifications);
                Assert.Empty(timelineNewer.FailureClassifications);
                if (historyEnabled)
                {
                    Assert.DoesNotContain(history!.GetLatestFailures(), result => result.Test == "B.Tests.Test1");
                }
            }
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task Late_history_reclassification_crosses_cleared_result_generations()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB,
            primaryOutcome: TestStatus.Passed, selectedOutcome: TestStatus.Failed);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        using var history = RunHistoryStore.Open(_root + "-history", solution);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        orchestrator.RunHistory = history;

        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startup = orchestrator.AwaitRunAsync(state.CurrentRun!.RunId, _ct);
            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], ["B.Tests.Test1"]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            _ = strategy.ReleaseSelected.TrySetResult();
            var newer = await selected.WaitAsync(Timeout, _ct);
            Assert.Equal(FailureKind.Unknown, Assert.Single(newer.FailureClassifications).Kind);

            orchestrator.ClearResults(_root);
            _ = strategy.ReleasePrimary.TrySetResult();
            _ = await startup.WaitAsync(Timeout, _ct);

            var retained = Assert.Single(state.RecentRuns, run => run.RunId == newer.RunId);
            var timeline = Assert.Single(state.SessionTimeline, entry => entry.RunId == newer.RunId);
            Assert.True(retained.NoEarlierResults);
            Assert.Equal(FailureKind.Flaky, Assert.Single(retained.FailureClassifications).Kind);
            Assert.Equal(retained.FailureClassifications, timeline.FailureClassifications);
            Assert.Equal(FailureKind.Flaky, Assert.Single(history.GetLatestFailures()).Kind);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task AffectedSelectionCanUseExpressSlotDuringBulkRun()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        impact.PreviewResult = new ImpactAnalysisResult([], [projectB], false, false)
        {
            AffectedTestFqns = ["B.Tests.Test1"],
        };
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startup = orchestrator.AwaitRunAsync(state.CurrentRun!.RunId, _ct);

            var affected = orchestrator.RunAffectedAsync([projectB], _ct);
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            Assert.False(startup.IsCompleted);
            _ = strategy.ReleaseSelected.TrySetResult();
            var selected = await affected.WaitAsync(Timeout, _ct);
            Assert.False(selected.Reused);
            Assert.Equal(TestRunStatus.Completed, selected.Run!.Status);
            Assert.Equal(BuildStatus.Skipped, selected.Run.Build!.Status);

            _ = strategy.ReleasePrimary.TrySetResult();
            Assert.Equal(TestRunStatus.Completed, (await startup.WaitAsync(Timeout, _ct))!.Status);
            Assert.Equal(1, build.Calls);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public async Task AffectedSelectionSharesEquivalentRunWithoutOwningItsCancellation(bool filtered, int cancellation)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        impact.PreviewResult = new ImpactAnalysisResult([], [projectB], false, false)
        {
            AffectedTestFqns = filtered ? ["B.Tests.Test1"] : null,
        };
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProjectSelection: !filtered, gatedProjectBCall: 2);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        _ = strategy.ReleasePrimary.TrySetResult();
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], filtered ? ["B.Tests.Test1"] : null));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var affected = orchestrator.RunAffectedAsync([projectB], caller.Token);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running
                && item.Events.Any(e => e.Text == "Attached equivalent selected-run request.")));
            var demand = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running);
            Assert.Equal([projectB], demand.Origin.ChangedFiles);
            _ = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Running);

            if (cancellation == 1)
            {
                Assert.True(await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User));
                var cancelled = await affected.WaitAsync(Timeout, _ct);
                Assert.False(cancelled.Reused);
                Assert.Equal(TestRunStatus.Cancelled, cancelled.Run!.Status);
            }
            else if (cancellation == 2)
            {
                await caller.CancelAsync();
                _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => affected.WaitAsync(Timeout, _ct));
            }

            Assert.False(selected.IsCompleted);
            Assert.False(strategy.SelectedCancelled.Task.IsCompleted);
            _ = strategy.ReleaseSelected.TrySetResult();
            var selectedRun = await selected.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, selectedRun.Status);
            if (cancellation == 0)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                Assert.True(reused.Reused);
                Assert.Equal(selectedRun.RunId, reused.Run!.RunId);
            }
            Assert.Equal(1, build.Calls);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetReplacementRunIsScheduledAndSharesLaterFullDemand(bool cancel)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, gatedPrimaryCall: 2);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            await orchestrator.ResetAsync().WaitAsync(Timeout, _ct);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var runId = state.CurrentRun!.RunId;
            var original = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Reset" && item.State == WorkState.Running);
            Assert.Equal(WorkLane.Bulk, original.Lane);
            Assert.Equal(0, original.Worker);

            var full = orchestrator.RequestRunAsync();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == original.Id && item.Events.Any(e => e.Text == "Attached equivalent full-run request.")));
            if (cancel)
            {
                Assert.True(await scheduler.TryCancelAsync(original.Id, origin: WorkCancellationOrigin.User));
                await strategy.PrimaryCancelled.Task.WaitAsync(Timeout, _ct);
                _ = strategy.AllowPrimaryCancellation.TrySetResult();
                Assert.Equal(TestRunStatus.Cancelled, (await full.WaitAsync(Timeout, _ct))!.Status);
            }
            else
            {
                _ = strategy.ReleasePrimary.TrySetResult();
                var result = await full.WaitAsync(Timeout, _ct);
                Assert.Equal(TestRunStatus.Completed, result!.Status);
                Assert.Equal(runId, result.RunId);
            }
            Assert.Equal(2, build.Calls);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifySharesAnActiveUnfilteredProjectInsteadOfWaitingForAFullRerun(bool cancelVerification)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProjectSelection: true, gatedProjectBCall: 2);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        _ = strategy.ReleasePrimary.TrySetResult();
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            var startupId = state.LastRun!.RunId;

            var selected = orchestrator.RunSelectedAsync(new TestSelection([TestProjectNames.ProjectId(_root, projectB)]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            var original = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Running);
            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Verify" && item.State == WorkState.Running));
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == original.Id && item.Events.Any(e => e.Text == "Attached equivalent project request.")));
            _ = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.TestProject && item.Project == projectB
                    && item.State == WorkState.Running && item.Id == original.Id);
            Assert.Equal(2, strategy.ProjectBCalls);
            Assert.False(verification.IsCompleted);

            if (cancelVerification)
            {
                var plan = Assert.Single(scheduler.Snapshot.Items,
                    item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Verify" && item.State == WorkState.Running);
                Assert.True(await scheduler.TryCancelAsync(plan.Id, "Cancelled by user.", WorkCancellationOrigin.User));
                var cancelled = await verification.WaitAsync(Timeout, _ct);
                Assert.Equal(VerificationVerdict.Cancelled, cancelled.Verdict);
                Assert.False(selected.IsCompleted);
            }

            _ = strategy.ReleaseSelected.TrySetResult();
            Assert.Equal(TestRunStatus.Completed, (await selected.WaitAsync(Timeout, _ct)).Status);
            var verified = await verification.WaitAsync(Timeout, _ct);
            if (!cancelVerification)
            {
                Assert.Equal(VerificationVerdict.TestsFailed, verified.Verdict);
                Assert.Equal(VerificationSource.Composed, verified.Source);
                Assert.Equal(startupId, Assert.Single(verified.ComposedProjects,
                    project => project.ProjectPath == projectA).Run.RunId);
            }
            Assert.Equal(2, strategy.ProjectBCalls);
            Assert.Equal(1, build.Calls);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task VerifyDoesNotShareAFilteredProjectExecution()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProjectSelection: true, gatedProjectBCall: 3);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        _ = strategy.ReleasePrimary.TrySetResult();
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.Equal(1, strategy.ProjectBCalls);

            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], ["B.Tests.Test1"]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            var original = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Running);
            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.TestProject && item.Project == projectB && item.Id != original.Id
                    && item.State == WorkState.WaitingForResource));
            Assert.DoesNotContain(scheduler.Snapshot.Items.Single(item => item.Id == original.Id).Events,
                e => e.Text == "Attached equivalent project request.");

            _ = strategy.ReleaseSelected.TrySetResult();
            _ = await selected.WaitAsync(Timeout, _ct);
            var verified = await verification.WaitAsync(Timeout, _ct);
            Assert.Equal(VerificationVerdict.Passed, verified.Verdict);
            Assert.Equal(VerificationSource.Composed, verified.Source);
            var evidence = Assert.Single(verified.ComposedProjects, project => project.ProjectPath == projectB);
            Assert.Contains(evidence.Suites.SelectMany(suite => suite.Tests),
                test => test.FullyQualifiedName == "B.Tests.Other");
            Assert.Equal(2, strategy.ProjectBCalls);
            Assert.Equal(1, build.Calls);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public async Task FullAffectedRequestAttachesToStartupAndPromotesItsProjects(bool paused, int cancellation)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        impact.PreviewResult = new ImpactAnalysisResult([projectA, projectB], [projectA, projectB], false, true);
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProjectSelection: true);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Ready));
            var original = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.TestProject && item.Project == projectB);
            if (paused)
            {
                orchestrator.Pause();
                _ = strategy.AllowPrimaryCancellation.TrySetResult();
                await strategy.PrimaryCancelled.Task.WaitAsync(Timeout, _ct);
                await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                    item.Id == original.Id && item.State == WorkState.Held));
            }

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var affected = orchestrator.RunAffectedAsync([projectB], caller.Token);
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var promoted = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.TestProject && item.Project == projectB);
            Assert.Equal(original.Id, promoted.Id);
            Assert.Equal(WorkLane.Interactive, promoted.Lane);
            Assert.Equal(1, strategy.ProjectBCalls);
            _ = Assert.Single(state.Snapshot.ActiveRuns);

            if (cancellation != 0)
            {
                var demand = Assert.Single(scheduler.Snapshot.Items, item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running);
                Assert.Equal([projectB], demand.Origin.ChangedFiles);
                if (cancellation == 1)
                {
                    Assert.True(await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User));
                    var cancelled = await affected.WaitAsync(Timeout, _ct);
                    Assert.False(cancelled.Reused);
                    Assert.Equal(TestRunStatus.Cancelled, cancelled.Run!.Status);
                }
                else
                {
                    await caller.CancelAsync();
                    _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => affected.WaitAsync(Timeout, _ct));
                }
                await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                    item.Id == original.Id && item.Lane == WorkLane.Bulk));
                Assert.Equal(WorkLane.Bulk,
                    Assert.Single(scheduler.Snapshot.Items, item => item.Id == original.Id).Lane);
                Assert.False(strategy.SelectedCancelled.Task.IsCompleted);
            }

            _ = strategy.ReleaseSelected.TrySetResult();
            _ = strategy.ReleasePrimary.TrySetResult();
            if (cancellation == 0)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                Assert.True(reused.Reused);
                Assert.Equal(startupId, reused.Run!.RunId);
                Assert.Equal(TestRunStatus.Completed, reused.Run.Status);
            }
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.Equal(1, build.Calls);
            Assert.Equal(1, strategy.ProjectBCalls);
        }
        finally
        {
            orchestrator.Resume();
            strategy.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedStartupRetryResumesForExplicitDemandOrResume(bool explicitDemand)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        impact.PreviewResult = new ImpactAnalysisResult([projectA, projectB], [projectA, projectB], false, true);
        var state = new PistonState();
        var strategy = new PausedRetryStrategy(projectB);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new CountingBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace)
        { RetryFailedTests = 1 };
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.RetryStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            var startup = orchestrator.AwaitRunAsync(startupId, _ct);
            var retry = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.TestProject && item.Attempt == 1 && item.State == WorkState.Running);

            orchestrator.Pause();
            await strategy.RetryCancelled.Task.WaitAsync(Timeout, _ct);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == retry.Id && item.State == WorkState.Held));
            Assert.False(startup.IsCompleted);

            Task<AffectedRun>? affected = null;
            if (explicitDemand)
            {
                affected = orchestrator.RunAffectedAsync([projectB], _ct);
            }
            else
            {
                orchestrator.Resume();
            }

            await strategy.RetryRestarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var restarted = Assert.Single(scheduler.Snapshot.Items, item => item.Id == retry.Id);
            Assert.Equal(WorkState.Running, restarted.State);
            Assert.Equal(explicitDemand ? WorkLane.Interactive : WorkLane.Bulk, restarted.Lane);
            _ = strategy.ReleaseRetry.TrySetResult();

            var completed = (await startup.WaitAsync(Timeout, _ct))!;
            Assert.Equal(TestRunStatus.Completed, completed.Status);
            Assert.Equal(TestStatus.Passed, Assert.Single(completed.Tests,
                test => test.FullyQualifiedName == "B.Tests.Test1").Status);
            if (affected is not null)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                Assert.True(reused.Reused);
                Assert.Equal(startupId, reused.Run!.RunId);
            }
        }
        finally
        {
            orchestrator.Resume();
            _ = strategy.ReleaseRetry.TrySetResult();
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task FullAffectedRequestSharesAnUnfilteredForcedRun(int cancellation, bool filtered)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        impact.PreviewResult = new ImpactAnalysisResult([projectA, projectB], [projectA, projectB], false, true);
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProjectSelection: true,
            gatedPrimaryCall: 2, gateFilteredPrimary: true, gatedProjectBCall: 2);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            var changedFile = Path.Combine(Path.GetDirectoryName(projectB)!, "Edited.cs");
            File.WriteAllText(changedFile, "class Edited { }");
            if (filtered)
            {
                state.TestFilter = "FullyQualifiedName~Test1";
            }

            var forced = orchestrator.RequestRunAsync();
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var forcedId = state.CurrentRun!.RunId;
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Ready));
            var original = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Ready);

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var affected = orchestrator.RunAffectedAsync([changedFile], caller.Token);
            if (filtered)
            {
                await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests"
                    && item.State == WorkState.WaitingForResource));
                Assert.False(affected.IsCompleted);
                Assert.Equal(WorkLane.Bulk, Assert.Single(scheduler.Snapshot.Items, item => item.Id == original.Id).Lane);
                strategy.ReleaseAll();
                Assert.Equal(TestRunStatus.Completed, (await forced.WaitAsync(Timeout, _ct))!.Status);
                var separate = await affected.WaitAsync(Timeout, _ct);
                Assert.False(separate.Reused);
                Assert.NotEqual(forcedId, separate.Run!.RunId);
                return;
            }

            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var promoted = Assert.Single(scheduler.Snapshot.Items, item => item.Id == original.Id);
            Assert.Equal(WorkLane.Interactive, promoted.Lane);
            Assert.Equal(2, strategy.ProjectBCalls);
            _ = Assert.Single(state.Snapshot.ActiveRuns);

            if (cancellation != 0)
            {
                var demand = Assert.Single(scheduler.Snapshot.Items, item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running);
                var secondAffected = orchestrator.RunAffectedAsync([changedFile], _ct);
                await WaitForAsync(() => scheduler.Snapshot.Items.Count(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running) == 2);
                if (cancellation == 1)
                {
                    Assert.True(await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User));
                    var cancelled = await affected.WaitAsync(Timeout, _ct);
                    Assert.False(cancelled.Reused);
                    Assert.Equal(TestRunStatus.Cancelled, cancelled.Run!.Status);
                }
                else
                {
                    await caller.CancelAsync();
                    _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => affected.WaitAsync(Timeout, _ct));
                    await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                        item.Id == demand.Id && item.State == WorkState.Cancelled));
                }
                await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
                Assert.Equal(WorkLane.Interactive, Assert.Single(scheduler.Snapshot.Items, item => item.Id == original.Id).Lane);
                var secondDemand = Assert.Single(scheduler.Snapshot.Items, item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running);
                Assert.True(await scheduler.TryCancelAsync(secondDemand.Id, origin: WorkCancellationOrigin.User));
                Assert.Equal(TestRunStatus.Cancelled, (await secondAffected.WaitAsync(Timeout, _ct)).Run!.Status);
                await WaitForAsync(() => scheduler.Snapshot.Items.Any(item => item.Id == original.Id && item.Lane == WorkLane.Bulk));
                Assert.Equal(WorkLane.Bulk, Assert.Single(scheduler.Snapshot.Items, item => item.Id == original.Id).Lane);
                Assert.False(strategy.SelectedCancelled.Task.IsCompleted);
            }

            strategy.ReleaseAll();
            var full = await forced.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, full!.Status);
            if (cancellation == 0)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                Assert.True(reused.Reused);
                Assert.Equal(forcedId, reused.Run!.RunId);
            }
            Assert.Equal(2, build.Calls);
            Assert.Equal(2, strategy.ProjectBCalls);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task FullAffectedRequestDoesNotReuseFilteredStartup()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        impact.PreviewResult = new ImpactAnalysisResult([projectA, projectB], [projectA, projectB], false, true);
        var state = new PistonState { TestFilter = "FullyQualifiedName~Test1" };
        var strategy = new GatedStrategy(projectA, projectB, gateFilteredPrimary: true);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new CountingBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            var affected = orchestrator.RunAffectedAsync([projectB], _ct);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests"
                && item.State == WorkState.WaitingForResource));
            Assert.False(affected.IsCompleted);

            strategy.ReleaseAll();
            var result = await affected.WaitAsync(Timeout, _ct);
            Assert.False(result.Reused);
            Assert.NotEqual(startupId, result.Run!.RunId);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task WithdrawingInteractiveDemandKeepsOtherExplicitStartupDemand()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        impact.PreviewResult = new ImpactAnalysisResult([projectA, projectB], [projectA, projectB], false, true);
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProjectSelection: true);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new CountingBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            var bulk = orchestrator.RequestRunAsync();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Origin.Trigger == "Run tests" && item.Events.Any(e => e.Text == "Attached equivalent full-run request.")));

            orchestrator.Pause();
            var affected = orchestrator.RunAffectedAsync([projectB], _ct);
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            var demand = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running);
            Assert.True(await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User));
            Assert.Equal(TestRunStatus.Cancelled, (await affected.WaitAsync(Timeout, _ct)).Run!.Status);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Kind == WorkKind.TestProject
                && item.Project == projectB && item.State == WorkState.Running && item.Lane == WorkLane.Bulk);
            Assert.False(strategy.SelectedCancelled.Task.IsCompleted);

            strategy.ReleaseAll();
            Assert.Equal(startupId, (await bulk.WaitAsync(Timeout, _ct))!.RunId);
            Assert.Equal(1, strategy.ProjectBCalls);
        }
        finally
        {
            orchestrator.Resume();
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task FileChangeBuildWaitsForRunningTestsButPrecedesQueuedBulkTests()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var projectC = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "C.Tests")).FullName, "C.Tests.csproj");
        var fileA = Path.Combine(Path.GetDirectoryName(projectA)!, "Test.cs");
        File.WriteAllText(projectC, "<Project />");
        File.WriteAllText(fileA, "class A { }");
        var projects = new[] { projectA, projectB, projectC };
        impact.TestProjects = projects;
        impact.SourceScope = SourceInputScope.ForProjects(solution, projects, []);
        var watcher = new StubFileWatcherService();
        var state = new PistonState();
        var strategy = new FollowUpStrategy(projectB, projectC);
        var build = new FollowUpBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            var bulk = orchestrator.RequestRunAsync();
            await strategy.BlockedStarted.Task.WaitAsync(Timeout, _ct);

            File.WriteAllText(fileA, "class A { int X; }");
            var now = DateTimeOffset.UtcNow;
            watcher.TriggerChange(new FileChangeBatch(
                [new FileChangeEvent(fileA, WatcherChangeTypes.Changed, now)], now));
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.Build
                && item.Origin.Trigger == "FileChange" && item.State == WorkState.WaitingForResource));

            Assert.False(strategy.BlockedCancelled.Task.IsCompleted);
            Assert.False(strategy.TrailingStarted.Task.IsCompleted);
            Assert.False(build.FollowUpStarted.Task.IsCompleted);
            Assert.False(bulk.IsCompleted);

            _ = strategy.ReleaseBlocked.TrySetResult();
            await build.FollowUpStarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.False(strategy.TrailingStarted.Task.IsCompleted);

            _ = build.ReleaseFollowUp.TrySetResult();
            var original = await bulk.WaitAsync(Timeout, _ct);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            var followUp = Assert.Single(state.RecentRuns, run => run.Trigger == TestRunTrigger.FileChange);
            Assert.Equal(TestRunStatus.Incomplete, original!.Status);
            Assert.Equal(ProjectRunStatus.Superseded,
                Assert.Single(original.Projects, project => project.ProjectPath == projectA).Status);
            Assert.Equal(TestRunStatus.Completed, followUp.Status);
            Assert.Equal([projectA], followUp.Context!.TestProjects);
            Assert.True(strategy.TrailingStarted.Task.IsCompleted);
            Assert.Equal(3, build.Calls);
        }
        finally
        {
            _ = strategy.ReleaseBlocked.TrySetResult();
            _ = build.ReleaseFollowUp.TrySetResult();
        }
    }

    [Fact]
    public async Task FileChangeDuringStartupPlansBeforeUnaffectedProjectsFinish()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var projectC = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "C.Tests")).FullName, "C.Tests.csproj");
        var fileA = Path.Combine(Path.GetDirectoryName(projectA)!, "Test.cs");
        File.WriteAllText(projectC, "<Project />");
        File.WriteAllText(fileA, "class A { }");
        var projects = new[] { projectB, projectA, projectC };
        impact.TestProjects = projects;
        impact.SourceScope = SourceInputScope.ForProjects(solution, projects, []);
        impact.AnalyzeResult = new ImpactAnalysisResult([projectA], [projectA], false, false);
        var watcher = new StubFileWatcherService();
        var state = new PistonState();
        var strategy = new StartupChangeStrategy(projectB, projectC);
        var build = new FollowUpBuildService(followUpCall: 2);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.BlockedStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            var startup = orchestrator.AwaitRunAsync(startupId, _ct);

            File.WriteAllText(fileA, "class A { int X; }");
            var now = DateTimeOffset.UtcNow;
            watcher.TriggerChange(new FileChangeBatch(
                [new FileChangeEvent(fileA, WatcherChangeTypes.Changed, now)], now));
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.Build && item.Origin.Trigger == "FileChange"
                && item.State == WorkState.WaitingForResource));
            Assert.False(strategy.BlockedCancelled.Task.IsCompleted);
            Assert.False(strategy.TrailingStarted.Task.IsCompleted);
            Assert.False(build.FollowUpStarted.Task.IsCompleted);

            _ = strategy.ReleaseBlocked.TrySetResult();
            await build.FollowUpStarted.Task.WaitAsync(Timeout, _ct);
            Assert.False(strategy.TrailingStarted.Task.IsCompleted);
            _ = build.ReleaseFollowUp.TrySetResult();
            await strategy.TrailingStarted.Task.WaitAsync(Timeout, _ct);
            await WaitForAsync(() => state.RecentRuns.Any(run =>
                run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed));
            Assert.False(startup.IsCompleted);
            var followUp = Assert.Single(state.RecentRuns, run => run.Trigger == TestRunTrigger.FileChange);
            Assert.Equal([projectA], followUp.Context!.TestProjects);

            _ = strategy.ReleaseTrailing.TrySetResult();
            var original = await startup.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Incomplete, original!.Status);
            Assert.Equal(ProjectRunStatus.Superseded,
                Assert.Single(original.Projects, project => project.ProjectPath == projectA).Status);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            orchestrator.Pause();
            orchestrator.Resume();
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.Equal(2, build.Calls);
            Assert.Equal(2, state.RecentRuns.Count);
            Assert.DoesNotContain(scheduler.Snapshot.Items, item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Startup"
                && item.State is not (WorkState.Done or WorkState.Cancelled or WorkState.Superseded or WorkState.Failed));
        }
        finally
        {
            _ = strategy.ReleaseBlocked.TrySetResult();
            _ = strategy.ReleaseTrailing.TrySetResult();
            _ = build.ReleaseFollowUp.TrySetResult();
        }
    }

    [Fact]
    public async Task CoveredFileChangeDoesNotStartAnotherPipeline()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var fileA = Path.Combine(Path.GetDirectoryName(projectA)!, "Test.cs");
        var watcher = new StubFileWatcherService();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, gatedPrimaryCall: 2);
        var build = new CountingBuildService();
        var sink = new DelayedFileChangeSink(projectA, _ct);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, sink, scheduler, workspace);

        void Change(string path, string content)
        {
            File.WriteAllText(path, content);
            var now = DateTimeOffset.UtcNow;
            watcher.TriggerChange(new FileChangeBatch([new FileChangeEvent(path, WatcherChangeTypes.Changed, now)], now));
        }

        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        orchestrator.Pause();
        Change(fileA, "class Edited { }");
        var delayed = Task.Run(() => Change(projectA, "<Project><PropertyGroup /></Project>"), _ct);
        try
        {
            await sink.Recorded.Task.WaitAsync(Timeout, _ct);
            // Resume after the watcher records the edit but before it submits the scheduler demand.
            orchestrator.Resume();
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            Assert.Equal([fileA, projectA], Assert.Single(state.Snapshot.ActiveRuns).ChangedFiles);
            _ = sink.Release.TrySetResult();
            await delayed.WaitAsync(Timeout, _ct);

            await WaitForAsync(() => state.Snapshot.ActiveRuns.Count > 1 || scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "File change"
                && item.WaitingFor?.Text == "Waiting for concurrent work to finish."));
            _ = Assert.Single(state.Snapshot.ActiveRuns);

            _ = strategy.ReleasePrimary.TrySetResult();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            var followUp = Assert.Single(state.RecentRuns, run => run.Trigger == TestRunTrigger.FileChange);
            Assert.Equal(TestRunStatus.Completed, followUp.Status);
            Assert.Equal(2, build.Calls);
        }
        finally
        {
            _ = sink.Release.TrySetResult();
            strategy.ReleaseAll();
            await delayed.WaitAsync(Timeout, _ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunNextStartsFileChangeWhileAnOlderRunIsHeld(bool newerChangeDuringBuild)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var latest = Path.Combine(Path.GetDirectoryName(projectB)!, "Test.cs");
        var watcher = new StubFileWatcherService();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, gatedPrimaryCall: 2);
        var build = new FollowUpBuildService(followUpCall: 2);
        var sink = new DelayedFileChangeSink(latest, _ct);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, sink, scheduler, workspace);

        void Change(string file)
        {
            File.WriteAllText(file, "class Edited { }");
            var now = DateTimeOffset.UtcNow;
            watcher.TriggerChange(new FileChangeBatch([new FileChangeEvent(file, WatcherChangeTypes.Changed, now)], now));
        }

        Task delayed = Task.CompletedTask;
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Change(Path.Combine(Path.GetDirectoryName(projectA)!, "Test.cs"));
            await build.FollowUpStarted.Task.WaitAsync(Timeout, _ct);
            if (newerChangeDuringBuild)
            {
                // Advance the change generation before the build finishes, but enqueue only after pausing.
                delayed = Task.Run(() => Change(latest), _ct);
                await sink.Recorded.Task.WaitAsync(Timeout, _ct);
            }
            _ = build.ReleaseFollowUp.TrySetResult();
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var older = Assert.Single(state.Snapshot.ActiveRuns);
            orchestrator.Pause();
            _ = strategy.AllowPrimaryCancellation.TrySetResult();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.TestProject && item.Origin.RunId == older.RunId && item.State == WorkState.Held));

            _ = sink.Release.TrySetResult();
            if (!newerChangeDuringBuild)
            {
                Change(latest);
            }
            await delayed.WaitAsync(Timeout, _ct);
            bool IsHeldFollowUp(QueueItem item) => item.Kind == WorkKind.Plan && item.Origin.Trigger == "File change"
                && item.State == WorkState.Held && item.Origin.ChangedFiles.Contains(latest);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(IsHeldFollowUp));
            var followUp = Assert.Single(scheduler.Snapshot.Items, IsHeldFollowUp);
            Assert.True(await scheduler.TryRunNextAsync(followUp.Id).WaitAsync(Timeout, _ct));

            await WaitForAsync(() => state.RecentRuns.Any(run => run.Status == TestRunStatus.Completed
                && run.Trigger == TestRunTrigger.FileChange && run.ChangedFiles.Contains(latest)));
            Assert.True(orchestrator.IsPaused);
        }
        finally
        {
            _ = sink.Release.TrySetResult();
            _ = build.ReleaseFollowUp.TrySetResult();
            strategy.ReleaseAll();
            orchestrator.Resume();
            await delayed.WaitAsync(Timeout, _ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileChangeDuringStartupWaitsForUnverifiedProjectInputs(bool missingClosure)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var fileA = Path.Combine(Path.GetDirectoryName(projectA)!, "Test.cs");
        File.WriteAllText(fileA, "class A { }");
        impact.TestProjects = [projectB, projectA];
        impact.AnalyzeResult = new ImpactAnalysisResult([projectA], [projectA], false, false);
        if (missingClosure)
        {
            impact.ProjectClosureScope = project => project == projectA
                ? (null, "Project inputs are unavailable.")
                : (SourceInputScope.ForProjectClosure(solution, [project], []), null);
        }
        else
        {
            impact.VerificationCoverage = () => "The solution's build inputs cannot be verified.";
        }
        var watcher = new StubFileWatcherService();
        var state = new PistonState();
        var strategy = new StartupChangeStrategy(projectB, projectA);
        var build = new FollowUpBuildService(followUpCall: 2);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.BlockedStarted.Task.WaitAsync(Timeout, _ct);
            var startup = orchestrator.AwaitRunAsync(state.CurrentRun!.RunId, _ct);

            File.WriteAllText(fileA, "class A { int X; }");
            var now = DateTimeOffset.UtcNow;
            watcher.TriggerChange(new FileChangeBatch(
                [new FileChangeEvent(fileA, WatcherChangeTypes.Changed, now)], now));
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "File change"
                && item.State == WorkState.WaitingForResource));
            Assert.False(startup.IsCompleted);
            Assert.False(strategy.BlockedCancelled.Task.IsCompleted);
            Assert.False(build.FollowUpStarted.Task.IsCompleted);

            _ = strategy.ReleaseBlocked.TrySetResult();
            await build.FollowUpStarted.Task.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Incomplete, (await startup.WaitAsync(Timeout, _ct))!.Status);
            _ = build.ReleaseFollowUp.TrySetResult();
            _ = strategy.ReleaseTrailing.TrySetResult();
            await WaitForAsync(() => state.RecentRuns.Any(run =>
                run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed));
            var followUp = Assert.Single(state.RecentRuns, run => run.Trigger == TestRunTrigger.FileChange);
            Assert.Equal([projectA], followUp.Context!.TestProjects);
        }
        finally
        {
            _ = strategy.ReleaseBlocked.TrySetResult();
            _ = strategy.ReleaseTrailing.TrySetResult();
            _ = build.ReleaseFollowUp.TrySetResult();
        }
    }

    [Fact]
    public async Task VerificationDoesNotIgnoreNewerProjectResultsWhenAwaitingBulkRun()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, wholeProjectSelection: true);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new CountingBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], null));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            _ = strategy.ReleaseSelected.TrySetResult();
            Assert.Equal(TestRunStatus.Completed, (await selected.WaitAsync(Timeout, _ct)).Status);

            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            _ = strategy.ReleasePrimary.TrySetResult();
            var result = await verification.WaitAsync(Timeout, _ct);
            Assert.Equal(VerificationVerdict.TestsFailed, result.Verdict);
            Assert.Equal(VerificationSource.Composed, result.Source);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task CancellingInteractiveRunDoesNotCancelTheBulkRun()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new CountingBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startup = orchestrator.AwaitRunAsync(state.CurrentRun!.RunId, _ct);
            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], ["B.Tests.Test1"]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var demand = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Targeted" && item.State == WorkState.Running);
            _ = strategy.AllowSelectedCancellation.TrySetResult();

            Assert.True(await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User));
            Assert.Equal(TestRunStatus.Cancelled, (await selected.WaitAsync(Timeout, _ct)).Status);
            Assert.False(strategy.PrimaryCancelled.Task.IsCompleted);
            Assert.False(startup.IsCompleted);
            _ = strategy.ReleasePrimary.TrySetResult();
            Assert.Equal(TestRunStatus.Completed, (await startup.WaitAsync(Timeout, _ct))!.Status);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task SelectionQueuedDuringResetRunsAlongsideTheReplacementFullRun()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, gatedPrimaryCall: 2);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        var releaseGraph = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            impact.Initialization = releaseGraph.Task;
            var reset = orchestrator.ResetAsync();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.LoadGraph
                && item.Origin.Trigger == "Reset" && item.State == WorkState.Running));
            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], ["B.Tests.Test1"]));
            Assert.False(selected.IsCompleted);

            _ = releaseGraph.TrySetResult();
            await reset.WaitAsync(Timeout, _ct);
            try
            {
                await Task.WhenAll(strategy.PrimaryStarted.Task, strategy.SelectedStarted.Task).WaitAsync(Timeout, _ct);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"Primary started: {strategy.PrimaryStarted.Task.IsCompleted}; " +
                    $"selection started: {strategy.SelectedStarted.Task.IsCompleted}; " +
                    $"selection: {selected.Status} {selected.Exception}; builds: {build.Calls}; queue: " +
                    string.Join("; ", scheduler.Snapshot.Items.Select(item =>
                        $"{item.Id} {item.Kind} {item.Origin.Trigger} {item.State} {item.WaitingFor?.Text} {item.Reason}")));
            }
            Assert.Equal(2, build.Calls);
            Assert.Equal(2, state.Snapshot.ActiveRuns.Count);

            _ = strategy.ReleaseSelected.TrySetResult();
            Assert.Equal(TestRunStatus.Completed, (await selected.WaitAsync(Timeout, _ct)).Status);
            Assert.False(strategy.ReleasePrimary.Task.IsCompleted);
            _ = strategy.ReleasePrimary.TrySetResult();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, state.LastRun?.Status);
        }
        finally
        {
            _ = releaseGraph.TrySetResult();
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task VerificationDoesNotReuseResultsFromBeforeReset()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, gatedPrimaryCall: 2);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new CountingBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        var releaseGraph = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Completed, state.LastRun?.Status);

            impact.Initialization = releaseGraph.Task;
            var reset = orchestrator.ResetAsync();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.LoadGraph
                && item.Origin.Trigger == "Reset" && item.State == WorkState.Running));
            var verification = await orchestrator.VerifyAsync(TimeSpan.FromMilliseconds(100), _ct).WaitAsync(Timeout, _ct);
            Assert.Equal(VerificationVerdict.TimedOut, verification.Verdict);

            _ = releaseGraph.TrySetResult();
            await reset.WaitAsync(Timeout, _ct);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            _ = strategy.ReleasePrimary.TrySetResult();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
        }
        finally
        {
            _ = releaseGraph.TrySetResult();
            strategy.ReleaseAll();
        }
    }

    [Fact]
    public async Task ResetFencesAnInProgressVerificationGraphRefresh()
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, gatedPrimaryCall: 2);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new CountingBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        var coverageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCoverage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.NotEmpty(state.TestSuites);
            impact.VerificationCoverage = () =>
            {
                _ = coverageStarted.TrySetResult();
                releaseCoverage.Task.GetAwaiter().GetResult();
                return null;
            };

            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            await coverageStarted.Task.WaitAsync(Timeout, _ct);
            var reset = orchestrator.ResetAsync();
            Assert.False(reset.IsCompleted);
            Assert.NotEmpty(state.TestSuites);

            _ = releaseCoverage.TrySetResult();
            await reset.WaitAsync(Timeout, _ct);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            Assert.False(verification.IsCompleted);
            _ = strategy.ReleasePrimary.TrySetResult();
            Assert.Equal(VerificationVerdict.Passed, (await verification.WaitAsync(Timeout, _ct)).Verdict);
        }
        finally
        {
            _ = releaseCoverage.TrySetResult();
            strategy.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetClearsOldRunsBeforeCancelledExecutionsReleaseTheirOutputs(bool shareExecutions)
    {
        var (solution, projectA, projectB, impact) = CreateSolution();
        if (!shareExecutions)
        {
            impact.ProjectClosureScope = _ => (null, "Project inputs are unavailable.");
        }
        var state = new PistonState();
        var strategy = new GatedStrategy(projectA, projectB, reportAfterCancellation: true);
        var build = new CountingBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            var startupId = state.CurrentRun!.RunId;
            var startup = orchestrator.AwaitRunAsync(startupId, _ct);
            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], ["B.Tests.Test1"]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            var selectedId = state.CurrentRun!.RunId;

            var reset = orchestrator.ResetAsync();
            await Task.WhenAll(strategy.PrimaryCancelled.Task, strategy.SelectedCancelled.Task).WaitAsync(Timeout, _ct);
            await reset.WaitAsync(Timeout, _ct);
            await WaitForAsync(() => state.CurrentRun?.Trigger == TestRunTrigger.Forced);
            Assert.False(strategy.PrimaryExited.Task.IsCompleted);
            Assert.DoesNotContain(state.Snapshot.ActiveRuns, run => run.RunId == startupId || run.RunId == selectedId);
            Assert.Empty(state.TestSuites);
            Assert.Equal(1, build.Calls);

            _ = strategy.AllowPrimaryCancellation.TrySetResult();
            await strategy.PrimaryExited.Task.WaitAsync(Timeout, _ct);
            Assert.Equal(TestRunStatus.Cancelled, (await startup.WaitAsync(Timeout, _ct))!.Status);
            Assert.DoesNotContain(state.RecentRuns, run => run.RunId == startupId || run.RunId == selectedId);
            Assert.Empty(state.TestSuites);
            Assert.Equal(1, build.Calls);

            _ = strategy.AllowSelectedCancellation.TrySetResult();
            Assert.Equal(TestRunStatus.Cancelled, (await selected.WaitAsync(Timeout, _ct)).Status);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            Assert.Equal(2, build.Calls);
            Assert.Equal(TestRunStatus.Completed, state.LastRun?.Status);
            Assert.DoesNotContain(state.RecentRuns, run => run.RunId == startupId || run.RunId == selectedId);
        }
        finally
        {
            strategy.ReleaseAll();
        }
    }

    private (string Solution, string ProjectA, string ProjectB, ProvenanceImpactAnalyzer Impact) CreateSolution()
    {
        var solution = Path.Combine(_root, "App.slnx");
        var projectA = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName, "A.Tests.csproj");
        var projectB = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "B.Tests")).FullName, "B.Tests.csproj");
        File.WriteAllText(solution, "<Solution />");
        File.WriteAllText(projectA, "<Project />");
        File.WriteAllText(projectB, "<Project />");
        var projects = new[] { projectA, projectB };
        var impact = new ProvenanceImpactAnalyzer(projects)
        {
            SourceScope = SourceInputScope.ForProjects(solution, projects, []),
            ProjectClosureScope = project => (SourceInputScope.ForProjectClosure(solution, [project], []), null),
        };
        return (solution, projectA, projectB, impact);
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(Timeout);
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class DelayedFileChangeSink(string path, CancellationToken ct) : IActivityEventSink
    {
        public TaskCompletionSource Recorded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Emit(EngineActivityEvent activity)
        {
            if (activity is FileChangesDetectedActivityEvent change && change.ChangedFiles.Contains(path))
            {
                _ = Recorded.TrySetResult();
                Release.Task.WaitAsync(Timeout, ct).GetAwaiter().GetResult();
            }
        }
    }

    private sealed class CountingBuildService : IBuildService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, ct);

        public Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projects, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _calls);
            return Task.FromResult(new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.Zero));
        }
    }

    private sealed class PausedRetryStrategy(string failingProject) : ITestExecutionStrategy
    {
        private int _retries;
        public TaskCompletionSource RetryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RetryCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RetryRestarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRetry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            if (request.ProjectPath == failingProject && request.Filter is not null)
            {
                _ = (Interlocked.Increment(ref _retries) == 1 ? RetryStarted : RetryRestarted).TrySetResult();
                try
                {
                    await ReleaseRetry.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _ = RetryCancelled.TrySetResult();
                    throw;
                }
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var status = request.ProjectPath == failingProject && request.Filter is null
                ? TestStatus.Failed : TestStatus.Passed;
            var test = new TestResult($"{name}.Test1", "Test1", status, TimeSpan.Zero, null, null, null, null);
            return new ProjectTestResult(request.ProjectPath,
                [new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero)], null, [], Crashed: false);
        }
    }

    private sealed class FollowUpBuildService(int followUpCall = 3) : IBuildService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource FollowUpStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFollowUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, ct);

        public async Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projects, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == followUpCall)
            {
                _ = FollowUpStarted.TrySetResult();
                await ReleaseFollowUp.Task.WaitAsync(ct);
            }

            return new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.Zero);
        }
    }

    private sealed class StartupChangeStrategy(string blockedProject, string trailingProject) : ITestExecutionStrategy
    {
        public TaskCompletionSource BlockedStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BlockedCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TrailingStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseTrailing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            if (request.ProjectPath == blockedProject)
            {
                _ = BlockedStarted.TrySetResult();
                try
                {
                    await ReleaseBlocked.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _ = BlockedCancelled.TrySetResult();
                    throw;
                }
            }
            else if (request.ProjectPath == trailingProject)
            {
                _ = TrailingStarted.TrySetResult();
                await ReleaseTrailing.Task.WaitAsync(ct);
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var test = new TestResult($"{name}.Test", $"{name}.Test", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
            return new ProjectTestResult(request.ProjectPath,
                [new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero)], null, [], false);
        }
    }

    private sealed class FollowUpStrategy(string blockedProject, string trailingProject) : ITestExecutionStrategy
    {
        private int _blockedCalls;
        private int _trailingCalls;
        public TaskCompletionSource BlockedStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BlockedCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TrailingStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            if (request.ProjectPath == blockedProject && Interlocked.Increment(ref _blockedCalls) == 2)
            {
                _ = BlockedStarted.TrySetResult();
                try
                {
                    await ReleaseBlocked.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _ = BlockedCancelled.TrySetResult();
                    throw;
                }
            }
            if (request.ProjectPath == trailingProject && Interlocked.Increment(ref _trailingCalls) == 2)
            {
                _ = TrailingStarted.TrySetResult();
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var result = new TestResult($"{name}.Test", $"{name}.Test", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
            return new ProjectTestResult(request.ProjectPath,
                [new TestSuite(name, [result], DateTimeOffset.UtcNow, TimeSpan.Zero)], null, [], false);
        }
    }

    private sealed class GatedStrategy(
        string projectA, string projectB, bool wholeProjectSelection = false, bool reportAfterCancellation = false,
        int gatedPrimaryCall = 1, bool gateFilteredPrimary = false, int gatedProjectBCall = 1,
        string? gatedPrimaryProject = null, TestStatus primaryOutcome = TestStatus.Passed,
        TestStatus selectedOutcome = TestStatus.Failed)
        : ITestExecutionStrategy
    {
        private int _primaryCalls;
        private int _projectBCalls;
        public int ProjectBCalls => Volatile.Read(ref _projectBCalls);
        public TaskCompletionSource PrimaryStarted { get; } = NewSignal();
        public TaskCompletionSource SelectedStarted { get; } = NewSignal();
        public TaskCompletionSource PrimaryCancelled { get; } = NewSignal();
        public TaskCompletionSource SelectedCancelled { get; } = NewSignal();
        public TaskCompletionSource PrimaryExited { get; } = NewSignal();
        public TaskCompletionSource ReleasePrimary { get; } = NewSignal();
        public TaskCompletionSource ReleaseSelected { get; } = NewSignal();
        public TaskCompletionSource AllowPrimaryCancellation { get; } = NewSignal();
        public TaskCompletionSource AllowSelectedCancellation { get; } = NewSignal();

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            var selected = request.ProjectPath == projectB
                && (request.Filter is not null || wholeProjectSelection && Interlocked.Increment(ref _projectBCalls) == gatedProjectBCall);
            var primary = request.ProjectPath == (gatedPrimaryProject ?? projectA) && (request.Filter is null || gateFilteredPrimary)
                && Interlocked.Increment(ref _primaryCalls) == gatedPrimaryCall;
            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var running = Result($"{name}.Test1", TestStatus.Running);
            if (primary || selected)
            {
                onProgress?.Invoke([new TestSuite(name, [running], DateTimeOffset.UtcNow, TimeSpan.Zero)]);
                _ = (primary ? PrimaryStarted : SelectedStarted).TrySetResult();
                try
                {
                    await (primary ? ReleasePrimary.Task : ReleaseSelected.Task).WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _ = (primary ? PrimaryCancelled : SelectedCancelled).TrySetResult();
                    await (primary ? AllowPrimaryCancellation.Task : AllowSelectedCancellation.Task);
                    if (reportAfterCancellation)
                    {
                        onProgress?.Invoke([new TestSuite(name, [Result($"{name}.Late", TestStatus.Failed)],
                            DateTimeOffset.UtcNow, TimeSpan.Zero)]);
                    }
                    if (primary)
                    {
                        _ = PrimaryExited.TrySetResult();
                    }
                    throw;
                }
            }

            var tests = new List<TestResult>
            {
                Result($"{name}.Test1", selected ? selectedOutcome : primaryOutcome),
            };
            if (request.ProjectPath == projectB && !selected)
            {
                tests.Add(Result("B.Tests.Other", TestStatus.Passed));
            }
            return new ProjectTestResult(request.ProjectPath,
                [new TestSuite(name, tests, DateTimeOffset.UtcNow, TimeSpan.Zero)], null, [], false);
        }

        public void ReleaseAll()
        {
            _ = ReleasePrimary.TrySetResult();
            _ = ReleaseSelected.TrySetResult();
            _ = AllowPrimaryCancellation.TrySetResult();
            _ = AllowSelectedCancellation.TrySetResult();
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static TestResult Result(string name, TestStatus status) =>
            new(name, name, status, TimeSpan.Zero, null, null, null, null);
    }
}
