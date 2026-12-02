// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;

namespace Piston.Engine.Verification;

/// <summary>
/// Pure decision rules for current full verification. A result counts only when it is a terminal,
/// full-scope, unfiltered run whose post-run source fingerprint matches the present source.
/// </summary>
public static class VerificationPolicy
{
    /// <summary>Decides the next step from a snapshot of engine state.</summary>
    /// <param name="current">Present source fingerprint; null when it could not be computed.</param>
    /// <param name="active">The run currently queued or executing, if any.</param>
    /// <param name="recentRuns">Terminal runs, newest first.</param>
    /// <param name="userFilter">The user test filter currently configured.</param>
    /// <param name="hasPendingSourceChanges">True when the watcher holds changes that have not triggered a run yet.</param>
    /// <param name="requiredTestProjects">Test projects in the freshly evaluated graph, when available.</param>
    public static VerificationDecision Decide(
        SourceFingerprint? current,
        TestRunRecord? active,
        IReadOnlyList<TestRunRecord> recentRuns,
        string? userFilter,
        bool hasPendingSourceChanges,
        IReadOnlyList<string>? requiredTestProjects = null)
    {
        if (!string.IsNullOrWhiteSpace(userFilter))
        {
            return new VerificationDecision(
                VerificationAction.Final,
                Verdict: VerificationVerdict.NotFullScope,
                Reason: $"Test filter '{userFilter}' is active; clear it (set_test_filter with an empty string) for full verification.");
        }

        if (active is not null)
        {
            return IsAwaitable(active)
                && (active.Scope is null || CoversTestProjects(active, requiredTestProjects))
                ? new VerificationDecision(VerificationAction.AwaitActive, active)
                : new VerificationDecision(VerificationAction.RequestForced);
        }

        if (current is null || hasPendingSourceChanges)
        {
            return new VerificationDecision(VerificationAction.RequestForced);
        }

        // A newer run may contain failing or incomplete project evidence, even if it is selective.
        // Present coverage says nothing about inputs outside the fingerprint when the candidate ran,
        // so the run must carry its own coverage.
        var newest = recentRuns.FirstOrDefault(r =>
            !r.Restored && r.IsFullScope && r.Freshness == ResultFreshness.Current && r.SourceAfter == current);

        return newest is not null && newest.InputCoverageVerified && IsReusable(newest)
            && !recentRuns.TakeWhile(r => !ReferenceEquals(r, newest)).Any(r => !r.Restored)
            && CoversTestProjects(newest, requiredTestProjects)
            ? new VerificationDecision(VerificationAction.Reuse, newest)
            : new VerificationDecision(VerificationAction.RequestForced);
    }

    /// <summary>
    /// Selects complete, unfiltered project results matching freshly evaluated closure fingerprints.
    /// Returns null if any project lacks trustworthy evidence; recent runs are ordered newest first.
    /// </summary>
    internal static IReadOnlyList<ComposedProjectEvidence>? Compose(
        IReadOnlyDictionary<string, SourceFingerprint> currentProjects,
        IReadOnlyList<TestRunRecord> recentRuns,
        Func<TestRunRecord, TestRunProjectOutcome, bool>? projectIsCurrent = null)
    {
        if (currentProjects.Count == 0)
        {
            return null;
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var evidence = new List<ComposedProjectEvidence>(currentProjects.Count);
        foreach (var (projectPath, fingerprint) in currentProjects)
        {
            TestRunRecord? candidate = null;
            foreach (var run in recentRuns.Where(r => !r.Restored))
            {
                if (run.Context?.TestProjects is not { } selected)
                {
                    // A solution-target run might have touched any project.
                    return null;
                }

                if (selected.Contains(projectPath, pathComparer))
                {
                    candidate = run;
                    break;
                }
            }

            if (candidate is null || !HasUsableProjectResults(candidate)
                || candidate.Scope is not (TestRunScope.Full or TestRunScope.Selective)
                || candidate.IsFiltered || !candidate.InputCoverageVerified
                || candidate.SourceBefore is null || candidate.SourceAfter is null
                || candidate.RunnerError is not null || candidate.DuplicateTestIds.Count != 0)
            {
                return null;
            }

            if (projectIsCurrent is null
                && (candidate.Freshness != ResultFreshness.Current
                    || candidate.SourceBefore != candidate.SourceAfter || candidate.SourceChangeObserved))
            {
                return null;
            }

            var outcomes = candidate.Projects.Where(p => pathComparer.Equals(p.ProjectPath, projectPath)).ToList();
            if (outcomes.Count != 1)
            {
                return null;
            }

            var outcome = outcomes[0];
            if (outcome.Status != ProjectRunStatus.Completed || outcome.TestCount <= 0
                || string.IsNullOrWhiteSpace(outcome.ProjectId)
                || (projectIsCurrent is null
                    ? outcome.Freshness != ResultFreshness.Current
                    : !projectIsCurrent(candidate, outcome))
                || outcome.SourceBefore != fingerprint || outcome.SourceAfter != fingerprint
                || candidate.Projects.Count(p => p.ProjectId == outcome.ProjectId) != 1)
            {
                return null;
            }

            var suites = candidate.Suites.Where(s => s.ProjectId == outcome.ProjectId).ToList();
            var tests = suites.SelectMany(s => s.Tests).ToList();
            if (suites.Any(s => s.DiscoveryOnly || s.Restored)
                || tests.Count != outcome.TestCount
                || tests.Any(t => t.Status is not (TestStatus.Passed or TestStatus.Failed or TestStatus.Skipped))
                || tests.Select(t => t.ResultKey).Distinct(StringComparer.Ordinal).Count() != tests.Count)
            {
                return null;
            }

            evidence.Add(new ComposedProjectEvidence(projectPath, candidate, outcome, suites));
        }

        return evidence;
    }

    /// <summary>
    /// Whether a successful whole-solution build is bound to the present source, without a newer
    /// ambiguous or failed build that could invalidate it.
    /// </summary>
    internal static bool HasCurrentFullBuild(SourceFingerprint current, IReadOnlyList<TestRunRecord> recentRuns)
    {
        foreach (var run in recentRuns.Where(r => !r.Restored))
        {
            if (run.StartedAt is null)
            {
                continue;
            }

            if (!HasUsableProjectResults(run) || run.Context is null
                || run.Freshness != ResultFreshness.Current || run.SourceBefore != current || run.SourceAfter != current
                || run.SourceChangeObserved || run.Build?.Status is not (BuildStatus.Succeeded or BuildStatus.Skipped))
            {
                return false;
            }

            // Filtered runs do not evaluate full input coverage, but a skipped build cannot replace
            // the outputs of an earlier verified build.
            if (!run.InputCoverageVerified && !(run.IsFiltered && run.Build.Status == BuildStatus.Skipped))
            {
                return false;
            }

            if (run.Build.Status == BuildStatus.Succeeded && run.Context.BuildTargets is null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Projects for which the newest relevant evidence cannot prove a complete current result.</summary>
    internal static IReadOnlyList<string> ProjectsWithoutEvidence(
        IReadOnlyDictionary<string, SourceFingerprint> currentProjects,
        IReadOnlyList<TestRunRecord> recentRuns,
        Func<TestRunRecord, TestRunProjectOutcome, bool>? projectIsCurrent = null) =>
        [.. currentProjects.Where(project =>
            Compose(new Dictionary<string, SourceFingerprint> { [project.Key] = project.Value }, recentRuns, projectIsCurrent) is null)
            .Select(project => project.Key)];

    private static bool HasUsableProjectResults(TestRunRecord run) =>
        run.Status == TestRunStatus.Completed
        || (run.Status == TestRunStatus.Incomplete
            && run.Projects.Any(project => project.Status is ProjectRunStatus.Cancelled or ProjectRunStatus.Superseded));

    /// <summary>Evaluates a terminal run against the present source fingerprint.</summary>
    public static VerificationEvaluation Evaluate(
        TestRunRecord run, SourceFingerprint? current, IReadOnlyList<string>? requiredTestProjects = null)
    {
        switch (run.Status)
        {
            case TestRunStatus.Faulted:
                return new(VerificationVerdict.Faulted, false, run.StatusReason ?? "The run faulted.");
            case TestRunStatus.Cancelled:
                return new(VerificationVerdict.Cancelled, !run.CancelledByUser, run.StatusReason ?? "The run was cancelled.");
            case TestRunStatus.Queued or TestRunStatus.Running:
                return new(VerificationVerdict.Cancelled, true, "The run did not reach a terminal state.");
        }

        if (run.IsFiltered || run.Scope != TestRunScope.Full)
        {
            return new(VerificationVerdict.NotFullScope, false,
                run.IsFiltered
                    ? $"Run was filtered ('{run.Context?.EffectiveFilter}'); it does not cover the full scope."
                    : "Run was selective; it does not cover the full scope.");
        }

        if (!CoversTestProjects(run, requiredTestProjects))
        {
            return new(VerificationVerdict.Stale, true,
                "Run selection does not cover every test project in the refreshed solution graph.");
        }

        if (run.Restored || run.Freshness != ResultFreshness.Current)
        {
            return new(VerificationVerdict.Stale, true,
                run.FreshnessReason ?? (run.Restored ? "Restored results have not been re-verified." : $"Run freshness is {run.Freshness}."));
        }

        if (current is null)
        {
            return new(VerificationVerdict.Stale, true, "Present source fingerprint could not be computed.");
        }

        if (run.SourceAfter != current)
        {
            return new(VerificationVerdict.Stale, true, "Source changed after the run finished.");
        }

        if (!run.InputCoverageVerified)
        {
            return new(VerificationVerdict.Stale, true,
                "Build-input coverage was not established when the run started; inputs outside the source fingerprint may have differed.");
        }

        switch (run.Status)
        {
            case TestRunStatus.BuildFailed:
                return new(VerificationVerdict.BuildFailed, false, run.StatusReason ?? "Build failed.");
            case TestRunStatus.Incomplete:
                return new(VerificationVerdict.Incomplete, false, run.StatusReason ?? "Run was incomplete.");
        }

        if (run.DuplicateTestIds.Count > 0)
        {
            return new(VerificationVerdict.Incomplete, false,
                $"{run.DuplicateTestIds.Count} duplicate test ID(s); results cannot be attributed reliably.");
        }

        var unfinished = run.Tests.Count(t => t.Status is TestStatus.NotRun or TestStatus.Running);
        if (unfinished > 0)
        {
            return new(VerificationVerdict.Incomplete, false, $"{unfinished} test(s) have not finished.");
        }

        var failed = run.Tests.Count(t => t.Status == TestStatus.Failed);
        return failed > 0
            ? new(VerificationVerdict.TestsFailed, false, $"{failed} test(s) failed.")
            : new(VerificationVerdict.Passed, false, null);
    }

    /// <summary>An active run that will produce a full-scope, unfiltered result.</summary>
    internal static bool IsAwaitable(TestRunRecord active) =>
        !active.IsFiltered
        && (active.Scope == TestRunScope.Full
            || (active.Scope is null && active.Trigger is not (TestRunTrigger.FileChange or TestRunTrigger.Targeted)));

    private static bool IsReusable(TestRunRecord run) =>
        run.IsCurrentFullResult
        || run.Status == TestRunStatus.BuildFailed;

    private static bool CoversTestProjects(TestRunRecord run, IReadOnlyList<string>? requiredTestProjects) =>
        requiredTestProjects is null || requiredTestProjects.Count == 0
        || (run.Context?.TestProjects is { } selected
            && requiredTestProjects.All(p => selected.Contains(p,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)));
}
