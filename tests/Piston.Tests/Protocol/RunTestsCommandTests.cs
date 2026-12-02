// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Nodes;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Hosting.Protocol;
using Piston.Protocol.JsonRpc;
using Piston.Tests.Mcp;
using Xunit;

namespace Piston.Tests.Protocol;

public sealed class RunTestsCommandTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ProtocolMethods.EngineCancelQueueItem, true)]
    [InlineData(ProtocolMethods.EngineRunQueueItemNext, false)]
    public async Task QueueActionUsesItemIdAndReturnsEligibility(string method, bool accepted)
    {
        var engine = new StubEngine { QueueActionAccepted = accepted };
        var result = await new EngineCommandDispatcher(engine).HandleCommandAsync(
            method, JsonNode.Parse("""{"id":42}"""), _ct);

        (result!["accepted"]!.GetValue<bool>()).ShouldBe(accepted);
        if (method == ProtocolMethods.EngineCancelQueueItem)
        {
            (engine.LastCancelledQueueItem).ShouldBe(new WorkId(42));
            (engine.LastPromotedQueueItem).ShouldBeNull();
        }
        else
        {
            (engine.LastPromotedQueueItem).ShouldBe(new WorkId(42));
            (engine.LastCancelledQueueItem).ShouldBeNull();
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"id":0}""")]
    [InlineData("""{"id":-1}""")]
    [InlineData("""{"id":"invalid"}""")]
    public async Task QueueActionRejectsInvalidIds(string json)
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());
        var error = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.EngineCancelQueueItem, JsonNode.Parse(json), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
        (error.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task RunFailed_WithNoFailures_ReportsTheReasonWithoutRunning()
    {
        var engine = new StubEngine();
        var ex = await (() => new EngineCommandDispatcher(engine)
            .HandleCommandAsync(ProtocolMethods.EngineRunFailed, null, _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
        (ex.Message).ShouldBe("No failed tests to run.");
        (engine.LastSelection).ShouldBeNull();
        (engine.ForceRunCalled).ShouldBeFalse();
    }

    [Fact]
    public async Task RunFailed_UsesTheSameSelectionAsTheDashboard()
    {
        var engine = new StubEngine();
        engine.State.TestSuites =
        [
            new TestSuite("A.Tests",
                [new TestResult("A.C.Fail", "Fail", TestStatus.Failed, TimeSpan.Zero, null, null, null, null)],
                DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = "A.Tests/A.Tests.csproj" },
        ];
        _ = await new EngineCommandDispatcher(engine).HandleCommandAsync(ProtocolMethods.EngineRunFailed, null, _ct);
        (engine.LastSelection!.ProjectIds).ShouldBe(["A.Tests/A.Tests.csproj"]);
        (engine.LastSelection.Tests!).ShouldBe(["A.C.Fail"]);
    }

    [Fact]
    public async Task StartsTheRun_AndRepliesWithoutAwaitingIt()
    {
        var engine = new StubEngine();
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.EngineRunTests,
            JsonNode.Parse("""{"projectIds":["A.Tests/A.Tests.csproj"],"tests":["A.C.M"]}"""),
            _ct);

        (result).ShouldBeNull();
        (engine.LastSelection!.ProjectIds).ShouldBe(["A.Tests/A.Tests.csproj"]);
        (engine.LastSelection.Tests!).ShouldBe(["A.C.M"]);
    }

    [Fact]
    public async Task WithoutTests_RunsWholeProjects()
    {
        var engine = new StubEngine();

        _ = await new EngineCommandDispatcher(engine).HandleCommandAsync(
            ProtocolMethods.EngineRunTests, JsonNode.Parse("""{"projectIds":["A.Tests/A.Tests.csproj"]}"""), _ct);

        (engine.LastSelection!.Tests).ShouldBeNull();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"projects":["A.Tests"]}""")]
    [InlineData("""{"projectIds":[]}""")]
    [InlineData("""{"projectIds":[" "]}""")]
    public async Task WithoutProjects_IsInvalidParams(string json)
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var ex = await (() =>
            dispatcher.HandleCommandAsync(ProtocolMethods.EngineRunTests, JsonNode.Parse(json), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task UnknownProject_IsInvalidParams()
    {
        var engine = new StubEngine { RunSelectedError = new ArgumentException("'X' is not a test project.") };

        var ex = await (() => new EngineCommandDispatcher(engine)
            .HandleCommandAsync(ProtocolMethods.EngineRunTests, JsonNode.Parse("""{"projectIds":["X"]}"""), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
        (ex.Message).ShouldBe("'X' is not a test project.");
    }

    [Fact]
    public async Task RunInProgress_IsReportedToTheCaller()
    {
        var engine = new StubEngine
        {
            RunSelectedRun = Task.FromException<TestRunRecord>(new InvalidOperationException("A test run is already in progress.")),
        };

        var ex = await (() => new EngineCommandDispatcher(engine)
            .HandleCommandAsync(ProtocolMethods.EngineRunTests, JsonNode.Parse("""{"projectIds":["A.Tests/A.Tests.csproj"]}"""), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidRequest);
        (ex.Message).ShouldBe("A test run is already in progress.");
    }
}
