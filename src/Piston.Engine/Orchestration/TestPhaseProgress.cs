// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

/// <summary>What <see cref="TestPhaseProgress"/> needs to track one run's test phase.</summary>
/// <param name="State">The state that shows the progress.</param>
/// <param name="SolutionDirectory">The directory project ids are relative to.</param>
/// <param name="TestTargets">The test projects the run executes, or null when it executes every test project.</param>
/// <param name="Filter">The effective test filter, when the run is filtered.</param>
/// <param name="GetTestProjectFacts">Describes a test project, to explain why it reported no tests.</param>
internal sealed record TestPhaseProgressSettings(
    PistonState State,
    string SolutionDirectory,
    IReadOnlyList<string>? TestTargets,
    string? Filter,
    Func<string, TestProjectFacts?> GetTestProjectFacts)
{
    /// <summary>The run whose live overlay this phase may publish; null leaves publication unguarded.</summary>
    public string? RunId { get; init; }

    /// <summary>Times running tests.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How often running tests are checked against the hang threshold.</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The shortest interval between overlay updates caused by live progress and streamed discovery.</summary>
    public TimeSpan NotifyInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a test may run before it is reported as possibly hanging; null reports none.</summary>
    public TimeSpan? HangThreshold { get; init; }

    /// <summary>The test timeout, named in the hang warning.</summary>
    public TimeSpan? TestTimeout { get; init; }

    /// <summary>Called when a project's results are complete, so pausing does not run it again.</summary>
    public Action<string>? ProjectSettled { get; init; }

    /// <summary>Called with every finished project's results, before the overlay reflects them.</summary>
    public Action<ProjectTestResult>? ProjectFinished { get; init; }

    /// <summary>Publishes this run's progress through its owner when several runs are active.</summary>
    public Func<Func<EngineSnapshot, EngineSnapshot>, bool>? UpdateRun { get; init; }
}

/// <summary>
/// Live view of one run's test phase: each test project's status and resource wait, the discovered and live
/// results composed into the overlay shown while tests run, the longest-running test with its hang warning, and
/// each project's outcome. The test runner reports through <see cref="Callbacks"/>, from several threads; once
/// <see cref="CompleteAsync"/> has run, later reports are ignored.
/// </summary>
internal sealed class TestPhaseProgress : IDisposable
{
    private readonly TestPhaseProgressSettings _settings;
    private readonly PistonState _state;
    private readonly string _solutionDirectory;
    private readonly bool _filtered;
    private readonly IReadOnlyList<TestSuite> _knownSuites;

    // Guards the collections and _over. Notifications are sent outside it: the throttled refresh takes it.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ProjectRunStatus> _projectStatuses;
    private readonly Dictionary<string, TestResourceWait> _resourceWaits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<TestResult>> _discoveredByProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<TestSuite>> _liveByProject = new(StringComparer.Ordinal);

    // Projects whose authoritative results replaced their discovery placeholders.
    private readonly HashSet<string> _settledProjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TestRunProjectOutcome> _projectOutcomes = new(StringComparer.Ordinal);
    private readonly RunningTestClock _runningClock;
    private readonly List<string> _possiblyHanging = [];
    private readonly CancellationTokenSource _discoveryCts;
    private readonly TrailingThrottle _throttledRefresh;
    private readonly ITimer _runningWatch;
    private Task _discoveryTask = Task.CompletedTask;
    private int _completedTestProjects;
    private bool _over;

    /// <summary>
    /// Seeds the overlay from the state's known results, publishes the pending projects and starts watching for
    /// hanging tests until <see cref="Dispose"/>.
    /// </summary>
    public TestPhaseProgress(TestPhaseProgressSettings settings, CancellationToken ct)
    {
        _settings = settings;
        _state = settings.State;
        _solutionDirectory = settings.SolutionDirectory;
        _filtered = !string.IsNullOrWhiteSpace(settings.Filter);
        var testTargets = settings.TestTargets;

        // A selective run seeds only the suites it executes.
        _knownSuites = testTargets is not null
            ? _state.TestSuites.Where(s => s.ProjectId is not null
                && testTargets.Any(p => string.Equals(s.ProjectId, TestProjectNames.ProjectId(_solutionDirectory, p), StringComparison.Ordinal))).ToList()
            : _state.TestSuites;

        _projectStatuses = testTargets is not null
            ? testTargets.ToDictionary(p => p, _ => ProjectRunStatus.Pending)
            : [];
        RefreshOverlay();

        foreach (var project in testTargets ?? [])
        {
            _projectOutcomes[project] = new TestRunProjectOutcome(project, ProjectRunStatus.Pending, 0)
            {
                ProjectId = TestProjectNames.ProjectId(_solutionDirectory, project),
            };
        }

        _state.NotifyChanged();

        _runningClock = new RunningTestClock(settings.Time);
        _discoveryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Frequent updates (live progress, streamed discovery) recompose the overlay at most every
        // NotifyInterval; the trailing invocation guarantees the latest state is shown.
        _throttledRefresh = new TrailingThrottle(
            () =>
            {
                lock (_gate)
                {
                    if (_over)
                    {
                        return;
                    }

                    RefreshOverlay();
                }

                _state.NotifyChanged();
            },
            settings.NotifyInterval);
        _runningWatch = settings.Time.CreateTimer(
            _ => CheckRunningTests(), null, settings.CheckInterval, settings.CheckInterval);

        Callbacks = new TestRunCallbacks
        {
            OnProjectWaiting = OnProjectWaiting,
            OnProjectResourcesAcquired = OnProjectResourcesAcquired,
            OnProjectStarted = OnProjectStarted,
            OnProjectInterrupted = OnProjectInterrupted,
            OnProjectProgress = OnProjectProgress,
            OnProjectCompleted = OnProjectCompleted,
        };
    }

    /// <summary>The callbacks that report the test runner's progress here.</summary>
    public TestRunCallbacks Callbacks { get; }

    /// <summary>
    /// Discovers the tests of the projects that have no known results yet, streaming each project's test list
    /// into the overlay before its results arrive. A filtered run discovers every project, with the filter, to
    /// tell which known tests will run. Best effort: a failure is logged when the phase completes.
    /// </summary>
    public void StartDiscovery(ITestRunnerService runner, TestRunCallbacks? scheduling = null)
    {
        if (_settings.TestTargets is not { Count: > 0 } testTargets)
        {
            return;
        }

        var knownProjectIds = _knownSuites.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        List<string> toDiscover = _filtered
            ? [.. testTargets]
            : [.. testTargets.Where(p => !knownProjectIds.Contains(TestProjectNames.ProjectId(_solutionDirectory, p)))];
        if (toDiscover.Count == 0)
        {
            return;
        }

        _discoveryTask = runner.DiscoverTestsAsync(
            toDiscover,
            _settings.Filter,
            (projectPath, tests) => UpdateOverlay(() =>
            {
                if (!_settledProjects.Contains(projectPath))
                {
                    _discoveredByProject[projectPath] = tests;
                }
            }, throttle: true),
            scheduling ?? new TestRunCallbacks(),
            _discoveryCts.Token);
    }

    /// <summary>
    /// The results of the projects that finished and the tests discovered so far: what is worth keeping from a
    /// run that stops early.
    /// </summary>
    public (IReadOnlyList<TestSuite> Settled, IReadOnlyDictionary<string, IReadOnlyList<TestResult>> Discovered) Interrupted()
    {
        lock (_gate)
        {
            return (
                [.. _settledProjects.SelectMany(p => _liveByProject.GetValueOrDefault(p) ?? [])],
                new Dictionary<string, IReadOnlyList<TestResult>>(_discoveredByProject, StringComparer.Ordinal));
        }
    }

    /// <summary>Each selected project's outcome so far, and the tests reported as possibly hanging.</summary>
    public (IReadOnlyList<TestRunProjectOutcome> Projects, IReadOnlyList<string> PossiblyHanging) Outcomes()
    {
        lock (_gate)
        {
            return ([.. _projectOutcomes.Values], [.. _possiblyHanging]);
        }
    }

    /// <summary>
    /// Ends the phase: later reports are ignored, the resource waits and the longest-running test are cleared,
    /// and discovery is cancelled and awaited.
    /// </summary>
    public async Task<IReadOnlyList<string>> CompleteAsync()
    {
        lock (_gate)
        {
            _over = true;
        }

        var changed = UpdateRun(snapshot =>
        {
            if (snapshot.ProjectResourceWaits.Count == 0 && snapshot.LongestRunningTest is null)
            {
                return snapshot;
            }

            return snapshot with
            {
                ProjectResourceWaits = new Dictionary<string, TestResourceWait>(),
                LongestRunningTest = null,
            };
        }, onlyWhenChanged: true);
        if (changed)
        {
            _state.NotifyChanged();
        }

        await _discoveryCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _discoveryTask.ConfigureAwait(false);
        }
        catch (ScheduledDiscoveryCancelledException ex)
        {
            return ex.Projects;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Instance?.Write("Orchestrator", $"Test discovery failed: {ex.Message}");
        }

        return [];
    }

    public void Dispose()
    {
        _discoveryCts.Dispose();
        _throttledRefresh.Dispose();
        _runningWatch.Dispose();
    }

    // Caller holds _gate. Progress counts only tests in this run, not the known results a filtered run keeps
    // for display.
    private void RefreshOverlay()
    {
        var statuses = new Dictionary<string, ProjectRunStatus>(_projectStatuses);
        var waits = new Dictionary<string, TestResourceWait>(_resourceWaits);
        var suites = PistonOrchestrator.ComposeTestOverlay(
            _knownSuites, _discoveredByProject, _liveByProject, _filtered,
            out var expectedTests, out var completedTests, _solutionDirectory);

        var projectCounts = new Dictionary<string, TestProjectProgressCount>(StringComparer.Ordinal);
        if (_settings.UpdateRun is not null)
        {
            foreach (var project in _settings.TestTargets ?? [])
            {
                var projectId = TestProjectNames.ProjectId(_solutionDirectory, project);
                var known = _knownSuites.Where(suite => suite.Key == projectId).ToArray();
                var discovered = _discoveredByProject.TryGetValue(project, out var tests)
                    ? new Dictionary<string, IReadOnlyList<TestResult>>(StringComparer.Ordinal) { [project] = tests }
                    : new Dictionary<string, IReadOnlyList<TestResult>>(StringComparer.Ordinal);
                var live = _liveByProject.TryGetValue(project, out var projectSuites)
                    ? new Dictionary<string, IReadOnlyList<TestSuite>>(StringComparer.Ordinal) { [project] = projectSuites }
                    : new Dictionary<string, IReadOnlyList<TestSuite>>(StringComparer.Ordinal);
                _ = PistonOrchestrator.ComposeTestOverlay(
                    known, discovered, live, _filtered, out var expected, out var completed, _solutionDirectory);
                projectCounts[project] = new TestProjectProgressCount(expected, completed);
            }
        }

        _ = UpdateRun(snapshot => snapshot with
        {
            ProjectStatuses = statuses,
            ProjectResourceWaits = waits,
            InProgressSuites = suites,
            ProjectProgressCounts = projectCounts,
            TotalExpectedTests = expectedTests,
            CompletedTests = completedTests,
            TotalTestProjects = _settings.TestTargets?.Count ?? 0,
            CompletedTestProjects = _completedTestProjects,
        });
    }

    private bool IsCurrentRun(EngineSnapshot snapshot) =>
        _settings.RunId is null || snapshot.CurrentRun?.RunId == _settings.RunId;

    private bool UpdateRun(Func<EngineSnapshot, EngineSnapshot> update, bool onlyWhenChanged = false)
    {
        var changed = false;
        EngineSnapshot Apply(EngineSnapshot snapshot)
        {
            var next = update(snapshot);
            changed = !ReferenceEquals(snapshot, next);
            return next;
        }

        if (_settings.UpdateRun is { } publish)
        {
            var accepted = publish(Apply);
            return accepted && (!onlyWhenChanged || changed);
        }

        _state.UpdateSnapshot(snapshot => IsCurrentRun(snapshot) ? Apply(snapshot) : snapshot);
        return onlyWhenChanged ? changed : IsCurrentRun(_state.Snapshot);
    }

    // Applies an overlay update unless the phase has already finished.
    private void UpdateOverlay(Action mutate, bool throttle = false)
    {
        lock (_gate)
        {
            if (_over)
            {
                return;
            }

            mutate();
            if (!throttle)
            {
                RefreshOverlay();
            }
        }

        // Signalled outside the lock: the throttled refresh takes it.
        if (throttle)
        {
            _throttledRefresh.Signal();
        }
        else
        {
            _state.NotifyChanged();
        }
    }

    // Times running tests from live progress, for the longest-running test and the hang warning.
    private void CheckRunningTests()
    {
        RunningTest? longest = null;
        var changed = false;
        List<(string ProjectPath, string Test, TimeSpan Elapsed)> newlyHanging = [];
        lock (_gate)
        {
            if (_over)
            {
                return;
            }

            var running = _runningClock.Running();
            foreach (var (projectPath, test, _, elapsed) in running)
            {
                if (_settings.HangThreshold is { } threshold && elapsed >= threshold && !_possiblyHanging.Contains(test))
                {
                    _possiblyHanging.Add(test);
                    newlyHanging.Add((projectPath, test, elapsed));
                }
            }

            if (running is [var first, ..])
            {
                longest = new RunningTest(first.Test, first.ProjectPath, first.StartedAt, _possiblyHanging.Contains(first.Test));
            }

            changed = UpdateRun(snapshot =>
            {
                if (longest == snapshot.LongestRunningTest)
                {
                    return snapshot;
                }

                return snapshot with { LongestRunningTest = longest };
            }, onlyWhenChanged: true);
        }

        foreach (var (projectPath, test, elapsed) in newlyHanging)
        {
            var message = $"{test} ({Path.GetFileNameWithoutExtension(projectPath)}) has been running for {Durations.Format(elapsed)} and may be hanging"
                + (_settings.TestTimeout is { } limit ? $"; it times out at {Durations.Format(limit)}" : "");
            DiagnosticLog.Instance?.Write("Orchestrator", message);
        }

        if (changed)
        {
            _state.NotifyChanged();
        }
    }

    private void OnProjectWaiting(string projectPath, TestResourceWait wait)
    {
        var blockers = wait.BlockedBy
            .Select(b => $"{b.Resource} ({b.Kind.ToString().ToLowerInvariant()} by {(b.Project is null ? "?" : Path.GetFileNameWithoutExtension(b.Project))}" +
                $"{(b.Worktree is null ? "" : $" in {b.Worktree}")}, pid {b.ProcessId})")
            .Distinct();
        DiagnosticLog.Instance?.Write("Orchestrator",
            $"{Path.GetFileNameWithoutExtension(projectPath)} waiting for test resources: {string.Join("; ", blockers)}");
        UpdateOverlay(() =>
        {
            _resourceWaits[projectPath] = wait;
            if (_projectStatuses.TryGetValue(projectPath, out var current)
                && current is ProjectRunStatus.Pending or ProjectRunStatus.WaitingForResources)
            {
                _projectStatuses[projectPath] = ProjectRunStatus.WaitingForResources;
            }
        });
    }

    private void OnProjectResourcesAcquired(string projectPath) => UpdateOverlay(() =>
    {
        _ = _resourceWaits.Remove(projectPath);
        if (_projectStatuses.GetValueOrDefault(projectPath) == ProjectRunStatus.WaitingForResources)
        {
            _projectStatuses[projectPath] = ProjectRunStatus.Pending;
        }
    });

    private void OnProjectStarted(string projectPath) => UpdateOverlay(() =>
    {
        _ = _resourceWaits.Remove(projectPath);
        if (_projectStatuses.ContainsKey(projectPath))
        {
            _projectStatuses[projectPath] = ProjectRunStatus.Running;
        }
    });

    private void OnProjectInterrupted(string projectPath)
    {
        UpdateOverlay(() =>
        {
            _runningClock.Clear(projectPath);
            _ = _resourceWaits.Remove(projectPath);
            _ = _liveByProject.Remove(projectPath);
            if (_projectStatuses.ContainsKey(projectPath) && !_settledProjects.Contains(projectPath))
            {
                _projectStatuses[projectPath] = ProjectRunStatus.Pending;
            }
        });
        CheckRunningTests();
    }

    private void OnProjectProgress(string projectPath, IReadOnlyList<TestSuite> liveSuites) =>
        UpdateOverlay(() =>
        {
            if (_settledProjects.Contains(projectPath))
            {
                return;
            }

            var projectId = TestProjectNames.IsProjectFile(projectPath)
                ? TestProjectNames.ProjectId(_solutionDirectory, projectPath) : null;
            _liveByProject[projectPath] = liveSuites.Select(s => s with { ProjectId = projectId ?? s.ProjectId }).ToList();
            _runningClock.Observe(projectPath, liveSuites);
        }, throttle: true);

    private void OnProjectCompleted(ProjectTestResult result)
    {
        _settings.ProjectFinished?.Invoke(result);
        UpdateOverlay(() =>
        {
            _completedTestProjects++;
            _runningClock.Clear(result.ProjectPath);
            _ = _resourceWaits.Remove(result.ProjectPath);

            var projectStatus = result.Superseded
                ? ProjectRunStatus.Superseded
                : result.Cancelled
                ? ProjectRunStatus.Cancelled
                : result.TimedOut is not null
                ? ProjectRunStatus.TimedOut
                : result.Crashed
                ? ProjectRunStatus.Crashed
                : result.RunnerError is not null && result.Suites.Count == 0
                    ? ProjectRunStatus.Failed
                    : ProjectRunStatus.Completed;

            if (_projectStatuses.ContainsKey(result.ProjectPath))
            {
                _projectStatuses[result.ProjectPath] = projectStatus;
            }

            var testCount = result.Suites.Sum(s => s.Tests.Count);

            // Only a project with complete results is finished; anything else is run again on resume.
            if (projectStatus == ProjectRunStatus.Completed && result.RunnerError is null && (testCount > 0 || _filtered))
            {
                _settings.ProjectSettled?.Invoke(result.ProjectPath);
            }

            string? noTestsReason = null;
            if (testCount == 0 && !_filtered && !result.Superseded && !result.Cancelled && !result.Crashed && result.TimedOut is null)
            {
                noTestsReason = NoTestsDiagnosis.Diagnose(_settings.GetTestProjectFacts(result.ProjectPath), result.Log);
                DiagnosticLog.Instance?.Write("Orchestrator",
                    $"{Path.GetFileNameWithoutExtension(result.ProjectPath)} reported no tests: {noTestsReason}");
            }

            var suspectedConflict = ResourceConflictScanner.Scan(result);
            if (suspectedConflict is not null)
            {
                DiagnosticLog.Instance?.Write("Orchestrator",
                    $"{Path.GetFileNameWithoutExtension(result.ProjectPath)}: {suspectedConflict}");
            }

            _projectOutcomes[result.ProjectPath] = new TestRunProjectOutcome(
                result.ProjectPath, projectStatus, testCount, noTestsReason, result.TimedOut)
            {
                ProjectId = TestProjectNames.ProjectId(_solutionDirectory, result.ProjectPath),
                Resources = result.Resources,
                SuspectedResourceConflict = suspectedConflict,
            };

            if (result.Superseded || result.Cancelled)
            {
                _ = _settledProjects.Add(result.ProjectPath);
                _ = _liveByProject.Remove(result.ProjectPath);
                _ = _discoveredByProject.Remove(result.ProjectPath);
            }

            if (!result.Superseded && !result.Cancelled && result.Suites.Count > 0)
            {
                var projectId = TestProjectNames.IsProjectFile(result.ProjectPath)
                    ? TestProjectNames.ProjectId(_solutionDirectory, result.ProjectPath) : null;
                _liveByProject[result.ProjectPath] = result.Suites.Select(s => s with { ProjectId = projectId ?? s.ProjectId }).ToList();

                // The project's final results are the authority on what ran: drop its discovery
                // placeholders, whose listed names may not match the final identities.
                if (!result.Crashed)
                {
                    _ = _settledProjects.Add(result.ProjectPath);
                    _ = _discoveredByProject.Remove(result.ProjectPath);
                }
            }
        });
    }
}
