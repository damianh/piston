// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Server;
using Piston.Engine;
using Piston.Engine.Models;
using Piston.Mcp.Tools;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class TestToolsTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly IMcpCallRecorder NullRecorder = NullMcpCallRecorder.Instance;

    [Fact]
    public void RunTestsToolMetadataPreservesWireName()
    {
        var tools = new TestTools(new StubEngine(), NullRecorder);
        var method = typeof(TestTools).GetMethod(nameof(TestTools.RunTestsAsync))!;
        var tool = McpServerTool.Create(method, tools);

        (tool.ProtocolTool.Name).ShouldBe("run_tests");
    }

    [Fact]
    public async Task RecordedCallsUseMcpToolNames()
    {
        var recorder = new CapturingRecorder();
        var engine = new StubEngine();
        var tools = new TestTools(engine, recorder);
        var advertised = typeof(TestTools).GetMethods()
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(m => McpServerTool.Create(m, tools).ProtocolTool.Name)
            .ToHashSet();

        _ = tools.GetTestResults();
        _ = (() => tools.GetTestRun("missing")).ShouldThrow<Exception>();
        _ = (() => tools.GetTestResult("missing")).ShouldThrow<Exception>();
        _ = tools.SetTestFilter("");
        _ = tools.ClearResults();
        _ = tools.StopTest();
        _ = await tools.RunTestsAsync(ct: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2), _ct);

        (recorder.ToolNames).ShouldBe(["get_test_results", "get_test_run", "get_test_result", "set_test_filter", "clear_results", "stop_test", "run_tests"]);
        foreach (var name in recorder.ToolNames)
{
    (advertised).ShouldContain(name);
};
    }

    [Fact]
    public void StopTestResolvesTheProjectFromTheSolutionDirectory()
    {
        var engine = new StubEngine();
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "w", "App.slnx");
        var tools = new TestTools(engine, new CapturingRecorder());

        var result = tools.StopTest(Path.Combine("tests", "Hangs.Tests.csproj"));

        var expected = Path.Combine(Path.GetTempPath(), "w", "tests", "Hangs.Tests.csproj");
        (engine.LastStopTestProject).ShouldBe(expected);
        (result).ShouldContain($"Stopped {expected} (running Ns.Hangs)");
    }

    [Fact]
    public void StopTestWithoutARunningTestSaysSo()
    {
        var tools = new TestTools(new StubEngine(), new CapturingRecorder());

        (tools.StopTest()).ShouldBe("No test project is running.");
    }

    private sealed class CapturingRecorder : IMcpCallRecorder
    {
        public List<string> ToolNames { get; } = [];

        public void Record(string toolName, string? paramsSummary, string? resultSummary, double durationMs, bool succeeded)
            => ToolNames.Add(toolName);
    }

    [Theory]
    [InlineData(PistonPhase.Idle)]
    [InlineData(PistonPhase.Watching)]
    public async Task RunTestsReturnsResultSummary(PistonPhase completedPhase)
    {
        var engine = new StubEngine { CompletedPhase = completedPhase };
        engine.State.Phase = PistonPhase.Idle;
        engine.State.CompletedTests = 5;
        engine.State.TotalExpectedTests = 5;
        engine.State.TestSuites =
        [
            new TestSuite("Suite1",
            [
                new TestResult("Test1", "Test1", TestStatus.Passed, TimeSpan.FromMilliseconds(100), null, null, null, null),
                new TestResult("Test2", "Test2", TestStatus.Passed, TimeSpan.FromMilliseconds(200), null, null, null, null),
            ], DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(300)),
        ];

        var tools = new TestTools(engine, NullRecorder);
        var result = await tools.RunTestsAsync(ct: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2), _ct);

        (engine.ForceRunCalled).ShouldBeTrue();
        (result).ShouldContain($"Phase: {completedPhase}");
        (result).ShouldContain("Passed: 2");
        (result).ShouldContain("Suites: 1");
    }

    [Fact]
    public async Task RunTestsCancellationStopsWaitingForEngine()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StubEngine { ForceRunCompletion = completion.Task };
        var tools = new TestTools(engine, NullRecorder);
        using var cts = new CancellationTokenSource();
        var run = tools.RunTestsAsync(ct: cts.Token);
        cts.Cancel();

        try
        {
            _ = await (() => run.WaitAsync(TimeSpan.FromSeconds(2), _ct)).ShouldThrowAsync<OperationCanceledException>();
            (engine.ForceRunCalled).ShouldBeTrue();
        }
        finally
        {
            completion.SetResult();
        }
    }

    [Fact]
    public void GetTestHistoryListsRunsNewestFirstAsRecorded()
    {
        var at = new DateTimeOffset(2025, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var engine = new StubEngine
        {
            Histories =
            [
                new("A.Tests", "A.Tests.One [net10.0]",
                [
                    new("run-1", at, TestStatus.Passed, 12.4, "abcdef0123456789"),
                    new("run-2", at.AddMinutes(1), TestStatus.Failed, 3, null),
                ], Flakiness: null) { ProjectId = "tests/A.Tests/A.Tests.csproj" },
            ],
        };

        var text = new TestTools(engine, NullRecorder).GetTestHistory("A.Tests.One", " tests/A.Tests/A.Tests.csproj ");

        (engine.LastHistoryProject).ShouldBe("tests/A.Tests/A.Tests.csproj");
        (text).StartsWith("A.Tests [tests/A.Tests/A.Tests.csproj] :: A.Tests.One [net10.0]", StringComparison.Ordinal).ShouldBeTrue();
        var passed = text.IndexOf("2025-03-04 05:06:07Z Passed        12ms run run-1 (abcdef012345)", StringComparison.Ordinal);
        var failed = text.IndexOf("2025-03-04 05:07:07Z Failed         3ms run run-2 (unknown source)", StringComparison.Ordinal);
        (failed > 0 && passed > failed).ShouldBeTrue(text);
    }

    [Fact]
    public void GetTestHistoryWithoutATestListsFlakyTests()
    {
        var engine = new StubEngine
        {
            Histories =
            [
                new("A.Tests", "A.Tests.Steady", [], Flakiness: null),
                new("A.Tests", "A.Tests.Wobbly", [], Flakiness: new FlakinessEvidence("abc", 1, 1, 0, [], [])) { ProjectId = "tests/A.Tests/A.Tests.csproj" },
            ],
        };

        var text = new TestTools(engine, NullRecorder).GetTestHistory();

        (text.ReplaceLineEndings("\n")).ShouldBe("A.Tests [tests/A.Tests/A.Tests.csproj] :: A.Tests.Wobbly (flaky)\n  Evidence: Passed 1 and failed 1 time(s) on source abc.");
    }

    [Fact]
    public void GetTestHistoryShowsEvidenceRetriesAndOtherWorktreeOutcomes()
    {
        var at = new DateTimeOffset(2025, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var source = "abcdef0123456789";
        var evidence = new FlakinessEvidence(source, 2, 1, 1, ["feature-x"],
        [
            new("run-2", at.AddMinutes(1), TestStatus.Passed, 1, null),
            new("run-2", at.AddMinutes(1), TestStatus.Failed, 0, null),
            new("run-9", at, TestStatus.Passed, 0, "feature-x"),
        ]);
        var engine = new StubEngine
        {
            Histories =
            [
                new("A.Tests", "A.Tests.One",
                [
                    new("run-2", at.AddMinutes(1), TestStatus.Failed, 3, source),
                    new("run-2", at.AddMinutes(1), TestStatus.Passed, 4, source, Attempt: 1),
                ], evidence) { ProjectId = "tests/A.Tests/A.Tests.csproj" },
            ],
        };

        var text = new TestTools(engine, NullRecorder).GetTestHistory("A.Tests.One");

        (text).ShouldContain("A.Tests [tests/A.Tests/A.Tests.csproj] :: A.Tests.One (flaky)");
        (text).ShouldContain("  Evidence: Passed 2 and failed 1 time(s) on source abcdef012345 (1 from in-run retries; other worktrees: feature-x).");
        (text).ShouldContain("  2025-03-04 05:06:07Z Passed  run run-9 in worktree feature-x");
        (text).ShouldContain("  2025-03-04 05:07:07Z Passed         4ms run run-2 retry 1 (abcdef012345)");
        (text).ShouldContain("  2025-03-04 05:07:07Z Failed         3ms run run-2 (abcdef012345)");
    }

    [Fact]
    public void GetTestHistoryExplainsWhenHistoryIsOffOrEmpty()
    {
        (new TestTools(new StubEngine(), NullRecorder).GetTestHistory("A.B")).Contains("history is off", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
        var engine = new StubEngine { Histories = [] };
        (new TestTools(engine, NullRecorder).GetTestHistory("A.B")).ShouldBe("No history is recorded for 'A.B'.");
        (new TestTools(engine, NullRecorder).GetTestHistory("")).ShouldBe("No flaky tests are recorded.");
    }

    [Fact]
    public void GetTestResultsReturnsFormattedOutput()
    {
        var engine = new StubEngine();
        engine.State.Phase = PistonPhase.Idle;
        engine.State.CompletedTests = 3;
        engine.State.TotalExpectedTests = 3;
        engine.State.TestSuites =
        [
            new TestSuite("Suite1",
            [
                new TestResult("NS.Test1", "Test1", TestStatus.Passed, TimeSpan.FromMilliseconds(50), null, null, null, null),
                new TestResult("NS.Test2", "Test2", TestStatus.Failed, TimeSpan.FromMilliseconds(100), null, "Assert failed", "at line 5", null),
                new TestResult("NS.Test3", "Test3", TestStatus.Skipped, TimeSpan.Zero, null, null, null, null),
            ], DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(150)),
        ];

        var tools = new TestTools(engine, NullRecorder);
        var result = tools.GetTestResults();

        (result).ShouldContain("Phase: Idle");
        (result).ShouldContain("Passed: 1");
        (result).ShouldContain("Failed: 1");
        (result).ShouldContain("Skipped: 1");
        (result).ShouldContain("Suite: Suite1");
        (result).ShouldContain("[Passed] Test1");
        (result).ShouldContain("[Failed] Test2");
        (result).ShouldContain("Assert failed");
        (result).ShouldContain("[Skipped] Test3");
        (result).ShouldContain("50ms");
    }

    [Fact]
    public void GetTestResultsWithNoSuitesReturnsEmpty()
    {
        var engine = new StubEngine();
        engine.State.Phase = PistonPhase.Idle;

        var tools = new TestTools(engine, NullRecorder);
        var result = tools.GetTestResults();

        (result).ShouldContain("Phase: Idle");
        (result).ShouldContain("Tests: 0/0");
    }

    [Fact]
    public void SetTestFilterSetsFilter()
    {
        var engine = new StubEngine();

        var tools = new TestTools(engine, NullRecorder);
        var result = tools.SetTestFilter("MyTest");

        (engine.LastFilter).ShouldBe("MyTest");
        (result).ShouldContain("MyTest");
    }

    [Fact]
    public void SetTestFilterEmptyClearsFilter()
    {
        var engine = new StubEngine();

        var tools = new TestTools(engine, NullRecorder);
        var result = tools.SetTestFilter("");

        (engine.LastFilter).ShouldBeNull();
        (result).ShouldContain("(none)");
    }

    [Fact]
    public void ClearResultsCallsEngine()
    {
        var engine = new StubEngine();

        var tools = new TestTools(engine, NullRecorder);
        var result = tools.ClearResults();

        (engine.ClearResultsCalled).ShouldBeTrue();
        (result).ShouldContain("Results cleared");
        var description = typeof(TestTools).GetMethod(nameof(TestTools.ClearResults))!
            .GetCustomAttribute<DescriptionAttribute>()!.Description;
        (description).ShouldContain("persisted coverage in the current solution directory");
    }
}
