// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Runtime.ExceptionServices;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

// Opt-in retries of a run's failed tests: re-runs only the failed tests, against the same build and without
// coverage, so a test that fails and then passes is evidence of flakiness. Retries run before the run's
// post-run source fingerprint, so every attempt belongs to the run.
public sealed partial class PistonOrchestrator
{
    /// <summary>A run with more failed tests than this is not retried: so many failures are likely a real breakage.</summary>
    public const int MaxRetriedFailures = 20;

    /// <summary>How many times a run re-runs its failed tests; 0 turns retries off.</summary>
    internal int RetryFailedTests { get; set; }

    /// <summary>
    /// Re-runs the failed tests up to <see cref="RetryFailedTests"/> times, stopping for each test once it passes.
    /// Returns the suites with each retried test's last attempt as its result and its earlier attempts in
    /// <see cref="TestResult.Attempts"/>, and why retries were skipped, if they were.
    /// </summary>
    /// <param name="targets">The run's test targets; null when the run targeted the solution.</param>
    /// <exception cref="OperationCanceledException">The run was cancelled while retrying.</exception>
    private async Task<(IReadOnlyList<TestSuite> Suites, string? SkippedReason,
        IReadOnlyDictionary<string, ProjectRunStatus> Interrupted)> RetryFailedTestsAsync(
        string runId,
        string solutionPath,
        IReadOnlyList<string>? targets,
        IReadOnlyList<TestSuite> suites,
        IReadOnlyList<ProjectTestResult> projects,
        CancellationToken ct,
        Scheduling.WorkLane lane,
        bool automatic,
        Scheduling.WorkOrigin origin,
        IReadOnlyDictionary<string, Scheduling.WorkInputStamp> projectInputStamps,
        long inputGeneration,
        Scheduling.WorkId? priorityCoordinator)
    {
        var limit = RetryFailedTests;
        if (limit <= 0)
        {
            return (suites, null, new Dictionary<string, ProjectRunStatus>());
        }

        var (failing, reasons) = RetryPolicy.Plan(solutionPath, targets, suites, projects, MaxRetriedFailures);
        if (failing.Count == 0)
        {
            return (suites, Join(reasons), new Dictionary<string, ProjectRunStatus>());
        }

        var log = DiagnosticLog.Instance;
        var current = new Dictionary<TestResult, TestResult>(ReferenceEqualityComparer.Instance);
        var earlier = new Dictionary<TestResult, List<TestAttempt>>(ReferenceEqualityComparer.Instance);
        var unretriable = new HashSet<TestResult>(ReferenceEqualityComparer.Instance);
        var interrupted = new Dictionary<string, ProjectRunStatus>(StringComparer.Ordinal);
        var running = new Dictionary<Task<RetryExecution>, int>();
        ExceptionDispatchInfo? retryFailure = null;
        foreach (var (_, _, failed) in failing)
        {
            foreach (var (_, test) in failed)
            {
                current[test] = test;
            }
        }

        EngineSnapshot retryView;
        lock (_runRecordsLock)
        {
            retryView = _activeRunViews.GetValueOrDefault(runId) ?? _state.Snapshot;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var resourceState = new SecondaryResourceState(
            _state, retryView, update => UpdateActiveRun(runId, update));
        using var serial = _testRunner is ScheduledTestRunnerService ? null : new SemaphoreSlim(1, 1);
        try
        {
            foreach (var group in failing)
            {
                Enqueue(group, 1);
            }

            while (running.Count > 0)
            {
                var pendingCount = failing.Sum(group => group.Failed.Count(f =>
                    !unretriable.Contains(f.Test) && current[f.Test].Status == TestStatus.Failed));
                var retryStatus = $"Retrying {pendingCount} failed test(s), up to {limit} attempt(s)";
                if (UpdateActiveRun(runId, snapshot => snapshot with { RetryStatus = retryStatus }))
                {
                    _state.NotifyChanged();
                }
                log?.Write("Orchestrator", retryStatus);

                var completedTask = await Task.WhenAny(running.Keys).ConfigureAwait(false);
                var attempt = running[completedTask];
                _ = running.Remove(completedTask);
                RetryExecution execution;
                try
                {
                    execution = await completedTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && retryFailure is not null)
                {
                    retryFailure.Throw();
                    throw;
                }
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var failed = execution.Group.Failed;
                    var result = execution.Result;
                    var completed = execution.Completed;

                    var assessment = RetryPolicy.Assess(execution.Group, result, completed);
                    if (assessment.SkippedReason is { } skippedReason)
                    {
                        foreach (var project in assessment.Interrupted)
                        {
                            interrupted[project.ProjectPath] = project.Superseded
                                ? ProjectRunStatus.Superseded : ProjectRunStatus.Cancelled;
                        }
                        unretriable.UnionWith(failed.Select(f => f.Test));
                        AddReason(reasons, skippedReason);
                    }
                    else
                    {
                        // Only a result that alone matches the failed test's suite, name and framework counts: a retry
                        // reporting the test twice, or without the framework of a multi-targeted test, is ambiguous.
                        result = result with
                        {
                            Suites = ArtifactStore?.Retain(runId, result.Suites) ?? result.Suites,
                        };
                        var byKey = RetryPolicy.Match(result.Suites);
                        foreach (var (suite, original) in failed)
                        {
                            if (!byKey.TryGetValue((suite, original.ResultKey), out var next))
                            {
                                _ = unretriable.Add(original);
                                AddReason(reasons, "A retry did not report some failed tests unambiguously, so they were not retried again.");
                                continue;
                            }

                            var previous = current[original];
                            (earlier.TryGetValue(original, out var list) ? list : earlier[original] = [])
                                .Add(new TestAttempt(previous.Status, previous.Duration, previous.ErrorMessage, previous.StackTrace));
                            current[original] = next;
                        }
                    }
                }
                finally
                {
                    CleanUpRunnerTemporaryDirectories(execution.Result.Projects);
                }

                if (attempt < limit)
                {
                    Enqueue(execution.Group, attempt + 1);
                }
                else
                {
                    unretriable.UnionWith(execution.Group.Failed
                        .Where(f => current[f.Test].Status == TestStatus.Failed)
                        .Select(f => f.Test));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Write("Orchestrator", $"Retrying failed tests stopped: {ex.GetType().Name}: {ex.Message}");
            AddReason(reasons, $"Retrying stopped after an error: {ex.Message}");
        }
        finally
        {
            if (running.Count > 0)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await ((Task)Task.WhenAll(running.Keys)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                foreach (var task in running.Keys.Where(task => task.Status == TaskStatus.RanToCompletion))
                {
                    CleanUpRunnerTemporaryDirectories(task.Result.Result.Projects);
                }
            }

            if (UpdateActiveRun(runId, snapshot => snapshot with { RetryStatus = null }))
            {
                _state.NotifyChanged();
            }
        }

        if (earlier.Count == 0)
        {
            return (suites, Join(reasons), interrupted);
        }

        return ([.. suites.Select(s => s with
        {
            Tests = [.. s.Tests.Select(t => earlier.TryGetValue(t, out var attempts)
                ? current[t] with { Attempts = attempts }
                : t)],
        })], Join(reasons), interrupted);

        void Enqueue(RetryGroup previous, int attempt)
        {
            var group = previous with
            {
                Failed = [.. previous.Failed.Where(f =>
                    !unretriable.Contains(f.Test) && current[f.Test].Status == TestStatus.Failed)],
            };
            if (group.Failed.Count == 0)
            {
                return;
            }

            string? filter;
            try
            {
                filter = TestSelectionFilter.Build(
                    [.. group.Failed.Select(f => f.Test.FullyQualifiedName).Distinct(StringComparer.Ordinal)],
                    group.Suites.SelectMany(s => s.Tests));
            }
            catch (ArgumentException ex)
            {
                log?.Write("Orchestrator", $"Not retrying: {ex.Message}");
                filter = null;
            }

            if (filter is null)
            {
                unretriable.UnionWith(group.Failed.Select(f => f.Test));
                AddReason(reasons, "Some failed tests could not be selected by a filter, so they were not retried.");
                return;
            }

            running.Add(RunGroupAsync(group, filter, attempt), attempt);
        }

        async Task<RetryExecution> RunGroupAsync(RetryGroup group, string filter, int attempt)
        {
            var entered = false;
            try
            {
                if (serial is not null)
                {
                    await serial.WaitAsync(stop.Token).ConfigureAwait(false);
                    entered = true;
                }

                var completed = new List<ProjectTestResult>();
                var result = await RunSecondaryTestsAsync(
                    solutionPath, group.Targets, filter, collectCoverage: false, p =>
                    {
                        lock (completed)
                        {
                            completed.Add(p);
                        }
                    }, stop.Token, resourceState, lane: lane, automatic: automatic, origin: origin, attempt: attempt,
                    projectInputStamps: projectInputStamps, inputGeneration: inputGeneration,
                    priorityCoordinator: priorityCoordinator)
                    .ConfigureAwait(false);
                if (stop.IsCancellationRequested)
                {
                    CleanUpRunnerTemporaryDirectories(result.Projects);
                    stop.Token.ThrowIfCancellationRequested();
                }

                return new RetryExecution(group, result, completed);
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException)
                {
                    _ = Interlocked.CompareExchange(ref retryFailure, ExceptionDispatchInfo.Capture(ex), null);
                }

                stop.Cancel();
                throw;
            }
            finally
            {
                if (entered)
                {
                    _ = serial!.Release();
                }
            }
        }
    }

    private sealed record RetryExecution(
        RetryGroup Group, TestRunResult Result, IReadOnlyList<ProjectTestResult> Completed);

    private static void AddReason(List<string> reasons, string reason)
    {
        if (!reasons.Contains(reason, StringComparer.Ordinal))
        {
            reasons.Add(reason);
        }
    }

    private static string? Join(List<string> reasons) => reasons.Count == 0 ? null : string.Join(" ", reasons);
}
