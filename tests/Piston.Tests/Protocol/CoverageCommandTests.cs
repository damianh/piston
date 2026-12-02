// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Piston.Engine.Coverage;
using Piston.Engine.Models;
using Piston.Hosting.Mapping;
using Piston.Hosting.Protocol;
using Piston.Mcp.Tools;
using Piston.Protocol.Dtos;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Piston.Tests.Mcp;
using Xunit;

namespace Piston.Tests.Protocol;

public sealed class CoverageCommandTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-coverage-cmd-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    private static CoverageFileSummary Summary(string path, int total, int covered, bool stale = false) =>
        new(path, "Lib", total, covered, 4, 3, stale, IsPartial: false, "hash", 3, DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData(ProtocolMethods.CoverageGetChangedLines)]
    [InlineData(ProtocolMethods.CoverageGetChangeDiff)]
    public async Task ChangedCoverage_AwaitingTrust_IsRejected(string method)
    {
        var engine = new StubEngine();
        engine.State.Phase = PistonPhase.AwaitingTrust;
        engine.State.CoverageEnabled = true;
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        var dispatcher = new EngineCommandDispatcher(engine);

        var exception = await (() => dispatcher.HandleCommandAsync(method, null, _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
        (exception.Message).Contains("trust", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
    }

    [Fact]
    public void StateSnapshot_MapsAndSerializesProjectCoverageAndStorageError()
    {
        var engine = new StubEngine();
        engine.SetProjectCoverage(
            new("/repo/Z.Tests.csproj", CoverageCollectionStatus.Measured, null, "run-ok"),
            new("/repo/A.Tests.csproj", CoverageCollectionStatus.Failed, "Bad report.", "run-bad"),
            new("/repo/B.Tests.csproj", CoverageCollectionStatus.Unknown, "Not measured.", null));
        engine.SetCoverageError("storage unavailable");

        var snapshot = engine.State.ToSnapshot();
        var json = JsonSerializer.SerializeToNode(snapshot, JsonRpcSerializer.Options)!;
        var roundTrip = JsonSerializer.Deserialize<StateSnapshotNotification>(json.ToJsonString(), JsonRpcSerializer.Options)!;

        (json["coverageError"]!.GetValue<string>()).ShouldBe("storage unavailable");
        var projects = json["projectCoverage"]!.AsArray();
        (projects.Select(project => project!["projectPath"]!.GetValue<string>())).ShouldBe(["/repo/A.Tests.csproj", "/repo/B.Tests.csproj", "/repo/Z.Tests.csproj"]);
        (projects.Select(project => project!["status"]!.GetValue<string>())).ShouldBe(["failed", "unknown", "measured"]);
        (projects[0]!["message"]!.GetValue<string>()).ShouldBe("Bad report.");
        (projects[0]!["runId"]!.GetValue<string>()).ShouldBe("run-bad");
        (roundTrip.ProjectCoverage).ShouldBe(snapshot.ProjectCoverage);
        (roundTrip.CoverageError).ShouldBe("storage unavailable");
    }

    [Fact]
    public async Task GetSummary_WithCoverageDisabled_ReportsDisabled()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.CoverageGetSummary, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeFalse();
        (result["files"]!.AsArray()).ShouldBeEmpty();
    }

    [Fact]
    public async Task GetSummary_ReturnsTotalsAndSolutionRelativePaths()
    {
        var engine = new StubEngine();
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        engine.CoverageReport = new CoverageReportSnapshot([
            Summary(Path.Combine(_root, "src", "A.cs"), 10, 5),
            Summary(Path.Combine(_root, "src", "B.cs"), 4, 4, stale: true),
        ]);
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.CoverageGetSummary, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeTrue();
        (result["linesTotal"]!.GetValue<int>()).ShouldBe(14);
        (result["linesCovered"]!.GetValue<int>()).ShouldBe(9);
        (result["branchesCovered"]!.GetValue<int>()).ShouldBe(6);
        var files = result["files"]!.AsArray();
        (files[0]!["relativePath"]!.GetValue<string>()).ShouldBe("src/A.cs");
        (files[1]!["isStale"]!.GetValue<bool>()).ShouldBeTrue();
    }

    [Fact]
    public async Task GetForFile_ReturnsLineStatusesAndRequestedSource()
    {
        var path = Path.Combine(_root, "A.cs");
        await File.WriteAllLinesAsync(path, ["if (x)", "  y();", "z();"], _ct);
        var engine = new StubEngine();
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        engine.FileCoverage["A.cs"] = new FileCoverageSnapshot(
            Summary(path, 3, 2),
            [new LineCoverage(1, 2, 1, 2), new LineCoverage(2, 2), new LineCoverage(3, 0)]);
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetForFile, JsonNode.Parse("""{"filePath":"A.cs","includeSource":true}"""), _ct);

        (result!["filePath"]!.GetValue<string>()).ShouldBe(path);
        var statuses = result["lines"]!.AsArray().Select(l => l!["status"]!.GetValue<string>());
        (statuses).ShouldBe(["partial", "covered", "uncovered"]);
        (result["summary"]!["relativePath"]!.GetValue<string>()).ShouldBe("A.cs");
        (result["source"]![1]!.GetValue<string>()).ShouldBe("  y();");
    }

    [Fact]
    public async Task GetForFile_StaleCoverageForExternalSymlink_DoesNotReturnSource()
    {
        var solution = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var path = Path.Combine(solution, "A.cs");
        var secret = Path.Combine(_root, "secret.txt");
        await File.WriteAllTextAsync(path, "class A {}", _ct);
        await File.WriteAllTextAsync(secret, "secret", _ct);
        var engine = new StubEngine();
        engine.State.SolutionPath = Path.Combine(solution, "App.slnx");
        engine.FileCoverage["A.cs"] = new FileCoverageSnapshot(
            Summary(path, 1, 1, stale: true), [new LineCoverage(1, 1)]);
        File.Delete(path);
        try
        {
            _ = File.CreateSymbolicLink(path, secret);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links is not permitted here.");
        }

        var result = await new EngineCommandDispatcher(engine).HandleCommandAsync(
            ProtocolMethods.CoverageGetForFile,
            new JsonObject { ["filePath"] = "A.cs", ["includeSource"] = true }, _ct);

        (result!["summary"]).ShouldNotBeNull();
        _ = (result["lines"]!.AsArray()).ShouldHaveSingleItem();
        (result["source"]).ShouldBeNull();
    }

    [Theory]
    [InlineData("binary")]
    [InlineData("oversized")]
    [InlineData("missing")]
    public async Task GetForFile_UnavailableSource_PreservesCoverageWithoutSource(string kind)
    {
        var path = Path.Combine(_root, "A.cs");
        if (kind == "binary")
        {
            await File.WriteAllBytesAsync(path, [0x4D, 0x5A, 0x00, 0x01], _ct);
        }
        else if (kind == "oversized")
        {
            await File.WriteAllTextAsync(path, new string('x', 1024 * 1024 + 1), _ct);
        }

        var engine = new StubEngine();
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        engine.FileCoverage["A.cs"] = new FileCoverageSnapshot(Summary(path, 1, 1), [new LineCoverage(1, 1)]);

        var result = await new EngineCommandDispatcher(engine).HandleCommandAsync(
            ProtocolMethods.CoverageGetForFile,
            new JsonObject { ["filePath"] = "A.cs", ["includeSource"] = true }, _ct);

        (result!["summary"]).ShouldNotBeNull();
        _ = (result["lines"]!.AsArray()).ShouldHaveSingleItem();
        (result["source"]).ShouldBeNull();
    }

    [Fact]
    public async Task GetForFile_UnmeasuredFile_ReturnsNoLinesSummaryOrSource()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetForFile, JsonNode.Parse("""{"filePath":"/etc/passwd","includeSource":true}"""), _ct);

        (result!["lines"]!.AsArray()).ShouldBeEmpty();
        (result["summary"]).ShouldBeNull();
        (result["source"]).ShouldBeNull();
    }

    [Fact]
    public async Task GetCoveringTests_ReturnsEachTestWithItsGranularityAndLines()
    {
        var engine = new StubEngine();
        engine.CoveringTests["A.cs"] =
        [
            new CoveringTest("T.A.One", "/t/T.csproj", "class", [new CoveredLineRange(3, 5)], IsCurrent: true),
            new CoveringTest("T.B.One", "/t/T.csproj", "run", [], IsCurrent: false),
        ];
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetCoveringTests, JsonNode.Parse("""{"filePath":"A.cs"}"""), _ct);

        var tests = result!["tests"]!.AsArray();
        (tests.Select(t => t!["testFqn"]!.GetValue<string>())).ShouldBe(["T.A.One", "T.B.One"]);
        (tests[0]!["granularity"]!.GetValue<string>()).ShouldBe("class");
        (tests[0]!["executedLines"]![0]!["end"]!.GetValue<int>()).ShouldBe(5);
        (tests[1]!["isCurrent"]!.GetValue<bool>()).ShouldBeFalse();
    }

    [Fact]
    public async Task GetCoveringTests_NoPathOrNoRecording_ReturnsNoTests()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var missing = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetCoveringTests, JsonNode.Parse("""{"filePath":"B.cs"}"""), _ct);
        var empty = await dispatcher.HandleCommandAsync(ProtocolMethods.CoverageGetCoveringTests, null, _ct);

        (missing!["tests"]!.AsArray()).ShouldBeEmpty();
        (empty!["tests"]!.AsArray()).ShouldBeEmpty();
    }

    [Fact]
    public async Task GetChangedLines_WithCoverageDisabled_ReportsDisabled()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.CoverageGetChangedLines, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeFalse();
        (result["totals"]!["changedLines"]!.GetValue<int>()).ShouldBe(0);
        (result["files"]!.AsArray()).ShouldBeEmpty();
    }

    [Fact]
    public async Task GetChangedLines_RequestedWhileARunHoldsTheCoverageLock_IsCancellable()
    {
        Git("init", "-q", "-b", "main");
        var path = Path.Combine(_root, "A.cs");
        await File.WriteAllLinesAsync(path, ["a"], _ct);
        Git("add", ".");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");
        await File.WriteAllLinesAsync(path, ["A"], _ct);

        var engine = new StubEngine { CoverageReport = new CoverageReportSnapshot([]) };
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        using var release = new ManualResetEventSlim();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        engine.OnGetCoverageReport = () =>
        {
            CoverageToolsTests.CancelAndBlock(cts, release);
            return engine.CoverageReport;
        };
        engine.OnGetFileCoverage = _ => CoverageToolsTests.CancelAndBlock(cts, release);
        var dispatcher = new EngineCommandDispatcher(engine);
        try
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            _ = await (() => dispatcher.HandleCommandAsync(
                ProtocolMethods.CoverageGetChangedLines, JsonNode.Parse("""{"base":"working"}"""), cts.Token)).ShouldThrowAsync<OperationCanceledException>();

            (stopwatch.Elapsed < TimeSpan.FromSeconds(10)).ShouldBeTrue($"Took {stopwatch.Elapsed}.");
        }
        finally
        {
            release.Set();
        }
    }

    [Theory]
    [InlineData("""{"base":1}""")]
    [InlineData("""{"baseRef":false}""")]
    public async Task GetChangedLines_WronglyTypedParams_AreInvalidParams(string @params)
    {
        var engine = new StubEngine { CoverageReport = new CoverageReportSnapshot([]) };
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        var dispatcher = new EngineCommandDispatcher(engine);

        var ex = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetChangedLines, JsonNode.Parse(@params), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task GetChangedLines_OptionLikeBase_IsInvalidParams()
    {
        var engine = new StubEngine { CoverageReport = new CoverageReportSnapshot([]) };
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        var dispatcher = new EngineCommandDispatcher(engine);

        var ex = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetChangedLines, JsonNode.Parse("""{"base":"--output=/tmp/x"}"""), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task GetChangedLines_ReturnsLineRangesPerVerdict()
    {
        Git("init", "-q", "-b", "main");
        var path = Path.Combine(_root, "src", "A.cs");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllLinesAsync(path, ["a", "b", "c", "d"], _ct);
        Git("add", ".");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");
        await File.WriteAllLinesAsync(path, ["A", "B", "C", "D"], _ct);

        var engine = new StubEngine { CoverageReport = new CoverageReportSnapshot([]) };
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        engine.FileCoverage[path] = new FileCoverageSnapshot(Summary(path, 3, 2), [new(1, 2, 1, 2), new(2, 1), new(3, 0)]);
        engine.CoveringTests[path] = [new CoveringTest("T.Fail", "/t/T.csproj", "test", [new CoveredLineRange(1, 2)], IsCurrent: true)];
        engine.State.TestSuites =
        [
            new Engine.Models.TestSuite(
                "T",
                [new Engine.Models.TestResult("T.Fail", "Fail", Engine.Models.TestStatus.Failed, TimeSpan.Zero, null, null, null, null)],
                DateTimeOffset.UnixEpoch,
                TimeSpan.Zero),
        ];
        var dispatcher = new EngineCommandDispatcher(engine);

        var node = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetChangedLines, JsonNode.Parse("""{"base":"working"}"""), _ct);
        var result = node.Deserialize<ChangedLineCoverageDto>(JsonRpcSerializer.Options)!;

        (result.Enabled).ShouldBeTrue();
        (result.Totals).ShouldBe(new ChangedLineTotalsDto(4, 0, 2, 1, 1, 0));
        (result.UnknownReasons["stale"]).ShouldBe(0);
        (result.FilesOmitted).ShouldBe(0);
        var file = (result.Files).ShouldHaveSingleItem();
        (file.RelativePath).ShouldBe("src/A.cs");
        (file.DetailOmitted).ShouldBeFalse();
        (file.CoveredByPassing).ShouldBeEmpty();
        (file.CoveredOnlyByFailing).ShouldBe([new LineRangeDto(1, 2)]);
        (file.Uncovered).ShouldBe([new LineRangeDto(3, 3)]);
        (file.NonExecutable).ShouldBe([new LineRangeDto(4, 4)]);
        (file.Unknown).ShouldBeEmpty();
        (file.PartialBranches).ShouldBe([new ChangedLineBranchesDto(1, 1, 2)]);
        (file.FailingTests).ShouldBe(["T.Fail"]);
        (file.FailingTestsOmitted).ShouldBe(0);
    }

    [Fact]
    public void ChangedLines_ManyLinesAndRepeatedFailingTests_FitInOneMessageWithExactTotals()
    {
        const int Files = 20, LinesPerFile = 5_000, FailingTests = 50;
        var failing = Enumerable.Range(0, FailingTests)
            .Select(i => new CoveringTest($"T.{new string('x', 300)}.Fail{i:D3}", "/t/T.csproj", "test", [new CoveredLineRange(1, LinesPerFile)], IsCurrent: true))
            .ToList();
        // Odd lines ran under failing tests and even lines did not, so no two adjacent lines share a verdict.
        var lineCoverage = Enumerable.Range(1, LinesPerFile).Select(n => new LineCoverage(n, n % 2)).ToList();
        var paths = Enumerable.Range(0, Files).Select(i => $"/repo/src/F{i:D2}.cs").ToList();
        var changes = new ChangedLinesResult(
            "working tree",
            paths.ToDictionary(p => p, _ => new SortedSet<int>(Enumerable.Range(1, LinesPerFile))));

        var dto = ChangedLineVerdicts.Classify(
                changes,
                p => new FileCoverageSnapshot(Summary(p, LinesPerFile, LinesPerFile / 2), lineCoverage),
                _ => failing,
                _ => CoveringTestOutcome.Failed)
            .ToDto("/repo");

        var size = JsonRpcSerializer.Serialize(new JsonRpcResponse("1", JsonSerializer.SerializeToNode(dto, JsonRpcSerializer.Options))).Length;
        TestContext.Current.TestOutputHelper?.WriteLine($"Serialized reply: {size} bytes");
        (size < MessageFramer.DefaultMaxMessageSize).ShouldBeTrue($"{size} bytes");
        (dto.Totals).ShouldBe(new ChangedLineTotalsDto(Files * LinesPerFile, 0, Files * LinesPerFile / 2, Files * LinesPerFile / 2, 0, 0));
        (dto.Files.Count + dto.FilesOmitted).ShouldBe(Files);
        (dto.Files).Any(f => f.DetailOmitted).ShouldBeTrue();
        (dto.Warnings).Any(w => w.Contains("too large", StringComparison.Ordinal)).ShouldBeTrue();

        var first = dto.Files[0];
        (first.DetailOmitted).ShouldBeFalse();
        (first.CoveredOnlyByFailing.Count).ShouldBe(LinesPerFile / 2);
        (first.FailingTests.Count).ShouldBe(CoverageTools.MaxFailingTestsPerFile);
        (first.FailingTestsOmitted).ShouldBe(FailingTests - CoverageTools.MaxFailingTestsPerFile);
        foreach (var f in dto.Files)
{
    (f.Totals.ChangedLines).ShouldBe(LinesPerFile);
};
    }

    [Fact]
    public void ChangedLines_OverBudget_KeepsTotalsThenOmitsFiles()
    {
        var paths = Enumerable.Range(0, 3).Select(i => $"/repo/src/F{i}.cs").ToList();
        var changes = new ChangedLinesResult(
            "working tree", paths.ToDictionary(p => p, _ => new SortedSet<int>([1, 3, 5, 7, 9])));
        var result = ChangedLineVerdicts.Classify(changes, _ => null, _ => null, _ => CoveringTestOutcome.NoResult);
        var full = result.ToDto("/repo");
        var detailSize = JsonSerializer.SerializeToUtf8Bytes(full.Files[0], JsonRpcSerializer.Options).Length + 1;
        var summarySize = JsonSerializer.SerializeToUtf8Bytes(
            full.Files[1] with { Unknown = [], FailingTests = [], DetailOmitted = true }, JsonRpcSerializer.Options).Length + 1;

        var dto = result.ToDto("/repo", budget: detailSize + summarySize);

        (dto.Totals).ShouldBe(new ChangedLineTotalsDto(15, 0, 0, 0, 0, 15));
        (dto.UnknownReasons["notMeasured"]).ShouldBe(15);
        (dto.Files.Count).ShouldBe(2);
        (dto.FilesOmitted).ShouldBe(1);
        (dto.Files[0].DetailOmitted).ShouldBeFalse();
        ((dto.Files[0].Unknown).ShouldHaveSingleItem().Reason).ShouldBe("notMeasured");
        (dto.Files[1].DetailOmitted).ShouldBeTrue();
        (dto.Files[1].Unknown).ShouldBeEmpty();
        (dto.Files[1].Totals.Unknown).ShouldBe(5);
        (dto.Warnings).Any(w => w.Contains("1 file(s) give only totals and 1 file(s) are omitted", StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Fact]
    public async Task GetCoveringTests_GivesEachTestsLatestOutcome()
    {
        var engine = new StubEngine();
        engine.CoveringTests["A.cs"] =
        [
            new CoveringTest("T.Pass", "/t/T.csproj", "test", [new CoveredLineRange(1, 1)], IsCurrent: true),
            new CoveringTest("T.Fail", "/t/T.csproj", "test", [new CoveredLineRange(1, 1)], IsCurrent: true),
            new CoveringTest("T.Gone", "/t/T.csproj", "test", [new CoveredLineRange(1, 1)], IsCurrent: true),
        ];
        engine.State.TestSuites =
        [
            new Engine.Models.TestSuite(
                "T",
                [
                    new Engine.Models.TestResult("T.Pass", "Pass", Engine.Models.TestStatus.Passed, TimeSpan.Zero, null, null, null, null),
                    new Engine.Models.TestResult("T.Fail", "Fail", Engine.Models.TestStatus.Failed, TimeSpan.Zero, null, null, null, null),
                ],
                DateTimeOffset.UnixEpoch,
                TimeSpan.Zero),
        ];
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetCoveringTests, JsonNode.Parse("""{"filePath":"A.cs"}"""), _ct);

        var outcomes = result!["tests"]!.AsArray().ToDictionary(
            t => t!["testFqn"]!.GetValue<string>(), t => t!["outcome"]?.GetValue<string>());
        (outcomes["T.Pass"]).ShouldBe("passed");
        (outcomes["T.Fail"]).ShouldBe("failed");
        (outcomes["T.Gone"]).ShouldBe("noResult");
    }

    [Fact]
    public async Task GetChangeDiff_WithCoverageDisabled_ReportsDisabled()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var result = await dispatcher.HandleCommandAsync(ProtocolMethods.CoverageGetChangeDiff, null, _ct);

        (result!["enabled"]!.GetValue<bool>()).ShouldBeFalse();
        (result["files"]!.AsArray()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"base":"--output=/tmp/x"}""")]
    [InlineData("""{"base":"range"}""")]
    [InlineData("""{"context":"three"}""")]
    public async Task GetChangeDiff_InvalidParams_AreRejected(string @params)
    {
        var engine = new StubEngine { CoverageReport = new CoverageReportSnapshot([]) };
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        var dispatcher = new EngineCommandDispatcher(engine);

        var ex = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetChangeDiff, JsonNode.Parse(@params), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task GetChangeDiff_ReturnsHunksWithAVerdictOnEachAddedSourceLine()
    {
        Git("init", "-q", "-b", "main");
        var path = Path.Combine(_root, "src", "A.cs");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllLinesAsync(path, ["a", "b", "c", "d", "e", "f", "g", "h", "i", "j"], _ct);
        await File.WriteAllLinesAsync(Path.Combine(_root, "README.md"), ["old"], _ct);
        Git("add", ".");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");
        await File.WriteAllLinesAsync(path, ["a", "B", "C", "d", "e", "f", "g", "h", "i", "j"], _ct);
        await File.WriteAllLinesAsync(Path.Combine(_root, "README.md"), ["new"], _ct);

        var engine = new StubEngine { CoverageReport = new CoverageReportSnapshot([]) };
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        engine.FileCoverage[path] = new FileCoverageSnapshot(Summary(path, 2, 1), [new(2, 3, 1, 2), new(3, 0)]);
        engine.CoveringTests[path] = [new CoveringTest("T.Pass", "/t/T.csproj", "test", [new CoveredLineRange(2, 2)], IsCurrent: true)];
        engine.State.TestSuites =
        [
            new Engine.Models.TestSuite(
                "T",
                [new Engine.Models.TestResult("T.Pass", "Pass", Engine.Models.TestStatus.Passed, TimeSpan.Zero, null, null, null, null)],
                DateTimeOffset.UnixEpoch,
                TimeSpan.Zero),
        ];
        var dispatcher = new EngineCommandDispatcher(engine);

        var node = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageGetChangeDiff, JsonNode.Parse("""{"base":"working","context":2}"""), _ct);
        var result = node.Deserialize<ChangeDiffDto>(JsonRpcSerializer.Options)!;

        (result.Enabled).ShouldBeTrue();
        (result.Totals).ShouldBe(new ChangedLineTotalsDto(2, 1, 0, 1, 0, 0));
        (result.FilesOmitted).ShouldBe(0);
        (result.Files.Select(f => f.RelativePath)).ShouldBe(["README.md", "src/A.cs"]);

        var readme = result.Files[0];
        (readme.IsCode).ShouldBeFalse();
        foreach (var l in readme.Hunks.SelectMany(h => h.Lines))
{
    (l.Verdict).ShouldBeNull();
};
        (readme.Hunks.SelectMany(h => h.Lines)).Any(l => l is { Kind: "added", Text: "new" }).ShouldBeTrue();

        var code = result.Files[1];
        (code.IsCode).ShouldBeTrue();
        (code.IsMeasured).ShouldBeTrue();
        (code.Status).ShouldBe("modified");
        var lines = (code.Hunks).ShouldHaveSingleItem().Lines;
        (lines).ShouldBe([
                new DiffLineDto("context", 1, 1, "a"),
                new DiffLineDto("removed", 2, null, "b"),
                new DiffLineDto("removed", 3, null, "c"),
                new DiffLineDto("added", null, 2, "B", "coveredByPassing", null, 3, 1, 2),
                new DiffLineDto("added", null, 3, "C", "uncovered", null, 0),
                new DiffLineDto("context", 4, 4, "d"),
                new DiffLineDto("context", 5, 5, "e"),
            ]);
        (node!["files"]![0]!.ToJsonString()).Contains("\"verdict\"", StringComparison.Ordinal).ShouldBeFalse();
    }

    [Fact]
    public void ChangeDiff_OverBudget_DropsHunksThenOmitsFiles()
    {
        var paths = Enumerable.Range(0, 3).Select(i => $"/repo/src/F{i}.cs").ToList();
        var lines = new[] { 1, 2, 3 };
        var changes = new ChangedLinesResult("working tree", paths.ToDictionary(p => p, _ => new SortedSet<int>(lines)))
        {
            Diff = paths.ToDictionary(p => p, _ => UnifiedDiff.Added([.. lines.Select(n => $"line {n}")])),
        };
        var classified = ChangedLineVerdicts.Classify(changes, _ => null, _ => null, _ => CoveringTestOutcome.NoResult);
        var result = classified with { Diff = changes.Diff };
        var full = result.ToChangeDiffDto("/repo");
        foreach (var f in full.Files)
{
    (f.Hunks.Single().Lines.Count).ShouldBe(3);
};
        var withHunks = JsonSerializer.SerializeToUtf8Bytes(full.Files[0], JsonRpcSerializer.Options).Length + 1;
        var totalsOnly = JsonSerializer.SerializeToUtf8Bytes(
            full.Files[1] with { Hunks = [], HunksOmitted = true }, JsonRpcSerializer.Options).Length + 1;

        var dto = result.ToChangeDiffDto("/repo", budget: withHunks + totalsOnly);

        (dto.Totals).ShouldBe(full.Totals);
        (dto.Totals.Unknown).ShouldBe(9);
        (dto.Files.Count).ShouldBe(2);
        (dto.FilesOmitted).ShouldBe(1);
        (dto.Files[0].HunksOmitted).ShouldBeFalse();
        (dto.Files[0].Hunks[0].Lines[0].Verdict).ShouldBe("unknown");
        (dto.Files[0].Hunks[0].Lines[0].Reason).ShouldBe("notMeasured");
        (dto.Files[1].HunksOmitted).ShouldBeTrue();
        (dto.Files[1].Hunks).ShouldBeEmpty();
        (dto.Files[1].Totals.Unknown).ShouldBe(3);
        (dto.Warnings).Any(w => w.Contains("1 file(s) give only totals and 1 file(s) are omitted", StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Fact]
    public void ChangeDiff_MarksFilesWhoseRangeVersionDiffersFromTheWorkingTree()
    {
        string[] paths = ["/repo/src/Diverged.cs", "/repo/src/Same.cs"];
        var changes = new ChangedLinesResult("main..feature", paths.ToDictionary(p => p, _ => new SortedSet<int>([1])))
        {
            DivergedFiles = new HashSet<string>([paths[0]]),
            Diff = paths.ToDictionary(p => p, _ => UnifiedDiff.Added(["line 1"])),
        };
        var classified = ChangedLineVerdicts.Classify(changes, _ => null, _ => null, _ => CoveringTestOutcome.NoResult);

        var dto = (classified with { Diff = changes.Diff, DivergedFiles = changes.DivergedFiles }).ToChangeDiffDto("/repo");

        (dto.Files.Single(f => f.RelativePath == "src/Diverged.cs").IsDiverged).ShouldBeTrue();
        (dto.Files.Single(f => f.RelativePath == "src/Same.cs").IsDiverged).ShouldBeFalse();
    }

    [Fact]
    public async Task Export_ReturnsLcovContent()
    {
        var engine = new StubEngine();
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        var path = Path.Combine(_root, "A.cs");
        engine.CoverageReport = new CoverageReportSnapshot([Summary(path, 2, 1)]);
        engine.FileCoverage[path] = new FileCoverageSnapshot(Summary(path, 2, 1), [new(1, 1), new(2, 0)]);
        var dispatcher = new EngineCommandDispatcher(engine);

        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageExport, new JsonObject { ["format"] = "lcov" }, _ct);

        (result!["format"]!.GetValue<string>()).ShouldBe("lcov");
        (result["fileName"]!.GetValue<string>()).ShouldBe("lcov.info");
        (result["fileCount"]!.GetValue<int>()).ShouldBe(1);
        (result["content"]!.GetValue<string>()).Contains("DA:2,0", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Export_WhenResultsChangeDuringReadRejectsTheSnapshot()
    {
        var engine = new StubEngine();
        var path = Path.Combine(_root, "A.cs");
        var summary = Summary(path, 1, 1);
        engine.CoverageReport = new CoverageReportSnapshot([summary]);
        engine.FileCoverage[path] = new FileCoverageSnapshot(summary, [new(1, 1)]);
        engine.OnGetFileCoverage = _ =>
        {
            engine.State.BeginResultsUpdate();
            engine.State.EndResultsUpdate();
        };

        var error = await (() => new EngineCommandDispatcher(engine)
            .HandleCommandAsync(ProtocolMethods.CoverageExport, new JsonObject { ["format"] = "lcov" }, _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (error.Code).ShouldBe(JsonRpcErrorCodes.InvalidRequest);
        (error.Message).Contains("changed while they were read", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Export_ChunksOneSnapshotAndPreservesUnicodeAtTheBoundary()
    {
        var engine = new StubEngine();
        var path = new string('x', EngineCommandDispatcher.CoverageExportChunkChars - 8) + "\U0001F600.cs";
        var summary = Summary(path, 1, 1);
        engine.CoverageReport = new CoverageReportSnapshot([summary]);
        engine.FileCoverage[path] = new FileCoverageSnapshot(summary, [new(1, 1)]);
        var expected = CoverageExporter.Export(engine, CoverageExportFormat.Lcov)!.Content;
        var dispatcher = new EngineCommandDispatcher(engine);
        var result = await dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageExport, new JsonObject { ["format"] = "lcov" }, _ct);
        var chunk = result!.Deserialize<CoverageExportDto>(JsonRpcSerializer.Options)!;
        var content = new StringBuilder(chunk.Content);
        _ = (chunk.NextOffset).ShouldNotBeNull();
        (chunk.Content.Length).ShouldBe(EngineCommandDispatcher.CoverageExportChunkChars - 1);
        (char.IsHighSurrogate(chunk.Content[^1])).ShouldBeFalse();
        (JsonRpcSerializer.Serialize(new JsonRpcResponse("1", result)).Length < MessageFramer.DefaultMaxMessageSize).ShouldBeTrue();

        var id = chunk.ExportId;
        foreach (var command in new[]
        {
            new ExportCoverageCommand("lcov", id, chunk.NextOffset.Value + 1),
            new ExportCoverageCommand("cobertura", id, chunk.NextOffset.Value)
        })
        {
            var invalid = await (() => dispatcher.HandleCommandAsync(
                ProtocolMethods.CoverageExport, JsonSerializer.SerializeToNode(command, JsonRpcSerializer.Options), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
            (invalid.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
        }

        var otherConnection = new EngineCommandDispatcher(engine);
        var unknown = await (() => otherConnection.HandleCommandAsync(
            ProtocolMethods.CoverageExport,
            JsonSerializer.SerializeToNode(new ExportCoverageCommand("lcov", id, chunk.NextOffset.Value), JsonRpcSerializer.Options), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
        (unknown.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);

        engine.CoverageReport = null;
        while (chunk.NextOffset is { } offset)
        {
            result = await dispatcher.HandleCommandAsync(
                ProtocolMethods.CoverageExport,
                JsonSerializer.SerializeToNode(new ExportCoverageCommand("lcov", id, offset), JsonRpcSerializer.Options), _ct);
            chunk = result!.Deserialize<CoverageExportDto>(JsonRpcSerializer.Options)!;
            (chunk.ExportId).ShouldBe(id);
            (JsonRpcSerializer.Serialize(new JsonRpcResponse("1", result)).Length < MessageFramer.DefaultMaxMessageSize).ShouldBeTrue();
            _ = content.Append(chunk.Content);
        }

        (content.ToString()).ShouldBe(expected);
        var completed = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageExport,
            JsonSerializer.SerializeToNode(new ExportCoverageCommand("lcov", id, 1), JsonRpcSerializer.Options), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
        (completed.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("unknown", 0)]
    public async Task Export_RejectsInvalidContinuation(string? exportId, int offset)
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());
        var error = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageExport,
            JsonSerializer.SerializeToNode(new ExportCoverageCommand("lcov", exportId, offset), JsonRpcSerializer.Options), _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
        (error.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task Export_RejectsUnknownFormatAndDisabledCoverage()
    {
        var dispatcher = new EngineCommandDispatcher(new StubEngine());

        var badFormat = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageExport, new JsonObject { ["format"] = "html" }, _ct)).ShouldThrowExactlyAsync<JsonRpcException>();
        var disabled = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.CoverageExport, new JsonObject { ["format"] = "cobertura" }, _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (badFormat.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
        (disabled.Message).Contains("disabled", StringComparison.Ordinal).ShouldBeTrue();
    }

    private void Git(params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(psi)!;
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        (process.ExitCode == 0).ShouldBeTrue(error);
    }
}
