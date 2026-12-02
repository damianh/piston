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
            var item = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Build);
            Assert.Equal(WorkState.Running, item.State);
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.Equal(origin.Trigger, item.Origin.Trigger);
            Assert.Equal(origin.RunId, item.Origin.RunId);
            Assert.Equal(origin.ChangedFiles, item.Origin.ChangedFiles);
            Assert.Equal(@"C:\repo\A.csproj", item.Project);
        }
        finally
        {
            _ = inner.Release.TrySetResult();
        }

        Assert.Equal(BuildStatus.Succeeded, (await build.WaitAsync(_ct)).Status);
        Assert.Equal([@"C:\repo\A.csproj"], inner.Projects);
        Assert.Equal(["A"], built);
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
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build.WaitAsync(_ct));
            Assert.False(inner.Started.Task.IsCompleted);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(WorkState.Done, (await occupied.Completion.WaitAsync(_ct)).State);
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
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build.WaitAsync(_ct));
        await scheduler.SettledAsync().WaitAsync(_ct);

        Assert.Equal(0, scheduler.Snapshot.Workers.Busy);
        Assert.Equal(WorkState.Cancelled, Assert.Single(scheduler.Snapshot.Items).State);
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

        Assert.Equal(failure, result);
        var item = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Build);
        Assert.Equal(WorkState.Failed, item.State);
        Assert.Equal("Build failed with 2 error(s).", item.Reason);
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
        var item = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Build);

        Assert.True(await scheduler.TryCancelAsync(item.Id, "Cancelled by user.", WorkCancellationOrigin.User));
        var ex = await Assert.ThrowsAsync<ScheduledBuildCancelledException>(() => build.WaitAsync(_ct));
        await scheduler.SettledAsync().WaitAsync(_ct);

        Assert.Equal("Cancelled by user.", ex.Message);
        Assert.Equal(WorkState.Cancelled, Assert.Single(scheduler.Snapshot.Items).State);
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
            Assert.False(inner.Started.Task.IsCompleted);
            Assert.False(strategy.SecondStarted.Task.IsCompleted);
            Assert.Equal(WorkState.WaitingForResource,
                Assert.Single(scheduler.Snapshot.Items, item => item.Project == "B").State);

            _ = strategy.ReleaseFirst.TrySetResult();
            await first.WaitAsync(_ct);
            await inner.Started.Task.WaitAsync(_ct);
            Assert.False(strategy.SecondStarted.Task.IsCompleted);
        }
        finally
        {
            _ = strategy.ReleaseFirst.TrySetResult();
            _ = inner.Release.TrySetResult();
        }

        Assert.Equal(BuildStatus.Succeeded, (await build.WaitAsync(_ct)).Status);
        await second.WaitAsync(_ct);
        Assert.True(strategy.SecondStarted.Task.IsCompleted);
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
            Assert.False(strategy.SecondStarted.Task.IsCompleted);
            var waiting = Assert.Single(scheduler.Snapshot.Items, item => item.Project == "B");
            Assert.Equal(WorkState.WaitingForResource, waiting.State);
            Assert.Contains("instrumented-outputs", waiting.WaitingFor!.Text);
        }
        finally
        {
            _ = strategy.ReleaseFirst.TrySetResult();
        }
        _ = await mapping.WaitAsync(_ct);
        await reader.WaitAsync(_ct);
        Assert.True(strategy.SecondStarted.Task.IsCompleted);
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
