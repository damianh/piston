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
            (DateTime.UtcNow < deadline).ShouldBeTrue("The startup run did not finish.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static TestResult Test(TestRunRecord run, string name) =>
        (run.Suites.SelectMany(s => s.Tests)).Where(t => t.FullyQualifiedName == name).ShouldHaveSingleItem();

    [Fact]
    public async Task Failed_tests_are_not_retried_by_default()
    {
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";

        var run = await RunAsync();

        _ = (_runner.Calls).ShouldHaveSingleItem();
        (run.RetryLimit).ShouldBe(0);
        (Test(run, "B.Tests.Test1").Attempts).ShouldBeEmpty();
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
        (test.Status).ShouldBe(TestStatus.Passed);
        var attempt = (test.Attempts).ShouldHaveSingleItem();
        ((attempt.Status, attempt.ErrorMessage)).ShouldBe((TestStatus.Failed, "boom"));
        (run.RetryLimit).ShouldBe(2);
        (run.RetriesSkippedReason).ShouldBeNull();
        (_runner.Calls.Count).ShouldBe(2);
        (_runner.Calls[1].Filter).ShouldBe("FullyQualifiedName=B.Tests.Test1");
        (_runner.Calls[1].Coverage).ShouldBeFalse();
        (_state.RetryStatus).ShouldBeNull();
        (_state.TestSuites.SelectMany(s => s.Tests)).Any(t => t.FullyQualifiedName == "B.Tests.Test1" && t.Status == TestStatus.Passed).ShouldBeTrue();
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

        (run.Status).ShouldBe(TestRunStatus.Cancelled);
        (run.StatusReason).Contains("retrying", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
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

        (run.Status).ShouldBe(TestRunStatus.Completed);
        (Test(run, "B.Tests.Test1").Status).ShouldBe(TestStatus.Failed);
        (run.RetriesSkippedReason).Contains("retry runner failed", StringComparison.Ordinal).ShouldBeTrue();
        (_state.RetryStatus).ShouldBeNull();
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
        ((test.Status, test.ResultKey)).ShouldBe((TestStatus.Failed, "B.Tests.Test1 [net10.0]"));
        (test.Attempts).ShouldBeEmpty();
        (_runner.Calls.Count).ShouldBe(2);
        (run.RetriesSkippedReason).Contains("unambiguously", StringComparison.Ordinal).ShouldBeTrue();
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
        (test.Status).ShouldBe(TestStatus.Failed);
        (test.Attempts).ShouldBeEmpty();
        (run.RetriesSkippedReason).Contains("unambiguously", StringComparison.Ordinal).ShouldBeTrue();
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
        (test.Status).ShouldBe(TestStatus.Failed);
        (test.Attempts).ShouldBeEmpty();
        (_runner.Calls.Count).ShouldBe(2);
        (run.RetriesSkippedReason).Contains("not being retried", StringComparison.Ordinal).ShouldBeTrue();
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
        (test.Status).ShouldBe(TestStatus.Failed);
        (test.Attempts).ShouldBeEmpty();
        (_runner.Calls.Count).ShouldBe(2);
        (run.RetriesSkippedReason).Contains("crashed", StringComparison.Ordinal).ShouldBeTrue();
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

        (Test(run, "B.Tests.Test1").Status).ShouldBe(TestStatus.Passed);
        (run.RetriesSkippedReason).Contains("timed out", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task A_test_that_keeps_failing_is_retried_up_to_the_limit()
    {
        _orchestrator.RetryFailedTests = 2;
        await StartAsync();
        _runner.FailingTest = "B.Tests.Test1";

        var run = await RunAsync();

        var test = Test(run, "B.Tests.Test1");
        (test.Status).ShouldBe(TestStatus.Failed);
        (test.Attempts.Select(a => a.Status)).ShouldBe([TestStatus.Failed, TestStatus.Failed]);
        (_runner.Calls.Count).ShouldBe(3);
        (Test(run, "A.Tests.Test1").Attempts).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_with_too_many_failures_is_not_retried_and_says_why()
    {
        _orchestrator.RetryFailedTests = 1;
        await StartAsync();
        _runner.ExtraFailures = PistonOrchestrator.MaxRetriedFailures / 2 + 1;

        var run = await RunAsync();

        _ = (_runner.Calls).ShouldHaveSingleItem();
        (run.RetriesSkippedReason).Contains("not retried", StringComparison.Ordinal).ShouldBeTrue();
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

        var classification = (run.FailureClassifications).ShouldHaveSingleItem();
        (classification.Kind).ShouldBe(FailureKind.Flaky);
        var evidence = (classification.Flakiness).ShouldBeOfType<FlakinessEvidence>();
        // The startup run passed on the same source too.
        (evidence.Source).ShouldNotBeNull();
        ((evidence.Passed, evidence.Failed, evidence.RetryOutcomes)).ShouldBe((2, 1, 1));
        (history.GetRuns()[0].PassedOnRetry).ShouldBe(1);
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
            (retries.Length).ShouldBe(2);
            if (interruption != "none")
            {
                cancelled = (retries[0].Project).ShouldBeOfType<string>();
                if (interruption == "cancel")
                {
                    (await scheduler.TryCancelAsync(
                        retries[0].Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
                }
                else
                {
                    scheduler.Supersede(retries[0].Id);
                    await scheduler.SettledAsync().WaitAsync(_ct);
                }
                (run.IsCompleted).ShouldBeFalse();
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
            (completed.Status).ShouldBe(TestRunStatus.Incomplete);
            ((completed.Projects).Where(project => project.ProjectPath == cancelled).ShouldHaveSingleItem().Status).ShouldBe(status);
            (state.ProjectStatuses[cancelled!]).ShouldBe(status);
            (completed.RetriesSkippedReason).Contains(interruption == "cancel" ? "cancelled" : "superseded", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
            (Test(completed, $"{Path.GetFileNameWithoutExtension(cancelled)}.Test1").Status).ShouldBe(TestStatus.Failed);
            var other = (Projects).Where(project => project != cancelled).ShouldHaveSingleItem();
            var passed = Test(completed, $"{Path.GetFileNameWithoutExtension(other)}.Test1");
            (passed.Status).ShouldBe(TestStatus.Passed);
            _ = (passed.Attempts).ShouldHaveSingleItem();
        }
        else
        {
            (completed.Status).ShouldBe(TestRunStatus.Completed);
            foreach (var test in completed.Tests)
{
    {
                (test.Status).ShouldBe(TestStatus.Passed);
                _ = (test.Attempts).ShouldHaveSingleItem();
            }
};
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
            var control = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Retry failed tests" && item.State == WorkState.Running).ShouldHaveSingleItem();
            (await scheduler.TryCancelAsync(control.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
            var completed = await run.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (completed!.Status).ShouldBe(TestRunStatus.Cancelled);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var attempts = scheduler.Snapshot.Items.Where(item => item.Attempt == 1).ToArray();
            (attempts.Length).ShouldBe(2);
            foreach (var item in attempts)
{
    (item.State).ShouldBe(WorkState.Cancelled);
};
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
            (strategy.ReleaseOther.Task.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = strategy.ReleaseOther.TrySetResult();
        }

        var completed = (await run.WaitAsync(TimeSpan.FromSeconds(10), _ct))!;
        (completed.Status).ShouldBe(TestRunStatus.Completed);
        var first = Test(completed, "A.Tests.Test1");
        var second = Test(completed, "B.Tests.Test1");
        (first.Status).ShouldBe(passes ? TestStatus.Passed : TestStatus.Failed);
        (first.Attempts.Select(a => a.Status)).ShouldBe([TestStatus.Failed, TestStatus.Failed]);
        (second.Status).ShouldBe(TestStatus.Passed);
        _ = (second.Attempts).ShouldHaveSingleItem();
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
