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

        Assert.Equal(2, _state.TotalTestProjects);
        Assert.Equal(0, _state.CompletedTestProjects);
        Assert.Equal(ProjectRunStatus.Pending, _state.ProjectStatuses[ProjA]);
        Assert.Equal(ProjectRunStatus.Pending, _state.ProjectStatuses[ProjB]);
        Assert.True(notifications > 0);
        var (outcomes, hanging) = progress.Outcomes();
        Assert.Equal([IdA, IdB], outcomes.Select(o => o.ProjectId).Order(StringComparer.Ordinal));
        Assert.All(outcomes, o => Assert.Equal(ProjectRunStatus.Pending, o.Status));
        Assert.Empty(hanging);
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

        var suite = Assert.Single(_state.InProgressSuites);
        Assert.Equal(IdA, suite.ProjectId);
        Assert.All(suite.Tests, t => Assert.Equal(TestStatus.NotRun, t.Status));
        Assert.Equal(2, _state.TotalExpectedTests);
        Assert.Equal(0, _state.CompletedTests);
    }

    [Fact]
    public void ResourceWait_MovesTheProjectThroughWaitingAndRunning()
    {
        using var progress = Start([ProjA]);
        var wait = Wait();

        progress.Callbacks.OnProjectWaiting!(ProjA, wait);
        Assert.Equal(ProjectRunStatus.WaitingForResources, _state.ProjectStatuses[ProjA]);
        Assert.Same(wait, _state.ProjectResourceWaits[ProjA]);

        progress.Callbacks.OnProjectResourcesAcquired!(ProjA);
        Assert.Equal(ProjectRunStatus.Pending, _state.ProjectStatuses[ProjA]);
        Assert.Empty(_state.ProjectResourceWaits);

        progress.Callbacks.OnProjectWaiting!(ProjA, wait);
        progress.Callbacks.OnProjectStarted!(ProjA);
        Assert.Equal(ProjectRunStatus.Running, _state.ProjectStatuses[ProjA]);
        Assert.Empty(_state.ProjectResourceWaits);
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
        Assert.NotNull(_state.LongestRunningTest);

        progress.Callbacks.OnProjectInterrupted!(ProjA);

        Assert.Equal(ProjectRunStatus.Pending, _state.ProjectStatuses[ProjA]);
        Assert.Null(_state.LongestRunningTest);
        Assert.DoesNotContain(_state.InProgressSuites, suite =>
            suite.Tests.Any(test => test.Status == TestStatus.Running));
        Assert.Equal(0, _state.CompletedTestProjects);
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

        var snapshot = Assert.Single(observed);
        Assert.Empty(snapshot.ProjectResourceWaits);
        Assert.Null(snapshot.LongestRunningTest);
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

        Assert.Equal(ProjectRunStatus.WaitingForResources, _state.ProjectStatuses[ProjB]);
        Assert.DoesNotContain(ProjA, _state.ProjectStatuses.Keys);
        Assert.Equal("B.Slow", _state.LongestRunningTest!.Name);

        _ = await older.CompleteAsync();

        Assert.Contains(ProjB, _state.ProjectResourceWaits.Keys);
        Assert.Equal("B.Slow", _state.LongestRunningTest!.Name);
        Assert.Equal(ProjectRunStatus.WaitingForResources, _state.ProjectStatuses[ProjB]);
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

        Assert.Equal([ProjA], settled);
        Assert.Equal([ProjA], finished);
        Assert.Equal(ProjectRunStatus.Completed, _state.ProjectStatuses[ProjA]);
        Assert.Equal(ProjectRunStatus.Pending, _state.ProjectStatuses[ProjB]);
        Assert.Equal(1, _state.CompletedTestProjects);
        Assert.Equal(2, _state.TotalExpectedTests);
        Assert.Equal(2, _state.CompletedTests);
        var outcome = Assert.Single(progress.Outcomes().Projects, o => o.ProjectPath == ProjA);
        Assert.Equal(ProjectRunStatus.Completed, outcome.Status);
        Assert.Equal(2, outcome.TestCount);
        Assert.Null(outcome.NoTestsReason);
        Assert.Equal(IdA, Assert.Single(progress.Interrupted().Settled).ProjectId);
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

        Assert.Equal(expected, _state.ProjectStatuses[ProjA]);
        Assert.Equal(expected, Assert.Single(progress.Outcomes().Projects).Status);
        Assert.Equal(1, _state.CompletedTestProjects);
        Assert.Equal([ProjA], finished);
        Assert.Empty(settled);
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

        Assert.Equal(expected, _state.ProjectStatuses[ProjA]);
        var outcome = Assert.Single(progress.Outcomes().Projects, item => item.ProjectPath == ProjA);
        Assert.Equal(expected, outcome.Status);
        Assert.Null(outcome.NoTestsReason);
        Assert.Equal([ProjB], settled);
        var (results, discovered) = progress.Interrupted();
        Assert.Equal("B.Complete", Assert.Single(Assert.Single(results).Tests).FullyQualifiedName);
        Assert.DoesNotContain(ProjA, discovered.Keys);
        Assert.DoesNotContain(_state.InProgressSuites, suite =>
            suite.Tests.Any(test => test.FullyQualifiedName.StartsWith("A.", StringComparison.Ordinal)));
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

        var outcome = Assert.Single(progress.Outcomes().Projects);
        Assert.Equal(ProjectRunStatus.Completed, outcome.Status);
        Assert.Equal(explained, outcome.NoTestsReason is not null);
        Assert.Equal(settled, settledProjects.Count == 1);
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

        Assert.Equal(new RunningTest("A.Slow", ProjA, DateTimeOffset.UnixEpoch, false), _state.LongestRunningTest);
        Assert.Empty(progress.Outcomes().PossiblyHanging);

        time.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal(new RunningTest("A.Slow", ProjA, DateTimeOffset.UnixEpoch, true), _state.LongestRunningTest);
        Assert.Equal(["A.Slow"], progress.Outcomes().PossiblyHanging);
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

        var call = Assert.Single(runner.Calls);
        string[] expected = filtered ? [ProjA, ProjB] : [ProjB];
        Assert.Equal(expected, call.Projects);
        Assert.Equal(filter, call.Filter);

        _ = await progress.CompleteAsync();

        Assert.True(runner.DiscoveryToken.IsCancellationRequested);
    }

    [Fact]
    public void DiscoveredTests_AreQueuedUntilTheProjectCompletes_AndKeptWhenTheRunIsInterrupted()
    {
        var runner = new DiscoveryRunner();
        using var progress = Start([ProjA, ProjB]);
        progress.StartDiscovery(runner);

        runner.Report(ProjA, Test("A.Listed"));

        var queued = Assert.Single(_state.InProgressSuites);
        Assert.Equal("A.Listed", Assert.Single(queued.Tests).FullyQualifiedName);
        Assert.Equal(TestStatus.NotRun, Assert.Single(queued.Tests).Status);
        Assert.Equal(1, _state.TotalExpectedTests);

        runner.Report(ProjB, Test("B.Listed"));
        progress.Callbacks.OnProjectCompleted!(Completed(ProjA, Suite("A.Tests", Test("A.Final", TestStatus.Passed))));
        runner.Report(ProjA, Test("A.Late"));

        // A's final results replace what discovery listed for it; B is only discovered.
        var overlay = _state.InProgressSuites.ToDictionary(s => s.ProjectId!, s => s.Tests.Select(t => t.FullyQualifiedName).ToList());
        Assert.Equal(["A.Final"], overlay[IdA]);
        Assert.Equal(["B.Listed"], overlay[IdB]);
        Assert.Equal(2, _state.TotalExpectedTests);
        Assert.Equal(1, _state.CompletedTests);
        var (settled, discovered) = progress.Interrupted();
        Assert.Equal(["A.Final"], Assert.Single(settled).Tests.Select(t => t.FullyQualifiedName));
        Assert.Equal([ProjB], discovered.Keys);
    }

    [Fact]
    public async Task Completing_ClearsTheLiveState_AndIgnoresLaterReports()
    {
        var time = new ManualTimeProvider();
        using var progress = Start([ProjA], configure: s => s with { Time = time, CheckInterval = TimeSpan.FromSeconds(1) });
        progress.Callbacks.OnProjectWaiting!(ProjA, Wait());
        progress.Callbacks.OnProjectProgress!(ProjA, [Suite("A.Tests", Test("A.Slow", TestStatus.Running))]);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotEmpty(_state.ProjectResourceWaits);
        Assert.NotNull(_state.LongestRunningTest);

        _ = await progress.CompleteAsync();

        Assert.Empty(_state.ProjectResourceWaits);
        Assert.Null(_state.LongestRunningTest);

        progress.Callbacks.OnProjectStarted!(ProjA);
        progress.Callbacks.OnProjectCompleted!(Completed(ProjA, Suite("A.Tests", Test("A.Slow", TestStatus.Passed))));
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(0, _state.CompletedTestProjects);
        Assert.Null(_state.LongestRunningTest);
        Assert.Equal(ProjectRunStatus.Pending, Assert.Single(progress.Outcomes().Projects).Status);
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
