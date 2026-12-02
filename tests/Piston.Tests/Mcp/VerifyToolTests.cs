// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine;
using Piston.Engine.Models;
using Piston.Engine.Verification;
using Piston.Mcp.Tools;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class VerifyToolTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly SourceFingerprint Source = new("piston-source-v2", new string('a', 64), 3);

    private static TestRunRecord Run(TestRunStatus status = TestRunStatus.Completed, BuildResult? build = null,
        IReadOnlyList<TestResult>? tests = null) => new()
        {
            RunId = "run-7",
            EngineInstanceId = "engine",
            Sequence = 7,
            Trigger = TestRunTrigger.Forced,
            Status = status,
            Scope = TestRunScope.Full,
            Freshness = ResultFreshness.Current,
            RequestedAt = DateTimeOffset.UnixEpoch,
            SourceAfter = Source,
            Build = build,
            Suites = tests is null ? [] : [new TestSuite("T", tests, DateTimeOffset.UnixEpoch, TimeSpan.Zero)],
        };

    private static TestResult Test(string fqn, TestStatus status, string? error = null) =>
        new(fqn, fqn, status, TimeSpan.Zero, null, error, null, null);

    private static async Task<string> VerifyAsync(VerificationResult verification, int timeoutSeconds = 600)
    {
        var engine = new StubEngine { NextVerification = verification };
        return await new TestTools(engine, NullMcpCallRecorder.Instance).VerifyAsync(timeoutSeconds, ct: CancellationToken.None);
    }

    [Fact]
    public async Task Passed_ReportsReuseFingerprintCountsAndPointer()
    {
        var run = Run(tests: [Test("A.One", TestStatus.Passed), Test("A.Two", TestStatus.Skipped)]);
        var text = await VerifyAsync(new(VerificationVerdict.Passed, null, VerificationSource.Reused, 1, run, Source));

        (text).ShouldStartsWith("Verdict: Passed");
        (text).ShouldContain("Counts as full verification: yes");
        (text).ShouldContain("Reused: yes (Reused), attempts: 1");
        (text).ShouldContain($"Source: piston-source-v2:{Source.Value} (3 files)");
        (text).ShouldContain("Tests: 2 (Passed: 1, Failed: 0, Skipped: 1)");
        (text).ShouldEndsWith("Details: get_test_run(\"run-7\")");
    }

    [Fact]
    public async Task Composed_ReportsContributingRunsFailuresAndRetries()
    {
        var failed = Test("A.Fail", TestStatus.Failed, "broken");
        var retried = Test("B.Flaky", TestStatus.Passed) with
        {
            Attempts = [new TestAttempt(TestStatus.Failed, TimeSpan.Zero, "retry", null)],
        };
        var runA = Run(tests: [failed]);
        var runB = Run(tests: [retried]) with { RunId = "run-8" };
        var projectA = new TestRunProjectOutcome("a", ProjectRunStatus.Completed, 1) { ProjectId = "a" };
        var projectB = new TestRunProjectOutcome("b", ProjectRunStatus.Completed, 1) { ProjectId = "b" };
        var verification = new VerificationResult(VerificationVerdict.TestsFailed, "1 test(s) failed.",
            VerificationSource.Composed, 1, null, Source)
        {
            ComposedProjects =
            [
                new("a", runA, projectA, runA.Suites),
                new("b", runB, projectB, runB.Suites),
            ],
        };

        var text = await VerifyAsync(verification);

        (text).ShouldContain("Counts as full verification: no");
        (text).ShouldContain("Reused: yes (Composed)");
        (text).ShouldContain("Tests: 2 (Passed: 1, Failed: 1, Skipped: 0)");
        (text).ShouldContain("a: get_test_run(\"run-7\")");
        (text).ShouldContain("b: get_test_run(\"run-8\")");
        (text).ShouldContain("a :: A.Fail: broken");
        (text).ShouldContain("b :: B.Flaky: passed on attempt 2");
    }

    [Fact]
    public async Task TestsFailed_TagsFailuresWithHistoryAndListsNewOnesFirst()
    {
        var run = Run(tests: [Test("A.Old", TestStatus.Failed, "old"), Test("A.Unseen", TestStatus.Failed), Test("A.Broke", TestStatus.Failed, "new")]) with
        {
            FailureClassifications =
            [
                new("T", "A.Old", FailureKind.PreExisting, "failed in 3 runs"),
                new("T", "A.Unseen", FailureKind.Unknown, "no earlier result"),
                new("T", "A.Broke", FailureKind.New, "passed in run-6"),
            ],
        };

        var text = await VerifyAsync(new(VerificationVerdict.TestsFailed, "3 test(s) failed.", VerificationSource.Forced, 1, run, Source));

        (text).ShouldContain("Failure history: 1 new, 1 pre-existing, 0 flaky, 1 unknown");
        var broke = text.IndexOf("  - A.Broke [new]: new", StringComparison.Ordinal);
        var unseen = text.IndexOf("  - A.Unseen [unknown history]", StringComparison.Ordinal);
        var old = text.IndexOf("  - A.Old [pre-existing]: old", StringComparison.Ordinal);
        (broke >= 0 && unseen > broke && old > unseen).ShouldBeTrue(text);
    }

    [Fact]
    public async Task TestsFailed_MatchesHistoryByProjectBeforeCappingFailures()
    {
        var projects = Enumerable.Range(0, 20).Select(i => $"Old{i}").Append("New").ToList();
        var run = Run() with
        {
            Suites = projects.Select(project => new TestSuite(project,
                [Test("Shared.Test", TestStatus.Failed)], DateTimeOffset.UnixEpoch, TimeSpan.Zero)
            {
                ProjectId = $"tests/{project}/{project}.csproj",
            }).ToList(),
            FailureClassifications = projects.Select(project => new FailureClassification(project, "Shared.Test",
                project == "New" ? FailureKind.New : FailureKind.PreExisting, "history")
            {
                ProjectId = $"tests/{project}/{project}.csproj",
            }).ToList(),
        };

        var text = await VerifyAsync(new(VerificationVerdict.TestsFailed, "21 test(s) failed.",
            VerificationSource.Forced, 1, run, Source));

        (text).ShouldContain("Failure history: 1 new, 20 pre-existing");
        var newlyFailed = text.IndexOf("  - New [tests/New/New.csproj] :: Shared.Test [new]", StringComparison.Ordinal);
        var old = text.IndexOf("  - Old0 [tests/Old0/Old0.csproj] :: Shared.Test [pre-existing]", StringComparison.Ordinal);
        (newlyFailed >= 0 && old > newlyFailed).ShouldBeTrue(text);
        (text).ShouldNotContain("Old19 [tests/Old19/Old19.csproj]");
        (text).ShouldContain("... 1 more");
    }

    [Fact]
    public async Task Passed_ListsTestsThatPassedOnRetryWithTheirEvidence()
    {
        var retried = Test("A.Wobbly", TestStatus.Passed) with
        {
            Attempts = [new TestAttempt(TestStatus.Failed, TimeSpan.Zero, "first try\nmore", null)],
        };
        var evidence = new FlakinessEvidence(null, 1, 1, 1, [], [new("run-7", DateTimeOffset.UnixEpoch, TestStatus.Failed, 0, null)]);
        var run = Run(tests: [retried, Test("A.Steady", TestStatus.Passed)]) with
        {
            FailureClassifications = [new("T", "A.Wobbly", FailureKind.Flaky, evidence.Describe(), evidence)],
            RetryLimit = 2,
        };

        var text = await VerifyAsync(new(VerificationVerdict.Passed, null, VerificationSource.Forced, 1, run, Source));

        (text).ShouldStartsWith("Verdict: Passed");
        (text).ShouldContain("Passed on retry (1):");
        (text).ShouldContain("  - A.Wobbly: passed on attempt 2 after 1 failure(s) [flaky: 1 passed/1 failed in retries of one run]: first try");
        (text).ShouldNotContain("A.Steady:");
        (text).ShouldNotContain("Failure history");
    }

    [Fact]
    public async Task TestsFailed_TagsRetriedFailuresAndFlakyEvidenceAndSkippedRetries()
    {
        var failed = Test("A.Broken", TestStatus.Failed, "still") with
        {
            Attempts = [new TestAttempt(TestStatus.Failed, TimeSpan.Zero, "first", null)],
        };
        var evidence = new FlakinessEvidence(new string('b', 64), 3, 2, 0, ["feature-x"], []);
        var run = Run(tests: [failed, Test("A.Other", TestStatus.Failed, "nope")]) with
        {
            FailureClassifications =
            [
                new("T", "A.Broken", FailureKind.PreExisting, "failed before"),
                new("T", "A.Other", FailureKind.Flaky, evidence.Describe(), evidence),
            ],
            RetriesSkippedReason = "Too many failures to retry.",
        };

        var text = await VerifyAsync(new(VerificationVerdict.TestsFailed, "2 test(s) failed.", VerificationSource.Forced, 1, run, Source));

        (text).ShouldContain("  - A.Broken [pre-existing] (failed all 2 attempts): still");
        (text).ShouldContain("  - A.Other [flaky: 3 passed/2 failed on bbbbbbbbbbbb, other worktrees: feature-x]: nope");
        (text).ShouldContain("Retries skipped: Too many failures to retry.");
    }

    [Fact]
    public async Task TestsFailed_WithoutHistory_HasNoHistoryLine()
    {
        var text = await VerifyAsync(new(VerificationVerdict.TestsFailed, "1 test(s) failed.", VerificationSource.Forced, 1,
            Run(tests: [Test("A.Fail", TestStatus.Failed, "boom")]), Source));

        (text).ShouldNotContain("Failure history");
        (text).ShouldContain("  - A.Fail: boom");
    }

    [Fact]
    public async Task TestsFailed_ListsCappedFailures()
    {
        var failures = Enumerable.Range(0, 25)
            .Select(i => Test($"A.Fail{i}", TestStatus.Failed, i == 0 ? new string('x', 1000) + "\nline2" : "boom"))
            .ToList();
        var text = await VerifyAsync(new(VerificationVerdict.TestsFailed, "25 test(s) failed.",
            VerificationSource.Forced, 1, Run(tests: failures), Source));

        (text).ShouldContain("Counts as full verification: no");
        (text).ShouldContain("Failed tests (25):");
        (text).ShouldContain("  - A.Fail1: boom");
        (text).ShouldNotContain("A.Fail24");
        (text).ShouldContain("... 5 more");
        (text).ShouldNotContain(new string('x', 500));
        (text).ShouldNotContain("\nline2");
    }

    [Fact]
    public async Task BuildFailed_ListsBuildErrorsOfThatRun()
    {
        var build = new BuildResult(BuildStatus.Failed, ["/w/A.cs(3,5): error CS0103: The name 'x' does not exist"], [], TimeSpan.Zero)
        {
            OmittedErrors = 4,
        };
        var text = await VerifyAsync(new(VerificationVerdict.BuildFailed, "Build failed.",
            VerificationSource.Forced, 1, Run(TestRunStatus.BuildFailed, build), Source));

        (text).ShouldContain("Verdict: BuildFailed");
        (text).ShouldContain("Build errors (1):");
        (text).ShouldContain("error CS0103");
        (text).ShouldContain("... 4 more build error(s) omitted");
    }

    [Fact]
    public async Task BuildFailed_LongBuildError_KeepsStartAndEnd()
    {
        var error = "dotnet build exited with code 1 without reporting a recognizable error. Last 2 line(s) of output:\n" +
            new string('x', 2000) + "\nThe real cause is here.";
        var build = new BuildResult(BuildStatus.Failed, [error], [], TimeSpan.Zero);
        var text = await VerifyAsync(new(VerificationVerdict.BuildFailed, "Build failed.",
            VerificationSource.Forced, 1, Run(TestRunStatus.BuildFailed, build), Source));

        (text).ShouldContain("Build errors (1):");
        (text).ShouldContain("exited with code 1");
        (text).ShouldContain("The real cause is here.");
        (text).ShouldNotContain(new string('x', VerificationReport.MaxBuildErrorLength));
    }

    [Fact]
    public async Task NoRun_ReportsVerdictAndReasonOnly()
    {
        var engine = new StubEngine
        {
            NextVerification = new(VerificationVerdict.NotFullScope, "Test filter 'X' is active.", VerificationSource.None, 0, null, Source),
        };

        var text = await new TestTools(engine, NullMcpCallRecorder.Instance).VerifyAsync(5, ct: CancellationToken.None);

        (text).ShouldContain("Verdict: NotFullScope");
        (text).ShouldContain("Reason: Test filter 'X' is active.");
        (text).ShouldNotContain("get_test_run");
        (engine.LastVerifyTimeout).ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Recorder_ReceivesMetadataWithoutFailureDetails()
    {
        var recorder = new CapturingRecorder();
        var engine = new StubEngine
        {
            NextVerification = new(VerificationVerdict.TestsFailed, "private verification reason",
                VerificationSource.Forced, 1,
                Run(tests: [Test("Private.Test", TestStatus.Failed, "private assertion input")]), Source),
        };

        var result = await new TestTools(engine, recorder).VerifyAsync(ct: _ct);

        (result).ShouldContain("private assertion input");
        (recorder.ResultSummary).ShouldBe("Verdict: TestsFailed; source: Forced; attempts: 1");
    }

    private sealed class CapturingRecorder : IMcpCallRecorder
    {
        public string? ResultSummary { get; private set; }

        public void Record(string toolName, string? paramsSummary, string? resultSummary, double durationMs, bool succeeded) =>
            ResultSummary = resultSummary;
    }

    [Fact]
    public async Task Incomplete_ListsFailedEmptyAndUnfinishedProjectsAndTests()
    {
        var run = Run(TestRunStatus.Incomplete, tests: [Test("A.Pending", TestStatus.NotRun)]) with
        {
            Projects =
            [
                new("Failed.csproj", ProjectRunStatus.Failed, 0),
                new("Empty.csproj", ProjectRunStatus.Completed, 0, "Add Microsoft.NET.Test.Sdk."),
                new("Crashed.csproj", ProjectRunStatus.Crashed, 0),
                new("Good.csproj", ProjectRunStatus.Completed, 1),
            ],
        };
        var text = await VerifyAsync(new(VerificationVerdict.Incomplete, "Incomplete results",
            VerificationSource.Forced, 1, run, Source));

        (text).ShouldContain("Projects without complete results (3)");
        (text).ShouldContain("Failed.csproj: Failed");
        (text).ShouldContain("Empty.csproj: no test results (Add Microsoft.NET.Test.Sdk.)");
        (text).ShouldContain("Crashed.csproj: Crashed");
        (text).ShouldNotContain("Good.csproj");
        (text).ShouldContain("A.Pending: NotRun");
    }
}
