// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class ScheduledBuildServiceTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task BuildIsVisibleAndPreservesItsRequestAndProgress()
    {
        var inner = new GatedBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var service = new ScheduledBuildService(inner, scheduler, workspace);
        var built = new List<string>();
        var origin = new WorkOrigin("FileChange", [@"C:\repo\A.cs"], "run-1");

        var build = service.BuildAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"], built.Add,
            WorkLane.Interactive, origin, automatic: true, _ct);
        try
        {
            await inner.Started.Task.WaitAsync(_ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var item = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Build).ShouldHaveSingleItem();
            (item.State).ShouldBe(WorkState.Running);
            (item.Lane).ShouldBe(WorkLane.Interactive);
            (item.Origin.Trigger).ShouldBe(origin.Trigger);
            (item.Origin.RunId).ShouldBe(origin.RunId);
            (item.Origin.ChangedFiles).ShouldBe(origin.ChangedFiles);
            (item.Project).ShouldBe(@"C:\repo\A.csproj");
        }
        finally
        {
            _ = inner.Release.TrySetResult();
        }

        ((await build.WaitAsync(_ct)).Status).ShouldBe(BuildStatus.Succeeded);
        (inner.Projects).ShouldBe([@"C:\repo\A.csproj"]);
        (built).ShouldBe(["A"]);
    }

    [Fact]
    public async Task CancellingAWaitingBuildDoesNotStartIt()
    {
        var inner = new GatedBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var service = new ScheduledBuildService(inner, scheduler, workspace);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var occupied = scheduler.Submit(new WorkRequest(WorkKind.TestProject, WorkLane.Bulk, workspace,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })));
        await started.Task.WaitAsync(_ct);

        using var cts = new CancellationTokenSource();
        try
        {
            var build = service.BuildAsync(workspace.SolutionPath, cts.Token);
            await scheduler.SettledAsync().WaitAsync(_ct);
            cts.Cancel();
            _ = await (() => build.WaitAsync(_ct)).ShouldThrowAsync<OperationCanceledException>();
            (inner.Started.Task.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = release.TrySetResult();
        }

        ((await occupied.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
    }

    [Fact]
    public async Task CancellingARunningBuildStopsItAndReleasesTheWorker()
    {
        var inner = new GatedBuildService();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var service = new ScheduledBuildService(inner, scheduler, workspace);
        using var cts = new CancellationTokenSource();

        var build = service.BuildAsync(workspace.SolutionPath, cts.Token);
        await inner.Started.Task.WaitAsync(_ct);
        cts.Cancel();
        _ = await (() => build.WaitAsync(_ct)).ShouldThrowAsync<OperationCanceledException>();
        await scheduler.SettledAsync().WaitAsync(_ct);

        (scheduler.Snapshot.Workers.Busy).ShouldBe(0);
        ((scheduler.Snapshot.Items).ShouldHaveSingleItem().State).ShouldBe(WorkState.Cancelled);
    }

    [Fact]
    public async Task FailedBuildResultMarksWorkItemFailedAndReturnsDiagnostics()
    {
        var failure = new BuildResult(BuildStatus.Failed, ["CS0001: boom"], ["CS0168: unused"], TimeSpan.FromMilliseconds(5))
        {
            OmittedErrors = 1,
        };
        var inner = new GatedBuildService { Result = failure };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var service = new ScheduledBuildService(inner, scheduler, workspace);
        _ = inner.Release.TrySetResult();

        var result = await service.BuildAsync(workspace.SolutionPath, _ct).WaitAsync(_ct);
        await scheduler.SettledAsync().WaitAsync(_ct);

        (result).ShouldBe(failure);
        var item = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Build).ShouldHaveSingleItem();
        (item.State).ShouldBe(WorkState.Failed);
        (item.Reason).ShouldBe("Build failed with 2 error(s).");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserCancellingRunningBuildThrowsScheduledBuildCancelledException(bool returnFailedOnCancel)
    {
        var inner = new GatedBuildService { ReturnFailedOnCancel = returnFailedOnCancel };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var service = new ScheduledBuildService(inner, scheduler, workspace);

        var build = service.BuildAsync(workspace.SolutionPath, _ct);
        await inner.Started.Task.WaitAsync(_ct);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var item = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Build).ShouldHaveSingleItem();

        (await scheduler.TryCancelAsync(item.Id, "Cancelled by user.", WorkCancellationOrigin.User)).ShouldBeTrue();
        var ex = await (() => build.WaitAsync(_ct)).ShouldThrowExactlyAsync<ScheduledBuildCancelledException>();
        await scheduler.SettledAsync().WaitAsync(_ct);

        (ex.Message).ShouldBe("Cancelled by user.");
        ((scheduler.Snapshot.Items).ShouldHaveSingleItem().State).ShouldBe(WorkState.Cancelled);
    }

    [Theory]
    [InlineData(WorkKind.TestProject)]
    [InlineData(WorkKind.Discover)]
    [InlineData(WorkKind.MapCoverage)]
    public async Task WaitingBuildReservesOutputsAgainstLaterReaders(WorkKind kind)
    {
        var inner = new GatedBuildService();
        var strategy = new GatedTestStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var buildService = new ScheduledBuildService(inner, scheduler, workspace);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, null);

        Task ReadOutputs(string project) => kind == WorkKind.Discover
            ? runner.DiscoverTestsAsync([project], null, (_, _) => { }, _ct)
            : runner.RunTestsAsync(workspace.SolutionPath, [project], null, kind == WorkKind.MapCoverage,
                new TestRunCallbacks { Kind = kind }, _ct);

        var first = ReadOutputs("A");
        await strategy.FirstStarted.Task.WaitAsync(_ct);
        var build = buildService.BuildAsync(workspace.SolutionPath, null, null,
            WorkLane.Interactive, WorkOrigin.None, automatic: false, _ct);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var second = ReadOutputs("B");
        try
        {
            await scheduler.SettledAsync().WaitAsync(_ct);
            (inner.Started.Task.IsCompleted).ShouldBeFalse();
            (strategy.SecondStarted.Task.IsCompleted).ShouldBeFalse();
            ((scheduler.Snapshot.Items).Where(item => item.Project == "B").ShouldHaveSingleItem().State).ShouldBe(WorkState.WaitingForResource);

            _ = strategy.ReleaseFirst.TrySetResult();
            await first.WaitAsync(_ct);
            await inner.Started.Task.WaitAsync(_ct);
            (strategy.SecondStarted.Task.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = strategy.ReleaseFirst.TrySetResult();
            _ = inner.Release.TrySetResult();
        }

        ((await build.WaitAsync(_ct)).Status).ShouldBe(BuildStatus.Succeeded);
        await second.WaitAsync(_ct);
        (strategy.SecondStarted.Task.IsCompleted).ShouldBeTrue();
    }

    [Theory]
    [InlineData(WorkKind.TestProject)]
    [InlineData(WorkKind.Discover)]
    public async Task InstrumentedOutputsAreNotReadBeforeCoverageMappingFinishes(WorkKind kind)
    {
        var strategy = new GatedTestStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, null);
        var mapping = runner.RunTestsAsync(workspace.SolutionPath, ["A"], null, true,
            new TestRunCallbacks { Kind = WorkKind.MapCoverage, OutputGroup = "output-a" }, _ct);
        await strategy.FirstStarted.Task.WaitAsync(_ct);
        var reader = kind == WorkKind.Discover
            ? runner.DiscoverTestsAsync(["B"], null, (_, _) => { }, _ct)
            : runner.RunTestsAsync(workspace.SolutionPath, ["B"], null, false,
                new TestRunCallbacks { Lane = WorkLane.Interactive }, _ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(_ct);
            (strategy.SecondStarted.Task.IsCompleted).ShouldBeFalse();
            var waiting = (scheduler.Snapshot.Items).Where(item => item.Project == "B").ShouldHaveSingleItem();
            (waiting.State).ShouldBe(WorkState.WaitingForResource);
            (waiting.WaitingFor!.Text).ShouldContain("instrumented-outputs");
        }
        finally
        {
            _ = strategy.ReleaseFirst.TrySetResult();
        }
        _ = await mapping.WaitAsync(_ct);
        await reader.WaitAsync(_ct);
        (strategy.SecondStarted.Task.IsCompleted).ShouldBeTrue();
    }

    private sealed class GatedTestStrategy : ITestExecutionStrategy
    {
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            await ReadAsync(request.ProjectPath, ct);
            return new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false);
        }

        public async Task<IReadOnlyList<TestResult>> DiscoverAsync(
            string projectPath, string? filter, Action<IReadOnlyList<TestResult>>? onPartial, CancellationToken ct)
        {
            await ReadAsync(projectPath, ct);
            return [];
        }

        private async Task ReadAsync(string project, CancellationToken ct)
        {
            if (project == "A")
            {
                _ = FirstStarted.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(ct);
            }
            else
            {
                _ = SecondStarted.TrySetResult();
            }
        }
    }

    private sealed class GatedBuildService : IBuildService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<string>? Projects { get; private set; }
        public BuildResult Result { get; init; } = new(BuildStatus.Succeeded, [], [], TimeSpan.Zero);
        public bool ReturnFailedOnCancel { get; init; }

        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, null, ct);

        public Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct) =>
            BuildAsync(solutionPath, projectPaths, null, ct);

        public async Task<BuildResult> BuildAsync(
            string solutionPath, IReadOnlyList<string>? projectPaths, Action<string>? onProjectBuilt, CancellationToken ct)
        {
            Projects = projectPaths;
            _ = Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ReturnFailedOnCancel)
            {
                return new BuildResult(BuildStatus.Failed, [], [], TimeSpan.Zero);
            }

            onProjectBuilt?.Invoke("A");
            return Result;
        }
    }
}
