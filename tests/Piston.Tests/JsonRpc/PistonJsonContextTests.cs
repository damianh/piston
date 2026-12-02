// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Piston.Protocol.Dtos;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Xunit;

namespace Piston.Tests.JsonRpc;

/// <summary>
/// Roundtrip tests that verify the STJ source-gen context produces identical output
/// to reflection-based serialization and that all wire-format invariants are preserved.
/// </summary>
public sealed class PistonJsonContextTests
{
    // Reference options without TypeInfoResolver for comparison
    private static readonly JsonSerializerOptions ReflectionOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        WriteIndented = false,
    };

    // ── StateSnapshotNotification (most complex type) ─────────────────────────

    [Fact]
    public void StateSnapshotNotification_Roundtrip_FieldsMatch()
    {
        var snapshot = BuildSnapshot();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonRpcSerializer.Options);
        var result = JsonSerializer.Deserialize<StateSnapshotNotification>(bytes, JsonRpcSerializer.Options);

        (result).ShouldNotBeNull();
        (result.Phase).ShouldBe(PistonPhaseDto.Testing);
        _ = (result.Suites).ShouldHaveSingleItem();
        (result.Suites[0].Name).ShouldBe("MyTest.Suite");
        _ = (result.Suites[0].Tests).ShouldHaveSingleItem();
        (result.Suites[0].Tests[0].Status.ToString().ToLower() == "passed" ? "Passed" : result.Suites[0].Tests[0].Status.ToString()).ShouldBe("Passed");
        (result.TotalExpectedTests).ShouldBe(1);
        (result.CompletedTests).ShouldBe(1);
        (result.ProjectStatuses).ShouldNotBeNull();
        (result.ProjectStatuses!["proj1"]).ShouldBe(ProjectRunStatusDto.Completed);
    }

    [Fact]
    public void StateSnapshotNotification_SolutionDisplayPath_RoundtripsAndSupportsLegacyPayloads()
    {
        var snapshot = BuildSnapshot() with { SolutionDisplayPath = "src/App.slnf" };
        var node = JsonSerializer.SerializeToNode(snapshot, JsonRpcSerializer.Options)!.AsObject();
        var result = JsonSerializer.Deserialize<StateSnapshotNotification>(node.ToJsonString(), JsonRpcSerializer.Options);
        (result!.SolutionDisplayPath).ShouldBe("src/App.slnf");
        (result.SolutionPath).ShouldBe(snapshot.SolutionPath);

        (node.Remove("solutionDisplayPath")).ShouldBeTrue();
        var legacy = JsonSerializer.Deserialize<StateSnapshotNotification>(node.ToJsonString(), JsonRpcSerializer.Options);
        (legacy!.SolutionDisplayPath).ShouldBeNull();
        (legacy.SolutionPath).ShouldBe(snapshot.SolutionPath);
    }

    [Fact]
    public void StateSnapshotNotification_WireFormat_CamelCaseKeys()
    {
        var snapshot = BuildSnapshot();
        var json = JsonSerializer.Serialize(snapshot, JsonRpcSerializer.Options);

        (json).ShouldContain("\"phase\":");
        (json).ShouldContain("\"suites\":");
        (json).ShouldContain("\"totalExpectedTests\":");
        (json).ShouldContain("\"projectStatuses\":");
        (json).ShouldNotContain("\"Phase\":");
    }

    [Fact]
    public void StateSnapshotNotification_WireFormat_EnumAsString()
    {
        var snapshot = BuildSnapshot();
        var json = JsonSerializer.Serialize(snapshot, JsonRpcSerializer.Options);

        (json).ShouldContain("\"testing\"");     // PistonPhaseDto.Testing as camelCase string
        (json).ShouldContain("\"passed\"");       // TestStatusDto.Passed as camelCase string
        (json).ShouldContain("\"completed\"");    // ProjectRunStatusDto.Completed as camelCase string
    }

    [Theory]
    [InlineData(ProjectRunStatusDto.Superseded, "superseded")]
    [InlineData(ProjectRunStatusDto.Cancelled, "cancelled")]
    public void StateSnapshotNotification_InterruptedProjectRoundtrips(ProjectRunStatusDto status, string wireValue)
    {
        var snapshot = BuildSnapshot() with
        {
            ProjectStatuses = new Dictionary<string, ProjectRunStatusDto> { ["proj1"] = status },
        };
        var json = JsonSerializer.Serialize(snapshot, JsonRpcSerializer.Options);

        (json).ShouldContain($"\"{wireValue}\"");
        var result = JsonSerializer.Deserialize<StateSnapshotNotification>(json, JsonRpcSerializer.Options);
        (result!.ProjectStatuses!["proj1"]).ShouldBe(status);
    }

    [Fact]
    public void StateSnapshotNotification_WireFormat_NullOmission()
    {
        var snapshot = BuildSnapshot() with { SolutionPath = null, LastBuild = null };
        var json = JsonSerializer.Serialize(snapshot, JsonRpcSerializer.Options);

        (json).ShouldNotContain("\"solutionPath\"");
        (json).ShouldNotContain("\"lastBuild\"");
    }

    [Fact]
    public void StateSnapshotNotification_LegacyPayloadWithoutCoverageStatusRemainsReadable()
    {
        var snapshot = BuildSnapshot() with
        {
            ProjectCoverage = [new ProjectCoverageDto("/repo/A.Tests.csproj", "partial", "Filtered.", "run-1")],
            CoverageError = "storage failure",
        };
        var node = JsonSerializer.SerializeToNode(snapshot, JsonRpcSerializer.Options)!.AsObject();
        (node.Remove("projectCoverage")).ShouldBeTrue();
        (node.Remove("coverageError")).ShouldBeTrue();

        var legacy = JsonSerializer.Deserialize<StateSnapshotNotification>(node.ToJsonString(), JsonRpcSerializer.Options);

        (legacy).ShouldNotBeNull();
        (legacy.ProjectCoverage).ShouldBeNull();
        (legacy.CoverageError).ShouldBeNull();
        (legacy.Phase).ShouldBe(snapshot.Phase);
        var reserialized = JsonSerializer.SerializeToNode(legacy, JsonRpcSerializer.Options)!.AsObject();
        (reserialized.ContainsKey("projectCoverage")).ShouldBeFalse();
        (reserialized.ContainsKey("coverageError")).ShouldBeFalse();
    }

    [Fact]
    public void StateSnapshotNotification_RunProvenance_Roundtrip()
    {
        var fingerprint = new SourceFingerprintDto("piston-source-v2", new string('a', 64), 12);
        var run = new TestRunDto(
            "run-1", "engine-1", 3, "Forced", "Completed", null, "Full", false, true, "Current", null, true,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            fingerprint, fingerprint, false, null, new List<string> { "/w/T.csproj" }, 2, 1, 1, 0, 0);
        var snapshot = BuildSnapshot() with { LastRun = run };

        var json = JsonSerializer.Serialize(snapshot, JsonRpcSerializer.Options);
        var result = JsonSerializer.Deserialize<StateSnapshotNotification>(json, JsonRpcSerializer.Options);

        (json).ShouldContain("\"lastRun\":");
        (json).ShouldNotContain("\"activeRun\"");
        (result?.LastRun).ShouldNotBeNull();
        (result.LastRun.RunId).ShouldBe("run-1");
        (result.LastRun.SourceAfter).ShouldBe(fingerprint);
        (result.LastRun.IsCurrentFullResult).ShouldBeTrue();
        (result.ActiveRun).ShouldBeNull();
    }

    [Fact]
    public void StateSnapshotNotification_IgnoresLegacyAdmission()
    {
        var run = new TestRunDto(
            "run-2", "engine-1", 4, "Forced", "Queued", null, null, false, false, "Unknown", null, false,
            DateTimeOffset.UnixEpoch, null, null, null, null, false, null, new List<string>(), 0, 0, 0, 0, 0);

        var json = JsonSerializer.Serialize(BuildSnapshot() with { ActiveRun = run }, JsonRpcSerializer.Options);
        var node = JsonNode.Parse(json)!.AsObject();
        node["activeRun"]!["admission"] = new JsonObject { ["state"] = "Queued" };
        var result = JsonSerializer.Deserialize<StateSnapshotNotification>(node.ToJsonString(), JsonRpcSerializer.Options);

        (result?.ActiveRun?.Status).ShouldBe("Queued");
        (JsonSerializer.Serialize(result, JsonRpcSerializer.Options)).ShouldNotContain("\"admission\"");
    }

    [Fact]
    public void StateSnapshotNotification_WithoutRunProvenance_DeserializesFromLegacyJson()
    {
        var json = JsonSerializer.Serialize(BuildSnapshot(), JsonRpcSerializer.Options);
        var node = JsonNode.Parse(json)!.AsObject();
        _ = node.Remove("lastRun");
        _ = node.Remove("activeRun");

        var result = JsonSerializer.Deserialize<StateSnapshotNotification>(node.ToJsonString(), JsonRpcSerializer.Options);

        (result).ShouldNotBeNull();
        (result.LastRun).ShouldBeNull();
    }

    // ── IReadOnlyList / IReadOnlyDictionary concrete collection roundtrip ──────

    [Fact]
    public void TestSuiteDto_WithReadOnlyListTests_Roundtrip()
    {
        var suite = new TestSuiteDto(
            "Suite1",
            new List<TestResultDto>
            {
                new("ns.Test1", "Test1", TestStatusDto.Passed, 10.0, null, null, null, null),
                new("ns.Test2", "Test2", TestStatusDto.Failed, 5.0,  "output", "assertion failed", "at ...", null),
            },
            DateTimeOffset.UtcNow,
            15.0);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(suite, JsonRpcSerializer.Options);
        var result = JsonSerializer.Deserialize<TestSuiteDto>(bytes, JsonRpcSerializer.Options);

        (result).ShouldNotBeNull();
        (result.Tests.Count).ShouldBe(2);
        (result.Tests[0].Status).ShouldBe(TestStatusDto.Passed);
        (result.Tests[1].Status).ShouldBe(TestStatusDto.Failed);
        (result.Tests[1].ErrorMessage).ShouldBe("assertion failed");
        (result.Tests[0].ErrorMessage).ShouldBeNull();  // null omission roundtrip
    }

    [Fact]
    public void FileCoverageUpdatedNotification_WithCoverageLines_Roundtrip()
    {
        var notification = new FileCoverageUpdatedNotification(
            "/src/Foo.cs",
            new List<CoverageLineDto>
            {
                new(1, 3,  "covered"),
                new(2, 0,  "uncovered"),
                new(3, -1, "notCoverable"),
            });

        var bytes = JsonSerializer.SerializeToUtf8Bytes(notification, JsonRpcSerializer.Options);
        var result = JsonSerializer.Deserialize<FileCoverageUpdatedNotification>(bytes, JsonRpcSerializer.Options);

        (result).ShouldNotBeNull();
        (result.FilePath).ShouldBe("/src/Foo.cs");
        (result.Lines.Count).ShouldBe(3);
        (result.Lines[0].HitCount).ShouldBe(3);
        (result.Lines[1].HitCount).ShouldBe(0);
        (result.Lines[2].HitCount).ShouldBe(-1);
        (result.Lines[2].Status).ShouldBe("notCoverable");
    }

    [Fact]
    public void BuildResultDto_WithStringLists_Roundtrip()
    {
        var build = new BuildResultDto(
            BuildStatusDto.Failed,
            new List<string> { "Error CS0001", "Error CS0002" },
            new List<string> { "Warning CS0612" },
            123.4,
            OmittedErrors: 7,
            OmittedWarnings: 3);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(build, JsonRpcSerializer.Options);
        var result = JsonSerializer.Deserialize<BuildResultDto>(bytes, JsonRpcSerializer.Options);

        (result).ShouldNotBeNull();
        (result.Status).ShouldBe(BuildStatusDto.Failed);
        (result.Errors.Count).ShouldBe(2);
        (result.Errors[0]).ShouldBe("Error CS0001");
        _ = (result.Warnings).ShouldHaveSingleItem();
        (result.OmittedErrors).ShouldBe(7);
        (result.OmittedWarnings).ShouldBe(3);
        (result.Status).ShouldBe(BuildStatusDto.Failed);
    }

    // ── Envelope types with JsonNode? ─────────────────────────────────────────

    [Fact]
    public void RequestEnvelope_WithComplexParamsNode_Roundtrip()
    {
        var paramsNode = JsonNode.Parse("{\"solutionPath\":\"/repo/foo.slnx\",\"extra\":{\"nested\":42}}");
        var request = new JsonRpcRequest("id-1", "engine/start", paramsNode);
        var bytes = JsonRpcSerializer.Serialize(request);
        var result = JsonRpcSerializer.DeserializeRequest(bytes);

        (result.Id).ShouldBe("id-1");
        (result.Method).ShouldBe("engine/start");
        (result.Params).ShouldNotBeNull();
        (result.Params!["solutionPath"]!.GetValue<string>()).ShouldBe("/repo/foo.slnx");
        (result.Params["extra"]!["nested"]!.GetValue<int>()).ShouldBe(42);
    }

    [Fact]
    public void ResponseEnvelope_WithResultNode_Roundtrip()
    {
        var resultNode = JsonNode.Parse("{\"filePath\":\"/src/Foo.cs\",\"lines\":[]}");
        var response = new JsonRpcResponse("id-2", resultNode, null);
        var bytes = JsonRpcSerializer.Serialize(response);
        var result = JsonRpcSerializer.DeserializeResponse(bytes);

        (result.Id).ShouldBe("id-2");
        (result.Result).ShouldNotBeNull();
        (result.Result!["filePath"]!.GetValue<string>()).ShouldBe("/src/Foo.cs");
        (result.Error).ShouldBeNull();
    }

    [Fact]
    public void NotificationEnvelope_WithNullParams_Roundtrip()
    {
        var notification = new JsonRpcNotification("engine/forceRun", null);
        var bytes = JsonRpcSerializer.Serialize(notification);
        var result = JsonRpcSerializer.DeserializeNotification(bytes);

        (result.Method).ShouldBe("engine/forceRun");
        (result.Params).ShouldBeNull();
    }

    // ── Wire format parity: source-gen == reflection ──────────────────────────

    [Fact]
    public void WireFormatParity_StateSnapshotNotification_MatchesReflection()
    {
        var snapshot = BuildSnapshot();
        var sourceGenJson = JsonSerializer.Serialize(snapshot, JsonRpcSerializer.Options);
        var reflectJson = JsonSerializer.Serialize(snapshot, ReflectionOptions);

        (sourceGenJson).ShouldBe(reflectJson);
    }

    [Fact]
    public void WireFormatParity_TestSuiteDto_MatchesReflection()
    {
        var suite = new TestSuiteDto(
            "Suite1",
            new List<TestResultDto>
            {
                new("ns.Test1", "Test1", TestStatusDto.Passed, 10.0, null, null, null, "source.cs"),
            },
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            10.0);

        var sourceGenJson = JsonSerializer.Serialize(suite, JsonRpcSerializer.Options);
        var reflectJson = JsonSerializer.Serialize(suite, ReflectionOptions);

        (sourceGenJson).ShouldBe(reflectJson);
    }

    [Fact]
    public void WireFormatParity_FileCoverageUpdatedNotification_MatchesReflection()
    {
        var notification = new FileCoverageUpdatedNotification(
            "/src/Bar.cs",
            new List<CoverageLineDto> { new(5, 2, "covered") });

        var sourceGenJson = JsonSerializer.Serialize(notification, JsonRpcSerializer.Options);
        var reflectJson = JsonSerializer.Serialize(notification, ReflectionOptions);

        (sourceGenJson).ShouldBe(reflectJson);
    }

    // ── Named param records ───────────────────────────────────────────────────

    [Fact]
    public void StartCommandParams_Roundtrip_CamelCase()
    {
        var @params = new StartCommandParams("/solution/path.slnx");
        var json = JsonSerializer.Serialize(@params, JsonRpcSerializer.Options);
        var result = JsonSerializer.Deserialize<StartCommandParams>(json, JsonRpcSerializer.Options);

        (json).ShouldContain("\"solutionPath\"");
        (result).ShouldNotBeNull();
        (result.SolutionPath).ShouldBe("/solution/path.slnx");
    }

    [Fact]
    public void SetFilterCommandParams_NullFilter_NullOmitted()
    {
        var @params = new SetFilterCommandParams(null);
        var json = JsonSerializer.Serialize(@params, JsonRpcSerializer.Options);

        (json).ShouldNotContain("\"filter\"");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static StateSnapshotNotification BuildSnapshot() =>
        new(
            Phase: PistonPhaseDto.Testing,
            Suites: new List<TestSuiteDto>
            {
                new("MyTest.Suite",
                    new List<TestResultDto>
                    {
                        new("MyTest.Suite.Test1", "Test1", TestStatusDto.Passed, 12.0, null, null, null, null),
                    },
                    DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
                    12.0),
            },
            InProgressSuites: new List<TestSuiteDto>(),
            LastBuild: new BuildResultDto(
                                          BuildStatusDto.Succeeded,
                                          new List<string>(),
                                          new List<string>(),
                                          55.0),
            LastRunTime: DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            LastBuildDurationMs: 55.0,
            LastTestDurationMs: 12.0,
            LastTestRunnerError: null,
            TotalExpectedTests: 1,
            CompletedTests: 1,
            VerifiedSinceChangeCount: 3,
            LastFileChangeTime: null,
            SolutionPath: "/repo/solution.slnx",
            AffectedProjects: new List<string> { "proj1" },
            AffectedTestProjects: new List<string> { "proj1.Tests" },
            LastChangedFiles: new List<string> { "src/Foo.cs" },
            CoverageEnabled: false,
            HasCoverageData: false,
            CoverageImpactDetail: null,
            TotalTestProjects: 1,
            CompletedTestProjects: 1,
            ProjectStatuses: new Dictionary<string, ProjectRunStatusDto>
            {
                ["proj1"] = ProjectRunStatusDto.Completed,
            }
        );
}
