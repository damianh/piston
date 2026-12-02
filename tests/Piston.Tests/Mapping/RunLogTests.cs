// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Nodes;
using Piston.Engine;
using Piston.Engine.Models;
using Piston.Hosting.Mapping;
using Piston.Hosting.Protocol;
using Piston.Protocol.JsonRpc;
using Piston.Tests.Mcp;
using Xunit;

namespace Piston.Tests.Mapping;

public sealed class RunLogTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void FindRunLog_ReturnsTheLogOfTheProjectsLatestRun()
    {
        var other = Log("B.Tests.csproj", "other project");
        var latest = Log("A.Tests.csproj", "multi-targeted run");
        var state = new PistonState
        {
            TestSuites =
            [
                Suite("B.Tests", other, "run-1", Test("B.T1", null)),
                Suite("A.Tests", latest, "run-2", Test("A.T1", "net8.0"), Test("A.T1", "net10.0")),
            ],
        };

        var dto = state.FindRunLog("A.Tests");

        (dto).ShouldNotBeNull();
        (dto.RunId).ShouldBe("run-2");
        (dto.Runner).ShouldBe("VSTest");
        (dto.ExitCode).ShouldBe(1);
        ((dto.Entries).ShouldHaveSingleItem().Message).ShouldBe("multi-targeted run");
    }

    [Fact]
    public void FindRunLog_DuplicateNamesAreSelectedByProjectId()
    {
        var state = new PistonState
        {
            TestSuites =
            [
                Suite("Tests", Log("One.Tests.csproj", "first"), "run-1", Test("T.One", null)) with { ProjectId = "One/Tests.csproj" },
                Suite("Tests", Log("Two.Tests.csproj", "second"), "run-2", Test("T.Two", null)) with { ProjectId = "Two/Tests.csproj" },
            ],
        };

        ((state.FindRunLog("One/Tests.csproj")!.Entries).ShouldHaveSingleItem().Message).ShouldBe("first");
        ((state.FindRunLog("Two/Tests.csproj")!.Entries).ShouldHaveSingleItem().Message).ShouldBe("second");
        (state.FindRunLog("Tests")).ShouldBeNull();
    }

    [Fact]
    public void FindRunLog_SolutionFallbackUsesTheSuiteName()
    {
        var state = new PistonState
        {
            TestSuites =
            [
                Suite("One", Log("All.slnx", "first"), "run-1", Test("Shared.Test", null)) with { ProjectId = null },
                Suite("Two", Log("All.slnx", "second"), "run-1", Test("Shared.Test", null)) with { ProjectId = null },
            ],
        };

        ((state.FindRunLog("One")!.Entries).ShouldHaveSingleItem().Message).ShouldBe("first");
        ((state.FindRunLog("Two")!.Entries).ShouldHaveSingleItem().Message).ShouldBe("second");
    }

    [Fact]
    public void FindRunLog_AfterASelectiveRun_ReturnsTheLatestSuitesLog()
    {
        // A selective run keeps the project's untouched results in the earlier suite and appends its own.
        var state = new PistonState
        {
            TestSuites =
            [
                Suite("A.Tests", Log("A.Tests.csproj", "full run"), "run-1", Test("A.T1", null)),
                Suite("A.Tests", Log("A.Tests.csproj", "selective run"), "run-2", Test("A.T2", null))
                    with { Timestamp = Now.AddMinutes(1) },
            ],
        };

        var dto = state.FindRunLog("A.Tests");

        (dto).ShouldNotBeNull();
        (dto.RunId).ShouldBe("run-2");
        ((dto.Entries).ShouldHaveSingleItem().Message).ShouldBe("selective run");
    }

    [Fact]
    public void FindRunLog_UnknownProjectOrNoLog_ReturnsNull()
    {
        var state = new PistonState
        {
            TestSuites = [Suite("A.Tests", log: null, runId: null, Test("A.T1", null))],
        };

        (state.FindRunLog("A.Tests")).ShouldBeNull();
        (state.FindRunLog("a.tests")).ShouldBeNull();
        (state.FindRunLog("Missing.Tests")).ShouldBeNull();
    }

    [Fact]
    public async Task Dispatcher_GetRunLog_ReturnsTheLog()
    {
        var engine = new StubEngine();
        engine.State.TestSuites = [Suite("A.Tests", Log("A.Tests.csproj", "hello"), "run-1", Test("A.T1", null))];
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.TestsGetRunLog, JsonNode.Parse("""{"projectId":"A.Tests"}"""), _ct);

        var log = result!["log"]!;
        (log["projectPath"]!.GetValue<string>()).ShouldBe("A.Tests.csproj");
        (log["entries"]![0]!["message"]!.GetValue<string>()).ShouldBe("hello");
    }

    [Fact]
    public async Task Dispatcher_GetRunLog_WithoutProject_IsInvalidParams()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var ex = await (() =>
            dispatcher.HandleCommandAsync(ProtocolMethods.TestsGetRunLog, JsonNode.Parse("{}"), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2100)] // beyond what the log retains, so it already has an omitted marker
    public async Task Dispatcher_GetRunLog_FullLogOfLongLines_FitsInOneMessage(int lines)
    {
        // Every character of this filler needs escaping in JSON, the worst case for the serialized size.
        var filler = new string('\u0001', 4000);
        var log = new ExecutionLog("A.Tests.csproj") { Runner = "VSTest", ExitCode = 1 };
        for (var i = 0; i < lines; i++)
        {
            log.Append("stdout", $"line {i}:\"<é>\n{filler}");
        }

        var engine = new StubEngine();
        engine.State.TestSuites = [Suite("A.Tests", log, "run-1", Test("A.T1", null))];
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.TestsGetRunLog, JsonNode.Parse("""{"projectId":"A.Tests"}"""), _ct);
        var message = JsonRpcSerializer.Serialize(new JsonRpcResponse("1", result));

        (message.Length < MessageFramer.DefaultMaxMessageSize).ShouldBeTrue($"Serialized run log is {message.Length} bytes.");

        var entries = result!["log"]!["entries"]!.AsArray();
        var marker = (entries).Where(e => e!["category"]!.GetValue<string>() == ExecutionLog.OmittedCategory).ShouldHaveSingleItem();
        var omitted = result["log"]!["omittedEntries"]!.GetValue<int>();
        (marker!["message"]!.GetValue<string>()).Contains($"{omitted} line(s) omitted", StringComparison.Ordinal).ShouldBeTrue();
        (entries.Count - 1 + omitted).ShouldBe(lines);
        (entries[0]!["message"]!.GetValue<string>()).StartsWith("line 0:", StringComparison.Ordinal).ShouldBeTrue();
        (entries[^1]!["message"]!.GetValue<string>()).StartsWith($"line {lines - 1}:", StringComparison.Ordinal).ShouldBeTrue();
    }

    private static ExecutionLog Log(string project, string message)
    {
        var log = new ExecutionLog(project) { Runner = "VSTest", ExitCode = 1 };
        log.Append("stdout", message);
        log.Complete();
        return log;
    }

    private static TestResult Test(string fqn, string? tfm) =>
        new(fqn, fqn, TestStatus.Passed, TimeSpan.Zero, null, null, null, null) { TargetFramework = tfm };

    private static TestSuite Suite(string name, ExecutionLog? log, string? runId, params TestResult[] tests) =>
        new(name, tests, Now, TimeSpan.Zero) { ExecutionLog = log, RunId = runId, ProjectId = name };
}
