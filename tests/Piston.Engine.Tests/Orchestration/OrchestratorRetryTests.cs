// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.History;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

/// <summary>Opt-in retries of a run's failed tests, which gather flakiness evidence.</summary>
public sealed class OrchestratorRetryTests : IDisposable
{
    private static readonly string[] Projects = ["/src/A.Tests/A.Tests.csproj", "/src/B.Tests/B.Tests.csproj"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-retries-{Guid.NewGuid():N}");
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly PistonState _state = new();
    private readonly ProvenanceTestRunner _runner = new();
    private readonly PistonOrchestrator _orchestrator;

    public OrchestratorRetryTests()
    {
        _ = Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "App.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { }");
        _orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), _runner, new ProvenanceImpactAnalyzer(Projects), _state);
    }

    private string SolutionPath => Path.Combine(_root, "App.slnx");

    public void Dispose()
    {
        _orchestrator.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(_root + "-history", recursive: true); } catch { /* best effort */ }
    }

    private async Task<TestRunRecord> RunAsync()
    {
        _runner.Calls.Clear();
        return (await _orchestrator.RequestRunAsync())!;
    }

    private async Task StartAsync()
    {
        await _orchestrator.StartAsync(SolutionPath);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_state.LastRun is not { Trigger: TestRunTrigger.Startup })
        {
            Assert.True(DateTime.UtcNow < deadline, "The startup run did not finish.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static TestResult Test(TestRunRecord run, string name) =>
        Assert.Single(run.Suites.SelectMany(s => s.Tests), t => t.FullyQualifiedName == name);

    [Fact]
    public async Task Failed_tests_are_not_retried_by_default()
    {
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";

        var run = await RunAsync();

        _ = Assert.Single(_runner.Calls);
        Assert.Equal(0, run.RetryLimit);
        Assert.Empty(Test(run, "B.Tests.Test1").Attempts);
    }

    [Fact]
    public async Task A_test_that_passes_on_retry_counts_as_passed_and_keeps_its_failed_attempt()
    {
        _orchestrator.RetryFailedTests = 2;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.FailuresRemaining = 1;

        var run = await RunAsync();

        var test = Test(run, "B.Tests.Test1");
        Assert.Equal(TestStatus.Passed, test.Status);
        var attempt = Assert.Single(test.Attempts);
        Assert.Equal((TestStatus.Failed, "boom"), (attempt.Status, attempt.ErrorMessage));
        Assert.Equal(2, run.RetryLimit);
        Assert.Null(run.RetriesSkippedReason);
        Assert.Equal(2, _runner.Calls.Count);
        Assert.Equal("FullyQualifiedName=B.Tests.Test1", _runner.Calls[1].Filter);
        Assert.False(_runner.Calls[1].Coverage);
        Assert.Null(_state.RetryStatus);
        Assert.Contains(_state.TestSuites.SelectMany(s => s.Tests), t => t.FullyQualifiedName == "B.Tests.Test1" && t.Status == TestStatus.Passed);
    }

    [Fact]
    public async Task A_cancelled_retry_cancels_the_run()
    {
        _orchestrator.RetryFailedTests = 1;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.DuringRun = () =>
        {
            if (_runner.LastFilter is not null)
            {
                throw new OperationCanceledException("Retry cancelled.");
            }
        };

        var run = await RunAsync();

        Assert.Equal(TestRunStatus.Cancelled, run.Status);
        Assert.Contains("retrying", run.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_exception_in_a_retry_is_reported_without_cancelling_the_run()
    {
        _orchestrator.RetryFailedTests = 1;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.DuringRun = () =>
        {
            if (_runner.LastFilter is not null)
            {
                throw new InvalidOperationException("retry runner failed");
            }
        };

        var run = await RunAsync();

        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.Equal(TestStatus.Failed, Test(run, "B.Tests.Test1").Status);
        Assert.Contains("retry runner failed", run.RetriesSkippedReason, StringComparison.Ordinal);
        Assert.Null(_state.RetryStatus);
    }

    [Fact]
    public async Task A_retry_that_reports_no_framework_does_not_clear_a_framework_specific_failure()
    {
        _orchestrator.RetryFailedTests = 2;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.FailingTestFramework = "net10.0";
        _runner.FailuresRemaining = 1;

        var run = await RunAsync();

        var test = Test(run, "B.Tests.Test1");
        Assert.Equal((TestStatus.Failed, "B.Tests.Test1 [net10.0]"), (test.Status, test.ResultKey));
        Assert.Empty(test.Attempts);
        Assert.Equal(2, _runner.Calls.Count);
        Assert.Contains("unambiguously", run.RetriesSkippedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retry_that_reports_the_test_twice_does_not_clear_the_failure()
    {
        _orchestrator.RetryFailedTests = 1;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.FailuresRemaining = 1;
        _runner.DuringRun = () => _runner.DuplicateFirstTest = _runner.LastFilter is not null;

        var run = await RunAsync();

        var test = Test(run, "B.Tests.Test1");
        Assert.Equal(TestStatus.Failed, test.Status);
        Assert.Empty(test.Attempts);
        Assert.Contains("unambiguously", run.RetriesSkippedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retry_that_fails_a_test_not_being_retried_is_not_used()
    {
        _orchestrator.RetryFailedTests = 2;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.FailuresRemaining = 1;
        _runner.DuringRun = () => _runner.ExtraFailures = _runner.LastFilter is null ? 0 : 1;

        var run = await RunAsync();

        var test = Test(run, "B.Tests.Test1");
        Assert.Equal(TestStatus.Failed, test.Status);
        Assert.Empty(test.Attempts);
        Assert.Equal(2, _runner.Calls.Count);
        Assert.Contains("not being retried", run.RetriesSkippedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retry_that_crashes_is_not_used_and_says_why()
    {
        _orchestrator.RetryFailedTests = 2;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.FailuresRemaining = 1;
        _runner.DuringRun = () =>
        {
            if (_runner.LastFilter is not null)
            {
                _ = _runner.CrashedProjects.Add(Projects[1]);
            }
        };

        var run = await RunAsync();

        var test = Test(run, "B.Tests.Test1");
        Assert.Equal(TestStatus.Failed, test.Status);
        Assert.Empty(test.Attempts);
        Assert.Equal(2, _runner.Calls.Count);
        Assert.Contains("crashed", run.RetriesSkippedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_timed_out_project_is_reported_as_not_retried_while_other_failures_are_retried()
    {
        _orchestrator.RetryFailedTests = 1;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.FailuresRemaining = 1;
        _runner.TimedOutProjects[Projects[0]] = new TestTimeout("A.Tests.Slow", TimeSpan.FromSeconds(30));

        var run = await RunAsync();

        Assert.Equal(TestStatus.Passed, Test(run, "B.Tests.Test1").Status);
        Assert.Contains("timed out", run.RetriesSkippedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_test_that_keeps_failing_is_retried_up_to_the_limit()
    {
        _orchestrator.RetryFailedTests = 2;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";

        var run = await RunAsync();

        var test = Test(run, "B.Tests.Test1");
        Assert.Equal(TestStatus.Failed, test.Status);
        Assert.Equal([TestStatus.Failed, TestStatus.Failed], test.Attempts.Select(a => a.Status));
        Assert.Equal(3, _runner.Calls.Count);
        Assert.Empty(Test(run, "A.Tests.Test1").Attempts);
    }

    [Fact]
    public async Task A_run_with_too_many_failures_is_not_retried_and_says_why()
    {
        _orchestrator.RetryFailedTests = 1;
        await StartAsync();
        _runner.ExtraFailures = PistonOrchestrator.MaxRetriedFailures / 2 + 1;

        var run = await RunAsync();

        _ = Assert.Single(_runner.Calls);
        Assert.Contains("not retried", run.RetriesSkippedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Passing_on_retry_is_classified_flaky_with_evidence()
    {
        using var history = RunHistoryStore.Open(_root + "-history", SolutionPath);
        _orchestrator.RunHistory = history;
        _orchestrator.RetryFailedTests = 1;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";
        _runner.FailuresRemaining = 1;

        var run = await RunAsync();

        var classification = Assert.Single(run.FailureClassifications);
        Assert.Equal(FailureKind.Flaky, classification.Kind);
        var evidence = Assert.IsType<FlakinessEvidence>(classification.Flakiness);
        // The startup run passed on the same source too.
        Assert.NotNull(evidence.Source);
        Assert.Equal((2, 1, 1), (evidence.Passed, evidence.Failed, evidence.RetryOutcomes));
        Assert.Equal(1, history.GetRuns()[0].PassedOnRetry);
        _orchestrator.RunHistory = null;
    }

    [Theory]
    [InlineData("none")]
    [InlineData("cancel")]
    [InlineData("supersede")]
    public async Task RetryProjectsAreQueuedTogetherAndInterruptionPreservesOtherProjects(string interruption)
    {
        var state = new PistonState();
        var strategy = new GatedRetryStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, SolutionPath, _root, 0);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, new ProvenanceImpactAnalyzer(Projects),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace)
        { RetryFailedTests = 1 };
        await orchestrator.StartAsync(SolutionPath);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
        strategy.FailMainRuns = true;

        var run = orchestrator.RequestRunAsync();
        string? cancelled = null;
        try
        {
            await strategy.BothRetriesStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var retries = scheduler.Snapshot.Items.Where(item => item.Attempt == 1 && item.State == WorkState.Running).ToArray();
            Assert.Equal(2, retries.Length);
            if (interruption != "none")
            {
                cancelled = Assert.IsType<string>(retries[0].Project);
                if (interruption == "cancel")
                {
                    Assert.True(await scheduler.TryCancelAsync(
                        retries[0].Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct));
                }
                else
                {
                    scheduler.Supersede(retries[0].Id);
                    await scheduler.SettledAsync().WaitAsync(_ct);
                }
                Assert.False(run.IsCompleted);
            }
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var completed = (await run.WaitAsync(TimeSpan.FromSeconds(10), _ct))!;
        if (interruption != "none")
        {
            var status = interruption == "cancel" ? ProjectRunStatus.Cancelled : ProjectRunStatus.Superseded;
            Assert.Equal(TestRunStatus.Incomplete, completed.Status);
            Assert.Equal(status, Assert.Single(completed.Projects, project => project.ProjectPath == cancelled).Status);
            Assert.Equal(status, state.ProjectStatuses[cancelled!]);
            Assert.Contains(interruption == "cancel" ? "cancelled" : "superseded",
                completed.RetriesSkippedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(TestStatus.Failed, Test(completed, $"{Path.GetFileNameWithoutExtension(cancelled)}.Test1").Status);
            var other = Assert.Single(Projects, project => project != cancelled);
            var passed = Test(completed, $"{Path.GetFileNameWithoutExtension(other)}.Test1");
            Assert.Equal(TestStatus.Passed, passed.Status);
            _ = Assert.Single(passed.Attempts);
        }
        else
        {
            Assert.Equal(TestRunStatus.Completed, completed.Status);
            Assert.All(completed.Tests, test =>
            {
                Assert.Equal(TestStatus.Passed, test.Status);
                _ = Assert.Single(test.Attempts);
            });
        }
    }

    [Fact]
    public async Task CancellingRetryControlStopsItsProjectAttempts()
    {
        var state = new PistonState();
        var strategy = new GatedRetryStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, SolutionPath, _root, 0);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, new ProvenanceImpactAnalyzer(Projects),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace)
        { RetryFailedTests = 1 };
        await orchestrator.StartAsync(SolutionPath);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
        strategy.FailMainRuns = true;

        var run = orchestrator.RequestRunAsync();
        try
        {
            await strategy.BothRetriesStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var control = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Retry failed tests" && item.State == WorkState.Running);
            Assert.True(await scheduler.TryCancelAsync(control.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct));
            var completed = await run.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.Equal(TestRunStatus.Cancelled, completed!.Status);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var attempts = scheduler.Snapshot.Items.Where(item => item.Attempt == 1).ToArray();
            Assert.Equal(2, attempts.Length);
            Assert.All(attempts, item => Assert.Equal(WorkState.Cancelled, item.State));
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryCanAdvanceWithoutWaitingForAnotherProject(bool passes)
    {
        var state = new PistonState();
        var strategy = new IndependentRetryStrategy { FirstProjectPasses = passes };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, SolutionPath, _root, 0);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, new ProvenanceImpactAnalyzer(Projects),
            state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace)
        { RetryFailedTests = 2 };
        await orchestrator.StartAsync(SolutionPath);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
        strategy.FailMainRuns = true;
        var oneRemaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.StateChanged += () =>
        {
            if (state.RetryStatus == "Retrying 1 failed test(s), up to 2 attempt(s)")
            {
                _ = oneRemaining.TrySetResult();
            }
        };

        var run = orchestrator.RequestRunAsync();
        try
        {
            await strategy.SecondAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await oneRemaining.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.False(strategy.ReleaseOther.Task.IsCompleted);
        }
        finally
        {
            _ = strategy.ReleaseOther.TrySetResult();
        }

        var completed = (await run.WaitAsync(TimeSpan.FromSeconds(10), _ct))!;
        Assert.Equal(TestRunStatus.Completed, completed.Status);
        var first = Test(completed, "A.Tests.Test1");
        var second = Test(completed, "B.Tests.Test1");
        Assert.Equal(passes ? TestStatus.Passed : TestStatus.Failed, first.Status);
        Assert.Equal([TestStatus.Failed, TestStatus.Failed], first.Attempts.Select(a => a.Status));
        Assert.Equal(TestStatus.Passed, second.Status);
        _ = Assert.Single(second.Attempts);
    }

    private sealed class IndependentRetryStrategy : ITestExecutionStrategy
    {
        private int _firstAttempts;
        public bool FailMainRuns { get; set; }
        public bool FirstProjectPasses { get; set; }
        public TaskCompletionSource OtherStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseOther { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondAttemptStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var status = FailMainRuns ? TestStatus.Failed : TestStatus.Passed;
            if (request.Filter is not null)
            {
                if (name == "B.Tests")
                {
                    _ = OtherStarted.TrySetResult();
                    await ReleaseOther.Task.WaitAsync(ct);
                    status = TestStatus.Passed;
                }
                else if (Interlocked.Increment(ref _firstAttempts) == 1)
                {
                    await OtherStarted.Task.WaitAsync(ct);
                }
                else
                {
                    _ = SecondAttemptStarted.TrySetResult();
                    status = FirstProjectPasses ? TestStatus.Passed : TestStatus.Failed;
                }
            }

            var test = new TestResult($"{name}.Test1", "Test1", status, TimeSpan.Zero, null, null, null, null);
            return new ProjectTestResult(request.ProjectPath,
                [new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero)], null, [], Crashed: false);
        }
    }

    private sealed class GatedRetryStrategy : ITestExecutionStrategy
    {
        private int _started;
        public bool FailMainRuns { get; set; }
        public TaskCompletionSource BothRetriesStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            if (request.Filter is not null)
            {
                if (Interlocked.Increment(ref _started) == 2)
                {
                    _ = BothRetriesStarted.TrySetResult();
                }
                await Release.Task.WaitAsync(ct);
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var status = FailMainRuns && request.Filter is null ? TestStatus.Failed : TestStatus.Passed;
            var test = new TestResult($"{name}.Test1", "Test1", status, TimeSpan.Zero, null, null, null, null);
            var suite = new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero);
            return new ProjectTestResult(request.ProjectPath, [suite], null, [], Crashed: false);
        }
    }
}
