// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using ModelContextProtocol;
using Piston.Engine;
using Piston.Engine.Models;
using Piston.Hosting.Mapping;
using Piston.Mcp.Tools;
using Piston.Protocol.Dtos;
using Piston.Protocol.JsonRpc;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class TestRunToolTests
{
    private static readonly SourceFingerprint Source = new("piston-source-v2", new string('a', 64), 3);

    private static TestRunRecord Run(string id, long sequence, TestRunStatus status = TestRunStatus.Completed,
        TestRunScope scope = TestRunScope.Full, string? filter = null, ResultFreshness freshness = ResultFreshness.Current) => new()
        {
            RunId = id,
            EngineInstanceId = "engine",
            Sequence = sequence,
            Trigger = TestRunTrigger.Forced,
            Status = status,
            Scope = scope,
            Freshness = freshness,
            RequestedAt = DateTimeOffset.UnixEpoch,
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch,
            SourceBefore = Source,
            SourceAfter = Source,
            Context = new TestRunContext("/w/App.slnx", ["/w/T/T.csproj"], null, filter, filter, null, false,
            "Debug", "10.0.401", ".NET 10", "Linux", "/daemon",
            new Dictionary<string, string> { ["/w/T/T.csproj"] = "/w" }),
            Projects = [new TestRunProjectOutcome("/w/T/T.csproj", ProjectRunStatus.Completed, 2) { ProjectId = "T/T.csproj" }],
            Suites =
        [
            new TestSuite("T",
            [
                new TestResult("Ns.B.Second", "Second", TestStatus.Failed, TimeSpan.FromMilliseconds(2), null, "boom", null, null),
                new TestResult("Ns.A.First", "First", TestStatus.Passed, TimeSpan.FromMilliseconds(1), null, null, null, null),
            ], DateTimeOffset.UnixEpoch, TimeSpan.FromMilliseconds(3)) { RunId = id, ProjectId = "T/T.csproj" },
        ],
        };

    [Fact]
    public void OutcomeChangesPreserveProjectIdentityInMcpAndProtocolJson()
    {
        var run = Run("outcomes", 1) with
        {
            FixedTests = [new("A.Tests", "Shared.Test"), new("B.Tests", "Shared.Test")],
            NewlyFailingTests = [new("C.Tests", "Shared.Test")],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [run];
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var mcp = JsonDocument.Parse(tools.GetTestRun(run.RunId));
        var fixedTests = mcp.RootElement.GetProperty("fixedTests");
        (fixedTests.GetArrayLength()).ShouldBe(2);
        (fixedTests[0].GetProperty("project").GetString()).ShouldBe("A.Tests");
        (fixedTests[1].GetProperty("project").GetString()).ShouldBe("B.Tests");
        (fixedTests[1].GetProperty("key").GetString()).ShouldBe("Shared.Test");
        (mcp.RootElement.GetProperty("newlyFailingTests")[0].GetProperty("project").GetString()).ShouldBe("C.Tests");

        var dto = run.ToDto();
        ((dto.Projects!).ShouldHaveSingleItem().ProjectId).ShouldBe("T/T.csproj");
        var json = JsonSerializer.Serialize(dto, PistonJsonContext.Default.TestRunDto);
        var restored = JsonSerializer.Deserialize(json, PistonJsonContext.Default.TestRunDto)!;
        (restored.FixedTests!).ShouldBe([new("A.Tests", "Shared.Test"), new("B.Tests", "Shared.Test")]);
        (restored.NewlyFailingTests!).ShouldBe([new("C.Tests", "Shared.Test")]);
    }

    [Fact]
    public void RetriesAndFlakyEvidenceAppearInMcpAndProtocolJson()
    {
        var retried = new TestResult("Ns.C.Third", "Third", TestStatus.Passed, TimeSpan.FromMilliseconds(4), null, null, null, null)
        {
            Attempts = [new TestAttempt(TestStatus.Failed, TimeSpan.FromMilliseconds(5), "first", "at Third()")],
        };
        var evidence = new FlakinessEvidence(Source.Value, 1, 1, 1, ["feature-x"],
            [new("retries", DateTimeOffset.UnixEpoch, TestStatus.Failed, 0, null), new("run-9", DateTimeOffset.UnixEpoch, TestStatus.Passed, 0, "feature-x")]);
        var baseRun = Run("retries", 1);
        var run = baseRun with
        {
            Suites = [baseRun.Suites[0] with { Tests = [.. baseRun.Suites[0].Tests, retried] }],
            FailureClassifications = [new("T", "Ns.B.Second", FailureKind.Flaky, evidence.Describe(), evidence)],
            RetryLimit = 2,
            RetriesSkippedReason = "skipped for a reason",
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [run];

        using var mcp = JsonDocument.Parse(new TestTools(engine, NullMcpCallRecorder.Instance).GetTestRun(run.RunId));
        var root = mcp.RootElement;
        (root.GetProperty("retryLimit").GetInt32()).ShouldBe(2);
        (root.GetProperty("retriesSkippedReason").GetString()).ShouldBe("skipped for a reason");
        (root.GetProperty("summary").GetProperty("passedOnRetry").GetInt32()).ShouldBe(1);
        var third = root.GetProperty("tests").EnumerateArray().Single(t => t.GetProperty("fullyQualifiedName").GetString() == "Ns.C.Third");
        var attempt = (third.GetProperty("attempts").EnumerateArray()).ShouldHaveSingleItem();
        (attempt.GetProperty("status").GetString()).ShouldBe("Failed");
        (attempt.GetProperty("errorMessage").GetString()).ShouldBe("first");
        var flakiness = root.GetProperty("failureClassifications")[0].GetProperty("flakiness");
        (flakiness.GetProperty("source").GetString()).ShouldBe(Source.Value);
        (flakiness.GetProperty("retryOutcomes").GetInt32()).ShouldBe(1);
        (flakiness.GetProperty("otherWorktrees")[0].GetString()).ShouldBe("feature-x");
        (flakiness.GetProperty("outcomes")[1].GetProperty("worktree").GetString()).ShouldBe("feature-x");

        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(run.ToDto(), PistonJsonContext.Default.TestRunDto), PistonJsonContext.Default.TestRunDto)!;
        (restored.RetryLimit).ShouldBe(2);
        (restored.RetriesSkippedReason).ShouldBe("skipped for a reason");
        (restored.PassedOnRetry).ShouldBe(1);
        var resultDto = (retried.ToDto().Attempts!).ShouldHaveSingleItem();
        (resultDto).ShouldBe(new TestAttemptDto(TestStatusDto.Failed, 5, "first", "at Third()"));
        (baseRun.Suites[0].Tests[0].ToDto().Attempts).ShouldBeNull();
    }

    [Fact]
    public async Task RunTestsReportsTheRequestedRunsProvenance()
    {
        var engine = new StubEngine { NextRun = Run("run-1", 2) };
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        var result = await tools.RunTestsAsync(ct: CancellationToken.None);

        (result).ShouldContain("Run: run-1 | Status: Completed | Scope: Full | Filtered: no | Freshness: Current");
        (result).ShouldContain($"Source: piston-source-v2:{Source.Value}");
        (result).ShouldContain("Run tests: 2 (Passed: 1, Failed: 1, Skipped: 0)");
        (result).ShouldContain("GetTestRun(\"run-1\")");
    }

    [Fact]
    public void GetTestRunReturnsRunBoundJsonWithSortedIdentities()
    {
        var engine = new StubEngine();
        var older = Run("run-1", 1);
        var latest = Run("run-2", 2, scope: TestRunScope.Selective);
        engine.State.RecentRuns = [latest, older];
        engine.State.LastRun = latest;
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var doc = JsonDocument.Parse(tools.GetTestRun("run-1"));
        var root = doc.RootElement;

        (root.GetProperty("schema").GetString()).ShouldBe("piston.test-run/v1");
        (root.GetProperty("runId").GetString()).ShouldBe("run-1");
        (root.GetProperty("status").GetString()).ShouldBe("Completed");
        (root.GetProperty("scope").GetString()).ShouldBe("Full");
        (root.GetProperty("isCurrentFullResult").GetBoolean()).ShouldBeTrue();
        (root.GetProperty("restored").GetBoolean()).ShouldBeFalse();
        (root.GetProperty("sourceAfter").GetProperty("value").GetString()).ShouldBe(Source.Value);
        (root.GetProperty("context").GetProperty("sdkVersion").GetString()).ShouldBe("10.0.401");
        (root.GetProperty("context").GetProperty("workingDirectory").GetString()).ShouldBe("/daemon");
        (root.GetProperty("context").GetProperty("testWorkingDirectories")
            .GetProperty("/w/T/T.csproj").GetString()).ShouldBe("/w");
        (root.GetProperty("projects")[0].GetProperty("projectId").GetString()).ShouldBe("T/T.csproj");
        var tests = root.GetProperty("tests").EnumerateArray()
            .Select(t => (t.GetProperty("projectId").GetString(), t.GetProperty("fullyQualifiedName").GetString(), t.GetProperty("status").GetString()))
            .ToList();
        (tests).ShouldBe([("T/T.csproj", "Ns.A.First", "Passed"), ("T/T.csproj", "Ns.B.Second", "Failed")]);

        using var latestDoc = JsonDocument.Parse(tools.GetTestRun(""));
        (latestDoc.RootElement.GetProperty("runId").GetString()).ShouldBe("run-2");
        (latestDoc.RootElement.GetProperty("isCurrentFullResult").GetBoolean()).ShouldBeFalse();
    }

    [Fact]
    public void ProjectClosureProvenanceAppearsInMcpAndProtocolJson()
    {
        var closure = new SourceFingerprint("piston-project-closure-v1", new string('b', 64), 5);
        var run = Run("closure", 1) with
        {
            Projects = [new TestRunProjectOutcome("/w/T/T.csproj", ProjectRunStatus.Completed, 2)
            {
                ProjectId = "T/T.csproj",
                SourceBefore = closure,
                SourceAfter = closure,
                Freshness = ResultFreshness.Current,
            }],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [run];
        using var mcp = JsonDocument.Parse(new TestTools(engine, NullMcpCallRecorder.Instance).GetTestRun(run.RunId));
        var project = mcp.RootElement.GetProperty("projects")[0];
        (project.GetProperty("freshness").GetString()).ShouldBe("Current");
        (project.GetProperty("sourceBefore").GetProperty("algorithm").GetString()).ShouldBe(closure.Algorithm);
        (project.GetProperty("sourceAfter").GetProperty("value").GetString()).ShouldBe(closure.Value);

        var json = JsonSerializer.Serialize(run.ToDto(), PistonJsonContext.Default.TestRunDto);
        var restored = JsonSerializer.Deserialize(json, PistonJsonContext.Default.TestRunDto)!;
        var dto = (restored.Projects!).ShouldHaveSingleItem();
        (dto.Freshness).ShouldBe("Current");
        (dto.SourceBefore!.Value).ShouldBe(closure.Value);
        (dto.SourceAfter!.Value).ShouldBe(closure.Value);
    }

    [Fact]
    public void GetTestResultReturnsOutputAndAttachmentsForTheNewestMatchingRun()
    {
        var old = Run("run-old", 1) with
        {
            Suites =
            [
                new TestSuite("T", [new TestResult("Ns.A.First", "First", TestStatus.Passed, TimeSpan.Zero,
                    "old stdout", null, null, null)], DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = "T/T.csproj" },
            ],
        };
        var latest = Run("run-latest", 2) with
        {
            Suites =
            [
                new TestSuite("T", [new TestResult("Ns.A.First", "First", TestStatus.Failed, TimeSpan.FromMilliseconds(3),
                    "stdout", "error", "stack", null)
                {
                    ErrorOutput = "stderr",
                    Attachments =
                    [
                        new TestAttachment(".piston/artifacts/run-latest/0003-report.txt", "report.txt", "test report")
                        {
                            RunId = "run-latest",
                            Index = 3,
                            OriginalPath = "/tmp/report.txt",
                            SizeBytes = 12,
                            Retained = true,
                        },
                    ],
                }], DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = "T/T.csproj" },
            ],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [latest, old];
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var doc = JsonDocument.Parse(tools.GetTestResult("Ns.A.First"));
        var root = doc.RootElement;
        var match = (root.GetProperty("matches").EnumerateArray()).ShouldHaveSingleItem();

        (root.GetProperty("schema").GetString()).ShouldBe("piston.test-result/v1");
        (root.GetProperty("run").GetProperty("runId").GetString()).ShouldBe("run-latest");
        (match.GetProperty("standardOutput").GetString()).ShouldBe("stdout");
        (match.GetProperty("standardError").GetString()).ShouldBe("stderr");
        (match.GetProperty("errorMessage").GetString()).ShouldBe("error");
        var attachment = (match.GetProperty("attachments").EnumerateArray()).ShouldHaveSingleItem();
        (attachment.GetProperty("index").GetInt32()).ShouldBe(3);
        (attachment.GetProperty("fileName").GetString()).ShouldBe("report.txt");
        (attachment.GetProperty("retained").GetBoolean()).ShouldBeTrue();
    }

    [Fact]
    public void GetTestResultSupportsActiveRunProjectFilteringAndMethodMatching()
    {
        var run = Run("active-run", 3, status: TestRunStatus.Running) with
        {
            Suites =
            [
                new TestSuite("First", [new TestResult("Ns.Cases.Add(1,2)", "Add(1,2)", TestStatus.Passed,
                    TimeSpan.Zero, null, null, null, null) { Method = "Ns.Cases.Add" }],
                    DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = "First/Tests.csproj" },
                new TestSuite("Second", [new TestResult("Ns.Cases.Add(2,3)", "Add(2,3)", TestStatus.Passed,
                    TimeSpan.Zero, null, null, null, null) { Method = "Ns.Cases.Add" }],
                    DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = "Second/Tests.csproj" },
            ],
        };
        var engine = new StubEngine();
        engine.State.CurrentRun = run;

        using var doc = JsonDocument.Parse(new TestTools(engine, NullMcpCallRecorder.Instance)
            .GetTestResult("Ns.Cases.Add", "active", "Second/Tests.csproj"));

        var match = (doc.RootElement.GetProperty("matches").EnumerateArray()).ShouldHaveSingleItem();
        (match.GetProperty("projectId").GetString()).ShouldBe("Second/Tests.csproj");
        (match.GetProperty("fullyQualifiedName").GetString()).ShouldBe("Ns.Cases.Add(2,3)");
    }

    [Fact]
    public void GetTestResultMatchesCaseNameWithoutHashForTheRequestedFramework()
    {
        TestResult Case(string framework) => new("Ns.C.M(x: 1) #ba7816bf", "M(x: 1)", TestStatus.Passed,
            TimeSpan.Zero, null, null, null, null)
        { Method = "Ns.C.M", TargetFramework = framework };
        var run = Run("frameworks", 2) with
        {
            Suites =
            [
                new TestSuite("T", [Case("net8.0"), Case("net9.0")], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
            ],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [run];

        using var doc = JsonDocument.Parse(new TestTools(engine, NullMcpCallRecorder.Instance)
            .GetTestResult("Ns.C.M(x: 1) [net8.0]", run.RunId));

        var match = (doc.RootElement.GetProperty("matches").EnumerateArray()).ShouldHaveSingleItem();
        (match.GetProperty("targetFramework").GetString()).ShouldBe("net8.0");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetTestResultKeepsFailureClassificationsBoundToTheProject(bool useSuiteNameFallback)
    {
        var firstProject = useSuiteNameFallback ? "One" : "One/Tests.csproj";
        var secondProject = useSuiteNameFallback ? "Two" : "Two/Tests.csproj";
        var test = new TestResult("Shared.Test", "Test", TestStatus.Failed,
            TimeSpan.Zero, null, "boom", null, null);
        var run = Run("classifications", 1) with
        {
            Suites =
            [
                new TestSuite(useSuiteNameFallback ? "One" : "Tests", [test],
                    DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = useSuiteNameFallback ? null : firstProject },
                new TestSuite(useSuiteNameFallback ? "Two" : "Tests", [test],
                    DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = useSuiteNameFallback ? null : secondProject },
            ],
            FailureClassifications =
            [
                new(useSuiteNameFallback ? "One" : "Tests", "Shared.Test", FailureKind.PreExisting, "old failure")
                {
                    ProjectId = firstProject,
                },
                new(useSuiteNameFallback ? "Two" : "Tests", "Shared.Test", FailureKind.New, "new failure")
                {
                    ProjectId = secondProject,
                },
            ],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [run];

        using var doc = JsonDocument.Parse(new TestTools(engine, NullMcpCallRecorder.Instance)
            .GetTestResult("Shared.Test", run.RunId, secondProject));

        var match = (doc.RootElement.GetProperty("matches").EnumerateArray()).ShouldHaveSingleItem();
        (match.GetProperty("failureClassification").GetString()).ShouldBe("New");
    }

    [Fact]
    public void TestResultDtoCarriesSeparateStreamsAndRetainedArtifactUrl()
    {
        var result = new TestResult("Ns.Tests.Captures", "Captures", TestStatus.Passed, TimeSpan.Zero,
            "stdout", null, null, null)
        {
            ErrorOutput = "stderr",
            Attachments =
            [
                new TestAttachment(".piston/artifacts/0123456789abcdef0123456789abcdef/0002-report.txt",
                    "report.txt", "test report")
                {
                    RunId = "0123456789abcdef0123456789abcdef",
                    Index = 2,
                    OriginalPath = "/tmp/report.txt",
                    SizeBytes = 12,
                    Retained = true,
                },
            ],
        };

        var dto = result.ToDto();
        var attachment = (dto.Attachments).ShouldHaveSingleItem();

        (dto.Output).ShouldBe("stdout");
        (dto.ErrorOutput).ShouldBe("stderr");
        (attachment.FileName).ShouldBe("report.txt");
        (attachment.Url).ShouldBe("/artifacts/0123456789abcdef0123456789abcdef/2");
        (attachment.Retained).ShouldBeTrue();
    }

    [Fact]
    public void GetTestRunPreservesSolutionFallbackSuiteIdentities()
    {
        var run = Run("fallback", 1);
        var test = run.Suites[0].Tests[0] with { FullyQualifiedName = "Shared.Test" };
        run = run with
        {
            Suites =
            [
                run.Suites[0] with { Name = "One", ProjectId = null, Tests = [test] },
                run.Suites[0] with { Name = "Two", ProjectId = null, Tests = [test] },
            ],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [run];

        using var doc = JsonDocument.Parse(new TestTools(engine, NullMcpCallRecorder.Instance).GetTestRun(run.RunId));

        (doc.RootElement.GetProperty("tests").EnumerateArray()
            .Select(t => t.GetProperty("projectId").GetString())).ShouldBe(["One", "Two"]);
    }

    [Fact]
    public void GetTestRunKeepsIdenticalTestNamesSeparateByProjectId()
    {
        var run = Run("duplicate-tests", 1) with
        {
            Suites =
            [
                new TestSuite("Tests", [new("Shared.Test", "Shared.Test", TestStatus.Passed, TimeSpan.Zero, null, null, null, null)],
                    DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = "One/Tests.csproj" },
                new TestSuite("Tests", [new("Shared.Test", "Shared.Test", TestStatus.Failed, TimeSpan.Zero, null, null, null, null)],
                    DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = "Two/Tests.csproj" },
            ],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [run];
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var doc = JsonDocument.Parse(tools.GetTestRun(run.RunId));
        var tests = doc.RootElement.GetProperty("tests").EnumerateArray().ToArray();
        (tests.Length).ShouldBe(2);
        (tests[0].GetProperty("projectId").GetString()).ShouldBe("One/Tests.csproj");
        (tests[1].GetProperty("projectId").GetString()).ShouldBe("Two/Tests.csproj");
        foreach (var test in tests)
{
    (test.GetProperty("fullyQualifiedName").GetString()).ShouldBe("Shared.Test");
};
    }

    [Fact]
    public void GetTestRunReportsFilteredAndStaleRunsAsNotCurrentFullResults()
    {
        var engine = new StubEngine();
        engine.State.RecentRuns =
        [
            Run("filtered", 1, filter: "FullyQualifiedName~A"),
            Run("stale", 2, freshness: ResultFreshness.Stale),
        ];
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var filtered = JsonDocument.Parse(tools.GetTestRun("filtered"));
        (filtered.RootElement.GetProperty("isFiltered").GetBoolean()).ShouldBeTrue();
        (filtered.RootElement.GetProperty("isFullScope").GetBoolean()).ShouldBeFalse();
        (filtered.RootElement.GetProperty("isCurrentFullResult").GetBoolean()).ShouldBeFalse();

        using var stale = JsonDocument.Parse(tools.GetTestRun("stale"));
        (stale.RootElement.GetProperty("freshness").GetString()).ShouldBe("Stale");
        (stale.RootElement.GetProperty("isCurrentFullResult").GetBoolean()).ShouldBeFalse();
    }

    [Fact]
    public void GetTestRunReturnsActiveRun()
    {
        var engine = new StubEngine();
        engine.State.CurrentRun = Run("active-run", 3, status: TestRunStatus.Running, freshness: ResultFreshness.Unknown);
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var doc = JsonDocument.Parse(tools.GetTestRun("active"));

        (doc.RootElement.GetProperty("status").GetString()).ShouldBe("Running");
        (doc.RootElement.GetProperty("isTerminal").GetBoolean()).ShouldBeFalse();
    }

    [Theory]
    [InlineData(TestRunStatus.Queued)]
    [InlineData(TestRunStatus.Cancelled)]
    public void GetTestRunIncludesSolutionBeforeExecutionContextExists(TestRunStatus status)
    {
        var engine = new StubEngine();
        var run = Run("early", 1, status: status) with
        {
            SolutionPath = "/w/App.slnx",
            Context = null,
            StartedAt = null,
        };
        engine.State.CurrentRun = status == TestRunStatus.Queued ? run : null;
        engine.State.RecentRuns = [run];
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var doc = JsonDocument.Parse(tools.GetTestRun(status == TestRunStatus.Queued ? "active" : run.RunId));
        (doc.RootElement.GetProperty("solutionPath").GetString()).ShouldBe("/w/App.slnx");
        (doc.RootElement.GetProperty("context").ValueKind).ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public void BuildFailureDiagnosticsAreRunBoundInMcpAndProtocol()
    {
        const string diagnostic = "/w/Code.cs(15,9): error CS0103: MissingSymbol [App.csproj]";
        var failed = Run("failed-build", 1, status: TestRunStatus.BuildFailed) with
        {
            Build = new BuildResult(BuildStatus.Failed, [diagnostic], [], TimeSpan.FromMilliseconds(12))
            {
                OmittedErrors = 2,
                OmittedWarnings = 3,
            },
            Suites = [],
            Projects = [],
        };
        var engine = new StubEngine();
        engine.State.RecentRuns = [Run("newer", 2), failed];
        engine.State.LastBuild = new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.Zero);
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);
        using var doc = JsonDocument.Parse(tools.GetTestRun(failed.RunId));
        var root = doc.RootElement;
        (root.GetProperty("status").GetString()).ShouldBe("BuildFailed");
        (root.GetProperty("freshness").GetString()).ShouldBe("Current");
        (root.GetProperty("isCurrentFullResult").GetBoolean()).ShouldBeFalse();
        (root.GetProperty("tests").GetArrayLength()).ShouldBe(0);
        (root.GetProperty("build").GetProperty("status").GetString()).ShouldBe("Failed");
        (root.GetProperty("build").GetProperty("errors")[0].GetString()).ShouldBe(diagnostic);
        (root.GetProperty("build").GetProperty("omittedErrors").GetInt32()).ShouldBe(2);
        (root.GetProperty("build").GetProperty("omittedWarnings").GetInt32()).ShouldBe(3);

        var json = JsonSerializer.Serialize(failed.ToDto(), JsonRpcSerializer.Options);
        var dto = JsonSerializer.Deserialize<TestRunDto>(json, JsonRpcSerializer.Options)!;
        (dto.RunId).ShouldBe(failed.RunId);
        (dto.Build!.Status).ShouldBe(BuildStatusDto.Failed);
        (dto.Build.Errors).ShouldBe([diagnostic]);
        (dto.Build.OmittedErrors).ShouldBe(2);
        (dto.Build.OmittedWarnings).ShouldBe(3);
        (dto.Build.DurationMs).ShouldBe(12);
        (Run("no-build", 3).ToDto().Build).ShouldBeNull();
    }

    [Fact]
    public void SelectionExplanationAndReasonsRoundTripThroughTheProtocolAndMcp()
    {
        var reason = new TestSelectionReason("/w/src/A.cs", "4", "3-5", "class", "/w/T/T.csproj", Branches: [new(4, 1, 2)]);
        var baseRun = Run("selective", 4, scope: TestRunScope.Selective);
        var run = baseRun with
        {
            Context = baseRun.Context! with
            {
                SelectionExplanation = "Selected by changed lines.",
                SelectionReasons = new Dictionary<string, IReadOnlyList<TestSelectionReason>> { ["Ns.A.First"] = [reason] },
            },
        };

        var json = JsonSerializer.Serialize(run.ToDto(), JsonRpcSerializer.Options);
        var dto = JsonSerializer.Deserialize<TestRunDto>(json, JsonRpcSerializer.Options)!;

        (dto.SelectionExplanation).ShouldBe("Selected by changed lines.");
        var mapped = ((dto.SelectionReasons!).ShouldHaveSingleItem().Value).ShouldHaveSingleItem();
        ((mapped.FilePath, mapped.ChangedLines, mapped.ExecutedLines, mapped.Granularity)).ShouldBe(("/w/src/A.cs", "4", "3-5", "class"));
        (mapped.Branches).ShouldBe([new BranchLineDto(4, 1, 2)]);
        (Run("full", 5).ToDto().SelectionReasons).ShouldBeNull();

        var engine = new StubEngine();
        engine.State.RecentRuns = [run, Run("full", 5)];
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);
        using var document = JsonDocument.Parse(tools.GetTestRun("selective"));
        var context = document.RootElement.GetProperty("context");
        (context.GetProperty("selectionExplanation").GetString()).ShouldBe("Selected by changed lines.");
        var reasons = context.GetProperty("selectionReasons").GetProperty("Ns.A.First");
        (reasons.GetArrayLength()).ShouldBe(1);
        (reasons[0].GetProperty("filePath").GetString()).ShouldBe(reason.FilePath);
        (reasons[0].GetProperty("changedLines").GetString()).ShouldBe(reason.ChangedLines);
        (reasons[0].GetProperty("executedLines").GetString()).ShouldBe(reason.ExecutedLines);
        (reasons[0].GetProperty("granularity").GetString()).ShouldBe(reason.Granularity);
        (reasons[0].GetProperty("projectPath").GetString()).ShouldBe(reason.ProjectPath);
        ((
            reasons[0].GetProperty("branches")[0].GetProperty("line").GetInt32(),
            reasons[0].GetProperty("branches")[0].GetProperty("taken").GetInt32(),
            reasons[0].GetProperty("branches")[0].GetProperty("total").GetInt32())).ShouldBe((4, 1, 2));

        using var fullDocument = JsonDocument.Parse(tools.GetTestRun("full"));
        var fullContext = fullDocument.RootElement.GetProperty("context");
        (fullContext.GetProperty("selectionExplanation").ValueKind).ShouldBe(JsonValueKind.Null);
        (fullContext.GetProperty("selectionReasons").ValueKind).ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public void GetTestRunRejectsUnknownRun()
    {
        var tools = new TestTools(new StubEngine(), NullMcpCallRecorder.Instance);

        var ex = (() => tools.GetTestRun("missing")).ShouldThrowExactly<McpException>();
        (ex.Message).ShouldContain("missing");
        _ = (() => tools.GetTestRun("")).ShouldThrowExactly<McpException>();
    }

    [Fact]
    public void GetTestResultsIdentifiesLatestRunAndSuiteRuns()
    {
        var engine = new StubEngine();
        var run = Run("run-9", 9) with
        {
            Restored = true,
            Freshness = ResultFreshness.Unknown,
            FreshnessReason = "Restored from the previous Piston session; not re-verified since restart.",
        };
        engine.State.LastRun = run;
        engine.State.TestSuites = run.Suites.Select(s => s with { Restored = true }).ToList();
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        var result = tools.GetTestResults();

        (result).ShouldContain("Latest Run: run-9 | Status: Completed");
        (result).ShouldContain("Restored: Restored from the previous Piston session; not re-verified since restart.");
        (result).ShouldContain("Suite: T [T/T.csproj] (run run-9) (restored; not re-verified)");
        (result).ShouldContain("may combine several runs");
    }
    [Fact]
    public void GetTestRunAndResultsReportLocallyQueuedRunWithoutAdmission()
    {
        var engine = new StubEngine();
        engine.State.CurrentRun = Run("queued-run", 4, status: TestRunStatus.Queued, freshness: ResultFreshness.Unknown)
            with
        { StartedAt = null };
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        using var doc = JsonDocument.Parse(tools.GetTestRun("active"));
        (doc.RootElement.GetProperty("status").GetString()).ShouldBe("Queued");
        (doc.RootElement.TryGetProperty("admission", out _)).ShouldBeFalse();

        var results = tools.GetTestResults();
        (results).ShouldContain("Active Run: queued-run | Status: Queued");
        (results).ShouldNotContain("Admission:");
    }
}
