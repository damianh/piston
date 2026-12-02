// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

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

            (startup.IsCompleted).ShouldBeFalse();
            (state.CurrentRun!.RunId).ShouldNotBe(startupId);
            (state.FindRun(startupId)!.RunId).ShouldBe(startupId);
            (state.Snapshot.ActiveRuns.Count).ShouldBe(2);
            (state.ProjectStatuses[projectA]).ShouldBe(ProjectRunStatus.Running);
            (state.ProjectStatuses[projectB]).ShouldBe(ProjectRunStatus.Running);
            (state.TotalExpectedTests).ShouldBe(2);
            (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.TestProject
                && item.Project == projectB && item.Lane == WorkLane.Interactive && item.State == WorkState.Running).ShouldBeTrue();

            _ = strategy.ReleaseSelected.TrySetResult();
            var selectedRun = await selected.WaitAsync(Timeout, _ct);
            (selectedRun.Status).ShouldBe(TestRunStatus.Completed);
            (selectedRun.Build!.Status).ShouldBe(BuildStatus.Skipped);
            (state.CurrentRun!.RunId).ShouldBe(startupId);
            (startup.IsCompleted).ShouldBeFalse();

            _ = strategy.ReleasePrimary.TrySetResult();
            var bulk = await startup.WaitAsync(Timeout, _ct);
            (bulk!.Status).ShouldBe(TestRunStatus.Completed);
            (build.Calls).ShouldBe(1);
            var results = state.TestSuites.Where(suite => suite.Key == TestProjectNames.ProjectId(_root, projectB))
                .SelectMany(suite => suite.Tests).ToArray();
            ((results).Where(test => test.FullyQualifiedName == "B.Tests.Test1").ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);
            if (wholeProject)
            {
                (results).Any(test => test.FullyQualifiedName == "B.Tests.Other").ShouldBeFalse();
            }
            else
            {
                ((results).Where(test => test.FullyQualifiedName == "B.Tests.Other").ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Passed);
            }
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
            (startup.IsCompleted).ShouldBeFalse();
            _ = strategy.ReleaseSelected.TrySetResult();
            var selected = await affected.WaitAsync(Timeout, _ct);
            (selected.Reused).ShouldBeFalse();
            (selected.Run!.Status).ShouldBe(TestRunStatus.Completed);
            (selected.Run.Build!.Status).ShouldBe(BuildStatus.Skipped);

            _ = strategy.ReleasePrimary.TrySetResult();
            ((await startup.WaitAsync(Timeout, _ct))!.Status).ShouldBe(TestRunStatus.Completed);
            (build.Calls).ShouldBe(1);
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
            var demand = (scheduler.Snapshot.Items).Where(item =>
                item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running).ShouldHaveSingleItem();
            (demand.Origin.ChangedFiles).ShouldBe([projectB]);
            _ = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Running).ShouldHaveSingleItem();

            if (cancellation == 1)
            {
                (await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
                var cancelled = await affected.WaitAsync(Timeout, _ct);
                (cancelled.Reused).ShouldBeFalse();
                (cancelled.Run!.Status).ShouldBe(TestRunStatus.Cancelled);
            }
            else if (cancellation == 2)
            {
                await caller.CancelAsync();
                _ = await (() => affected.WaitAsync(Timeout, _ct)).ShouldThrowAsync<OperationCanceledException>();
            }

            (selected.IsCompleted).ShouldBeFalse();
            (strategy.SelectedCancelled.Task.IsCompleted).ShouldBeFalse();
            _ = strategy.ReleaseSelected.TrySetResult();
            var selectedRun = await selected.WaitAsync(Timeout, _ct);
            (selectedRun.Status).ShouldBe(TestRunStatus.Completed);
            if (cancellation == 0)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                (reused.Reused).ShouldBeTrue();
                (reused.Run!.RunId).ShouldBe(selectedRun.RunId);
            }
            (build.Calls).ShouldBe(1);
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
            var original = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Reset" && item.State == WorkState.Running).ShouldHaveSingleItem();
            (original.Lane).ShouldBe(WorkLane.Bulk);
            (original.Worker).ShouldBe(0);

            var full = orchestrator.RequestRunAsync();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == original.Id && item.Events.Any(e => e.Text == "Attached equivalent full-run request.")));
            if (cancel)
            {
                (await scheduler.TryCancelAsync(original.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
                await strategy.PrimaryCancelled.Task.WaitAsync(Timeout, _ct);
                _ = strategy.AllowPrimaryCancellation.TrySetResult();
                ((await full.WaitAsync(Timeout, _ct))!.Status).ShouldBe(TestRunStatus.Cancelled);
            }
            else
            {
                _ = strategy.ReleasePrimary.TrySetResult();
                var result = await full.WaitAsync(Timeout, _ct);
                (result!.Status).ShouldBe(TestRunStatus.Completed);
                (result.RunId).ShouldBe(runId);
            }
            (build.Calls).ShouldBe(2);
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
            var original = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Running).ShouldHaveSingleItem();
            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Verify" && item.State == WorkState.Running));
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == original.Id && item.Events.Any(e => e.Text == "Attached equivalent project request.")));
            _ = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.TestProject && item.Project == projectB
                    && item.State == WorkState.Running && item.Id == original.Id).ShouldHaveSingleItem();
            (strategy.ProjectBCalls).ShouldBe(2);
            (verification.IsCompleted).ShouldBeFalse();

            if (cancelVerification)
            {
                var plan = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Verify" && item.State == WorkState.Running).ShouldHaveSingleItem();
                (await scheduler.TryCancelAsync(plan.Id, "Cancelled by user.", WorkCancellationOrigin.User)).ShouldBeTrue();
                var cancelled = await verification.WaitAsync(Timeout, _ct);
                (cancelled.Verdict).ShouldBe(VerificationVerdict.Cancelled);
                (selected.IsCompleted).ShouldBeFalse();
            }

            _ = strategy.ReleaseSelected.TrySetResult();
            ((await selected.WaitAsync(Timeout, _ct)).Status).ShouldBe(TestRunStatus.Completed);
            var verified = await verification.WaitAsync(Timeout, _ct);
            if (!cancelVerification)
            {
                (verified.Verdict).ShouldBe(VerificationVerdict.TestsFailed);
                (verified.Source).ShouldBe(VerificationSource.Composed);
                ((verified.ComposedProjects).Where(project => project.ProjectPath == projectA).ShouldHaveSingleItem().Run.RunId).ShouldBe(startupId);
            }
            (strategy.ProjectBCalls).ShouldBe(2);
            (build.Calls).ShouldBe(1);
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
            (strategy.ProjectBCalls).ShouldBe(1);

            var selected = orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, projectB)], ["B.Tests.Test1"]));
            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            var original = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Running).ShouldHaveSingleItem();
            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Kind == WorkKind.TestProject && item.Project == projectB && item.Id != original.Id
                    && item.State == WorkState.WaitingForResource));
            (scheduler.Snapshot.Items.Single(item => item.Id == original.Id).Events).Any(e => e.Text == "Attached equivalent project request.").ShouldBeFalse();

            _ = strategy.ReleaseSelected.TrySetResult();
            _ = await selected.WaitAsync(Timeout, _ct);
            var verified = await verification.WaitAsync(Timeout, _ct);
            (verified.Verdict).ShouldBe(VerificationVerdict.Passed);
            (verified.Source).ShouldBe(VerificationSource.Composed);
            var evidence = (verified.ComposedProjects).Where(project => project.ProjectPath == projectB).ShouldHaveSingleItem();
            (evidence.Suites.SelectMany(suite => suite.Tests)).Any(test => test.FullyQualifiedName == "B.Tests.Other").ShouldBeTrue();
            (strategy.ProjectBCalls).ShouldBe(2);
            (build.Calls).ShouldBe(1);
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
            var original = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.TestProject && item.Project == projectB).ShouldHaveSingleItem();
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
            var promoted = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.TestProject && item.Project == projectB).ShouldHaveSingleItem();
            (promoted.Id).ShouldBe(original.Id);
            (promoted.Lane).ShouldBe(WorkLane.Interactive);
            (strategy.ProjectBCalls).ShouldBe(1);
            _ = (state.Snapshot.ActiveRuns).ShouldHaveSingleItem();

            if (cancellation != 0)
            {
                var demand = (scheduler.Snapshot.Items).Where(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running).ShouldHaveSingleItem();
                (demand.Origin.ChangedFiles).ShouldBe([projectB]);
                if (cancellation == 1)
                {
                    (await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
                    var cancelled = await affected.WaitAsync(Timeout, _ct);
                    (cancelled.Reused).ShouldBeFalse();
                    (cancelled.Run!.Status).ShouldBe(TestRunStatus.Cancelled);
                }
                else
                {
                    await caller.CancelAsync();
                    _ = await (() => affected.WaitAsync(Timeout, _ct)).ShouldThrowAsync<OperationCanceledException>();
                }
                await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                    item.Id == original.Id && item.Lane == WorkLane.Bulk));
                ((scheduler.Snapshot.Items).Where(item => item.Id == original.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Bulk);
                (strategy.SelectedCancelled.Task.IsCompleted).ShouldBeFalse();
            }

            _ = strategy.ReleaseSelected.TrySetResult();
            _ = strategy.ReleasePrimary.TrySetResult();
            if (cancellation == 0)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                (reused.Reused).ShouldBeTrue();
                (reused.Run!.RunId).ShouldBe(startupId);
                (reused.Run.Status).ShouldBe(TestRunStatus.Completed);
            }
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            (build.Calls).ShouldBe(1);
            (strategy.ProjectBCalls).ShouldBe(1);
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
            var retry = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.TestProject && item.Attempt == 1 && item.State == WorkState.Running).ShouldHaveSingleItem();

            orchestrator.Pause();
            await strategy.RetryCancelled.Task.WaitAsync(Timeout, _ct);
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == retry.Id && item.State == WorkState.Held));
            (startup.IsCompleted).ShouldBeFalse();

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
            var restarted = (scheduler.Snapshot.Items).Where(item => item.Id == retry.Id).ShouldHaveSingleItem();
            (restarted.State).ShouldBe(WorkState.Running);
            (restarted.Lane).ShouldBe(explicitDemand ? WorkLane.Interactive : WorkLane.Bulk);
            _ = strategy.ReleaseRetry.TrySetResult();

            var completed = (await startup.WaitAsync(Timeout, _ct))!;
            (completed.Status).ShouldBe(TestRunStatus.Completed);
            ((completed.Tests).Where(test => test.FullyQualifiedName == "B.Tests.Test1").ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Passed);
            if (affected is not null)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                (reused.Reused).ShouldBeTrue();
                (reused.Run!.RunId).ShouldBe(startupId);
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
            var original = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Ready).ShouldHaveSingleItem();

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var affected = orchestrator.RunAffectedAsync([changedFile], caller.Token);
            if (filtered)
            {
                await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests"
                    && item.State == WorkState.WaitingForResource));
                (affected.IsCompleted).ShouldBeFalse();
                ((scheduler.Snapshot.Items).Where(item => item.Id == original.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Bulk);
                strategy.ReleaseAll();
                ((await forced.WaitAsync(Timeout, _ct))!.Status).ShouldBe(TestRunStatus.Completed);
                var separate = await affected.WaitAsync(Timeout, _ct);
                (separate.Reused).ShouldBeFalse();
                (separate.Run!.RunId).ShouldNotBe(forcedId);
                return;
            }

            await strategy.SelectedStarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var promoted = (scheduler.Snapshot.Items).Where(item => item.Id == original.Id).ShouldHaveSingleItem();
            (promoted.Lane).ShouldBe(WorkLane.Interactive);
            (strategy.ProjectBCalls).ShouldBe(2);
            _ = (state.Snapshot.ActiveRuns).ShouldHaveSingleItem();

            if (cancellation != 0)
            {
                var demand = (scheduler.Snapshot.Items).Where(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running).ShouldHaveSingleItem();
                var secondAffected = orchestrator.RunAffectedAsync([changedFile], _ct);
                await WaitForAsync(() => scheduler.Snapshot.Items.Count(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running) == 2);
                if (cancellation == 1)
                {
                    (await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
                    var cancelled = await affected.WaitAsync(Timeout, _ct);
                    (cancelled.Reused).ShouldBeFalse();
                    (cancelled.Run!.Status).ShouldBe(TestRunStatus.Cancelled);
                }
                else
                {
                    await caller.CancelAsync();
                    _ = await (() => affected.WaitAsync(Timeout, _ct)).ShouldThrowAsync<OperationCanceledException>();
                    await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                        item.Id == demand.Id && item.State == WorkState.Cancelled));
                }
                await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
                ((scheduler.Snapshot.Items).Where(item => item.Id == original.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Interactive);
                var secondDemand = (scheduler.Snapshot.Items).Where(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running).ShouldHaveSingleItem();
                (await scheduler.TryCancelAsync(secondDemand.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
                ((await secondAffected.WaitAsync(Timeout, _ct)).Run!.Status).ShouldBe(TestRunStatus.Cancelled);
                await WaitForAsync(() => scheduler.Snapshot.Items.Any(item => item.Id == original.Id && item.Lane == WorkLane.Bulk));
                ((scheduler.Snapshot.Items).Where(item => item.Id == original.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Bulk);
                (strategy.SelectedCancelled.Task.IsCompleted).ShouldBeFalse();
            }

            strategy.ReleaseAll();
            var full = await forced.WaitAsync(Timeout, _ct);
            (full!.Status).ShouldBe(TestRunStatus.Completed);
            if (cancellation == 0)
            {
                var reused = await affected.WaitAsync(Timeout, _ct);
                (reused.Reused).ShouldBeTrue();
                (reused.Run!.RunId).ShouldBe(forcedId);
            }
            (build.Calls).ShouldBe(2);
            (strategy.ProjectBCalls).ShouldBe(2);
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
            (affected.IsCompleted).ShouldBeFalse();

            strategy.ReleaseAll();
            var result = await affected.WaitAsync(Timeout, _ct);
            (result.Reused).ShouldBeFalse();
            (result.Run!.RunId).ShouldNotBe(startupId);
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
            var demand = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected tests" && item.State == WorkState.Running).ShouldHaveSingleItem();
            (await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
            ((await affected.WaitAsync(Timeout, _ct)).Run!.Status).ShouldBe(TestRunStatus.Cancelled);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.TestProject
                && item.Project == projectB && item.State == WorkState.Running && item.Lane == WorkLane.Bulk).ShouldBeTrue();
            (strategy.SelectedCancelled.Task.IsCompleted).ShouldBeFalse();

            strategy.ReleaseAll();
            ((await bulk.WaitAsync(Timeout, _ct))!.RunId).ShouldBe(startupId);
            (strategy.ProjectBCalls).ShouldBe(1);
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

            (strategy.BlockedCancelled.Task.IsCompleted).ShouldBeFalse();
            (strategy.TrailingStarted.Task.IsCompleted).ShouldBeFalse();
            (build.FollowUpStarted.Task.IsCompleted).ShouldBeFalse();
            (bulk.IsCompleted).ShouldBeFalse();

            _ = strategy.ReleaseBlocked.TrySetResult();
            await build.FollowUpStarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            (strategy.TrailingStarted.Task.IsCompleted).ShouldBeFalse();

            _ = build.ReleaseFollowUp.TrySetResult();
            var original = await bulk.WaitAsync(Timeout, _ct);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            var followUp = (state.RecentRuns).Where(run => run.Trigger == TestRunTrigger.FileChange).ShouldHaveSingleItem();
            (original!.Status).ShouldBe(TestRunStatus.Incomplete);
            ((original.Projects).Where(project => project.ProjectPath == projectA).ShouldHaveSingleItem().Status).ShouldBe(ProjectRunStatus.Superseded);
            (followUp.Status).ShouldBe(TestRunStatus.Completed);
            (followUp.Context!.TestProjects).ShouldBe([projectA]);
            (strategy.TrailingStarted.Task.IsCompleted).ShouldBeTrue();
            (build.Calls).ShouldBe(3);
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
            (strategy.BlockedCancelled.Task.IsCompleted).ShouldBeFalse();
            (strategy.TrailingStarted.Task.IsCompleted).ShouldBeFalse();
            (build.FollowUpStarted.Task.IsCompleted).ShouldBeFalse();

            _ = strategy.ReleaseBlocked.TrySetResult();
            await build.FollowUpStarted.Task.WaitAsync(Timeout, _ct);
            (strategy.TrailingStarted.Task.IsCompleted).ShouldBeFalse();
            _ = build.ReleaseFollowUp.TrySetResult();
            await strategy.TrailingStarted.Task.WaitAsync(Timeout, _ct);
            await WaitForAsync(() => state.RecentRuns.Any(run =>
                run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed));
            (startup.IsCompleted).ShouldBeFalse();
            var followUp = (state.RecentRuns).Where(run => run.Trigger == TestRunTrigger.FileChange).ShouldHaveSingleItem();
            (followUp.Context!.TestProjects).ShouldBe([projectA]);

            _ = strategy.ReleaseTrailing.TrySetResult();
            var original = await startup.WaitAsync(Timeout, _ct);
            (original!.Status).ShouldBe(TestRunStatus.Incomplete);
            ((original.Projects).Where(project => project.ProjectPath == projectA).ShouldHaveSingleItem().Status).ShouldBe(ProjectRunStatus.Superseded);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            orchestrator.Pause();
            orchestrator.Resume();
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            (build.Calls).ShouldBe(2);
            (state.RecentRuns.Count).ShouldBe(2);
            (scheduler.Snapshot.Items).Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Startup"
                && item.State is not (WorkState.Done or WorkState.Cancelled or WorkState.Superseded or WorkState.Failed)).ShouldBeFalse();
        }
        finally
        {
            _ = strategy.ReleaseBlocked.TrySetResult();
            _ = strategy.ReleaseTrailing.TrySetResult();
            _ = build.ReleaseFollowUp.TrySetResult();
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
            (startup.IsCompleted).ShouldBeFalse();
            (strategy.BlockedCancelled.Task.IsCompleted).ShouldBeFalse();
            (build.FollowUpStarted.Task.IsCompleted).ShouldBeFalse();

            _ = strategy.ReleaseBlocked.TrySetResult();
            await build.FollowUpStarted.Task.WaitAsync(Timeout, _ct);
            ((await startup.WaitAsync(Timeout, _ct))!.Status).ShouldBe(TestRunStatus.Incomplete);
            _ = build.ReleaseFollowUp.TrySetResult();
            _ = strategy.ReleaseTrailing.TrySetResult();
            await WaitForAsync(() => state.RecentRuns.Any(run =>
                run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed));
            var followUp = (state.RecentRuns).Where(run => run.Trigger == TestRunTrigger.FileChange).ShouldHaveSingleItem();
            (followUp.Context!.TestProjects).ShouldBe([projectA]);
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
            ((await selected.WaitAsync(Timeout, _ct)).Status).ShouldBe(TestRunStatus.Completed);

            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            _ = strategy.ReleasePrimary.TrySetResult();
            var result = await verification.WaitAsync(Timeout, _ct);
            (result.Verdict).ShouldBe(VerificationVerdict.TestsFailed);
            (result.Source).ShouldBe(VerificationSource.Composed);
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
            var demand = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Targeted" && item.State == WorkState.Running).ShouldHaveSingleItem();
            _ = strategy.AllowSelectedCancellation.TrySetResult();

            (await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
            ((await selected.WaitAsync(Timeout, _ct)).Status).ShouldBe(TestRunStatus.Cancelled);
            (strategy.PrimaryCancelled.Task.IsCompleted).ShouldBeFalse();
            (startup.IsCompleted).ShouldBeFalse();
            _ = strategy.ReleasePrimary.TrySetResult();
            ((await startup.WaitAsync(Timeout, _ct))!.Status).ShouldBe(TestRunStatus.Completed);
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
            (selected.IsCompleted).ShouldBeFalse();

            _ = releaseGraph.TrySetResult();
            await reset.WaitAsync(Timeout, _ct);
            try
            {
                await Task.WhenAll(strategy.PrimaryStarted.Task, strategy.SelectedStarted.Task).WaitAsync(Timeout, _ct);
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException($"Primary started: {strategy.PrimaryStarted.Task.IsCompleted}; " +
                    $"selection started: {strategy.SelectedStarted.Task.IsCompleted}; " +
                    $"selection: {selected.Status} {selected.Exception}; builds: {build.Calls}; queue: " +
                    string.Join("; ", scheduler.Snapshot.Items.Select(item =>
                        $"{item.Id} {item.Kind} {item.Origin.Trigger} {item.State} {item.WaitingFor?.Text} {item.Reason}")));
            }
            (build.Calls).ShouldBe(2);
            (state.Snapshot.ActiveRuns.Count).ShouldBe(2);

            _ = strategy.ReleaseSelected.TrySetResult();
            ((await selected.WaitAsync(Timeout, _ct)).Status).ShouldBe(TestRunStatus.Completed);
            (strategy.ReleasePrimary.Task.IsCompleted).ShouldBeFalse();
            _ = strategy.ReleasePrimary.TrySetResult();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            (state.LastRun?.Status).ShouldBe(TestRunStatus.Completed);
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
            (state.LastRun?.Status).ShouldBe(TestRunStatus.Completed);

            impact.Initialization = releaseGraph.Task;
            var reset = orchestrator.ResetAsync();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.LoadGraph
                && item.Origin.Trigger == "Reset" && item.State == WorkState.Running));
            var verification = await orchestrator.VerifyAsync(TimeSpan.FromMilliseconds(100), _ct).WaitAsync(Timeout, _ct);
            (verification.Verdict).ShouldBe(VerificationVerdict.TimedOut);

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
            (state.TestSuites).ShouldNotBeEmpty();
            impact.VerificationCoverage = () =>
            {
                _ = coverageStarted.TrySetResult();
                releaseCoverage.Task.GetAwaiter().GetResult();
                return null;
            };

            var verification = orchestrator.VerifyAsync(Timeout, _ct);
            await coverageStarted.Task.WaitAsync(Timeout, _ct);
            var reset = orchestrator.ResetAsync();
            (reset.IsCompleted).ShouldBeFalse();
            (state.TestSuites).ShouldNotBeEmpty();

            _ = releaseCoverage.TrySetResult();
            await reset.WaitAsync(Timeout, _ct);
            await strategy.PrimaryStarted.Task.WaitAsync(Timeout, _ct);
            (verification.IsCompleted).ShouldBeFalse();
            _ = strategy.ReleasePrimary.TrySetResult();
            ((await verification.WaitAsync(Timeout, _ct)).Verdict).ShouldBe(VerificationVerdict.Passed);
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
            (strategy.PrimaryExited.Task.IsCompleted).ShouldBeFalse();
            (state.Snapshot.ActiveRuns).Any(run => run.RunId == startupId || run.RunId == selectedId).ShouldBeFalse();
            (state.TestSuites).ShouldBeEmpty();
            (build.Calls).ShouldBe(1);

            _ = strategy.AllowPrimaryCancellation.TrySetResult();
            await strategy.PrimaryExited.Task.WaitAsync(Timeout, _ct);
            ((await startup.WaitAsync(Timeout, _ct))!.Status).ShouldBe(TestRunStatus.Cancelled);
            (state.RecentRuns).Any(run => run.RunId == startupId || run.RunId == selectedId).ShouldBeFalse();
            (state.TestSuites).ShouldBeEmpty();
            (build.Calls).ShouldBe(1);

            _ = strategy.AllowSelectedCancellation.TrySetResult();
            ((await selected.WaitAsync(Timeout, _ct)).Status).ShouldBe(TestRunStatus.Cancelled);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
            (build.Calls).ShouldBe(2);
            (state.LastRun?.Status).ShouldBe(TestRunStatus.Completed);
            (state.RecentRuns).Any(run => run.RunId == startupId || run.RunId == selectedId).ShouldBeFalse();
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
        int gatedPrimaryCall = 1, bool gateFilteredPrimary = false, int gatedProjectBCall = 1)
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
            var primary = request.ProjectPath == projectA && (request.Filter is null || gateFilteredPrimary)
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
                Result($"{name}.Test1", selected ? TestStatus.Failed : TestStatus.Passed),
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
