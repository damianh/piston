// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Nodes;
using Piston.Protocol.Dtos;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Xunit;

namespace Piston.Tests.JsonRpc;

public sealed class JsonRpcSerializerTests
{
    // ── JsonRpcRequest round-trip ─────────────────────────────────────────────

    [Fact]
    public void SerializeRequest_RoundTrip_FieldsMatch()
    {
        var request = new JsonRpcRequest("req-1", "engine/forceRun");
        var bytes = JsonRpcSerializer.Serialize(request);

        var result = JsonRpcSerializer.DeserializeRequest(bytes);

        (result.JsonRpc).ShouldBe("2.0");
        (result.Id).ShouldBe("req-1");
        (result.Method).ShouldBe("engine/forceRun");
        (result.Params).ShouldBeNull();
    }

    [Fact]
    public void SerializeRequest_WithParams_RoundTrip()
    {
        var paramsNode = JsonNode.Parse("{\"solutionPath\":\"/repo/foo.slnx\"}");
        var request = new JsonRpcRequest("req-2", "engine/start", paramsNode);
        var bytes = JsonRpcSerializer.Serialize(request);

        var result = JsonRpcSerializer.DeserializeRequest(bytes);

        (result.Id).ShouldBe("req-2");
        (result.Method).ShouldBe("engine/start");
        (result.Params).ShouldNotBeNull();
        (result.Params!["solutionPath"]!.GetValue<string>()).ShouldBe("/repo/foo.slnx");
    }

    // ── JsonRpcNotification round-trip ────────────────────────────────────────

    [Fact]
    public void SerializeNotification_RoundTrip_FieldsMatch()
    {
        var notification = new JsonRpcNotification("engine/phaseChanged",
            JsonNode.Parse("{\"phase\":\"Testing\",\"detail\":null}"));
        var bytes = JsonRpcSerializer.Serialize(notification);

        var result = JsonRpcSerializer.DeserializeNotification(bytes);

        (result.JsonRpc).ShouldBe("2.0");
        (result.Method).ShouldBe("engine/phaseChanged");
        (result.Params).ShouldNotBeNull();
    }

    // ── JsonRpcResponse round-trip ────────────────────────────────────────────

    [Fact]
    public void SerializeResponse_Success_RoundTrip()
    {
        var response = new JsonRpcResponse("req-3", JsonNode.Parse("null"));
        var bytes = JsonRpcSerializer.Serialize(response);

        var result = JsonRpcSerializer.DeserializeResponse(bytes);

        (result.JsonRpc).ShouldBe("2.0");
        (result.Id).ShouldBe("req-3");
        (result.Error).ShouldBeNull();
    }

    [Fact]
    public void SerializeResponse_Error_RoundTrip()
    {
        var response = new JsonRpcResponse("req-4", Error: new JsonRpcError(-32601, "Method not found"));
        var bytes = JsonRpcSerializer.Serialize(response);

        var result = JsonRpcSerializer.DeserializeResponse(bytes);

        (result.Id).ShouldBe("req-4");
        (result.Error).ShouldNotBeNull();
        (result.Error!.Code).ShouldBe(-32601);
        (result.Error.Message).ShouldBe("Method not found");
        (result.Error.Data).ShouldBeNull();
    }

    // ── StartCommand params ───────────────────────────────────────────────────

    [Fact]
    public void SerializeStartCommandParams_RoundTrip_SolutionPathMatches()
    {
        var cmd = new StartCommand("/path/to/solution.slnx");
        var paramsNode = JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(cmd, JsonRpcSerializer.Options));

        var result = JsonRpcSerializer.DeserializeParams<StartCommand>(paramsNode);

        (result).ShouldNotBeNull();
        (result!.SolutionPath).ShouldBe("/path/to/solution.slnx");
    }

    // ── StateSnapshotNotification deep equality ───────────────────────────────

    [Fact]
    public void SerializeStateSnapshot_RoundTrip_DeepEquality()
    {
        var snapshot = new StateSnapshotNotification(
            Phase: PistonPhaseDto.Testing,
            Suites: [new TestSuiteDto("MySuite",
                                          [new TestResultDto("FQN.Test1", "Test1", TestStatusDto.Passed, 42.0, null, null, null, null)],
                                          DateTimeOffset.UtcNow,
                                          42.0)],
            InProgressSuites: [],
            LastBuild: null,
            LastRunTime: DateTimeOffset.UtcNow,
            LastBuildDurationMs: 100.0,
            LastTestDurationMs: 200.0,
            LastTestRunnerError: null,
            TotalExpectedTests: 1,
            CompletedTests: 1,
            VerifiedSinceChangeCount: 1,
            LastFileChangeTime: null,
            SolutionPath: "/repo/foo.slnx",
            AffectedProjects: null,
            AffectedTestProjects: null,
            LastChangedFiles: null,
            CoverageEnabled: false,
            HasCoverageData: false,
            CoverageImpactDetail: null,
            TotalTestProjects: 1,
            CompletedTestProjects: 1,
            ProjectStatuses: null
        );

        var paramsNode = JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(snapshot, JsonRpcSerializer.Options));

        var result = JsonRpcSerializer.DeserializeParams<StateSnapshotNotification>(paramsNode);

        (result).ShouldNotBeNull();
        (result!.Phase).ShouldBe(PistonPhaseDto.Testing);
        _ = (result.Suites).ShouldHaveSingleItem();
        (result.Suites[0].Name).ShouldBe("MySuite");
        _ = (result.Suites[0].Tests).ShouldHaveSingleItem();
        (result.Suites[0].Tests[0].DisplayName).ShouldBe("Test1");
        (result.Suites[0].Tests[0].Status).ShouldBe(TestStatusDto.Passed);
        (result.SolutionPath).ShouldBe("/repo/foo.slnx");
    }

    // ── Enum serialization ────────────────────────────────────────────────────

    [Fact]
    public void EnumSerialization_PistonPhase_SerializesAsString()
    {
        var notification = new JsonRpcNotification("engine/phaseChanged",
            JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(
                new PhaseChangedNotification(PistonPhaseDto.Testing, null),
                JsonRpcSerializer.Options)));

        var bytes = JsonRpcSerializer.Serialize(notification);
        var json = System.Text.Encoding.UTF8.GetString(bytes.Span);

        (json).Contains("\"testing\"", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
    }

    [Fact]
    public void EnumDeserialization_PistonPhase_RoundTrips()
    {
        var original = new PhaseChangedNotification(PistonPhaseDto.Testing, null);
        var node = JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(original, JsonRpcSerializer.Options));
        var result = JsonRpcSerializer.DeserializeParams<PhaseChangedNotification>(node);

        (result).ShouldNotBeNull();
        (result!.Phase).ShouldBe(PistonPhaseDto.Testing);
    }

    // ── Null params ───────────────────────────────────────────────────────────

    [Fact]
    public void DeserializeParams_NullNode_ReturnsDefault()
    {
        var result = JsonRpcSerializer.DeserializeParams<StartCommand>(null);
        (result).ShouldBeNull();
    }

    // ── Unknown fields ignored ────────────────────────────────────────────────

    [Fact]
    public void DeserializeMessage_UnknownFields_Ignored()
    {
        var json = "{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"engine/forceRun\",\"unknownField\":\"value\"}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);

        var result = JsonRpcSerializer.DeserializeRequest(bytes);

        (result.Id).ShouldBe("1");
        (result.Method).ShouldBe("engine/forceRun");
    }

    // ── DeserializeMessage discriminator ─────────────────────────────────────

    [Fact]
    public void DeserializeMessage_Request_ReturnsJsonRpcRequest()
    {
        var request = new JsonRpcRequest("x", "engine/stop");
        var bytes = JsonRpcSerializer.Serialize(request);

        var msg = JsonRpcSerializer.DeserializeMessage(bytes);

        _ = (msg).ShouldBeOfType<JsonRpcRequest>();
    }

    [Fact]
    public void DeserializeMessage_Notification_ReturnsJsonRpcNotification()
    {
        var notification = new JsonRpcNotification("engine/phaseChanged");
        var bytes = JsonRpcSerializer.Serialize(notification);

        var msg = JsonRpcSerializer.DeserializeMessage(bytes);

        _ = (msg).ShouldBeOfType<JsonRpcNotification>();
    }

    [Fact]
    public void DeserializeMessage_Response_ReturnsJsonRpcResponse()
    {
        var response = new JsonRpcResponse("x");
        var bytes = JsonRpcSerializer.Serialize(response);

        var msg = JsonRpcSerializer.DeserializeMessage(bytes);

        _ = (msg).ShouldBeOfType<JsonRpcResponse>();
    }
}
