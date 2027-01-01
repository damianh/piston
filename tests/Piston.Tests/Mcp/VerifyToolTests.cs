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

    [Theory]
    [InlineData(VerificationVerdict.NotFullScope,
        "Test filter 'X' is active; clear it (set_test_filter with an empty string) for full verification.",
        "remove 'testFilter' from .piston.json", "set_test_filter")]
    [InlineData(VerificationVerdict.TimedOut,
        "No current full result within 1s; run run-7 is still Building and continues.",
        "rerun with a larger --timeout", "and continues")]
    public void OneShotReport_UsesCliGuidance(
        VerificationVerdict verdict, string reason, string expected, string unavailable)
    {
        var result = new VerificationResult(verdict, reason, VerificationSource.None, 1, null, Source);

        var cli = VerificationReport.Format(result, mcpToolsAvailable: false);
        var mcp = VerificationReport.Format(result);

        Assert.Contains(expected, cli);
        Assert.DoesNotContain(unavailable, cli);
        Assert.Contains(reason, mcp);
    }

    [Fact]
    public async Task Passed_ReportsReuseFingerprintCountsAndPointer()
    {
        var run = Run(tests: [Test("A.One", TestStatus.Passed), Test("A.Two", TestStatus.Skipped)]);
        var text = await VerifyAsync(new(VerificationVerdict.Passed, null, VerificationSource.Reused, 1, run, Source));

        Assert.StartsWith("Verdict: Passed", text);
        Assert.Contains("Counts as full verification: yes", text);
        Assert.Contains("Reused: yes (Reused), attempts: 1", text);
        Assert.Contains($"Source: piston-source-v2:{Source.Value} (3 files)", text);
        Assert.Contains("Tests: 2 (Passed: 1, Failed: 0, Skipped: 1)", text);
        Assert.EndsWith("Details: get_test_run(\"run-7\")", text);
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

        Assert.Contains("Counts as full verification: no", text);
        Assert.Contains("Reused: yes (Composed)", text);
        Assert.Contains("Tests: 2 (Passed: 1, Failed: 1, Skipped: 0)", text);
        Assert.Contains("a: get_test_run(\"run-7\")", text);
        Assert.Contains("b: get_test_run(\"run-8\")", text);
        Assert.Contains("a :: A.Fail: broken", text);
        Assert.Contains("b :: B.Flaky: passed on attempt 2", text);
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

        Assert.Contains("Failure history: 1 new, 1 pre-existing, 0 flaky, 1 unknown", text);
        var broke = text.IndexOf("  - A.Broke [new]: new", StringComparison.Ordinal);
        var unseen = text.IndexOf("  - A.Unseen [unknown history]", StringComparison.Ordinal);
        var old = text.IndexOf("  - A.Old [pre-existing]: old", StringComparison.Ordinal);
        Assert.True(broke >= 0 && unseen > broke && old > unseen, text);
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

        Assert.Contains("Failure history: 1 new, 20 pre-existing", text);
        var newlyFailed = text.IndexOf("  - New [tests/New/New.csproj] :: Shared.Test [new]", StringComparison.Ordinal);
        var old = text.IndexOf("  - Old0 [tests/Old0/Old0.csproj] :: Shared.Test [pre-existing]", StringComparison.Ordinal);
        Assert.True(newlyFailed >= 0 && old > newlyFailed, text);
        Assert.DoesNotContain("Old19 [tests/Old19/Old19.csproj]", text);
        Assert.Contains("... 1 more", text);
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

        Assert.StartsWith("Verdict: Passed", text);
        Assert.Contains("Passed on retry (1):", text);
        Assert.Contains("  - A.Wobbly: passed on attempt 2 after 1 failure(s) [flaky: 1 passed/1 failed in retries of one run]: first try", text);
        Assert.DoesNotContain("A.Steady:", text);
        Assert.DoesNotContain("Failure history", text);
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

        Assert.Contains("  - A.Broken [pre-existing] (failed all 2 attempts): still", text);
        Assert.Contains("  - A.Other [flaky: 3 passed/2 failed on bbbbbbbbbbbb, other worktrees: feature-x]: nope", text);
        Assert.Contains("Retries skipped: Too many failures to retry.", text);
    }

    [Fact]
    public async Task TestsFailed_WithoutHistory_HasNoHistoryLine()
    {
        var text = await VerifyAsync(new(VerificationVerdict.TestsFailed, "1 test(s) failed.", VerificationSource.Forced, 1,
            Run(tests: [Test("A.Fail", TestStatus.Failed, "boom")]), Source));

        Assert.DoesNotContain("Failure history", text);
        Assert.Contains("  - A.Fail: boom", text);
    }

    [Fact]
    public async Task TestsFailed_ListsCappedFailures()
    {
        var failures = Enumerable.Range(0, 25)
            .Select(i => Test($"A.Fail{i}", TestStatus.Failed, i == 0 ? new string('x', 1000) + "\nline2" : "boom"))
            .ToList();
        var text = await VerifyAsync(new(VerificationVerdict.TestsFailed, "25 test(s) failed.",
            VerificationSource.Forced, 1, Run(tests: failures), Source));

        Assert.Contains("Counts as full verification: no", text);
        Assert.Contains("Failed tests (25):", text);
        Assert.Contains("  - A.Fail1: boom", text);
        Assert.DoesNotContain("A.Fail24", text);
        Assert.Contains("... 5 more", text);
        Assert.DoesNotContain(new string('x', 500), text);
        Assert.DoesNotContain("\nline2", text);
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

        Assert.Contains("Verdict: BuildFailed", text);
        Assert.Contains("Build errors (1):", text);
        Assert.Contains("error CS0103", text);
        Assert.Contains("... 4 more build error(s) omitted", text);
    }

    [Fact]
    public async Task BuildFailed_LongBuildError_KeepsStartAndEnd()
    {
        var error = "dotnet build exited with code 1 without reporting a recognizable error. Last 2 line(s) of output:\n" +
            new string('x', 2000) + "\nThe real cause is here.";
        var build = new BuildResult(BuildStatus.Failed, [error], [], TimeSpan.Zero);
        var text = await VerifyAsync(new(VerificationVerdict.BuildFailed, "Build failed.",
            VerificationSource.Forced, 1, Run(TestRunStatus.BuildFailed, build), Source));

        Assert.Contains("Build errors (1):", text);
        Assert.Contains("exited with code 1", text);
        Assert.Contains("The real cause is here.", text);
        Assert.DoesNotContain(new string('x', VerificationReport.MaxBuildErrorLength), text);
    }

    [Fact]
    public async Task NoRun_ReportsVerdictAndReasonOnly()
    {
        var engine = new StubEngine
        {
            NextVerification = new(VerificationVerdict.NotFullScope, "Test filter 'X' is active.", VerificationSource.None, 0, null, Source),
        };

        var text = await new TestTools(engine, NullMcpCallRecorder.Instance).VerifyAsync(5, ct: CancellationToken.None);

        Assert.Contains("Verdict: NotFullScope", text);
        Assert.Contains("Reason: Test filter 'X' is active.", text);
        Assert.DoesNotContain("get_test_run", text);
        Assert.Equal(TimeSpan.FromSeconds(5), engine.LastVerifyTimeout);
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

        Assert.Contains("private assertion input", result);
        Assert.Equal("Verdict: TestsFailed; source: Forced; attempts: 1", recorder.ResultSummary);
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

        Assert.Contains("Projects without complete results (3)", text);
        Assert.Contains("Failed.csproj: Failed", text);
        Assert.Contains("Empty.csproj: no test results (Add Microsoft.NET.Test.Sdk.)", text);
        Assert.Contains("Crashed.csproj: Crashed", text);
        Assert.DoesNotContain("Good.csproj", text);
        Assert.Contains("A.Pending: NotRun", text);
    }
}
