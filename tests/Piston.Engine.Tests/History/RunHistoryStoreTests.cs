// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.History;
using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.History;

public sealed class RunHistoryStoreTests : IDisposable
{
    private const string Project = "App.Tests";
    private const string ProjectId = "App.Tests/App.Tests.csproj";
    private const string Test = "App.Tests.CalculatorTests.Adds";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "piston-history-tests", Guid.NewGuid().ToString("N"));
    private readonly string _solution;
    private readonly ManualTime _time = new(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private int _sequence;

    public RunHistoryStoreTests()
    {
        var worktree = Path.Combine(_root, "repo");
        _ = Directory.CreateDirectory(worktree);
        _solution = Path.Combine(worktree, "App.slnx");
        File.WriteAllText(_solution, "<Solution />");
    }

    private string BaseDirectory => Path.Combine(_root, "history");

    [Fact]
    public void First_failure_has_unknown_history()
    {
        using var store = Open();

        var classifications = store.Record(Run("s1", TestStatus.Failed));

        ((classifications).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.Unknown);
    }

    [Fact]
    public void Failure_after_a_pass_is_new()
    {
        using var store = Open();
        _ = store.Record(Run("s1", TestStatus.Passed));

        var classification = (store.Record(Run("s2", TestStatus.Failed))).ShouldHaveSingleItem();

        (classification.Kind).ShouldBe(FailureKind.New);
        (classification.Project).ShouldBe(Project);
        (classification.Test).ShouldBe(Test);
    }

    [Fact]
    public void Failure_after_a_failure_is_pre_existing()
    {
        using var store = Open();
        _ = store.Record(Run("s1", TestStatus.Passed));
        _ = store.Record(Run("s2", TestStatus.Failed));

        var classification = (store.Record(Run("s3", TestStatus.Failed))).ShouldHaveSingleItem();

        (classification.Kind).ShouldBe(FailureKind.PreExisting);
        (classification.Evidence).Contains("2", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void Pass_and_fail_on_the_same_source_is_flaky()
    {
        using var store = Open();
        _ = store.Record(Run("same", TestStatus.Passed));

        ((store.Record(Run("same", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.Flaky);
        ((store.GetFlakyTests()).ShouldHaveSingleItem().Test).ShouldBe(Test);
    }

    [Fact]
    public void Edit_break_fix_on_different_sources_is_not_flaky()
    {
        using var store = Open();
        _ = store.Record(Run("s1", TestStatus.Passed));
        _ = store.Record(Run("s2", TestStatus.Failed));
        _ = store.Record(Run("s3", TestStatus.Passed));

        ((store.Record(Run("s4", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.New);
        (store.GetFlakyTests()).ShouldBeEmpty();
    }

    [Fact]
    public void Runs_with_unknown_freshness_carry_no_source_and_cannot_be_flaky()
    {
        using var store = Open();
        _ = store.Record(Run("same", TestStatus.Passed) with { Freshness = ResultFreshness.Stale });

        ((store.Record(Run("same", TestStatus.Failed) with { Freshness = ResultFreshness.Stale })).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.New);
        foreach (var e in (store.GetTestHistory(Test)).ShouldHaveSingleItem().Runs)
{
    (e.Source).ShouldBeNull();
};
    }

    [Fact]
    public void Latest_failures_list_tests_whose_last_result_failed_classified_as_when_recorded()
    {
        using var store = Open();
        _ = store.Record(Run("s1", TestStatus.Passed));
        _ = store.Record(Run("s2", TestStatus.Failed));
        _ = store.Record(Run("s2", TestStatus.Skipped));

        var latest = (store.GetLatestFailures()).ShouldHaveSingleItem();
        (latest.Kind).ShouldBe(FailureKind.New);
        (latest.Test).ShouldBe(Test);

        _ = store.Record(Run("s3", TestStatus.Passed));
        (store.GetLatestFailures()).ShouldBeEmpty();
    }

    [Fact]
    public void Recording_a_run_twice_is_a_no_op()
    {
        using var store = Open();
        var run = Run("s1", TestStatus.Failed);
        _ = store.Record(run);

        (store.Record(run)).ShouldBeEmpty();
        _ = ((store.GetTestHistory(Test)).ShouldHaveSingleItem().Runs).ShouldHaveSingleItem();
        _ = (store.GetRuns()).ShouldHaveSingleItem();
    }

    [Fact]
    public void History_matches_the_name_with_or_without_target_framework()
    {
        using var store = Open();
        _ = store.Record(Run("s1", TestStatus.Passed, targetFramework: "net10.0"));

        ((store.GetTestHistory(Test)).ShouldHaveSingleItem().Test).ShouldBe(Test + " [net10.0]");
        (store.GetTestHistory(Test, "other")).ShouldBeEmpty();
    }

    [Fact]
    public void HistoryOfRemovedProjects_RemainsQueryableByItsStoredId()
    {
        using (var store = Open())
        {
            _ = store.Record(Run("s1", TestStatus.Passed));
        }

        using var reopened = Open();
        reopened.ResolveLegacyProjects(
            [Path.Combine(Path.GetDirectoryName(_solution)!, "Renamed", "Tests.csproj")],
            Path.GetDirectoryName(_solution)!);

        ((reopened.GetTestHistory(Test, ProjectId)).ShouldHaveSingleItem().ProjectId).ShouldBe(ProjectId);
        (reopened.GetTestHistory(Test, "Renamed/Tests.csproj")).ShouldBeEmpty();
        _ = (() => reopened.GetTestHistory(Test, "Unknown/Tests.csproj")).ShouldThrowExactly<ArgumentException>();
    }

    [Fact]
    public void Entries_per_test_and_stored_runs_are_capped()
    {
        using var store = Open();
        for (var i = 0; i < RunHistoryStore.MaxStoredRuns + 5; i++)
        {
            _ = store.Record(Run($"s{i}", TestStatus.Passed));
        }

        ((store.GetTestHistory(Test)).ShouldHaveSingleItem().Runs.Count).ShouldBe(RunHistoryStore.MaxEntriesPerTest);
        var runs = store.GetRuns();
        (runs.Count).ShouldBe(RunHistoryStore.MaxStoredRuns);
        (runs[0].RunId).ShouldBe($"run-{_sequence}");
    }

    [Fact]
    public void History_survives_save_and_reopen()
    {
        string failedRunId;
        using (var store = Open())
        {
            _ = store.Record(Run("s1", TestStatus.Passed));
            var failed = Run("s2", TestStatus.Failed);
            failedRunId = failed.RunId;
            _ = store.Record(failed);
        }

        using var reopened = Open();
        var history = (reopened.GetTestHistory(Test)).ShouldHaveSingleItem();
        (history.Runs.Select(e => e.Status)).ShouldBe([TestStatus.Passed, TestStatus.Failed]);
        (history.Runs.Select(e => e.Source)).ShouldBe(["s1", "s2"]);
        var run = (reopened.GetRun(failedRunId)).ShouldBeOfType<StoredRun>();
        (run.Summary.Failed).ShouldBe(1);
        var result = (run.Results).ShouldHaveSingleItem();
        (result.ErrorMessage).ShouldBe("boom");
        (result.StackTrace).ShouldBe("at Adds()");
        ((reopened.Record(Run("s3", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.PreExisting);
    }

    [Fact]
    public void FallbackSuiteNames_PreserveDotsBeforeAndAfterReopening()
    {
        var passed = FallbackRun(TestStatus.Passed);
        var failed = FallbackRun(TestStatus.Failed);
        using (var store = Open())
        {
            _ = store.Record(passed);
            _ = store.Record(failed);
            AssertNames(store);
        }

        using var reopened = Open();
        AssertNames(reopened);

        TestRunRecord FallbackRun(TestStatus status)
        {
            var run = Run("same", status);
            return run with { Suites = [run.Suites[0] with { ProjectId = null }] };
        }

        void AssertNames(RunHistoryStore store)
        {
            var history = (store.GetTestHistory(Test, Project)).ShouldHaveSingleItem();
            (history.Project).ShouldBe(Project);
            (history.ProjectId).ShouldBe(Project);
            ((store.GetLatestFailures()).ShouldHaveSingleItem().Project).ShouldBe(Project);
            ((store.GetFlakyTests()).ShouldHaveSingleItem().Project).ShouldBe(Project);
            var result = ((store.GetRun(failed.RunId)).ShouldBeOfType<StoredRun>().Results).ShouldHaveSingleItem();
            (result.Project).ShouldBe(Project);
            (result.ProjectId).ShouldBe(Project);
        }
    }

    [Fact]
    public void VersionOneHistory_MigratesUniqueProjectNamesToIds()
    {
        var location = HistoryLocation.Resolve(BaseDirectory, _solution);
        _ = Directory.CreateDirectory(location.Directory);
        File.WriteAllText(location.FilePath, LegacyFile());

        using (var store = Open())
        {
            (((store.GetRun("legacy-run")).ShouldBeOfType<StoredRun>().Results).ShouldHaveSingleItem().Project).ShouldBe(Project);
            store.ResolveLegacyProjects([Path.Combine(Path.GetDirectoryName(_solution)!, "App.Tests", "App.Tests.csproj")],
                Path.GetDirectoryName(_solution)!);
            store.Save();

            var history = (store.GetTestHistory(Test, ProjectId)).ShouldHaveSingleItem();
            (history.ProjectId).ShouldBe(ProjectId);
            AssertLegacyRun(store);
        }

        using var reopened = Open();
        AssertLegacyRun(reopened);
        (File.ReadAllText(location.FilePath)).Contains("\"Version\":2", StringComparison.Ordinal).ShouldBeTrue();

        static void AssertLegacyRun(RunHistoryStore store)
        {
            var run = (store.GetRun("legacy-run")).ShouldBeOfType<StoredRun>();
            var result = (run.Results).ShouldHaveSingleItem();
            (result.ProjectId).ShouldBe(ProjectId);
            (result.Project).ShouldBe(Project);
            (result.Test).ShouldBe(Test);
            (result.Status).ShouldBe(TestStatus.Passed);
            (result.DurationMs).ShouldBe(12.5);
        }
    }

    [Fact]
    public void VersionOneHistory_DropsProjectNamesThatAreNowAmbiguous()
    {
        var location = HistoryLocation.Resolve(BaseDirectory, _solution);
        _ = Directory.CreateDirectory(location.Directory);
        File.WriteAllText(location.FilePath, LegacyFile());

        using var store = Open();
        store.ResolveLegacyProjects(
            [
                Path.Combine(Path.GetDirectoryName(_solution)!, "App.Tests", "App.Tests.csproj"),
                Path.Combine(Path.GetDirectoryName(_solution)!, "Other", "App.Tests.csproj"),
            ],
            Path.GetDirectoryName(_solution)!);

        (store.GetTestHistory(Test)).ShouldBeEmpty();
        ((store.GetRun("legacy-run")).ShouldBeOfType<StoredRun>().Results).ShouldBeEmpty();
    }

    [Fact]
    public void A_second_store_for_the_same_worktree_is_read_only()
    {
        using var owner = Open();
        using var second = Open();

        (owner.ReadOnly).ShouldBeFalse();
        (second.ReadOnly).ShouldBeTrue();
        _ = second.Record(Run("s1", TestStatus.Passed));
        second.Save();
        (File.Exists(second.Location.FilePath)).ShouldBeFalse();
    }

    [Fact]
    public void Tests_not_run_within_the_retention_period_are_pruned_on_save()
    {
        using (var store = Open())
        {
            _ = store.Record(Run("s1", TestStatus.Passed));
            _time.Now += RunHistoryStore.Retention + TimeSpan.FromDays(1);
        }

        using var reopened = Open();
        (reopened.GetTestHistory(Test)).ShouldBeEmpty();
    }

    [Fact]
    public void History_inside_the_worktree_is_refused() =>
        (() => RunHistoryStore.Open(Path.Combine(Path.GetDirectoryName(_solution)!, ".history"), _solution)).ShouldThrowExactly<InvalidOperationException>();

    [Fact]
    public void A_corrupt_file_starts_empty()
    {
        var location = HistoryLocation.Resolve(BaseDirectory, _solution);
        _ = Directory.CreateDirectory(location.Directory);
        File.WriteAllText(location.FilePath, "{ not json");
        var messages = new List<string>();

        using var store = RunHistoryStore.Open(BaseDirectory, _solution, messages.Add, _time);

        (store.GetRuns()).ShouldBeEmpty();
        (messages).Any(m => m.Contains(location.FilePath, StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Fact]
    public void Passing_on_retry_is_flaky_from_in_run_evidence_even_without_a_source()
    {
        using var store = Open();
        var run = Run("s1", TestStatus.Passed, attempts: [TestStatus.Failed], freshness: ResultFreshness.Stale);

        var classification = (store.Record(run)).ShouldHaveSingleItem();

        (classification.Kind).ShouldBe(FailureKind.Flaky);
        var evidence = (classification.Flakiness).ShouldBeOfType<FlakinessEvidence>();
        (evidence.Source).ShouldBeNull();
        ((evidence.Passed, evidence.Failed, evidence.RetryOutcomes)).ShouldBe((1, 1, 1));
        (classification.Evidence).Contains("retries of the same build", StringComparison.Ordinal).ShouldBeTrue();
        var history = (store.GetTestHistory(Test)).ShouldHaveSingleItem();
        (history.Runs.Select(e => (e.Status, e.Attempt))).ShouldBe([(TestStatus.Failed, 0), (TestStatus.Passed, 1)]);
        (history.Flaky).ShouldBeTrue();
        var summary = (store.GetRuns()).ShouldHaveSingleItem();
        ((summary.Retried, summary.PassedOnRetry, summary.Failed)).ShouldBe((1, 1, 0));
    }

    [Fact]
    public void Retry_attempts_survive_save_and_reopen()
    {
        var run = Run("s1", TestStatus.Passed, attempts: [TestStatus.Failed, TestStatus.Failed]);
        using (var store = Open())
        {
            _ = store.Record(run);
        }

        using var reopened = Open();
        var history = (reopened.GetTestHistory(Test)).ShouldHaveSingleItem();
        (history.ProjectId).ShouldBe(ProjectId);
        (history.Runs.Select(e => e.Attempt)).ShouldBe([0, 1, 2]);
        var result = ((reopened.GetRun(run.RunId)).ShouldBeOfType<StoredRun>().Results).ShouldHaveSingleItem();
        (result.ProjectId).ShouldBe(ProjectId);
        (result.Status).ShouldBe(TestStatus.Passed);
        var attempts = (result.Attempts).ShouldBeAssignableTo<IReadOnlyList<StoredAttempt>>();
        (attempts.Select(a => a.Status)).ShouldBe([TestStatus.Failed, TestStatus.Failed]);
        (attempts[0].ErrorMessage).ShouldBe("boom");
        (reopened.GetRuns()[0].PassedOnRetry).ShouldBe(1);
    }

    [Fact]
    public void Earlier_runs_are_judged_by_their_final_result()
    {
        using var store = Open();
        _ = store.Record(Run("s1", TestStatus.Passed));
        ((store.Record(Run("s2", TestStatus.Failed, attempts: [TestStatus.Failed]))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.New);

        var classification = (store.Record(Run("s3", TestStatus.Failed))).ShouldHaveSingleItem();

        (classification.Kind).ShouldBe(FailureKind.PreExisting);
        (classification.Evidence).Contains("1 earlier run(s)", StringComparison.Ordinal).ShouldBeTrue();
        ((store.GetLatestFailures()).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.PreExisting);
    }

    [Fact]
    public void Flaky_evidence_counts_the_outcomes_on_the_source()
    {
        using var store = Open();
        _ = store.Record(Run("same", TestStatus.Passed));
        _ = store.Record(Run("same", TestStatus.Passed));
        _ = store.Record(Run("other", TestStatus.Failed));

        var classification = (store.Record(Run("same", TestStatus.Failed))).ShouldHaveSingleItem();

        var evidence = (classification.Flakiness).ShouldBeOfType<FlakinessEvidence>();
        (evidence.Source).ShouldBe("same");
        ((evidence.Passed, evidence.Failed, evidence.RetryOutcomes)).ShouldBe((2, 1, 0));
        (evidence.OtherWorktrees).ShouldBeEmpty();
        (evidence.Outcomes.Count).ShouldBe(3);
        (evidence.Outcomes[0].Status).ShouldBe(TestStatus.Failed);
        (classification.Evidence).Contains("Passed 2 and failed 1 time(s)", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void Outcomes_in_another_worktree_on_the_same_source_count_as_flaky_evidence()
    {
        var other = CreateLinkedWorktree("feature");
        using (var sibling = RunHistoryStore.Open(BaseDirectory, other, time: _time))
        {
            _ = sibling.Record(Run("same", TestStatus.Passed));
        }

        using var store = Open();
        var classification = (store.Record(Run("same", TestStatus.Failed))).ShouldHaveSingleItem();

        (classification.Kind).ShouldBe(FailureKind.Flaky);
        var evidence = (classification.Flakiness).ShouldBeOfType<FlakinessEvidence>();
        (evidence.OtherWorktrees).ShouldBe(["feature"]);
        ((evidence.Passed, evidence.Failed)).ShouldBe((1, 1));
        (evidence.Outcomes).Any(o => o.Worktree == "feature" && o.Status == TestStatus.Passed).ShouldBeTrue();
        (classification.Evidence).Contains("other worktrees: feature", StringComparison.Ordinal).ShouldBeTrue();
        ((store.GetTestHistory(Test)).ShouldHaveSingleItem().Flaky).ShouldBeTrue();
        _ = (store.GetFlakyTests()).ShouldHaveSingleItem();
    }

    [Fact]
    public void Outcomes_in_another_worktree_older_than_the_retention_are_not_flaky_evidence()
    {
        var other = CreateLinkedWorktree("feature");
        using (var sibling = RunHistoryStore.Open(BaseDirectory, other, time: _time))
        {
            _ = sibling.Record(Run("same", TestStatus.Passed));
        }
        _time.Now += RunHistoryStore.Retention + TimeSpan.FromDays(1);

        using var store = Open();

        ((store.Record(Run("same", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.Unknown);
    }

    [Fact]
    public void Another_project_with_the_same_name_in_another_worktree_is_not_flaky_evidence()
    {
        var other = CreateLinkedWorktree("feature");
        using (var sibling = RunHistoryStore.Open(BaseDirectory, other, time: _time))
        {
            var run = Run("same", TestStatus.Passed);
            _ = sibling.Record(run with
            {
                Suites = [(run.Suites).ShouldHaveSingleItem() with { ProjectId = "Other/App.Tests.csproj" }],
            });
        }

        using var store = Open();
        var classification = (store.Record(Run("same", TestStatus.Failed))).ShouldHaveSingleItem();

        (classification.ProjectId).ShouldBe(ProjectId);
        (classification.Kind).ShouldBe(FailureKind.Unknown);
        (classification.Flakiness).ShouldBeNull();
        (store.GetFlakyTests()).ShouldBeEmpty();
    }

    [Fact]
    public void Outcomes_of_a_deleted_history_of_another_worktree_stop_counting()
    {
        var other = CreateLinkedWorktree("feature");
        using (var sibling = RunHistoryStore.Open(BaseDirectory, other, time: _time))
        {
            _ = sibling.Record(Run("same", TestStatus.Passed));
        }

        using var store = Open();
        ((store.Record(Run("same", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.Flaky);

        File.Delete(HistoryLocation.Resolve(BaseDirectory, other).FilePath);

        ((store.Record(Run("same", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldNotBe(FailureKind.Flaky);
    }

    [Fact]
    public void Another_worktree_with_a_different_source_is_not_flaky_evidence()
    {
        var other = CreateLinkedWorktree("feature");
        using (var sibling = RunHistoryStore.Open(BaseDirectory, other, time: _time))
        {
            _ = sibling.Record(Run("theirs", TestStatus.Passed));
        }

        using var store = Open();

        ((store.Record(Run("mine", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.Unknown);
    }

    [Fact]
    public void An_unreadable_history_of_another_worktree_is_ignored()
    {
        var other = CreateLinkedWorktree("feature");
        var location = HistoryLocation.Resolve(BaseDirectory, other);
        _ = Directory.CreateDirectory(location.Directory);
        File.WriteAllText(location.FilePath, "{ not json");
        var messages = new List<string>();
        using var store = RunHistoryStore.Open(BaseDirectory, _solution, messages.Add, _time);
        store.SaveDelay = TimeSpan.FromMinutes(10);

        ((store.Record(Run("s1", TestStatus.Failed))).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.Unknown);
        _ = store.GetFlakyTests();

        _ = (messages).Where(m => m.Contains(location.FilePath, StringComparison.Ordinal)).ShouldHaveSingleItem();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private RunHistoryStore Open()
    {
        var store = RunHistoryStore.Open(BaseDirectory, _solution, time: _time);
        store.SaveDelay = TimeSpan.FromMinutes(10);
        return store;
    }

    // Makes the fixture's worktree a git repository and adds a linked worktree of it; returns its solution path.
    private string CreateLinkedWorktree(string name)
    {
        var gitDir = Path.Combine(_root, "repo", ".git");
        var worktreeGitDir = Path.Combine(gitDir, "worktrees", name);
        _ = Directory.CreateDirectory(worktreeGitDir);
        File.WriteAllText(Path.Combine(worktreeGitDir, "commondir"), "../..");
        var worktree = Path.Combine(_root, name);
        _ = Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {worktreeGitDir}");
        var solution = Path.Combine(worktree, "App.slnx");
        File.WriteAllText(solution, "<Solution />");
        return solution;
    }

    private TestRunRecord Run(
        string source,
        TestStatus status,
        string? targetFramework = null,
        IReadOnlyList<TestStatus>? attempts = null,
        ResultFreshness freshness = ResultFreshness.Current)
    {
        _sequence++;
        _time.Now += TimeSpan.FromMinutes(1);
        var result = new TestResult(Test, "Adds", status, TimeSpan.FromMilliseconds(12.5), null,
            status == TestStatus.Failed ? "boom" : null, status == TestStatus.Failed ? "at Adds()" : null, null)
        {
            TargetFramework = targetFramework,
            Attempts = [.. (attempts ?? []).Select(a => new TestAttempt(a, TimeSpan.FromMilliseconds(10), a == TestStatus.Failed ? "boom" : null, null))],
        };
        return new TestRunRecord
        {
            RunId = $"run-{_sequence}",
            EngineInstanceId = "engine",
            Sequence = _sequence,
            Trigger = TestRunTrigger.Forced,
            Status = TestRunStatus.Completed,
            Freshness = freshness,
            RequestedAt = _time.Now,
            CompletedAt = _time.Now,
            SourceAfter = new SourceFingerprint("sha256", source, 1),
            Suites = [new TestSuite(Project, [result], _time.Now, result.Duration) { ProjectId = ProjectId }],
        };
    }

    private string LegacyFile() => """
        {
          "Version": 1,
          "Names": ["App.Tests", "App.Tests.CalculatorTests.Adds"],
          "Tests": [
            {
              "Project": 0,
              "Test": 1,
              "Runs": [
                { "RunId": "legacy-run", "At": "2025-01-01T00:00:00+00:00", "Status": "P", "DurationMs": 12.5 }
              ]
            }
          ],
          "Runs": [
            {
              "Summary": {
                "RunId": "legacy-run",
                "Trigger": 0,
                "Status": 0,
                "Scope": null,
                "IsFullScope": true,
                "Freshness": 0,
                "RequestedAt": "2025-01-01T00:00:00+00:00",
                "CompletedAt": "2025-01-01T00:00:00+00:00",
                "Source": null,
                "Passed": 1,
                "Failed": 0,
                "Skipped": 0
              },
              "Projects": [0],
              "Tests": [1],
              "Statuses": "P",
              "DurationsMs": [12.5]
            }
          ]
        }
        """;

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
