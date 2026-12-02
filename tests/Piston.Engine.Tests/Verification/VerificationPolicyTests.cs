// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Verification;
using Xunit;

namespace Piston.Engine.Tests.Verification;

public sealed class VerificationPolicyTests
{
    private static readonly SourceFingerprint Source = new("piston-source-v2", "abc", 3);
    private static readonly SourceFingerprint Other = new("piston-source-v2", "def", 3);

    private static TestRunRecord Run(
        TestRunStatus status = TestRunStatus.Completed,
        TestRunScope? scope = TestRunScope.Full,
        ResultFreshness freshness = ResultFreshness.Current,
        SourceFingerprint? after = null,
        string? filter = null,
        TestRunTrigger trigger = TestRunTrigger.Forced,
        bool failing = false,
        bool duplicate = false,
        string runId = "run-1",
        bool coverageVerified = true) => new()
        {
            RunId = runId,
            EngineInstanceId = "engine",
            Sequence = 1,
            Trigger = trigger,
            Status = status,
            Scope = scope,
            Freshness = freshness,
            RequestedAt = DateTimeOffset.UtcNow,
            SourceAfter = after ?? Source,
            InputCoverageVerified = coverageVerified,
            Context = new TestRunContext("/s.slnx", null, null, filter, filter, null, false, "Debug", null, "rt", "os", "/"),
            Suites =
            [
                new TestSuite("A", [new TestResult("A.T1", "T1", failing ? TestStatus.Failed : TestStatus.Passed,
                    TimeSpan.Zero, null, null, null, null)], DateTimeOffset.UtcNow, TimeSpan.Zero),
            ],
            DuplicateTestIds = duplicate ? ["A.T1"] : [],
        };

    [Fact]
    public void Decide_ReusesNewestCurrentFullRun()
    {
        var run = Run();
        var decision = VerificationPolicy.Decide(Source, null, [run], null, false);
        (decision.Action).ShouldBe(VerificationAction.Reuse);
        (decision.Run).ShouldBeSameAs(run);
    }

    [Theory]
    [InlineData(ResultFreshness.Unknown)]
    [InlineData(ResultFreshness.Current)]
    public void Decide_DoesNotReuseRestoredRun(ResultFreshness freshness)
    {
        var restored = Run() with
        {
            Restored = true,
            Freshness = freshness,
            FreshnessReason = "Restored from disk; not re-verified.",
        };

        var decision = VerificationPolicy.Decide(Source, null, [restored], null, false);

        (decision.Action).ShouldBe(VerificationAction.RequestForced);
        (restored.IsCurrentFullResult).ShouldBeFalse();
        var evaluation = VerificationPolicy.Evaluate(restored, Source);
        (evaluation.Verdict).ShouldBe(VerificationVerdict.Stale);
        (evaluation.Reason).ShouldBe(restored.FreshnessReason);
    }

    [Theory]
    [InlineData(TestRunStatus.Completed)]
    [InlineData(TestRunStatus.BuildFailed)]
    public void Decide_DoesNotReuseRunWithoutItsOwnInputCoverage(TestRunStatus status)
    {
        var decision = VerificationPolicy.Decide(Source, null, [Run(status, coverageVerified: false)], null, false);
        (decision.Action).ShouldBe(VerificationAction.RequestForced);
    }

    [Fact]
    public void Evaluate_RunWithoutItsOwnInputCoverageIsRetryableStale()
    {
        var evaluation = VerificationPolicy.Evaluate(Run(coverageVerified: false), Source);
        (evaluation.Verdict).ShouldBe(VerificationVerdict.Stale);
        (evaluation.Retryable).ShouldBeTrue();
    }

    [Fact]
    public void Decide_ReusesBuildFailedForSameSource()
    {
        var decision = VerificationPolicy.Decide(Source, null, [Run(TestRunStatus.BuildFailed)], null, false);
        (decision.Action).ShouldBe(VerificationAction.Reuse);
    }

    [Theory]
    [InlineData(TestRunStatus.Completed)]
    [InlineData(TestRunStatus.BuildFailed)]
    [InlineData(TestRunStatus.Running)]
    public void RefreshedGraph_RejectsExplicitSelectionMissingTestProjects(TestRunStatus status)
    {
        var run = Run(status) with
        {
            Context = Run().Context! with { TestProjects = ["/A.Tests.csproj"] },
        };
        string[] required = ["/A.Tests.csproj", "/B.Tests.csproj"];
        var active = status == TestRunStatus.Running ? run : null;
        var decision = VerificationPolicy.Decide(Source, active, [run], null, false, required);

        (decision.Action).ShouldBe(VerificationAction.RequestForced);
        if (run.IsTerminal)
        {
            var evaluation = VerificationPolicy.Evaluate(run, Source, required);
            (evaluation.Verdict).ShouldBe(VerificationVerdict.Stale);
            (evaluation.Retryable).ShouldBeTrue();
        }
    }

    [Fact]
    public void RefreshedGraph_AllowsSupersetButRejectsUnknownTerminalSelection()
    {
        string[] required = ["/A.Tests.csproj"];
        var run = Run() with
        {
            Context = Run().Context! with { TestProjects = ["/A.Tests.csproj", "/B.Tests.csproj"] },
        };
        (VerificationPolicy.Decide(Source, null, [run], null, false, required).Action).ShouldBe(VerificationAction.Reuse);
        (VerificationPolicy.Decide(Source, null, [Run()], null, false, required).Action).ShouldBe(VerificationAction.RequestForced);
        (VerificationPolicy.Decide(Source, Run(TestRunStatus.Queued, scope: null), [], null, false, required).Action).ShouldBe(VerificationAction.AwaitActive);
    }

    [Fact]
    public void RefreshedGraph_UsesPlatformProjectPathComparison()
    {
        var run = Run() with
        {
            Context = Run().Context! with { TestProjects = ["/a.Tests.csproj"] },
        };
        string[] required = ["/A.Tests.csproj"];

        var decision = VerificationPolicy.Decide(Source, null, [run], null, false, required);
        var evaluation = VerificationPolicy.Evaluate(run, Source, required);

        (decision.Action).ShouldBe(OperatingSystem.IsWindows() ? VerificationAction.Reuse : VerificationAction.RequestForced);
        (evaluation.Verdict).ShouldBe(OperatingSystem.IsWindows() ? VerificationVerdict.Passed : VerificationVerdict.Stale);
    }

    public static TheoryData<TestRunRecord> NonReusable => new()
    {
        Run(scope: TestRunScope.Selective),
        Run(filter: "Category=Fast"),
        Run(freshness: ResultFreshness.Stale),
        Run(after: Other),
        Run(TestRunStatus.Cancelled),
        Run(TestRunStatus.Incomplete),
        Run(TestRunStatus.Faulted),
        Run(duplicate: true),
    };

    [Theory]
    [MemberData(nameof(NonReusable))]
    public void Decide_RequestsForcedRunWhenLatestDoesNotQualify(TestRunRecord run) =>
        (VerificationPolicy.Decide(Source, null, [run], null, false).Action).ShouldBe(VerificationAction.RequestForced);

    [Fact]
    public void Decide_NewerFailureForSameSourceIsNotHiddenByOlderPass()
    {
        var newerIncomplete = Run(TestRunStatus.Incomplete, runId: "run-2");
        var decision = VerificationPolicy.Decide(Source, null, [newerIncomplete, Run()], null, false);
        (decision.Action).ShouldBe(VerificationAction.RequestForced);
    }

    [Fact]
    public void Decide_PendingChangesOrUnknownSourceForceRun()
    {
        (VerificationPolicy.Decide(Source, null, [Run()], null, true).Action).ShouldBe(VerificationAction.RequestForced);
        (VerificationPolicy.Decide(null, null, [Run()], null, false).Action).ShouldBe(VerificationAction.RequestForced);
    }

    [Fact]
    public void Decide_UserFilterIsFinalNotFullScope()
    {
        var decision = VerificationPolicy.Decide(Source, null, [Run()], "Category=Fast", false);
        (decision.Action).ShouldBe(VerificationAction.Final);
        (decision.Verdict).ShouldBe(VerificationVerdict.NotFullScope);
    }

    [Fact]
    public void Decide_AwaitsActiveFullRunButSupersedesSelectiveWatcherRun()
    {
        var full = Run(TestRunStatus.Running, scope: null, trigger: TestRunTrigger.Forced);
        (VerificationPolicy.Decide(Source, full, [], null, false).Action).ShouldBe(VerificationAction.AwaitActive);

        var watcherFull = Run(TestRunStatus.Running, trigger: TestRunTrigger.FileChange);
        (VerificationPolicy.Decide(Source, watcherFull, [], null, false).Action).ShouldBe(VerificationAction.AwaitActive);

        var watcherUnknown = Run(TestRunStatus.Queued, scope: null, trigger: TestRunTrigger.FileChange);
        (VerificationPolicy.Decide(Source, watcherUnknown, [], null, false).Action).ShouldBe(VerificationAction.RequestForced);

        var selective = Run(TestRunStatus.Running, scope: TestRunScope.Selective, trigger: TestRunTrigger.FileChange);
        (VerificationPolicy.Decide(Source, selective, [], null, false).Action).ShouldBe(VerificationAction.RequestForced);
    }

    [Theory]
    [InlineData(TestRunStatus.Completed, false, VerificationVerdict.Passed, false)]
    [InlineData(TestRunStatus.Completed, true, VerificationVerdict.TestsFailed, false)]
    [InlineData(TestRunStatus.BuildFailed, false, VerificationVerdict.BuildFailed, false)]
    [InlineData(TestRunStatus.Incomplete, false, VerificationVerdict.Incomplete, false)]
    [InlineData(TestRunStatus.Cancelled, false, VerificationVerdict.Cancelled, true)]
    [InlineData(TestRunStatus.Faulted, false, VerificationVerdict.Faulted, false)]
    public void Evaluate_MapsTerminalStatus(TestRunStatus status, bool failing, VerificationVerdict verdict, bool retryable)
    {
        var evaluation = VerificationPolicy.Evaluate(Run(status, failing: failing), Source);
        (evaluation.Verdict).ShouldBe(verdict);
        (evaluation.Retryable).ShouldBe(retryable);
    }

    [Fact]
    public void Evaluate_NeverPassesNonCurrentResults()
    {
        (VerificationPolicy.Evaluate(Run(after: Other), Source).Verdict).ShouldBe(VerificationVerdict.Stale);
        (VerificationPolicy.Evaluate(Run(), null).Verdict).ShouldBe(VerificationVerdict.Stale);
        (VerificationPolicy.Evaluate(Run(freshness: ResultFreshness.Stale), Source).Verdict).ShouldBe(VerificationVerdict.Stale);
        (VerificationPolicy.Evaluate(Run(scope: TestRunScope.Selective), Source).Verdict).ShouldBe(VerificationVerdict.NotFullScope);
        (VerificationPolicy.Evaluate(Run(filter: "X"), Source).Verdict).ShouldBe(VerificationVerdict.NotFullScope);
        (VerificationPolicy.Evaluate(Run(duplicate: true), Source).Verdict).ShouldBe(VerificationVerdict.Incomplete);
    }

    [Theory]
    [InlineData(TestStatus.NotRun)]
    [InlineData(TestStatus.Running)]
    public void Evaluate_UnfinishedTestsAreIncompleteEvenInCompletedRun(TestStatus status)
    {
        var run = Run() with
        {
            Suites = [new TestSuite("A",
                [new TestResult("A.T1", "T1", status, TimeSpan.Zero, null, null, null, null)],
                DateTimeOffset.UtcNow, TimeSpan.Zero)],
        };

        (run.IsCurrentFullResult).ShouldBeFalse();
        (VerificationPolicy.Evaluate(run, Source).Verdict).ShouldBe(VerificationVerdict.Incomplete);
        (VerificationPolicy.Decide(Source, null, [run], null, false).Action).ShouldBe(VerificationAction.RequestForced);
    }
}
