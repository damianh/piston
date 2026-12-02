// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Coverage;
using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

public sealed class CoverageProcessorTests : IDisposable
{
    private readonly string _tempDir;

    public CoverageProcessorTests() => _tempDir = Directory.CreateTempSubdirectory("piston-coverage-proc-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private string WriteCoberturaXml(string content)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.xml");
        File.WriteAllText(path, content);
        return path;
    }

    private string SimpleXml(string filePath, params int[] hitLines)
    {
        var lineElements = string.Join(
            Environment.NewLine,
            hitLines.Select(l => $"                        <line number=\"{l}\" hits=\"1\" />"));

        return
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<coverage version=\"1.9\" timestamp=\"1700000000\">\n" +
            "  <sources><source>/repo</source></sources>\n" +
            "  <packages>\n" +
            "    <package name=\"Lib\">\n" +
            "      <classes>\n" +
            $"        <class filename=\"{filePath}\">\n" +
            "          <lines>\n" +
            lineElements + "\n" +
            "          </lines>\n" +
            "        </class>\n" +
            "      </classes>\n" +
            "    </package>\n" +
            "  </packages>\n" +
            "</coverage>";
    }

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ProcessCoverageAsync_SingleReport_StoresCorrectMappings()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());

        var xmlPath = WriteCoberturaXml(SimpleXml("src/Lib/Code.cs", 5, 6, 7));
        var testFqns = new[] { "Lib.Tests.Test1", "Lib.Tests.Test2" };
        var runId = store.CreateRunId();

        _ = await processor.ProcessCoverageAsync(runId, [xmlPath], testFqns, store);

        _ = (store.StoredCoverage).ShouldHaveSingleItem();
        var (storedRunId, map) = store.StoredCoverage[0];
        (storedRunId).ShouldBe(runId);

        // Both test FQNs should be in the map
        (map.ContainsKey("Lib.Tests.Test1")).ShouldBeTrue();
        (map.ContainsKey("Lib.Tests.Test2")).ShouldBeTrue();

        // Each test should cover lines 5, 6, 7
        var test1Lines = map["Lib.Tests.Test1"].Select(l => l.LineNumber).ToList();
        (test1Lines).ShouldContain(5);
        (test1Lines).ShouldContain(6);
        (test1Lines).ShouldContain(7);
    }

    [Fact]
    public async Task ProcessCoverageAsync_SourceRoot_IgnoresFilesOutsideIt()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());
        var inside = WriteCoberturaXml(SimpleXml("src/Lib/Code.cs", 1, 2));
        var outside = WriteCoberturaXml(SimpleXml("/tmp/fixture/Fixture.cs", 3));

        _ = await processor.ProcessCoverageAsync(
            store.CreateRunId(), [inside, outside], ["Lib.Tests.Test1"], store, sourceRoot: "/repo");

        var report = (store.StoredReports).ShouldHaveSingleItem();
        var expectedPath = Path.GetFullPath("/repo/src/Lib/Code.cs");
        (report.Files.Select(f => f.Coverage.FilePath)).ShouldBe([expectedPath]);
        var (_, map) = (store.StoredCoverage).ShouldHaveSingleItem();
        foreach (var line in map["Lib.Tests.Test1"])
{
    (line.FilePath).ShouldBe(expectedPath);
};
    }

    [Fact]
    public async Task ProcessCoverageAsync_MultipleReports_UnionOfCoverage()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());

        var xml1 = WriteCoberturaXml(SimpleXml("src/Lib/File1.cs", 1, 2));
        var xml2 = WriteCoberturaXml(SimpleXml("src/Lib/File2.cs", 10, 11));
        var testFqns = new[] { "Lib.Tests.Test1" };
        var runId = store.CreateRunId();

        _ = await processor.ProcessCoverageAsync(runId, [xml1, xml2], testFqns, store);

        _ = (store.StoredCoverage).ShouldHaveSingleItem();
        var (_, map) = store.StoredCoverage[0];

        var entries = map["Lib.Tests.Test1"];
        var files = entries.Select(e => e.FilePath).Distinct().ToList();

        // Both files should appear
        (files).Any(f => f.EndsWith("File1.cs", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();
        (files).Any(f => f.EndsWith("File2.cs", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();
    }

    [Fact]
    public async Task ProcessCoverageAsync_CaseDistinctFilesAcrossReports_UsesPlatformCaseRules()
    {
        using var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());
        var first = WriteCoberturaXml(SimpleXml("src/Code.cs", 1));
        var second = WriteCoberturaXml(SimpleXml("src/code.cs", 2));

        _ = await processor.ProcessCoverageAsync(store.CreateRunId(), [first, second], ["T"], store);

        var report = (store.StoredReports).ShouldHaveSingleItem();
        (report.Files.Count).ShouldBe(OperatingSystem.IsWindows() ? 1 : 2);
        var (_, map) = (store.StoredCoverage).ShouldHaveSingleItem();
        var paths = map["T"].Select(line => line.FilePath).Distinct(StringComparer.Ordinal).ToList();
        (paths.Count).ShouldBe(OperatingSystem.IsWindows() ? 1 : 2);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    public async Task ProcessCoverageAsync_Impact_RecordsEachUnitsSpansUnlessTheFileChangedSinceTheBuild(
        int startedOffsetMinutes, bool expectMapped)
    {
        var source = Path.Combine(_tempDir, "Code.cs");
        File.WriteAllText(source, string.Join("\n", Enumerable.Range(1, 10).Select(i => $"line {i}")));
        var reportA = WriteCoberturaXml(SimpleXml(source, 2, 3));
        var reportB = WriteCoberturaXml(SimpleXml(source, 8));
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_tempDir);
        var impact = new CoverageImpactOptions(
            [
                new CoverageRunUnit("/repo/A.Tests.csproj", "run", [reportA], ["A.Test"], Merge: false),
                new CoverageRunUnit("/repo/B.Tests.csproj", "run", [reportB], ["B.Test"], Merge: false),
            ],
            ImpactGranularity.Run,
            DateTime.UtcNow.AddMinutes(startedOffsetMinutes));

        var result = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [reportA, reportB], ["A.Test", "B.Test"], store, impact: impact);

        (result.Reports[reportA].SourceChanged).ShouldBe(!expectMapped);
        (result.Reports[reportB].SourceChanged).ShouldBe(!expectMapped);
        var edited = File.ReadAllText(source).Replace("line 3", "changed", StringComparison.Ordinal);
        var selection = store.SelectTests([new ChangedFile(source, edited)]);
        if (expectMapped)
        {
            _ = (store.GetUnits("/repo/A.Tests.csproj", ImpactGranularity.Run)).ShouldHaveSingleItem();
            var (fqn, reasons) = (selection.Tests).ShouldHaveSingleItem();
            (fqn).ShouldBe("A.Test");
            ((reasons).ShouldHaveSingleItem().ExecutedSpan).ShouldBe(new LineSpan(2, 3));
        }
        else
        {
            (store.GetUnits("/repo/A.Tests.csproj", ImpactGranularity.Run)).ShouldBeEmpty();
            (selection.Tests).ShouldBeEmpty();
            (selection.UnmappedFiles).ShouldBe([source]);
        }
    }

    [Fact]
    public async Task ProcessCoverageAsync_Impact_RecordsPerUnitBranchCountsIncludingZeroCoverage()
    {
        var source = Path.Combine(_tempDir, "BranchCode.cs");
        File.WriteAllText(source, "class C\n{\n  void M()\n  {\n    if (x) A();\n  }\n}");
        var xml = WriteCoberturaXml($"""
            <coverage version="1.9" timestamp="1700000000">
              <sources><source>{_tempDir}</source></sources>
              <packages><package name="Lib"><classes>
                <class filename="BranchCode.cs"><lines>
                  <line number="5" hits="1" branch="True" condition-coverage="50% (1/2)" />
                  <line number="6" hits="0" branch="True" condition-coverage="0% (0/2)" />
                </lines></class>
              </classes></package></packages>
            </coverage>
            """);
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_tempDir);
        var impact = new CoverageImpactOptions(
            [new CoverageRunUnit("/repo/A.Tests.csproj", "A.Test", [xml], ["A.Test"], Merge: false)],
            ImpactGranularity.Test,
            DateTime.UtcNow.AddMinutes(1));

        _ = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [xml], ["A.Test"], store, impact: impact);

        var reason = (store.SelectTests([
            new ChangedFile(source, File.ReadAllText(source).Replace("if (x)", "if (y)", StringComparison.Ordinal)),
        ]).Tests["A.Test"]).ShouldHaveSingleItem();
        (reason.Branches).ShouldBe([new BranchLine(5, 1, 2), new BranchLine(6, 0, 2)]);
        ((store.GetTestsExecuting(source)).ShouldHaveSingleItem().Branches).ShouldBe([new BranchLine(5, 1, 2), new BranchLine(6, 0, 2)]);
        ((store.GetUnits("/repo/A.Tests.csproj", ImpactGranularity.Test)).ShouldHaveSingleItem().HasBranches).ShouldBeTrue();
    }

    [Fact]
    public async Task RecordImpactAsync_PersistsFrameworkQualifiedTestResults()
    {
        var source = Path.Combine(_tempDir, "Code.cs");
        File.WriteAllText(source, "class Code { }");
        var report = WriteCoberturaXml(SimpleXml(source, 1));
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_tempDir);
        var unit = new CoverageRunUnit("/repo/A.Tests.csproj", "A.Test", [report], ["A.Test"], Merge: false)
        {
            TestResultKeys = ["A.Test [net8.0]", "A.Test [net9.0]"],
        };
        var impact = new CoverageImpactOptions([unit], ImpactGranularity.Test, DateTime.UtcNow.AddMinutes(1));

        var result = await new CoverageProcessor(new CoberturaParser()).RecordImpactAsync(
            store.CreateRunId(), impact, store);

        (result.Reports[report].Error).ShouldBeNull();
        ((store.GetUnits("/repo/A.Tests.csproj", ImpactGranularity.Test)).ShouldHaveSingleItem().TestResultKeys).ShouldBe(["A.Test [net8.0]", "A.Test [net9.0]"]);
    }

    [Fact]
    public async Task ProcessCoverageAsync_EmptyXmlPaths_DoesNotStoreAnything()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());
        var runId = store.CreateRunId();

        _ = await processor.ProcessCoverageAsync(runId, [], ["Lib.Tests.Test1"], store);

        (store.StoredCoverage).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessCoverageAsync_EmptyTestFqns_DoesNotStoreAnything()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());

        var xmlPath = WriteCoberturaXml(SimpleXml("src/Lib/Code.cs", 5));
        var runId = store.CreateRunId();

        _ = await processor.ProcessCoverageAsync(runId, [xmlPath], [], store);

        (store.StoredCoverage).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessCoverageAsync_ZeroHitLines_ExcludedFromMapping()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());

        var xmlPath = WriteCoberturaXml("""
            <?xml version="1.0" encoding="utf-8"?>
            <coverage version="1.9" timestamp="1700000000">
              <sources><source>/repo</source></sources>
              <packages>
                <package name="Lib">
                  <classes>
                    <class filename="src/Lib/Code.cs">
                      <lines>
                        <line number="5" hits="1" />
                        <line number="10" hits="0" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);

        var runId = store.CreateRunId();
        _ = await processor.ProcessCoverageAsync(runId, [xmlPath], ["Lib.Tests.Test1"], store);

        var (_, map) = store.StoredCoverage[0];
        var lineNumbers = map["Lib.Tests.Test1"].Select(l => l.LineNumber).ToList();

        (lineNumbers).ShouldContain(5);
        (lineNumbers).ShouldNotContain(10);
    }

    [Fact]
    public async Task ProcessCoverageAsync_MalformedXml_SkipsAndDoesNotThrow()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());

        var badXml = WriteCoberturaXml("this is not xml");
        var goodXml = WriteCoberturaXml(SimpleXml("src/Lib/Code.cs", 5));
        var runId = store.CreateRunId();

        // Should not throw; bad file is skipped, good file processed
        _ = await processor.ProcessCoverageAsync(runId, [badXml, goodXml], ["Lib.Tests.Test1"], store);

        // Good file coverage is stored
        _ = (store.StoredCoverage).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ProcessCoverageAsync_RecordsMergedReportWithContentHash()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());
        var source = Path.Combine(_tempDir, "Code.cs");
        File.WriteAllText(source, "class C {}");
        var xml1 = WriteCoberturaXml(SimpleXml(source, 1, 2));
        var xml2 = WriteCoberturaXml(SimpleXml(source, 2, 3));

        _ = await processor.ProcessCoverageAsync(store.CreateRunId(), [xml1, xml2], [], store, isFullRun: true);

        var (_, files, isFullRun) = (store.StoredReports).ShouldHaveSingleItem();
        (isFullRun).ShouldBeTrue();
        var file = (files).ShouldHaveSingleItem();
        (file.ContentHash).ShouldBe(CoverageReportFile.ComputeContentHash(source));
        (file.ContentHash).ShouldNotBeNull();
        (file.Coverage.Module).ShouldBe("Lib");
        (file.Coverage.Lines).ShouldBe([new LineCoverage(1, 1), new LineCoverage(2, 2), new LineCoverage(3, 1)]);
        (store.StoredCoverage).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessCoverageAsync_OnlyMalformedReports_RecordsNoReport()
    {
        var store = new StubCoverageStore();
        var processor = new CoverageProcessor(new CoberturaParser());

        _ = await processor.ProcessCoverageAsync(store.CreateRunId(), [WriteCoberturaXml("<not xml")], ["T"], store, isFullRun: true);

        (store.StoredReports).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessCoverageAsync_AttributesEachProjectsReportOnlyToItsOwnTests()
    {
        var store = new StubCoverageStore();
        var sourceA = Path.Combine(_tempDir, "A.cs");
        var sourceB = Path.Combine(_tempDir, "B.cs");
        File.WriteAllLines(sourceA, ["first line", "covered A"]);
        File.WriteAllLines(sourceB, ["1", "2", "3", "4", "5", "6", "covered B"]);
        var reportA = WriteCoberturaXml(SimpleXml(sourceA, 2));
        var reportB = WriteCoberturaXml(SimpleXml(sourceB, 7));
        var impact = new CoverageImpactOptions(
            [
                new CoverageRunUnit("/repo/A.Tests.csproj", "run", [reportA], ["A.Test"], Merge: false),
                new CoverageRunUnit("/repo/B.Tests.csproj", "run", [reportB], ["B.Test"], Merge: false),
            ],
            ImpactGranularity.Run,
            DateTime.UtcNow.AddMinutes(1));

        var result = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [reportA, reportB], ["A.Test", "B.Test"], store, impact: impact);

        (result.Reports[reportA]).ShouldBe(new CoverageReportResult(1, null));
        (result.Reports[reportB]).ShouldBe(new CoverageReportResult(1, null));
        var (_, map) = (store.StoredCoverage).ShouldHaveSingleItem();
        (map["A.Test"]).ShouldBe([new TestLineCoverage(sourceA, 2, 1)]);
        (map["B.Test"]).ShouldBe([new TestLineCoverage(sourceB, 7, 1)]);
    }

    [Fact]
    public async Task ProcessCoverageAsync_MalformedCompanionReportCannotReplaceEarlierFullCoverage()
    {
        var oldSource = Path.Combine(_tempDir, "Old.cs");
        var newSource = Path.Combine(_tempDir, "New.cs");
        File.WriteAllText(oldSource, "old");
        File.WriteAllText(newSource, "new");
        var good = WriteCoberturaXml(SimpleXml(newSource, 3));
        var malformed = WriteCoberturaXml("<coverage");
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_tempDir);
        await store.StoreReportAsync(store.CreateRunId(),
            [new CoverageReportFile(new FileCoverage(oldSource, [new LineCoverage(1, 1)], "Old"), null)],
            isFullRun: true);

        var result = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [good, malformed], ["T"], store, isFullRun: true, sourceRoot: _tempDir);

        (result.Reports[good]).ShouldBe(new CoverageReportResult(1, null));
        (result.Reports[malformed].FileCount).ShouldBe(0);
        (result.Reports[malformed].Error).Contains("Cannot read coverage report", StringComparison.Ordinal).ShouldBeTrue();
        var files = store.GetReportFiles().OrderBy(file => file.FilePath, StringComparer.Ordinal).ToList();
        (files.Select(file => file.FilePath)).ShouldBe([newSource, oldSource]);
        (files[0].IsPartial).ShouldBeTrue();
        (files[1].IsPartial).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessCoverageAsync_ReportWithoutMeasuredLinesCannotBeAFullMeasurement(bool malformedLine)
    {
        var store = new StubCoverageStore();
        var source = Path.Combine(_tempDir, "Code.cs");
        var lines = malformedLine ? """<line number="invalid" hits="1" />""" : "";
        var report = WriteCoberturaXml($$"""
            <coverage><packages><package name="Lib"><classes>
              <class filename="{{source}}"><lines>{{lines}}</lines></class>
            </classes></package></packages></coverage>
            """);

        var result = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [report], ["T"], store, isFullRun: true);

        (result.Reports[report].FileCount == 0 || result.Reports[report].Error is not null).ShouldBeTrue();
        (store.StoredReports).Any(stored => stored.IsFullRun).ShouldBeFalse();
        (store.StoredCoverage).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("wrong-root")]
    [InlineData("invalid-line")]
    public async Task ProcessCoverageAsync_PartiallyMalformedReportCannotMasqueradeAsFull(string kind)
    {
        var source = Path.Combine(_tempDir, "Code.cs");
        var root = kind == "wrong-root" ? "unrelated" : "coverage";
        var invalidLine = kind == "invalid-line" ? """<line number="bad" hits="1" />""" : "";
        var report = WriteCoberturaXml($$"""
            <{{root}}><packages><package name="Lib"><classes>
              <class filename="{{source}}"><lines>
                <line number="1" hits="1" />{{invalidLine}}
              </lines></class>
            </classes></package></packages></{{root}}>
            """);
        var store = new StubCoverageStore();

        var result = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [report], ["T"], store, isFullRun: true);

        (result.Reports[report].FileCount == 0 || result.Reports[report].Error is not null).ShouldBeTrue();
        (store.StoredReports).Any(stored => stored.IsFullRun).ShouldBeFalse();
    }

    [Fact]
    public async Task RecordImpactAsync_InvalidOrMixedUnitDoesNotReplaceImpactEvidence()
    {
        var source = Path.Combine(_tempDir, "Code.cs");
        File.WriteAllText(source, "class C { int Value = 1; }");
        var good = WriteCoberturaXml(SimpleXml(source, 1));
        var malformed = WriteCoberturaXml("<coverage");
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_tempDir);
        await store.RecordImpactAsync(new ImpactRecording(
            "/repo/B.Tests.csproj", ImpactGranularity.Run, "run", store.CreateRunId(), ["B.Old"],
            [new ImpactFile(source, [new(1, 1)], File.ReadAllText(source))], Merge: false));
        var impact = new CoverageImpactOptions(
            [
                new CoverageRunUnit("/repo/A.Tests.csproj", "run", [good], ["A.New"], Merge: false),
                new CoverageRunUnit("/repo/B.Tests.csproj", "run", [malformed], ["B.New"], Merge: false),
                new CoverageRunUnit("/repo/C.Tests.csproj", "run", [good, malformed], ["C.New"], Merge: false),
            ],
            ImpactGranularity.Run,
            DateTime.UtcNow.AddMinutes(1));

        var result = await new CoverageProcessor(new CoberturaParser()).RecordImpactAsync(
            store.CreateRunId(), impact, store, _tempDir);

        (result.Reports[good]).ShouldBe(new CoverageReportResult(1, null));
        (result.Reports[malformed].Error).Contains("Cannot read coverage report", StringComparison.Ordinal).ShouldBeTrue();
        (store.GetTestsExecuting(source).Select(test => test.TestFqn).Order(StringComparer.Ordinal)).ShouldBe(["A.New", "B.Old"]);
        (store.GetUnits("/repo/C.Tests.csproj", ImpactGranularity.Run)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordImpactAsync_UnreadableOrChangedSourceRejectsEntireUnit(bool changedSinceBuild)
    {
        var goodSource = Path.Combine(_tempDir, "Good.cs");
        var badSource = Path.Combine(_tempDir, "Bad.cs");
        File.WriteAllText(goodSource, "class Good { }");
        if (changedSinceBuild)
        {
            File.SetLastWriteTimeUtc(goodSource, DateTime.UtcNow.AddMinutes(-2));
            File.WriteAllText(badSource, "class Changed { }");
        }

        var goodReport = WriteCoberturaXml(SimpleXml(goodSource, 1));
        var badReport = WriteCoberturaXml(SimpleXml(badSource, 1));
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_tempDir);
        const string project = "/repo/A.Tests.csproj";
        await store.RecordImpactAsync(new ImpactRecording(
            project, ImpactGranularity.Test, "T", store.CreateRunId(), ["T.Old"],
            [new ImpactFile(goodSource, [new(1, 1)], File.ReadAllText(goodSource))], Merge: false));
        var impact = new CoverageImpactOptions(
            [new CoverageRunUnit(project, "T", [goodReport, badReport], ["T.New"], Merge: false)],
            ImpactGranularity.Test,
            DateTime.UtcNow.AddMinutes(changedSinceBuild ? -1 : 1));

        var result = await new CoverageProcessor(new CoberturaParser()).RecordImpactAsync(
            store.CreateRunId(), impact, store, _tempDir);

        (result.Reports[goodReport].SourceChanged).ShouldBeTrue();
        (result.Reports[badReport].SourceChanged).ShouldBeTrue();
        ((store.GetUnits(project, ImpactGranularity.Test)).ShouldHaveSingleItem().Tests).ShouldBe(["T.Old"]);
        (store.GetTestsExecuting(goodSource).Select(test => test.TestFqn)).ShouldBe(["T.Old"]);
    }

    [Fact]
    public void PrepareImpact_PopulatesContentHashAndWarmsSourceMembersCache()
    {
        var source = Path.Combine(_tempDir, "Cached.cs");
        var content = """
            namespace Demo;
            public class Cached
            {
                public int Compute() => 42;
            }
            """;
        File.WriteAllText(source, content);
        var xml = WriteCoberturaXml(SimpleXml(source, 4));
        var processor = new CoverageProcessor(new CoberturaParser());
        (processor.SupportsPreparedImpact).ShouldBeTrue();

        var impact = new CoverageImpactOptions(
            [new CoverageRunUnit("/repo/A.Tests.csproj", "Demo.CachedTests", [xml], ["Demo.CachedTests.T1"], Merge: false)],
            ImpactGranularity.Class,
            DateTime.UtcNow.AddMinutes(1));

        var prepared = processor.PrepareImpact(1, impact, _tempDir);

        var recording = (prepared.Recordings).ShouldHaveSingleItem();
        var file = (recording.Files).ShouldHaveSingleItem();
        var expectedHash = ImpactContent.Hash(content);
        (file.ContentHash).ShouldBe(expectedHash);
        var cachedFirst = SourceMembers.ParseCached(expectedHash, content);
        var cachedSecond = SourceMembers.ParseCached(expectedHash, content);
        (cachedSecond).ShouldBeSameAs(cachedFirst);
        (cachedFirst.Members).ShouldNotBeEmpty();
    }
}
