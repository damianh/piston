// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class TestOutcomeChangesTests
{
    private static TestResult Test(string name, TestStatus status, string? framework = null) =>
        new(name, name, status, TimeSpan.Zero, null, null, null, null) { TargetFramework = framework };

    private static IReadOnlyList<TestSuite> Suites(params TestResult[] tests) =>
        [new TestSuite("Tests", tests, DateTimeOffset.UnixEpoch, TimeSpan.Zero)];

    private static TestRunRecord Run(string id, long sequence, TestStatus status, bool noEarlierResults = false) =>
        new()
        {
            RunId = id,
            EngineInstanceId = "engine",
            Sequence = sequence,
            Trigger = TestRunTrigger.Startup,
            RequestedAt = DateTimeOffset.UnixEpoch.AddMinutes(sequence),
            Suites = Suites(Test("A.Fails", status)),
            NoEarlierResults = noEarlierResults,
        };

    [Fact]
    public void ReportsFixedAndNewlyFailingTests()
    {
        var previous = Suites(
            Test("A.Fixed", TestStatus.Failed),
            Test("A.StillFailing", TestStatus.Failed),
            Test("A.Broke", TestStatus.Passed),
            Test("A.StillPassing", TestStatus.Passed),
            Test("A.NotRerun", TestStatus.Failed));
        var current = Suites(
            Test("A.Fixed", TestStatus.Passed),
            Test("A.StillFailing", TestStatus.Failed),
            Test("A.Broke", TestStatus.Failed),
            Test("A.StillPassing", TestStatus.Passed),
            Test("A.NewAndFailing", TestStatus.Failed),
            Test("A.NewAndPassing", TestStatus.Passed));

        var (fixedTests, newlyFailing) = TestOutcomeChanges.Compare(previous, current);

        Assert.Equal([new("Tests", "A.Fixed")], fixedTests);
        Assert.Equal([new("Tests", "A.Broke"), new("Tests", "A.NewAndFailing")], newlyFailing);
    }

    [Fact]
    public void ReportsNothingWithoutEarlierResults()
    {
        var (fixedTests, newlyFailing) = TestOutcomeChanges.Compare([], Suites(Test("A.Fails", TestStatus.Failed)));

        Assert.Empty(fixedTests);
        Assert.Empty(newlyFailing);
    }

    [Fact]
    public void Late_earlier_pass_reconciles_newer_failure()
    {
        var newer = Run("newer", 2, TestStatus.Failed, noEarlierResults: true);
        var older = Run("older", 1, TestStatus.Passed, noEarlierResults: true);

        var reconciled = TestOutcomeChanges.Reconcile([newer, older],
            [SessionTimelineEntry.From(newer, false)], droppedTimelineRuns: 0,
            firstAffectedSequence: older.Sequence, resultsGeneration: older.ResultsGeneration);

        var reconciledNewer = Assert.Single(reconciled, run => run.RunId == newer.RunId);
        Assert.False(reconciledNewer.NoEarlierResults);
        Assert.Equal([new("Tests", "A.Fails")], reconciledNewer.NewlyFailingTests);
        Assert.Empty(reconciledNewer.FixedTests);
    }

    [Fact]
    public void Late_earlier_failure_reconciles_newer_fix()
    {
        var newer = Run("newer", 2, TestStatus.Passed, noEarlierResults: true);
        var older = Run("older", 1, TestStatus.Failed, noEarlierResults: true);

        var reconciled = TestOutcomeChanges.Reconcile([newer, older],
            [SessionTimelineEntry.From(newer, false)], droppedTimelineRuns: 0,
            firstAffectedSequence: older.Sequence, resultsGeneration: older.ResultsGeneration);

        var reconciledNewer = Assert.Single(reconciled, run => run.RunId == newer.RunId);
        Assert.False(reconciledNewer.NoEarlierResults);
        Assert.Empty(reconciledNewer.NewlyFailingTests);
        Assert.Equal([new("Tests", "A.Fails")], reconciledNewer.FixedTests);
    }

    [Fact]
    public void Reconcile_does_not_restore_tests_removed_by_an_intervening_full_run()
    {
        var older = Run("older", 1, TestStatus.Failed);
        var full = Run("full", 2, TestStatus.Passed) with
        {
            Scope = TestRunScope.Full,
            Suites = Suites(Test("B.Other", TestStatus.Passed)),
        };
        var newer = Run("newer", 3, TestStatus.Failed);

        var reconciled = TestOutcomeChanges.Reconcile([older, full, newer], [], 0, 1, 0);

        Assert.Equal([new("Tests", "A.Fails")], reconciled[2].NewlyFailingTests);
    }

    [Fact]
    public void Reconcile_preserves_results_for_superseded_projects_in_a_full_run()
    {
        var older = Run("older", 1, TestStatus.Failed);
        var full = Run("full", 2, TestStatus.Passed) with
        {
            Scope = TestRunScope.Full,
            Projects = [new TestRunProjectOutcome("Tests.csproj", ProjectRunStatus.Superseded, 0) { ProjectId = "Tests" }],
            Suites = [new TestSuite("Other", [Test("B.Other", TestStatus.Passed)], DateTimeOffset.UnixEpoch, TimeSpan.Zero)],
        };
        var newer = Run("newer", 3, TestStatus.Passed);

        var reconciled = TestOutcomeChanges.Reconcile([older, full, newer], [], 0, 1, 0);

        Assert.Equal([new("Tests", "A.Fails")], reconciled[2].FixedTests);
    }

    [Theory]
    [InlineData(ProjectRunStatus.Cancelled)]
    [InlineData(ProjectRunStatus.Superseded)]
    public void Interrupted_solution_target_preserves_unrelated_suites(ProjectRunStatus status)
    {
        var older = Run("older", 1, TestStatus.Failed);
        var full = Run("full", 2, TestStatus.Passed) with
        {
            Scope = TestRunScope.Full,
            Projects = [new TestRunProjectOutcome("solution.slnx", status, 0)],
            Suites = Suites(Test("B.Other", TestStatus.Passed)),
        };
        var newer = Run("newer", 3, TestStatus.Passed);

        var reconciled = TestOutcomeChanges.Reconcile([older, full, newer], [], 0, 1, 0);

        Assert.Equal([new("Tests", "A.Fails")], reconciled[2].FixedTests);
        Assert.False(TestOutcomeChanges.Affects(full, new("Tests", "A.Fails")));
        Assert.True(TestOutcomeChanges.Affects(full, new("Tests", "B.Other")));
    }

    [Fact]
    public void Interrupted_solution_target_preserves_unrelated_evicted_outcomes()
    {
        var omitted = Run("omitted", 1, TestStatus.Failed);
        var late = Run("late", 2, TestStatus.Passed) with
        {
            Scope = TestRunScope.Full,
            Projects = [new TestRunProjectOutcome("solution.slnx", ProjectRunStatus.Cancelled, 0)],
            Suites = Suites(Test("B.Other", TestStatus.Passed)),
        };
        var newer = Run("newer", 3, TestStatus.Passed) with { FixedTests = [new("Tests", "A.Fails")] };

        var reconciled = TestOutcomeChanges.Reconcile([late, newer],
            [SessionTimelineEntry.From(omitted, false), SessionTimelineEntry.From(newer, false)], 0, 2, 0);

        Assert.Equal([new("Tests", "A.Fails")], reconciled[1].FixedTests);
    }

    [Fact]
    public void Missing_earlier_run_makes_unavailable_comparison_unknown()
    {
        var omitted = Run("omitted", 1, TestStatus.Passed);
        var retained = Run("retained", 2, TestStatus.Failed);

        var reconciled = TestOutcomeChanges.Reconcile([retained],
            [SessionTimelineEntry.From(omitted, false), SessionTimelineEntry.From(retained, false)],
            droppedTimelineRuns: 0, firstAffectedSequence: retained.Sequence,
            resultsGeneration: retained.ResultsGeneration);

        Assert.True(Assert.Single(reconciled).NoEarlierResults);
        Assert.Empty(Assert.Single(reconciled).NewlyFailingTests);
    }

    [Theory]
    [InlineData(1, null, false)]
    [InlineData(1, "net10.0", false)]
    [InlineData(4, null, true)]
    [InlineData(4, "net10.0", true)]
    public void Dropped_history_makes_only_older_matching_baselines_unknown(long baselineSequence, string? framework, bool known)
    {
        var baseline = Run("baseline", baselineSequence, TestStatus.Failed) with
        {
            Suites = Suites(Test("A.Fails", TestStatus.Failed, "net10.0")),
        };
        var retained = Run("retained", 3, TestStatus.Passed) with { Suites = Suites(Test("B.Other", TestStatus.Passed)) };
        var newer = Run("newer", 5, TestStatus.Passed) with { Suites = Suites(Test("A.Fails", TestStatus.Passed, framework)) };

        var reconciled = TestOutcomeChanges.Reconcile([baseline, retained, newer],
            [SessionTimelineEntry.From(retained, false), SessionTimelineEntry.From(newer, false)],
            droppedTimelineRuns: 1, firstAffectedSequence: baseline.Sequence, resultsGeneration: 0);

        Assert.Equal(!known, reconciled[2].NoEarlierResults);
        if (known)
        {
            Assert.Equal([new("Tests", framework is null ? "A.Fails" : "A.Fails [net10.0]")], reconciled[2].FixedTests);
        }
        else
        {
            Assert.Empty(reconciled[2].FixedTests);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Completed_full_project_establishes_absence_after_missing_history(bool dropped)
    {
        var omitted = Run("omitted", 1, TestStatus.Failed);
        var full = Run("full", 2, TestStatus.Passed) with
        {
            Scope = TestRunScope.Full,
            Projects = [new TestRunProjectOutcome("Tests.csproj", ProjectRunStatus.Completed, 0) { ProjectId = "Tests" }],
            Suites = Suites(Test("B.Other", TestStatus.Passed)),
        };
        var newer = Run("newer", 3, TestStatus.Failed);
        var timeline = dropped
            ? new[] { SessionTimelineEntry.From(full, false), SessionTimelineEntry.From(newer, false) }
            : new[] { SessionTimelineEntry.From(omitted, false), SessionTimelineEntry.From(full, false), SessionTimelineEntry.From(newer, false) };

        var reconciled = TestOutcomeChanges.Reconcile([full, newer], timeline, dropped ? 1 : 0, 2, 0);

        Assert.False(reconciled[1].NoEarlierResults);
        Assert.Equal([new("Tests", "A.Fails")], reconciled[1].NewlyFailingTests);
    }

    [Theory]
    [InlineData(ProjectRunStatus.Cancelled, false)]
    [InlineData(ProjectRunStatus.Failed, false)]
    [InlineData(ProjectRunStatus.Completed, true)]
    public void Missing_history_after_or_without_a_completed_project_baseline_is_unknown(ProjectRunStatus status, bool missingAfter)
    {
        var full = Run("full", 2, TestStatus.Passed) with
        {
            Scope = TestRunScope.Full,
            Projects = [new TestRunProjectOutcome("Tests.csproj", status, 0) { ProjectId = "Tests" }],
            Suites = Suites(Test("B.Other", TestStatus.Passed)),
        };
        var omitted = Run("omitted", missingAfter ? 3 : 1, TestStatus.Failed);
        var newer = Run("newer", 4, TestStatus.Failed);

        var reconciled = TestOutcomeChanges.Reconcile([full, newer],
            [SessionTimelineEntry.From(omitted, false), SessionTimelineEntry.From(full, false), SessionTimelineEntry.From(newer, false)],
            0, 4, 0);

        Assert.True(reconciled[1].NoEarlierResults);
        Assert.Empty(reconciled[1].NewlyFailingTests);
    }

    [Fact]
    public void Reconcile_preserves_unrelated_changes_when_earlier_results_were_evicted()
    {
        var omitted = Run("omitted", 1, TestStatus.Failed);
        var late = Run("late", 2, TestStatus.Passed) with { Suites = Suites(Test("B.Other", TestStatus.Passed)) };
        var newer = Run("newer", 3, TestStatus.Passed) with { FixedTests = [new("Tests", "A.Fails")] };

        var reconciled = TestOutcomeChanges.Reconcile([late, newer],
            [SessionTimelineEntry.From(omitted, false), SessionTimelineEntry.From(newer, false)], 0, 2, 0);

        Assert.Equal([new("Tests", "A.Fails")], reconciled[1].FixedTests);
        Assert.False(reconciled[1].NoEarlierResults);
    }

    [Fact]
    public void Reconcile_matches_frameworkless_test_to_a_retained_framework_result()
    {
        var omitted = Run("omitted", 1, TestStatus.Passed);
        var late = Run("late", 2, TestStatus.Failed) with { Suites = Suites(Test("A.Fails", TestStatus.Failed, "net10.0")) };
        var newer = Run("newer", 3, TestStatus.Passed);

        var reconciled = TestOutcomeChanges.Reconcile([late, newer],
            [SessionTimelineEntry.From(omitted, false), SessionTimelineEntry.From(newer, false)], 0, 2, 0);

        Assert.Equal([new("Tests", "A.Fails")], reconciled[1].FixedTests);
        Assert.False(reconciled[1].NoEarlierResults);
    }

    [Fact]
    public void Reconcile_retains_restored_results_replaced_by_a_newer_run()
    {
        var restored = Suites(Test("A.Fails", TestStatus.Failed));
        var late = Run("late", 1, TestStatus.Passed) with { Suites = Suites(Test("B.Other", TestStatus.Passed)) };
        var newer = Run("newer", 2, TestStatus.Passed) with { FixedTests = [new("Tests", "A.Fails")] };

        var reconciled = TestOutcomeChanges.Reconcile([late, newer],
            [SessionTimelineEntry.From(newer, false)], 0, 1, 0, restored);

        Assert.Equal([new("Tests", "A.Fails")], reconciled[1].FixedTests);
    }

    [Fact]
    public void Reclassified_timeline_history_remains_bounded()
    {
        var run = Run("run", 1, TestStatus.Failed);
        var classifications = Enumerable.Range(0, SessionTimelineEntry.MaxListItems + 1)
            .Select(i => new FailureClassification("Tests", $"Test{i}", FailureKind.Unknown, "Unknown"))
            .ToArray();
        var entry = PistonOrchestrator.UpdateTimelineHistory(SessionTimelineEntry.From(run, true), run.RunId,
            true, new HashSet<string> { run.RunId },
            new Dictionary<string, IReadOnlyList<FailureClassification>> { [run.RunId] = classifications });

        Assert.Equal(SessionTimelineEntry.MaxListItems, entry.FailureClassifications.Count);
    }

    [Fact]
    public void Late_cancelled_run_without_results_does_not_trigger_reconciliation()
    {
        var late = Run("late", 1, TestStatus.Failed) with { Status = TestRunStatus.Cancelled, Suites = [] };
        var newer = Run("newer", 2, TestStatus.Passed) with { Status = TestRunStatus.Completed };
        var snapshot = new EngineSnapshot { RecentRuns = [newer], SessionTimeline = [SessionTimelineEntry.From(newer, false)] };

        Assert.False(PistonOrchestrator.ShouldReconcile(late, false, snapshot));
        Assert.True(PistonOrchestrator.ShouldReconcile(late, true, snapshot));
    }

    [Theory]
    [InlineData(TestRunStatus.Cancelled)]
    [InlineData(TestRunStatus.BuildFailed)]
    public void Nonpublishing_newer_runs_do_not_trigger_reconciliation(TestRunStatus status)
    {
        var late = Run("late", 1, TestStatus.Passed);
        var newer = Run("newer", 2, TestStatus.Passed) with { Status = status, Suites = [] };
        var snapshot = new EngineSnapshot { RecentRuns = [newer], SessionTimeline = [SessionTimelineEntry.From(newer, false)] };

        Assert.False(PistonOrchestrator.ShouldReconcile(late, true, snapshot));
        newer = newer with { Status = TestRunStatus.Completed, Scope = TestRunScope.Full };
        snapshot = snapshot with { RecentRuns = [newer], SessionTimeline = [SessionTimelineEntry.From(newer, false)] };
        Assert.True(PistonOrchestrator.ShouldReconcile(late, true, snapshot));
        Assert.False(PistonOrchestrator.ShouldReconcile(late with { ResultsGeneration = 1 }, true, snapshot));
    }

    [Fact]
    public void Evicted_empty_full_publication_makes_later_comparison_unknown()
    {
        var older = Run("older", 1, TestStatus.Failed);
        var omitted = Run("omitted", 2, TestStatus.Passed) with
        {
            Status = TestRunStatus.Completed,
            Scope = TestRunScope.Full,
            Suites = [],
        };
        var newer = Run("newer", 3, TestStatus.Passed);

        var reconciled = TestOutcomeChanges.Reconcile([older, newer],
            [SessionTimelineEntry.From(omitted, false), SessionTimelineEntry.From(newer, false)], 0, 1, 0);

        Assert.True(reconciled[1].NoEarlierResults);
        Assert.Empty(reconciled[1].FixedTests);
    }

    [Fact]
    public void Reconcile_ignores_interleaved_result_generations()
    {
        var older = Run("older", 1, TestStatus.Passed) with { ResultsGeneration = 1 };
        var other = Run("other", 2, TestStatus.Passed) with { ResultsGeneration = 0 };
        var newer = Run("newer", 3, TestStatus.Failed, noEarlierResults: true) with { ResultsGeneration = 1 };

        var reconciled = TestOutcomeChanges.Reconcile([older, other, newer], [], 0, 1, 1);

        Assert.Same(other, reconciled[1]);
        Assert.False(reconciled[2].NoEarlierResults);
        Assert.Equal([new("Tests", "A.Fails")], reconciled[2].NewlyFailingTests);
    }

    [Fact]
    public void Published_incomplete_full_run_replaces_previous_results()
    {
        var older = Run("older", 1, TestStatus.Failed);
        var full = Run("full", 2, TestStatus.Passed) with
        {
            Status = TestRunStatus.Incomplete,
            Scope = TestRunScope.Full,
            Suites = [],
            Projects = [new TestRunProjectOutcome("Tests.csproj", ProjectRunStatus.Crashed, 0) { ProjectId = "Tests" }],
        };
        var newer = Run("newer", 3, TestStatus.Passed);

        var reconciled = TestOutcomeChanges.Reconcile([older, full, newer], [], 0, 1, 0);

        Assert.True(reconciled[2].NoEarlierResults);
        Assert.Empty(reconciled[2].FixedTests);
    }

    [Fact]
    public void Late_baseline_reconciles_all_tests_in_an_initial_comparison()
    {
        var late = Run("late", 1, TestStatus.Passed) with { Suites = Suites(Test("B.Other", TestStatus.Passed)) };
        var newer = Run("newer", 2, TestStatus.Failed, noEarlierResults: true) with
        {
            Suites = Suites(Test("A.Fails", TestStatus.Failed), Test("B.Other", TestStatus.Passed)),
        };

        var reconciled = TestOutcomeChanges.Reconcile([late, newer], [], 0, 1, 0);

        Assert.False(reconciled[1].NoEarlierResults);
        Assert.Equal([new("Tests", "A.Fails")], reconciled[1].NewlyFailingTests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Evicted_timeline_handles_counts_beyond_capped_lists(bool full)
    {
        var outcomes = Enumerable.Range(0, 300).Select(i => new TestOutcomeReference("Tests", $"Test{i:D3}")).ToArray();
        var newer = Run("newer", 2, TestStatus.Passed) with { FixedTests = outcomes, NewlyFailingTests = outcomes };
        var late = Run("late", 1, TestStatus.Passed) with
        {
            Scope = full ? TestRunScope.Full : null,
            Suites = Suites(Test("Test000", TestStatus.Passed)),
        };

        var result = PistonOrchestrator.ReconcileTimelineWithoutDetails(SessionTimelineEntry.From(newer, false), late);

        Assert.True(result.NoEarlierResults);
        Assert.Equal(full ? 0 : 299, result.FixedCount);
        Assert.Equal(full ? 0 : 299, result.NewlyFailingCount);
        Assert.Equal(full ? 0 : 199, result.FixedTests.Count);
        Assert.Equal(full ? 0 : 199, result.NewlyFailingTests.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("net10.0")]
    public void DoesNotMixOutcomesFromDifferentProjects(string? framework)
    {
        IReadOnlyList<TestSuite> previous =
        [
            new("A.Tests", [Test("Shared.Test", TestStatus.Passed, framework)], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
            new("B.Tests", [Test("Shared.Test", TestStatus.Failed, "net10.0")], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
        ];
        IReadOnlyList<TestSuite> current =
        [
            previous[0],
            previous[1] with { Tests = [Test("Shared.Test", TestStatus.Failed, framework)] },
        ];

        var (fixedTests, newlyFailing) = TestOutcomeChanges.Compare(previous, current);

        Assert.Empty(fixedTests);
        Assert.Empty(newlyFailing);
    }

    [Fact]
    public void FailureInAnotherProjectDoesNotHideANewFailure()
    {
        var previous = Suites(Test("Shared.Test", TestStatus.Failed));
        var current = new[] { previous[0] with { Name = "Other.Tests" } };

        var (_, newlyFailing) = TestOutcomeChanges.Compare(previous, current);

        Assert.Equal([new("Other.Tests", "Shared.Test")], newlyFailing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreservesSameNamedFixesAndOppositeTransitionsInDifferentProjects(bool opposite)
    {
        IReadOnlyList<TestSuite> previous =
        [
            new("A.Tests", [Test("Shared.Test", TestStatus.Failed)], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
            new("B.Tests", [Test("Shared.Test", opposite ? TestStatus.Passed : TestStatus.Failed)], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
        ];
        IReadOnlyList<TestSuite> current =
        [
            previous[0] with { Tests = [Test("Shared.Test", TestStatus.Passed)] },
            previous[1] with { Tests = [Test("Shared.Test", opposite ? TestStatus.Failed : TestStatus.Passed)] },
        ];

        var (fixedTests, newlyFailing) = TestOutcomeChanges.Compare(previous, current);

        Assert.Contains(new("A.Tests", "Shared.Test"), fixedTests);
        if (opposite)
        {
            _ = Assert.Single(fixedTests);
            Assert.Equal([new("B.Tests", "Shared.Test")], newlyFailing);
        }
        else
        {
            Assert.Equal([new("A.Tests", "Shared.Test"), new("B.Tests", "Shared.Test")], fixedTests);
            Assert.Empty(newlyFailing);
        }
    }

    [Fact]
    public void MatchesFrameworkResultsByKeyAndFallsBackToTheName()
    {
        var previous = Suites(
            Test("A.Multi", TestStatus.Failed, "net8.0"),
            Test("A.Multi", TestStatus.Passed, "net10.0"),
            Test("A.Became", TestStatus.Failed));
        var current = Suites(
            Test("A.Multi", TestStatus.Passed, "net8.0"),
            Test("A.Multi", TestStatus.Failed, "net10.0"),
            Test("A.Became", TestStatus.Passed));

        var (fixedTests, newlyFailing) = TestOutcomeChanges.Compare(previous, current);

        Assert.Equal([new("Tests", "A.Became"), new("Tests", "A.Multi [net8.0]")], fixedTests);
        Assert.Equal([new("Tests", "A.Multi [net10.0]")], newlyFailing);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("net10.0", false)]
    [InlineData("net10.0", true)]
    public void ConflictingCurrentResultsDoNotReportAPreviousFailureAsFixed(string? framework, bool failureFirst)
    {
        var previous = Suites(Test("A.StillFailing", TestStatus.Failed, framework));
        var passed = Test("A.StillFailing", TestStatus.Passed, framework);
        var failed = Test("A.StillFailing", TestStatus.Failed, framework);
        var current = failureFirst ? Suites(failed, passed) : Suites(passed, failed);

        var (fixedTests, newlyFailing) = TestOutcomeChanges.Compare(previous, current);

        Assert.Empty(fixedTests);
        Assert.Empty(newlyFailing);
    }
}
