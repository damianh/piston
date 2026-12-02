// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Nodes;
using Piston.Engine.Models;
using Piston.Hosting.Protocol;
using Piston.Protocol.JsonRpc;
using Piston.Tests.Mcp;
using Xunit;

namespace Piston.Tests.Protocol;

public sealed class HistoryCommandTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static StoredRun Run(string id, params StoredTestResult[] results) => new(
        new StoredRunSummary(id, TestRunTrigger.FileChange, TestRunStatus.Completed, TestRunScope.Selective, IsFullScope: false,
            ResultFreshness.Current, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(3), "abc123", 1, 1, 0),
        results);

    [Fact]
    public async Task GetRuns_WithHistoryOff_ReportsDisabled()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.HistoryGetRuns, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeFalse();
        (result["runs"]!.AsArray()).ShouldBeEmpty();
    }

    [Fact]
    public async Task GetRuns_ReturnsSummariesWithEnumsAsStrings()
    {
        var engine = new StubEngine { StoredRuns = [Run("r2"), Run("r1")] };
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.HistoryGetRuns, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeTrue();
        var runs = result["runs"]!.AsArray();
        (runs.Select(r => r!["runId"]!.GetValue<string>())).ShouldBe(["r2", "r1"]);
        (runs[0]!["trigger"]!.GetValue<string>()).ShouldBe("FileChange");
        (runs[0]!["scope"]!.GetValue<string>()).ShouldBe("Selective");
        (runs[0]!["freshness"]!.GetValue<string>()).ShouldBe("Current");
        (runs[0]!["source"]!.GetValue<string>()).ShouldBe("abc123");
    }

    [Fact]
    public async Task GetRun_ReturnsPerTestResults()
    {
        var engine = new StubEngine
        {
            StoredRuns = [Run("r1",
                new StoredTestResult("A.Tests", "A.Passes", TestStatus.Passed, 12, null, null),
                new StoredTestResult("A.Tests", "A.Fails", TestStatus.Failed, 30, "boom", "at A.Fails()"))],
        };
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.HistoryGetRun, new JsonObject { ["runId"] = "r1" }, _ct);

        (result!["summary"]!["runId"]!.GetValue<string>()).ShouldBe("r1");
        var results = result["results"]!.AsArray();
        (results.Count).ShouldBe(2);
        (results[1]!["status"]!.GetValue<string>()).ShouldBe("Failed");
        (results[1]!["errorMessage"]!.GetValue<string>()).ShouldBe("boom");
        (results[1]!["durationMs"]!.GetValue<double>()).ShouldBe(30);
    }

    [Fact]
    public async Task GetRunPair_ReturnsBothRunsWithPerTestResults()
    {
        var engine = new StubEngine
        {
            StoredRuns =
            [
                Run("r2", new StoredTestResult("A.Tests", "A.Current", TestStatus.Passed, 12, null, null)),
                Run("r1", new StoredTestResult("A.Tests", "A.Baseline", TestStatus.Failed, 30, "boom", null)),
            ],
        };
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.HistoryGetRunPair,
            new JsonObject { ["runId"] = "r2", ["baselineId"] = "r1" }, _ct);

        (result!["run"]!["summary"]!["runId"]!.GetValue<string>()).ShouldBe("r2");
        (result["run"]!["results"]![0]!["test"]!.GetValue<string>()).ShouldBe("A.Current");
        (result["baseline"]!["summary"]!["runId"]!.GetValue<string>()).ShouldBe("r1");
        (result["baseline"]!["results"]![0]!["errorMessage"]!.GetValue<string>()).ShouldBe("boom");
    }

    [Fact]
    public async Task GetTestMarks_CombinesLatestFailuresWithFlakyTests()
    {
        var entry = new TestHistoryEntry("r1", DateTimeOffset.UnixEpoch, TestStatus.Passed, 5, "abc");
        var engine = new StubEngine
        {
            LatestFailures =
            [
                new FailureClassification("A.Tests", "A.Broke", FailureKind.New, "Passed in run r1."),
                new FailureClassification("A.Tests", "A.Wobbles", FailureKind.Flaky, "Passed and failed on abc."),
            ],
            Histories =
            [
                new TestHistory("A.Tests", "A.Wobbles", [entry], Flakiness: new FlakinessEvidence("abc", 1, 1, 0, [], [])),
                new TestHistory("A.Tests", "A.WobblesButPassing", [entry], Flakiness: new FlakinessEvidence("abc", 1, 1, 0, [], [])),
                new TestHistory("A.Tests", "A.Steady", [entry], Flakiness: null),
            ],
        };
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.HistoryGetTestMarks, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeTrue();
        var marks = result["tests"]!.AsArray().ToDictionary(m => m!["test"]!.GetValue<string>());
        (marks.Keys).ShouldBe(["A.Broke", "A.Wobbles", "A.WobblesButPassing"]);
        (marks["A.Broke"]!["failureKind"]!.GetValue<string>()).ShouldBe("New");
        (marks["A.Broke"]!["flaky"]!.GetValue<bool>()).ShouldBeFalse();
        (marks["A.Wobbles"]!["flaky"]!.GetValue<bool>()).ShouldBeTrue();
        (marks["A.WobblesButPassing"]!["failureKind"]).ShouldBeNull();
    }

    [Fact]
    public async Task GetTestMarks_CarryFlakyEvidence()
    {
        var at = DateTimeOffset.UnixEpoch;
        var failingEvidence = new FlakinessEvidence(null, 1, 1, 1, [], [new("r2", at, TestStatus.Failed, 0, null), new("r2", at, TestStatus.Passed, 1, null)]);
        var passingEvidence = new FlakinessEvidence("abcdef", 2, 1, 0, ["feature-x"], [new("r9", at, TestStatus.Failed, 0, "feature-x")]);
        var engine = new StubEngine
        {
            LatestFailures =
            [
                new FailureClassification("A.Tests", "A.Wobbles", FailureKind.Flaky, failingEvidence.Describe(), failingEvidence)
                {
                    ProjectId = "One/A.Tests.csproj",
                },
            ],
            Histories =
            [
                new TestHistory("A.Tests", "A.Wobbles", [], failingEvidence) { ProjectId = "One/A.Tests.csproj" },
                new TestHistory("A.Tests", "A.Wobbles", [], passingEvidence) { ProjectId = "Two/A.Tests.csproj" },
            ],
        };

        var result = await new EngineCommandDispatcher(engine).HandleCommandAsync(ProtocolMethods.HistoryGetTestMarks, null, _ct);

        var marks = result!["tests"]!.AsArray().ToDictionary(m => m!["projectId"]!.GetValue<string>());
        (marks.Count).ShouldBe(2);
        var failing = marks["One/A.Tests.csproj"]!["flakiness"]!;
        (failing["source"]).ShouldBeNull();
        (failing["retryOutcomes"]!.GetValue<int>()).ShouldBe(1);
        (failing["outcomes"]![1]!["attempt"]!.GetValue<int>()).ShouldBe(1);
        (failing["summary"]!.GetValue<string>()).ShouldStartsWith("Passed 1 and failed 1 time(s) within run r2");
        (marks["Two/A.Tests.csproj"]!["failureKind"]).ShouldBeNull();
        var passing = marks["Two/A.Tests.csproj"]!["flakiness"]!;
        (passing["source"]!.GetValue<string>()).ShouldBe("abcdef");
        (passing["otherWorktrees"]!.AsArray().Select(w => w!.GetValue<string>())).ShouldBe(["feature-x"]);
        (passing["outcomes"]![0]!["worktree"]!.GetValue<string>()).ShouldBe("feature-x");
    }

    [Fact]
    public async Task GetRun_IncludesRetryAttemptsAndCounts()
    {
        var run = Run("r1", new StoredTestResult("A.Tests", "A.Wobbles", TestStatus.Passed, 12, null, null,
            [new StoredAttempt(TestStatus.Failed, 8, "first")])
        { ProjectId = "One/A.Tests.csproj" });
        var engine = new StubEngine { StoredRuns = [run with { Summary = run.Summary with { Retried = 1, PassedOnRetry = 1 } }] };

        var result = await new EngineCommandDispatcher(engine).HandleCommandAsync(ProtocolMethods.HistoryGetRun, new JsonObject { ["runId"] = "r1" }, _ct);

        (result!["summary"]!["retried"]!.GetValue<int>()).ShouldBe(1);
        (result["summary"]!["passedOnRetry"]!.GetValue<int>()).ShouldBe(1);
        (result["results"]![0]!["projectId"]!.GetValue<string>()).ShouldBe("One/A.Tests.csproj");
        var attempt = (result["results"]![0]!["attempts"]!.AsArray()).ShouldHaveSingleItem()!;
        (attempt["status"]!.GetValue<string>()).ShouldBe("Failed");
        (attempt["errorMessage"]!.GetValue<string>()).ShouldBe("first");
    }

    [Fact]
    public async Task GetTestMarks_WithHistoryOff_ReportsDisabled()
    {
        var result = await new EngineCommandDispatcher(new StubEngine()).HandleCommandAsync(ProtocolMethods.HistoryGetTestMarks, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeFalse();
    }

    [Fact]
    public async Task GetTestHistory_ReturnsEntriesOldestFirstWithStatusAsString()
    {
        var engine = new StubEngine
        {
            Histories =
            [
                new TestHistory("A.Tests", "A.One", [
                    new TestHistoryEntry("r1", DateTimeOffset.UnixEpoch, TestStatus.Passed, 5, "abc"),
                    new TestHistoryEntry("r2", DateTimeOffset.UnixEpoch.AddMinutes(1), TestStatus.Failed, 9, null),
                ], Flakiness: null) { ProjectId = "tests/A.Tests/A.Tests.csproj" },
            ],
        };
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.HistoryGetTestHistory, new JsonObject { ["test"] = "A.One", ["projectId"] = "tests/A.Tests/A.Tests.csproj" }, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeTrue();
        var test = (result["tests"]!.AsArray()).ShouldHaveSingleItem()!;
        (test["runs"]!.AsArray().Select(r => r!["status"]!.GetValue<string>())).ShouldBe(["Passed", "Failed"]);
        (engine.LastHistoryProject).ShouldBe("tests/A.Tests/A.Tests.csproj");
    }

    [Fact]
    public async Task GetTestHistory_UnknownProject_IsInvalidParams()
    {
        var engine = new StubEngine { GetTestHistoryError = new ArgumentException("'Unknown/Tests.csproj' is not a test project ID in this solution.") };
        var dispatcher = new EngineCommandDispatcher(engine);

        var error = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.HistoryGetTestHistory, new JsonObject { ["test"] = "A.One", ["projectId"] = "Unknown/Tests.csproj" }, _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (error.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
        (error.Message).ShouldBe(engine.GetTestHistoryError.Message);
    }

    [Fact]
    public async Task GetTestHistory_WithHistoryOff_ReportsDisabled()
    {
        var result = await new EngineCommandDispatcher(new StubEngine()).HandleCommandAsync(
            ProtocolMethods.HistoryGetTestHistory, new JsonObject { ["test"] = "A.One" }, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeFalse();
        (result["tests"]!.AsArray()).ShouldBeEmpty();
    }

    [Fact]
    public async Task GetRun_UnknownOrMissingId_ReturnsNull()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine { StoredRuns = [Run("r1")] });

        (await dispatcher.HandleCommandAsync(ProtocolMethods.HistoryGetRun, new JsonObject { ["runId"] = "nope" }, _ct)).ShouldBeNull();
        (await dispatcher.HandleCommandAsync(ProtocolMethods.HistoryGetRun, null, _ct)).ShouldBeNull();
    }
}
