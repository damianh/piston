// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class TestPhaseProgressTests
{
    private const string IdA = "A.Tests/A.Tests.csproj";
    private const string IdB = "B.Tests/B.Tests.csproj";

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "piston-test-phase-progress");
    private static readonly string ProjA = Path.Combine(Root, "A.Tests", "A.Tests.csproj");
    private static readonly string ProjB = Path.Combine(Root, "B.Tests", "B.Tests.csproj");

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly PistonState _state = new();

    [Fact]
    public void Construction_PublishesEveryTargetAsPending()
    {
        var notifications = 0;
        _state.StateChanged += () => notifications++;

        using var progress = Start([ProjA, ProjB]);

        (_state.TotalTestProjects).ShouldBe(2);
        (_state.CompletedTestProjects).ShouldBe(0);
        (_state.ProjectStatuses[ProjA]).ShouldBe(ProjectRunStatus.Pending);
        (_state.ProjectStatuses[ProjB]).ShouldBe(ProjectRunStatus.Pending);
        (notifications > 0).ShouldBeTrue();
        var (outcomes, hanging) = progress.Outcomes();
        (outcomes.Select(o => o.ProjectId).Order(StringComparer.Ordinal)).ShouldBe([IdA, IdB]);
        foreach (var o in outcomes)
{
    (o.Status).ShouldBe(ProjectRunStatus.Pending);
};
        (hanging).ShouldBeEmpty();
    }

    [Fact]
    public void SelectiveRun_SeedsOnlyTheSelectedSuites_AsQueued()
    {
        _state.TestSuites =
        [
            KnownSuite(IdA, "A.Tests", Test("A.One", TestStatus.Passed), Test("A.Two", TestStatus.Failed)),
            KnownSuite(IdB, "B.Tests", Test("B.One", TestStatus.Passed)),
        ];

        using var progress = Start([ProjA]);

        var suite = (_state.InProgressSuites).ShouldHaveSingleItem();
        (suite.ProjectId).ShouldBe(IdA);
        foreach (var t in suite.Tests)
{
    (t.Status).ShouldBe(TestStatus.NotRun);
};
        (_state.TotalExpectedTests).ShouldBe(2);
        (_state.CompletedTests).ShouldBe(0);
    }

    [Fact]
    public void ResourceWait_MovesTheProjectThroughWaitingAndRunning()
    {
        using var progress = Start([ProjA]);
        var wait = Wait();

        progress.Callbacks.OnProjectWaiting!(ProjA, wait);
        (_state.ProjectStatuses[ProjA]).ShouldBe(ProjectRunStatus.WaitingForResources);
        (_state.ProjectResourceWaits[ProjA]).ShouldBeSameAs(wait);

        progress.Callbacks.OnProjectResourcesAcquired!(ProjA);
        (_state.ProjectStatuses[ProjA]).ShouldBe(ProjectRunStatus.Pending);
        (_state.ProjectResourceWaits).ShouldBeEmpty();

        progress.Callbacks.OnProjectWaiting!(ProjA, wait);
        progress.Callbacks.OnProjectStarted!(ProjA);
        (_state.ProjectStatuses[ProjA]).ShouldBe(ProjectRunStatus.Running);
        (_state.ProjectResourceWaits).ShouldBeEmpty();
    }

    [Fact]
    public void PausedProjectClearsLiveProgressAndReturnsToPending()
    {
        var time = new ManualTimeProvider();
        using var progress = Start([ProjA], configure: settings => settings with
        {
            Time = time,
            CheckInterval = TimeSpan.FromSeconds(1),
        });
        progress.Callbacks.OnProjectStarted!(ProjA);
        progress.Callbacks.OnProjectProgress!(ProjA, [Suite("A.Tests", Test("A.Slow", TestStatus.Running))]);
        time.Advance(TimeSpan.FromSeconds(1));
        (_state.LongestRunningTest).ShouldNotBeNull();

        progress.Callbacks.OnProjectInterrupted!(ProjA);

        (_state.ProjectStatuses[ProjA]).ShouldBe(ProjectRunStatus.Pending);
        (_state.LongestRunningTest).ShouldBeNull();
        (_state.InProgressSuites).Any(suite =>
            suite.Tests.Any(test => test.Status == TestStatus.Running)).ShouldBeFalse();
        (_state.CompletedTestProjects).ShouldBe(0);
    }

    [Fact]
    public async Task Completion_ClearsWaitsAndLongestRunningTestTogether()
    {
        using var progress = Start([ProjA]);
        progress.Callbacks.OnProjectWaiting!(ProjA, Wait());
        _state.LongestRunningTest = new RunningTest("A.Slow", ProjA, DateTimeOffset.UtcNow, false);
        var observed = new List<EngineSnapshot>();
        _state.StateChanged += () => observed.Add(_state.Snapshot);

        _ = await progress.CompleteAsync();

        var snapshot = (observed).ShouldHaveSingleItem();
        (snapshot.ProjectResourceWaits).ShouldBeEmpty();
        (snapshot.LongestRunningTest).ShouldBeNull();
    }

    [Fact]
    public async Task OlderRunCannotOverwriteOrClearNewerRunProgress()
    {
        var time = new ManualTimeProvider();
        _state.CurrentRun = Run("old", 1);
        using var older = Start([ProjA], configure: s => s with
        {
            RunId = "old",
            Time = time,
            CheckInterval = TimeSpan.FromSeconds(1),
        });
        older.Callbacks.OnProjectProgress!(ProjA, [Suite("A.Tests", Test("A.Slow", TestStatus.Running))]);

        _state.CurrentRun = Run("new", 2);
        using var newer = Start([ProjB], configure: s => s with
        {
            RunId = "new",
            Time = time,
            CheckInterval = TimeSpan.FromSeconds(1),
        });
        newer.Callbacks.OnProjectWaiting!(ProjB, Wait());
        newer.Callbacks.OnProjectProgress!(ProjB, [Suite("B.Tests", Test("B.Slow", TestStatus.Running))]);
        time.Advance(TimeSpan.FromSeconds(1));
        older.Callbacks.OnProjectStarted!(ProjA);

        (_state.ProjectStatuses[ProjB]).ShouldBe(ProjectRunStatus.WaitingForResources);
        (_state.ProjectStatuses.Keys).ShouldNotContain(ProjA);
        (_state.LongestRunningTest!.Name).ShouldBe("B.Slow");

        _ = await older.CompleteAsync();

        (_state.ProjectResourceWaits.Keys).ShouldContain(ProjB);
        (_state.LongestRunningTest!.Name).ShouldBe("B.Slow");
        (_state.ProjectStatuses[ProjB]).ShouldBe(ProjectRunStatus.WaitingForResources);
    }

    [Fact]
    public void CompletedProject_IsSettled_AndItsResultsReplaceTheQueuedTests()
    {
        List<string> settled = [];
        List<string> finished = [];
        using var progress = Start([ProjA, ProjB], configure: s => s with
        {
            ProjectSettled = settled.Add,
            ProjectFinished = result => finished.Add(result.ProjectPath),
        });

        progress.Callbacks.OnProjectStarted!(ProjA);
        progress.Callbacks.OnProjectCompleted!(Completed(
            ProjA, Suite("A.Tests", Test("A.One", TestStatus.Passed), Test("A.Two", TestStatus.Failed))));

        (settled).ShouldBe([ProjA]);
        (finished).ShouldBe([ProjA]);
        (_state.ProjectStatuses[ProjA]).ShouldBe(ProjectRunStatus.Completed);
        (_state.ProjectStatuses[ProjB]).ShouldBe(ProjectRunStatus.Pending);
        (_state.CompletedTestProjects).ShouldBe(1);
        (_state.TotalExpectedTests).ShouldBe(2);
        (_state.CompletedTests).ShouldBe(2);
        var outcome = (progress.Outcomes().Projects).Where(o => o.ProjectPath == ProjA).ShouldHaveSingleItem();
        (outcome.Status).ShouldBe(ProjectRunStatus.Completed);
        (outcome.TestCount).ShouldBe(2);
        (outcome.NoTestsReason).ShouldBeNull();
        ((progress.Interrupted().Settled).ShouldHaveSingleItem().ProjectId).ShouldBe(IdA);
    }

    [Theory]
    [InlineData("boom", false, false, ProjectRunStatus.Failed)]
    [InlineData(null, true, false, ProjectRunStatus.Crashed)]
    [InlineData(null, false, true, ProjectRunStatus.TimedOut)]
    public void ProjectThatDidNotComplete_IsReportedButNotSettled(
        string? runnerError, bool crashed, bool timedOut, ProjectRunStatus expected)
    {
        List<string> settled = [];
        List<string> finished = [];
        using var progress = Start([ProjA], configure: s => s with
        {
            ProjectSettled = settled.Add,
            ProjectFinished = result => finished.Add(result.ProjectPath),
        });

        // A runner error reports no results; a crash or a timeout keeps what ran before it.
        TestSuite[] suites = runnerError is null ? [Suite("A.Tests", Test("A.One", TestStatus.Passed))] : [];
        progress.Callbacks.OnProjectCompleted!(new ProjectTestResult(ProjA, suites, runnerError, [], crashed)
        {
            TimedOut = timedOut ? new TestTimeout("A.One", TimeSpan.FromMinutes(1)) : null,
        });

        (_state.ProjectStatuses[ProjA]).ShouldBe(expected);
        ((progress.Outcomes().Projects).ShouldHaveSingleItem().Status).ShouldBe(expected);
        (_state.CompletedTestProjects).ShouldBe(1);
        (finished).ShouldBe([ProjA]);
        (settled).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, ProjectRunStatus.Superseded)]
    [InlineData(false, ProjectRunStatus.Cancelled)]
    public async Task InterruptedProjectDiscardsPartialProgressAndKeepsOtherResults(bool superseded, ProjectRunStatus expected)
    {
        List<string> settled = [];
        var runner = new DiscoveryRunner();
        using var progress = Start([ProjA, ProjB], configure: s => s with { ProjectSettled = settled.Add });
        progress.StartDiscovery(runner);
        runner.Report(ProjA, Test("A.Discovered"));
        progress.Callbacks.OnProjectProgress!(ProjA, [Suite("A.Tests", Test("A.Partial", TestStatus.Passed))]);
        progress.Callbacks.OnProjectCompleted!(Completed(ProjB, Suite("B.Tests", Test("B.Complete", TestStatus.Passed))));

        progress.Callbacks.OnProjectCompleted!(new ProjectTestResult(ProjA, [], null, [], false)
        {
            Superseded = superseded,
            Cancelled = !superseded,
        });
        runner.Report(ProjA, Test("A.LateDiscovery"));
        progress.Callbacks.OnProjectProgress!(ProjA, [Suite("A.Tests", Test("A.Late", TestStatus.Passed))]);

        (_state.ProjectStatuses[ProjA]).ShouldBe(expected);
        var outcome = (progress.Outcomes().Projects).Where(item => item.ProjectPath == ProjA).ShouldHaveSingleItem();
        (outcome.Status).ShouldBe(expected);
        (outcome.NoTestsReason).ShouldBeNull();
        (settled).ShouldBe([ProjB]);
        var (results, discovered) = progress.Interrupted();
        (((results).ShouldHaveSingleItem().Tests).ShouldHaveSingleItem().FullyQualifiedName).ShouldBe("B.Complete");
        (discovered.Keys).ShouldNotContain(ProjA);
        (_state.InProgressSuites).Any(suite =>
            suite.Tests.Any(test => test.FullyQualifiedName.StartsWith("A.", StringComparison.Ordinal))).ShouldBeFalse();
        _ = await progress.CompleteAsync();
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("FullyQualifiedName~Nothing", false, true)]
    public void ProjectWithoutTests_IsExplainedAndLeftUnsettled_UnlessTheRunIsFiltered(
        string? filter, bool explained, bool settled)
    {
        List<string> settledProjects = [];
        using var progress = Start([ProjA], filter, s => s with { ProjectSettled = settledProjects.Add });

        progress.Callbacks.OnProjectCompleted!(Completed(ProjA));

        var outcome = (progress.Outcomes().Projects).ShouldHaveSingleItem();
        (outcome.Status).ShouldBe(ProjectRunStatus.Completed);
        (outcome.NoTestsReason is not null).ShouldBe(explained);
        (settledProjects.Count == 1).ShouldBe(settled);
    }

    [Fact]
    public void RunningTestPastTheHangThreshold_IsPublishedAsPossiblyHanging()
    {
        var time = new ManualTimeProvider();
        using var progress = Start([ProjA], configure: s => s with
        {
            Time = time,
            CheckInterval = TimeSpan.FromSeconds(1),
            HangThreshold = TimeSpan.FromSeconds(5),
        });
        progress.Callbacks.OnProjectProgress!(ProjA, [Suite("A.Tests", Test("A.Slow", TestStatus.Running))]);

        time.Advance(TimeSpan.FromSeconds(3));

        (_state.LongestRunningTest).ShouldBe(new RunningTest("A.Slow", ProjA, DateTimeOffset.UnixEpoch, false));
        (progress.Outcomes().PossiblyHanging).ShouldBeEmpty();

        time.Advance(TimeSpan.FromSeconds(3));

        (_state.LongestRunningTest).ShouldBe(new RunningTest("A.Slow", ProjA, DateTimeOffset.UnixEpoch, true));
        (progress.Outcomes().PossiblyHanging).ShouldBe(["A.Slow"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_SkipsProjectsWithKnownResults_UnlessTheRunIsFiltered(bool filtered)
    {
        _state.TestSuites = [KnownSuite(IdA, "A.Tests", Test("A.One", TestStatus.Passed))];
        var filter = filtered ? "FullyQualifiedName~One" : null;
        var runner = new DiscoveryRunner();
        using var progress = Start([ProjA, ProjB], filter);

        progress.StartDiscovery(runner);

        var call = (runner.Calls).ShouldHaveSingleItem();
        string[] expected = filtered ? [ProjA, ProjB] : [ProjB];
        (call.Projects).ShouldBe(expected);
        (call.Filter).ShouldBe(filter);

        _ = await progress.CompleteAsync();

        (runner.DiscoveryToken.IsCancellationRequested).ShouldBeTrue();
    }

    [Fact]
    public void DiscoveredTests_AreQueuedUntilTheProjectCompletes_AndKeptWhenTheRunIsInterrupted()
    {
        var runner = new DiscoveryRunner();
        using var progress = Start([ProjA, ProjB]);
        progress.StartDiscovery(runner);

        runner.Report(ProjA, Test("A.Listed"));

        var queued = (_state.InProgressSuites).ShouldHaveSingleItem();
        ((queued.Tests).ShouldHaveSingleItem().FullyQualifiedName).ShouldBe("A.Listed");
        ((queued.Tests).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.NotRun);
        (_state.TotalExpectedTests).ShouldBe(1);

        runner.Report(ProjB, Test("B.Listed"));
        progress.Callbacks.OnProjectCompleted!(Completed(ProjA, Suite("A.Tests", Test("A.Final", TestStatus.Passed))));
        runner.Report(ProjA, Test("A.Late"));

        // A's final results replace what discovery listed for it; B is only discovered.
        var overlay = _state.InProgressSuites.ToDictionary(s => s.ProjectId!, s => s.Tests.Select(t => t.FullyQualifiedName).ToList());
        (overlay[IdA]).ShouldBe(["A.Final"]);
        (overlay[IdB]).ShouldBe(["B.Listed"]);
        (_state.TotalExpectedTests).ShouldBe(2);
        (_state.CompletedTests).ShouldBe(1);
        var (settled, discovered) = progress.Interrupted();
        ((settled).ShouldHaveSingleItem().Tests.Select(t => t.FullyQualifiedName)).ShouldBe(["A.Final"]);
        (discovered.Keys).ShouldBe([ProjB]);
    }

    [Fact]
    public async Task Completing_ClearsTheLiveState_AndIgnoresLaterReports()
    {
        var time = new ManualTimeProvider();
        using var progress = Start([ProjA], configure: s => s with { Time = time, CheckInterval = TimeSpan.FromSeconds(1) });
        progress.Callbacks.OnProjectWaiting!(ProjA, Wait());
        progress.Callbacks.OnProjectProgress!(ProjA, [Suite("A.Tests", Test("A.Slow", TestStatus.Running))]);
        time.Advance(TimeSpan.FromSeconds(1));
        (_state.ProjectResourceWaits).ShouldNotBeEmpty();
        (_state.LongestRunningTest).ShouldNotBeNull();

        _ = await progress.CompleteAsync();

        (_state.ProjectResourceWaits).ShouldBeEmpty();
        (_state.LongestRunningTest).ShouldBeNull();

        progress.Callbacks.OnProjectStarted!(ProjA);
        progress.Callbacks.OnProjectCompleted!(Completed(ProjA, Suite("A.Tests", Test("A.Slow", TestStatus.Passed))));
        time.Advance(TimeSpan.FromSeconds(1));

        (_state.CompletedTestProjects).ShouldBe(0);
        (_state.LongestRunningTest).ShouldBeNull();
        ((progress.Outcomes().Projects).ShouldHaveSingleItem().Status).ShouldBe(ProjectRunStatus.Pending);
    }

    private static TestResult Test(string fqn, TestStatus status = TestStatus.NotRun) =>
        new(fqn, fqn, status, TimeSpan.Zero, null, null, null, null);

    private static TestRunRecord Run(string runId, long sequence) => new()
    {
        RunId = runId,
        EngineInstanceId = "engine",
        Sequence = sequence,
        Trigger = TestRunTrigger.Forced,
        RequestedAt = DateTimeOffset.UnixEpoch,
    };

    private static TestSuite Suite(string name, params TestResult[] tests) =>
        new(name, tests, DateTimeOffset.UnixEpoch, TimeSpan.Zero);

    private static TestSuite KnownSuite(string projectId, string name, params TestResult[] tests) =>
        Suite(name, tests) with { ProjectId = projectId };

    private static ProjectTestResult Completed(string project, params TestSuite[] suites) =>
        new(project, suites, null, [], false);

    private static TestResourceWait Wait() =>
        new(TestResourceWaitState.Waiting, ["port:5432"], false, [], 0, DateTimeOffset.UnixEpoch, null);

    // The hang watch is driven by a manual clock when a test needs it; otherwise its real timer never ticks.
    private TestPhaseProgress Start(
        IReadOnlyList<string>? targets,
        string? filter = null,
        Func<TestPhaseProgressSettings, TestPhaseProgressSettings>? configure = null)
    {
        var settings = new TestPhaseProgressSettings(_state, Root, targets, filter, _ => null)
        {
            CheckInterval = TimeSpan.FromHours(1),
        };
        return new TestPhaseProgress(configure?.Invoke(settings) ?? settings, _ct);
    }

    // Lists nothing by itself: tests are reported with Report, and discovery stays open until cancelled.
    private sealed class DiscoveryRunner : ITestRunnerService
    {
        private Action<string, IReadOnlyList<TestResult>>? _onDiscovered;

        public List<(IReadOnlyList<string> Projects, string? Filter)> Calls { get; } = [];

        public CancellationToken DiscoveryToken { get; private set; }

        public void Report(string project, params TestResult[] tests) => _onDiscovered!(project, tests);

        public async Task DiscoverTestsAsync(
            IReadOnlyList<string> testProjectPaths, string? filter, Action<string, IReadOnlyList<TestResult>> onDiscovered,
            CancellationToken ct)
        {
            Calls.Add((testProjectPaths, filter));
            _onDiscovered = onDiscovered;
            DiscoveryToken = ct;
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, string? filter, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, Action<ProjectTestResult>? onProjectCompleted,
            CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _elapsed;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + _elapsed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, _elapsed + dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        // Fires each due timer once, however far the clock moved.
        public void Advance(TimeSpan by)
        {
            _elapsed += by;
            foreach (var timer in _timers.Where(t => !t.Disposed && t.DueAt <= _elapsed).ToArray())
            {
                timer.Fire(_elapsed);
            }
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueAt, TimeSpan period) : ITimer
        {
            public TimeSpan DueAt { get; private set; } = dueAt;

            public bool Disposed { get; private set; }

            public void Fire(TimeSpan now)
            {
                if (period == Timeout.InfiniteTimeSpan)
                {
                    Disposed = true;
                }
                else
                {
                    DueAt = now + period;
                }

                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => Disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
