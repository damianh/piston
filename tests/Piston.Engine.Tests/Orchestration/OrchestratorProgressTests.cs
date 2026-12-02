// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

/// <summary>
/// Verifies that PistonState.CompletedTestProjects and ProjectStatuses are updated correctly
/// during a parallel test run. Uses stubbed services.
/// </summary>
public sealed class OrchestratorProgressTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task PipelineAndFileChanges_EmitEngineOwnedActivity()
    {
        var projects = new[] { "a.csproj" };
        var watcher = new StubFileWatcherService();
        var sink = new RecordingActivitySink();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new StubTestRunnerService(projects, TimeSpan.Zero),
            new StubImpactAnalyzer(projects), new PistonState(), null, null, false, sink);

        await orchestrator.StartAsync("/fake/solution.slnx");
        await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);

        var build = (sink.Events.OfType<BuildCompletedActivityEvent>()).ShouldHaveSingleItem();
        (build.Succeeded).ShouldBeTrue();
        (build.Errors).ShouldBeEmpty();
        (build.SolutionPath).ShouldBe("/fake/solution.slnx");
        var tests = (sink.Events.OfType<TestRunCompletedActivityEvent>()).ShouldHaveSingleItem();
        (tests.Passed).ShouldBe(1);
        (tests.Failed).ShouldBe(0);
        (tests.Failures).ShouldBeEmpty();

        watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent("/fake/A.cs", WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow));

        var changed = (sink.Events.OfType<FileChangesDetectedActivityEvent>()).ShouldHaveSingleItem();
        (changed.ChangedFiles).ShouldBe(new[] { "/fake/A.cs" });
        (changed.SolutionPath).ShouldBe("/fake/solution.slnx");
    }

    [Fact]
    public async Task DelayedOlderFileChangeDoesNotRestartAfterNewerChangeCompletes()
    {
        var projects = new[] { "a.csproj" };
        var watcher = new StubFileWatcherService();
        var sink = new BlockingChangeSink(_ct);
        var state = new PistonState();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new StubTestRunnerService(projects, TimeSpan.Zero),
            new StubImpactAnalyzer(projects), state, null, null, false, sink);
        await orchestrator.StartAsync("/fake/solution.slnx");
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var older = Task.Run(() => watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent("/fake/A.cs", WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow)), _ct);
        try
        {
            await sink.Blocked.Task.WaitAsync(_ct);
            watcher.TriggerChange(new FileChangeBatch(
                [new FileChangeEvent("/fake/B.cs", WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
                DateTimeOffset.UtcNow));
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        }
        finally
        {
            sink.Release.Set();
        }

        await older.WaitAsync(_ct);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        (sink.Events.OfType<BuildCompletedActivityEvent>().Count()).ShouldBe(2);
        (state.LastChangedFiles).ShouldBe(["/fake/B.cs"]);
    }

    [Fact]
    public async Task DelayedPausedChangeAlreadyCoveredByFullRunIsNotQueuedAgain()
    {
        var projects = new[] { "a.csproj" };
        var watcher = new StubFileWatcherService();
        var sink = new BlockingChangeSink(_ct);
        var state = new PistonState();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new StubBuildService(), new StubTestRunnerService(projects, TimeSpan.Zero),
            new FullScopeImpactAnalyzer(projects), state, null, null, false, sink);
        await orchestrator.StartAsync("/fake/solution.slnx");
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        orchestrator.Pause();

        var older = Task.Run(() => watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent("/fake/A.cs", WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow)), _ct);
        try
        {
            await sink.Blocked.Task.WaitAsync(_ct);
            watcher.TriggerChange(new FileChangeBatch(
                [new FileChangeEvent("/fake/A.cs", WatcherChangeTypes.Deleted, DateTimeOffset.UtcNow)],
                DateTimeOffset.UtcNow));
            (state.PausedChangeCount).ShouldBe(1);
            var run = await orchestrator.RequestRunAsync().WaitAsync(_ct);
            (run!.Status).ShouldBe(TestRunStatus.Completed);
            (state.PausedChangeCount).ShouldBe(0);
        }
        finally
        {
            sink.Release.Set();
        }

        await older.WaitAsync(_ct);
        (state.PausedChangeCount).ShouldBe(0);
    }

    [Fact]
    public async Task TestRunCompletedActivity_CapsFailuresAndMessagesButKeepsTotal()
    {
        var projects = new[] { "a.csproj" };
        var sink = new RecordingActivitySink();
        var runner = new StubTestRunnerService(projects, TimeSpan.Zero)
        {
            FailureCount = RetentionLimits.MaxActivityFailures + 7,
        };
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new StubBuildService(), runner,
            new StubImpactAnalyzer(projects), new PistonState(), null, null, false, sink);

        await orchestrator.StartAsync("/fake/solution.slnx");
        await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);

        var activity = (sink.Events.OfType<TestRunCompletedActivityEvent>()).ShouldHaveSingleItem();
        (activity.Failed).ShouldBe(RetentionLimits.MaxActivityFailures + 7);
        (activity.Failures.Count).ShouldBe(RetentionLimits.MaxActivityFailures);
        foreach (var f in activity.Failures)
{
    {
            (f.Message!.Length).ShouldBeInRange(1, RetentionLimits.MaxActivityMessageLength);
            (f.Message).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
        }
};
    }

    [Fact]
    public async Task SupersededBuild_IsNotReportedAsBuildFailure()
    {
        var projects = new[] { "a.csproj" };
        var watcher = new StubFileWatcherService();
        var sink = new RecordingActivitySink();
        var build = new FirstBuildBlocksUntilCancelledBuildService();
        await using var orchestrator = new PistonOrchestrator(
            watcher, build, new StubTestRunnerService(projects, TimeSpan.Zero),
            new StubImpactAnalyzer(projects), new PistonState(), null, null, false, sink);

        await orchestrator.StartAsync("/fake/solution.slnx");
        await build.FirstBuildStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent("/fake/A.cs", WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow));
        await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);

        var completed = (sink.Events.OfType<BuildCompletedActivityEvent>()).ShouldHaveSingleItem();
        (completed.Succeeded).ShouldBeTrue();
    }

    [Fact]
    public async Task Build_ReportsProjectProgress()
    {
        var projects = new[] { "/w/Lib/Lib.csproj", "/w/App.Tests/App.Tests.csproj" };
        var state = new PistonState();
        var sink = new RecordingActivitySink();
        var progress = new ConcurrentQueue<(int Completed, int Total, string? Last)>();
        state.StateChanged += () =>
        {
            if (state.Phase == PistonPhase.Building)
            {
                progress.Enqueue((state.CompletedBuildProjects, state.TotalBuildProjects, state.LastBuiltProject));
            }
        };
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(),
            new ReportingBuildService(["Lib", "Lib", "Unexpected", "App.Tests"]),
            new StubTestRunnerService(projects, TimeSpan.Zero),
            new BuildProjectsImpactAnalyzer(projects), state, null, null, false, sink);

        await orchestrator.StartAsync("/fake/solution.slnx");
        await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);

        (progress.Distinct().ToArray()).ShouldBe(new (int, int, string?)[] { (0, 2, null), (1, 2, "Lib"), (1, 2, "Unexpected"), (2, 2, "App.Tests") });
    }

    private sealed class ReportingBuildService(IReadOnlyList<string> builtProjects) : IBuildService
    {
        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, ct);

        public Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct) =>
            BuildAsync(solutionPath, projectPaths, null, ct);

        public Task<BuildResult> BuildAsync(
            string solutionPath,
            IReadOnlyList<string>? projectPaths,
            Action<string>? onProjectBuilt,
            CancellationToken ct)
        {
            foreach (var project in builtProjects)
            {
                onProjectBuilt?.Invoke(project);
            }

            return Task.FromResult(new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.FromMilliseconds(1)));
        }
    }

    private sealed class BuildProjectsImpactAnalyzer(IReadOnlyList<string> projects) : IImpactAnalyzer
    {
        private readonly StubImpactAnalyzer _inner = new(projects);

        public Task InitializeAsync(string solutionPath, CancellationToken ct) => Task.CompletedTask;
        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) => _inner.Analyze(changes);
        public ImpactAnalysisResult AnalyzeFullRun() => _inner.AnalyzeFullRun();
        public void InvalidateGraph() { }
        public IReadOnlyList<string> GetAllTestProjectPaths() => projects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => null;
        public IReadOnlyList<string> GetBuildProjectPaths(IReadOnlyList<string>? buildTargets) => projects;
    }

    private sealed class FullScopeImpactAnalyzer(IReadOnlyList<string> projects) : IImpactAnalyzer
    {
        public Task InitializeAsync(string solutionPath, CancellationToken ct) => Task.CompletedTask;
        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) =>
            new(projects, projects, RequiresGraphRebuild: false, IsFullRun: false);
        public ImpactAnalysisResult AnalyzeFullRun() =>
            new(projects, projects, RequiresGraphRebuild: false, IsFullRun: true);
        public void InvalidateGraph() { }
        public IReadOnlyList<string> GetAllTestProjectPaths() => projects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => null;
    }

    private sealed class FirstBuildBlocksUntilCancelledBuildService : IBuildService
    {
        private int _calls;

        public TaskCompletionSource FirstBuildStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, ct);

        public async Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) > 1)
            {
                return new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.FromMilliseconds(1));
            }

            // Mirrors BuildService: a killed build reports Failed with no diagnostics.
            _ = FirstBuildStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
            return new BuildResult(BuildStatus.Failed, [], [], TimeSpan.FromMilliseconds(1));
        }
    }

    private sealed class RecordingActivitySink : IActivityEventSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<EngineActivityEvent> Events { get; } = new();
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Emit(EngineActivityEvent activity)
        {
            Events.Enqueue(activity);
            if (activity is TestRunCompletedActivityEvent)
            {
                _ = Completed.TrySetResult();
            }
        }
    }

    private sealed class BlockingChangeSink(CancellationToken ct) : IActivityEventSink
    {
        private int _blocked;
        public ConcurrentQueue<EngineActivityEvent> Events { get; } = new();
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public void Emit(EngineActivityEvent activity)
        {
            Events.Enqueue(activity);
            if (activity is FileChangesDetectedActivityEvent change && change.ChangedFiles.Contains("/fake/A.cs")
                && Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                _ = Blocked.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(60), ct))
                {
                    throw new TimeoutException("The blocked file-change event was not released.");
                }
            }
        }
    }

    [Fact]
    public async Task ProjectStatuses_AreInitializedAsPending_BeforeTestRun()
    {
        var state = new PistonState();
        var projects = new[] { "a.csproj", "b.csproj", "c.csproj" };

        var testRunnerStub = new StubTestRunnerService(projects, delay: TimeSpan.Zero);

        var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(),
            new StubBuildService(),
            testRunnerStub,
            new StubImpactAnalyzer(projects),
            state);

        // Capture state changes
        var statuses = new List<IReadOnlyDictionary<string, ProjectRunStatus>>();
        state.StateChanged += () =>
        {
            if (state.ProjectStatuses.Count > 0)
            {
                statuses.Add(new Dictionary<string, ProjectRunStatus>(state.ProjectStatuses));
            }
        };

        await orchestrator.StartAsync("/fake/solution.slnx");
        await testRunnerStub.WaitForCompletionAsync();

        // At some point ProjectStatuses should have been set with 3 projects
        (statuses).Any(s => s.Count == 3).ShouldBeTrue();
        orchestrator.Dispose();
    }

    [Fact]
    public async Task CompletedTestProjects_IncrementsAsProjectsComplete()
    {
        var projects = new[] { "a.csproj", "b.csproj", "c.csproj" };
        var state = new PistonState();
        var completedCounts = new ConcurrentQueue<int>();

        var testRunnerStub = new StubTestRunnerService(projects, delay: TimeSpan.FromMilliseconds(10));

        var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(),
            new StubBuildService(),
            testRunnerStub,
            new StubImpactAnalyzer(projects),
            state);

        state.StateChanged += () =>
        {
            if (state.Phase == PistonPhase.Testing)
            {
                completedCounts.Enqueue(state.CompletedTestProjects);
            }
        };

        await orchestrator.StartAsync("/fake/solution.slnx");
        await testRunnerStub.WaitForCompletionAsync();

        // CompletedTestProjects should have gone from 0 up
        (completedCounts).ShouldContain(0);
        orchestrator.Dispose();
    }

    [Fact]
    public async Task TotalTestProjects_IsSetCorrectly_WhenTestProjectsAreKnown()
    {
        var projects = new[] { "a.csproj", "b.csproj" };
        var state = new PistonState();
        var totalCounts = new List<int>();

        var testRunnerStub = new StubTestRunnerService(projects, delay: TimeSpan.Zero);

        var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(),
            new StubBuildService(),
            testRunnerStub,
            new StubImpactAnalyzer(projects),
            state);

        state.StateChanged += () =>
        {
            if (state.Phase == PistonPhase.Testing)
            {
                totalCounts.Add(state.TotalTestProjects);
            }
        };

        await orchestrator.StartAsync("/fake/solution.slnx");
        await testRunnerStub.WaitForCompletionAsync();

        (totalCounts).ShouldContain(2);
        orchestrator.Dispose();
    }
}
