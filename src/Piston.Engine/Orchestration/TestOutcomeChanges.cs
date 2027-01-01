// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

/// <summary>Which tests a run fixed and which it newly broke, compared with the results before it.</summary>
internal static class TestOutcomeChanges
{
    private sealed record Outcome(TestSuite Suite, TestResult Test, long Sequence);

    private static bool IsUnfinished(TestRunProjectOutcome project) =>
        project.Status is ProjectRunStatus.Superseded or ProjectRunStatus.Cancelled;

    private static bool HasUnfinishedSolutionTarget(TestRunRecord run) =>
        run.Projects.Any(project => IsUnfinished(project) && !TestProjectNames.IsProjectFile(project.ProjectPath));

    internal static bool AffectsAll(TestRunRecord run) =>
        run.IsFullScope && !run.Projects.Any(IsUnfinished);

    internal static bool Affects(TestRunRecord run, TestOutcomeReference outcome)
    {
        if (run.IsFullScope && !HasUnfinishedSolutionTarget(run)
            && !run.Projects.Any(project => project.ProjectId == outcome.ProjectId && IsUnfinished(project)))
        {
            return true;
        }

        return run.Suites.Where(suite => suite.Key == outcome.ProjectId).SelectMany(suite => suite.Tests)
            .Any(test => test.ResultKey == outcome.Key
                || test.TargetFramework is null && outcome.Key.StartsWith(test.FullyQualifiedName + " [", StringComparison.Ordinal)
                || test.TargetFramework is not null && outcome.Key == test.FullyQualifiedName);
    }

    /// <summary>
    /// Compares each test <paramref name="current"/> ran with its earlier result in <paramref name="previous"/>,
    /// matched by suite and result key (or, for a result without a target framework, by suite and name). Nothing is newly failing
    /// when there are no earlier results, so the first run doesn't report every failure as new.
    /// </summary>
    public static (IReadOnlyList<TestOutcomeReference> Fixed, IReadOnlyList<TestOutcomeReference> NewlyFailing) Compare(
        IReadOnlyList<TestSuite> previous, IReadOnlyList<TestSuite> current)
    {
        var before = new Dictionary<(string Suite, string Key), bool>();
        var beforeByName = new Dictionary<(string Suite, string Name), bool>();
        foreach (var suite in previous)
        {
            foreach (var test in suite.Tests)
            {
                var failed = test.Status == TestStatus.Failed;
                var key = (suite.Key, test.ResultKey);
                var name = (suite.Key, test.FullyQualifiedName);
                before[key] = failed || before.GetValueOrDefault(key);
                beforeByName[name] = failed || beforeByName.GetValueOrDefault(name);
            }
        }

        if (before.Count == 0)
        {
            return ([], []);
        }

        var fixedTests = new HashSet<TestOutcomeReference>();
        var newlyFailing = new HashSet<TestOutcomeReference>();
        var currentlyFailing = new HashSet<TestOutcomeReference>();
        foreach (var suite in current)
        {
            foreach (var test in suite.Tests)
            {
                bool? failedBefore = before.TryGetValue((suite.Key, test.ResultKey), out var f) ? f
                    : test.TargetFramework is null && beforeByName.TryGetValue((suite.Key, test.FullyQualifiedName), out var n) ? n
                    : null;
                if (test.Status == TestStatus.Passed && failedBefore == true)
                {
                    _ = fixedTests.Add(new(suite.Name, test.ResultKey) { ProjectId = suite.Key });
                }
                else if (test.Status == TestStatus.Failed)
                {
                    _ = currentlyFailing.Add(new(suite.Name, test.ResultKey) { ProjectId = suite.Key });
                    if (failedBefore != true)
                    {
                        _ = newlyFailing.Add(new(suite.Name, test.ResultKey) { ProjectId = suite.Key });
                    }
                }
            }
        }

        // Conflicting results for one project and result key are never a fix.
        fixedTests.ExceptWith(currentlyFailing);
        return (
            [.. fixedTests.OrderBy(t => t.ProjectId, StringComparer.Ordinal).ThenBy(t => t.Key, StringComparer.Ordinal)],
            [.. newlyFailing.OrderBy(t => t.ProjectId, StringComparer.Ordinal).ThenBy(t => t.Key, StringComparer.Ordinal)]);
    }

    /// <summary>
    /// Recomputes outcome changes in request order after a late run arrives. Results older than the supplied runs
    /// are unavailable; missing timeline entries therefore make comparisons unknown until a retained result
    /// establishes the test's baseline again.
    /// </summary>
    public static IReadOnlyList<TestRunRecord> Reconcile(
        IReadOnlyList<TestRunRecord> runs,
        IReadOnlyList<SessionTimelineEntry> timeline,
        int droppedTimelineRuns,
        long firstAffectedSequence,
        long resultsGeneration,
        IReadOnlyList<TestSuite>? restoredBaseline = null)
    {
        var runIds = runs.Select(run => run.RunId).ToHashSet(StringComparer.Ordinal);
        var missingResults = timeline
            .Where(entry => !runIds.Contains(entry.RunId)
                && (entry.Passed + entry.Failed + entry.Skipped > 0
                    || entry.IsFullScope && entry.Status is TestRunStatus.Completed or TestRunStatus.Incomplete))
            .ToArray();
        var outcomes = new Dictionary<(string Project, string Test), Outcome>();
        var completedBaselines = new Dictionary<string, long>(StringComparer.Ordinal);
        var reconciled = new Dictionary<string, TestRunRecord>(StringComparer.Ordinal);
        var earliestTimelineSequence = timeline.Count > 0 ? timeline.Min(entry => entry.Sequence) : long.MinValue;
        var lateRun = runs.FirstOrDefault(run => run.Sequence == firstAffectedSequence && run.ResultsGeneration == resultsGeneration);
        var lateTests = lateRun?.Suites.SelectMany(suite =>
            suite.Tests.Select(test => (Project: suite.Key, Test: test))).ToArray() ?? [];
        var lateKeys = lateTests.Select(item => (item.Project, item.Test.ResultKey)).ToHashSet();
        var lateNames = lateTests.Select(item => (item.Project, item.Test.FullyQualifiedName)).ToHashSet();
        var lateWithoutFramework = lateTests.Where(item => item.Test.TargetFramework is null)
            .Select(item => (item.Project, item.Test.FullyQualifiedName)).ToHashSet();
        var unfinishedProjects = lateRun?.Projects
            .Where(project => project.Status is ProjectRunStatus.Superseded or ProjectRunStatus.Cancelled)
            .Select(project => project.ProjectId).ToHashSet(StringComparer.Ordinal) ?? [];

        bool IsAffected(string project, TestResult test) =>
            lateRun is { IsFullScope: true } && !HasUnfinishedSolutionTarget(lateRun) && !unfinishedProjects.Contains(project)
            || lateKeys.Contains((project, test.ResultKey))
            || lateWithoutFramework.Contains((project, test.FullyQualifiedName))
            || test.TargetFramework is null && lateNames.Contains((project, test.FullyQualifiedName));

        if (resultsGeneration == 0)
        {
            foreach (var suite in restoredBaseline ?? [])
            {
                foreach (var test in suite.Tests)
                {
                    outcomes[(suite.Key, test.ResultKey)] = new Outcome(suite, test, long.MinValue);
                }
            }
        }

        foreach (var run in runs.Where(run => run.ResultsGeneration == resultsGeneration).OrderBy(run => run.Sequence))
        {
            var previous = ToSuites(outcomes);
            var previousOutcomes = outcomes.ToDictionary(pair => pair.Key, pair => pair.Value);
            var previousByName = outcomes.Values
                .GroupBy(outcome => (outcome.Suite.Key, outcome.Test.FullyQualifiedName))
                .ToDictionary(group => group.Key, group => group.Min(outcome => outcome.Sequence));
            var unknownBefore = long.MinValue;
            foreach (var entry in missingResults.Where(entry =>
                entry.ResultsGeneration == run.ResultsGeneration && entry.Sequence < run.Sequence))
            {
                unknownBefore = Math.Max(unknownBefore, entry.Sequence);
            }

            var droppedEarlier = droppedTimelineRuns > 0
                && timeline.Any(entry => entry.ResultsGeneration == run.ResultsGeneration && entry.Sequence < run.Sequence);
            if (droppedEarlier)
            {
                unknownBefore = Math.Max(unknownBefore, earliestTimelineSequence);
            }
            var unknown = new HashSet<(string Project, string Test)>();
            var incomingKeys = run.Suites
                .SelectMany(suite => suite.Tests.Select(test => (suite.Key, test.ResultKey)))
                .ToHashSet();
            foreach (var suite in run.Suites)
            {
                foreach (var test in suite.Tests)
                {
                    if (test.Status is not (TestStatus.Passed or TestStatus.Failed))
                    {
                        continue;
                    }

                    var key = (suite.Key, test.ResultKey);
                    if (outcomes.TryGetValue(key, out var previousOutcome))
                    {
                        if (previousOutcome.Sequence < unknownBefore)
                        {
                            _ = unknown.Add(key);
                        }
                    }
                    else if (test.TargetFramework is null
                        && previousByName.TryGetValue((suite.Key, test.FullyQualifiedName), out var oldestMatch))
                    {
                        if (oldestMatch < unknownBefore)
                        {
                            _ = unknown.Add(key);
                        }
                    }
                    else if (unknownBefore > completedBaselines.GetValueOrDefault(suite.Key, long.MinValue))
                    {
                        _ = unknown.Add(key);
                    }
                }
            }

            IReadOnlyList<TestSuite> current;
            if (run.IsFullScope && (run.Suites.Count > 0
                || run.Status is TestRunStatus.Completed or TestRunStatus.Incomplete
                || run.Projects.Any(project => project.Status == ProjectRunStatus.Completed)))
            {
                var preservesAll = HasUnfinishedSolutionTarget(run);
                foreach (var project in run.Projects.Where(project => project.Status == ProjectRunStatus.Completed && !preservesAll))
                {
                    completedBaselines[project.ProjectId] = run.Sequence;
                }

                var unfinished = run.Projects
                    .Where(project => project.Status is ProjectRunStatus.Superseded or ProjectRunStatus.Cancelled)
                    .Select(project => project.ProjectId)
                    .ToHashSet(StringComparer.Ordinal);
                current = preservesAll
                    ? PistonOrchestrator.MergeTestSuites(previous, run.Suites)
                    : [.. previous.Where(suite => unfinished.Contains(suite.Key)), .. run.Suites];
            }
            else
            {
                current = PistonOrchestrator.MergeTestSuites(previous, run.Suites);
            }
            var (fixedTests, newlyFailing) = Compare(previous, current);
            var affectedKeys = run.Sequence == firstAffectedSequence || run.NoEarlierResults && previous.Any(suite => suite.Tests.Count > 0)
                ? incomingKeys
                : run.Suites.SelectMany(suite => suite.Tests
                    .Where(test => IsAffected(suite.Key, test))
                    .Select(test => (suite.Key, test.ResultKey))).ToHashSet();
            var fixedKnown = run.FixedTests.Where(test => !affectedKeys.Contains((test.ProjectId, test.Key)))
                .Concat(fixedTests.Where(test => affectedKeys.Contains((test.ProjectId, test.Key))
                    && !unknown.Contains((test.ProjectId, test.Key))))
                .Distinct().OrderBy(test => test.ProjectId, StringComparer.Ordinal).ThenBy(test => test.Key, StringComparer.Ordinal).ToArray();
            var newlyFailingKnown = run.NewlyFailingTests.Where(test => !affectedKeys.Contains((test.ProjectId, test.Key)))
                .Concat(newlyFailing.Where(test => affectedKeys.Contains((test.ProjectId, test.Key))
                    && !unknown.Contains((test.ProjectId, test.Key))))
                .Distinct().OrderBy(test => test.ProjectId, StringComparer.Ordinal).ThenBy(test => test.Key, StringComparer.Ordinal).ToArray();
            var hasResults = run.Tests.Any();
            var unknownComparison = unknown.Overlaps(affectedKeys);
            var noEarlierResults = (!previous.Any(suite => suite.Tests.Count > 0) && hasResults) || unknownComparison;
            if (affectedKeys.Count == 0)
            {
                noEarlierResults = run.NoEarlierResults;
            }

            outcomes.Clear();
            foreach (var suite in current)
            {
                foreach (var test in suite.Tests)
                {
                    var key = (suite.Key, test.ResultKey);
                    var outcomeSequence = incomingKeys.Contains(key)
                        ? run.Sequence
                        : previousOutcomes.TryGetValue(key, out var previousOutcome)
                            ? previousOutcome.Sequence
                            : run.Sequence;
                    if (!outcomes.TryGetValue(key, out var existingOutcome)
                        || test.Status == TestStatus.Failed && existingOutcome.Test.Status != TestStatus.Failed)
                    {
                        outcomes[key] = new Outcome(suite, test, outcomeSequence);
                    }
                }
            }

            var affected = run.Sequence >= firstAffectedSequence && run.ResultsGeneration == resultsGeneration;
            reconciled[run.RunId] = !affected || run.NoEarlierResults == noEarlierResults
                && run.FixedTests.SequenceEqual(fixedKnown)
                && run.NewlyFailingTests.SequenceEqual(newlyFailingKnown)
                    ? run
                    : run with
                    {
                        FixedTests = fixedKnown,
                        NewlyFailingTests = newlyFailingKnown,
                        NoEarlierResults = noEarlierResults,
                    };
        }

        return [.. runs.Select(run => reconciled.GetValueOrDefault(run.RunId, run))];
    }

    private static IReadOnlyList<TestSuite> ToSuites(
        IReadOnlyDictionary<(string Project, string Test), Outcome> outcomes) =>
        [.. outcomes
            .GroupBy(pair => pair.Key.Project, StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.First().Value.Suite;
                return new TestSuite(first.Name, [.. group.Select(pair => pair.Value.Test)],
                    first.Timestamp, first.TotalDuration)
                {
                    ProjectId = first.ProjectId,
                };
            })];
}
