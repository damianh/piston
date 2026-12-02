// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

public sealed partial class PistonOrchestrator
{
    private TestRunRecord? GetActiveRun(string runId)
    {
        lock (_runRecordsLock)
        {
            return _activeRunViews.GetValueOrDefault(runId)?.CurrentRun;
        }
    }

    private bool UpdateActiveRun(string runId, Func<EngineSnapshot, EngineSnapshot> update)
    {
        var published = false;
        lock (_runRecordsLock)
        {
            if (!_activeRunViews.TryGetValue(runId, out var view)
                || view.CurrentRun?.ResetGeneration != _resetGeneration)
            {
                return false;
            }

            _activeRunViews[runId] = update(view);
            _state.UpdateSnapshot(snapshot =>
            {
                if (snapshot.CurrentRun is not { } current || !_activeRunViews.ContainsKey(current.RunId))
                {
                    return snapshot;
                }

                published = true;
                return RenderActiveRuns(snapshot);
            });
        }

        return published;
    }

    private void PublishActiveRun(TestRunRecord run, bool starting = false)
    {
        var published = false;
        lock (_runRecordsLock)
        {
            if (run.ResetGeneration != _resetGeneration)
            {
                return;
            }

            _state.UpdateSnapshot(snapshot =>
            {
                if (starting)
                {
                    var newerCurrent = snapshot.CurrentRun is { } current
                        && current.EngineInstanceId == run.EngineInstanceId && current.Sequence > run.Sequence;
                    var newerLast = snapshot.LastRun is { } last
                        && last.EngineInstanceId == run.EngineInstanceId && last.Sequence > run.Sequence;
                    if (newerCurrent || newerLast)
                    {
                        return snapshot;
                    }

                    _activeRunViews[run.RunId] = snapshot with { CurrentRun = run };
                }
                else if (_activeRunViews.TryGetValue(run.RunId, out var view))
                {
                    _activeRunViews[run.RunId] = view with { CurrentRun = run };
                }
                else
                {
                    return snapshot;
                }

                if (!starting && (snapshot.CurrentRun is not { } owner || !_activeRunViews.ContainsKey(owner.RunId)))
                {
                    return snapshot;
                }

                published = true;
                return RenderActiveRuns(snapshot);
            });
        }

        if (published)
        {
            _state.NotifyChanged();
        }
    }

    // Caller holds _runRecordsLock. Per-project overlays retain the process that is actually running,
    // even when a newer request for that project is waiting for its execution claim.
    private EngineSnapshot RenderActiveRuns(EngineSnapshot snapshot)
    {
        var focus = _activeRunViews.Values.MaxBy(view => view.CurrentRun!.Sequence)!;
        var rendered = snapshot with
        {
            CurrentRun = focus.CurrentRun,
            ActiveRuns = [.. _activeRunViews.Values.Select(view => view.CurrentRun!)
                .OrderByDescending(run => run.Sequence)],
            Phase = focus.Phase,
            AffectedProjects = focus.AffectedProjects,
            AffectedTestProjects = focus.AffectedTestProjects,
            LastBuild = focus.LastBuild,
            LastBuildDuration = focus.LastBuildDuration,
            TotalBuildProjects = focus.TotalBuildProjects,
            CompletedBuildProjects = focus.CompletedBuildProjects,
            LastBuiltProject = focus.LastBuiltProject,
            LastTestRunnerError = focus.LastTestRunnerError,
            CoverageImpactDetail = focus.CoverageImpactDetail,
            RetryStatus = focus.RetryStatus,
            ProjectStatuses = focus.ProjectStatuses,
            ProjectResourceWaits = focus.ProjectResourceWaits,
            InProgressSuites = focus.InProgressSuites,
            ProjectProgressCounts = focus.ProjectProgressCounts,
            TotalExpectedTests = focus.TotalExpectedTests,
            CompletedTests = focus.CompletedTests,
            TotalTestProjects = focus.TotalTestProjects,
            CompletedTestProjects = focus.CompletedTestProjects,
            LongestRunningTest = focus.LongestRunningTest,
        };

        var testing = _activeRunViews.Values.Where(view => view.Phase == PistonPhase.Testing).ToArray();
        if (testing.Length < 2)
        {
            if (testing.Length == 1 && !ReferenceEquals(testing[0], focus))
            {
                var view = testing[0];
                rendered = rendered with
                {
                    ProjectStatuses = view.ProjectStatuses,
                    ProjectResourceWaits = view.ProjectResourceWaits,
                    InProgressSuites = view.InProgressSuites,
                    ProjectProgressCounts = view.ProjectProgressCounts,
                    TotalExpectedTests = view.TotalExpectedTests,
                    CompletedTests = view.CompletedTests,
                    TotalTestProjects = view.TotalTestProjects,
                    CompletedTestProjects = view.CompletedTestProjects,
                    LongestRunningTest = view.LongestRunningTest,
                };
            }

            return rendered;
        }

        var owners = testing.SelectMany(view => view.ProjectStatuses.Select(pair => (pair.Key, pair.Value, View: view)))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Select(group => group.OrderBy(item => ProgressRank(item.Value))
                .ThenByDescending(item => item.View.CurrentRun!.Sequence).First())
            .ToArray();
        var statuses = owners.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var waits = new Dictionary<string, TestResourceWait>(StringComparer.Ordinal);
        var counts = new Dictionary<string, TestProjectProgressCount>(StringComparer.Ordinal);
        var suites = new List<TestSuite>();
        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(_solutionPath!))!;
        foreach (var owner in owners)
        {
            if (owner.View.ProjectResourceWaits.TryGetValue(owner.Key, out var wait))
            {
                waits[owner.Key] = wait;
            }
            if (owner.View.ProjectProgressCounts.TryGetValue(owner.Key, out var count))
            {
                counts[owner.Key] = count;
            }

            var projectId = TestProjectNames.ProjectId(solutionDirectory, owner.Key);
            suites.AddRange(owner.View.InProgressSuites.Where(suite => suite.Key == projectId));
        }

        var longest = testing.Select(view => view.LongestRunningTest)
            .OfType<RunningTest>()
            .Where(test => owners.Any(owner => owner.Key == test.ProjectPath
                && owner.View.LongestRunningTest == test))
            .MinBy(test => test.StartedAt);
        return rendered with
        {
            ProjectStatuses = statuses,
            ProjectResourceWaits = waits,
            InProgressSuites = suites,
            ProjectProgressCounts = counts,
            TotalExpectedTests = counts.Values.Sum(count => count.Expected),
            CompletedTests = counts.Values.Sum(count => count.Completed),
            TotalTestProjects = owners.Length,
            CompletedTestProjects = owners.Count(item => ProgressRank(item.Value) == 3),
            LongestRunningTest = longest,
        };
    }

    private static int ProgressRank(ProjectRunStatus status) => status switch
    {
        ProjectRunStatus.Running => 0,
        ProjectRunStatus.WaitingForResources => 1,
        ProjectRunStatus.Pending => 2,
        _ => 3,
    };

    // Caller holds _artifactPublicationLock. A later partial selection wins for its tests, while an
    // earlier full run can still supply the rest of the project. A later complete project wins entirely.
    private IReadOnlyList<TestSuite> MergeOrderedResults(
        IReadOnlyList<TestSuite> existing, IReadOnlyList<TestSuite> incoming,
        IReadOnlyList<ProjectTestResult> projects, string solutionDirectory, long sequence, bool fullRun)
    {
        var newerComplete = _completeProjectSequences
            .Where(item => item.Value > sequence).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var newerSuites = existing.Where(suite => suite.RunId is { } runId
            && _publishedRunSequences.GetValueOrDefault(runId) > sequence).ToArray();
        var candidates = incoming.Where(suite => !newerComplete.Contains(suite.Key)).ToArray();
        var mergeProjects = projects.Select(project =>
            TestProjectNames.IsProjectFile(project.ProjectPath)
                && newerComplete.Contains(TestProjectNames.ProjectId(solutionDirectory, project.ProjectPath))
                ? project with { Superseded = true }
                : project).ToArray();
        var merged = fullRun
            ? MergeUnfinishedFullRunResults(existing, candidates, mergeProjects, solutionDirectory)
            : MergeTestSuites(existing, candidates);
        return MergeTestSuites(merged, newerSuites);
    }

    private void RememberPublishedResults(
        IReadOnlyList<TestSuite> suites, IReadOnlyList<ProjectTestResult> projects, string solutionDirectory,
        TestRunRecord run, bool unfiltered)
    {
        _publishedRunSequences[run.RunId] = run.Sequence;
        foreach (var project in projects)
        {
            if (!TestProjectNames.IsProjectFile(project.ProjectPath))
            {
                continue;
            }

            var path = project.ProjectPath;
            _publishedProjectSequences[path] = Math.Max(_publishedProjectSequences.GetValueOrDefault(path), run.Sequence);
            if (unfiltered && ProjectRunCompleted(project))
            {
                var projectId = TestProjectNames.ProjectId(solutionDirectory, path);
                _completeProjectSequences[projectId] = Math.Max(
                    _completeProjectSequences.GetValueOrDefault(projectId), run.Sequence);
            }
        }

        var retained = suites.Select(suite => suite.RunId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var runId in _publishedRunSequences.Keys.Where(id => !retained.Contains(id)).ToArray())
        {
            _ = _publishedRunSequences.Remove(runId);
        }
    }
}
