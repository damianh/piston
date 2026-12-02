// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Coverage;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Piston.Engine.Tests.Coverage;
using Xunit;

namespace Piston.Engine.Tests.Impact;

public sealed class ImpactAnalyzerTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    // ── Test fixture: temp directory with a synthetic project layout ──────────
    //
    //   Root/
    //     Lib/
    //       Lib.csproj
    //       Code.cs
    //     App/
    //       App.csproj
    //       Program.cs
    //     App.Tests/
    //       App.Tests.csproj
    //       AppTests.cs

    private readonly string _root;
    private readonly string _libCsproj;
    private readonly string _appCsproj;
    private readonly string _testsCsproj;
    private readonly string _libCode;
    private readonly string _appProgram;
    private readonly string _testsFile;
    private readonly StubSolutionGraph _graph;
    private readonly Func<string, ISolutionGraph> _factory;

    public ImpactAnalyzerTests()
    {
        _root = Directory.CreateTempSubdirectory("piston-impact-test-").FullName;

        // Create project directories and files
        var libDir = Directory.CreateDirectory(Path.Combine(_root, "Lib")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(_root, "App")).FullName;
        var testsDir = Directory.CreateDirectory(Path.Combine(_root, "App.Tests")).FullName;

        _libCsproj = Path.Combine(libDir, "Lib.csproj");
        _appCsproj = Path.Combine(appDir, "App.csproj");
        _testsCsproj = Path.Combine(testsDir, "App.Tests.csproj");
        _libCode = Path.Combine(libDir, "Code.cs");
        _appProgram = Path.Combine(appDir, "Program.cs");
        _testsFile = Path.Combine(testsDir, "AppTests.cs");

        // Create placeholder files so Tier 1 heuristic finds the csproj
        File.WriteAllText(_libCsproj, "<Project />");
        File.WriteAllText(_appCsproj, "<Project />");
        File.WriteAllText(_testsCsproj, "<Project />");
        File.WriteAllText(_libCode, "// lib");
        File.WriteAllText(_appProgram, "// app");
        File.WriteAllText(_testsFile, "// tests");

        // Stub graph: App.Tests depends on App, App depends on Lib
        _graph = new StubSolutionGraph(
            allProjects: [_libCsproj, _appCsproj, _testsCsproj],
            testProjects: [_testsCsproj],
            transitiveDependents: new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [_libCsproj] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _appCsproj, _testsCsproj },
                [_appCsproj] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _testsCsproj },
                [_testsCsproj] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            },
            transitiveDependencies: new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [_appCsproj] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _libCsproj },
                [_testsCsproj] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _appCsproj, _libCsproj },
            },
            fileToProject: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [_libCode] = _libCsproj,
                [_appProgram] = _appCsproj,
                [_testsFile] = _testsCsproj,
            }
        );

        _factory = _ => _graph;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private IImpactAnalyzer CreateInitialized()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        analyzer.InitializeAsync("solution.slnx", CancellationToken.None).GetAwaiter().GetResult();
        return analyzer;
    }

    private static FileChangeEvent Change(string path) =>
        new(path, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow);

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SourceScopeChanged_IsRaisedOnlyWhenTheScopeInputsChange()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        var raised = new List<SourceInputScope?>();
        analyzer.SourceScopeChanged += raised.Add;
        var solution = Path.Combine(_root, "App.slnx");
        _graph.SourceScope = SourceInputScope.ForProjects(solution, [_libCsproj], []);
        _graph.EvaluatedBeforeRestore = true;

        await analyzer.InitializeAsync(solution, _ct);
        _ = (raised).ShouldHaveSingleItem();

        _graph.SourceScope = SourceInputScope.ForProjects(solution, [_libCsproj], []);
        (analyzer.RefreshGraphIfEvaluatedBeforeRestore()).ShouldBeTrue();
        _ = (raised).ShouldHaveSingleItem();

        var widened = SourceInputScope.ForProjects(solution, [_libCsproj, _appCsproj], []);
        _graph.SourceScope = widened;
        (analyzer.RefreshGraphIfEvaluatedBeforeRestore()).ShouldBeTrue();
        (raised.Count).ShouldBe(2);
        (analyzer.SourceScope).ShouldBeSameAs(widened);
    }

    [Fact]
    public async Task RestoredTestProjectListIsUnavailableUntilTheGraphIsComplete()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        (analyzer.GetRestoredTestProjectPaths()).ShouldBeNull();
        _graph.EvaluatedBeforeRestore = true;
        await analyzer.InitializeAsync("solution.slnx", _ct);
        (analyzer.GetRestoredTestProjectPaths()).ShouldBeNull();
        (analyzer.GetAllTestProjectPaths()).ShouldBe([_testsCsproj]);

        _graph.EvaluatedBeforeRestore = false;
        (analyzer.GetRestoredTestProjectPaths()).ShouldBe([_testsCsproj]);
        analyzer.InvalidateGraph();
        (analyzer.GetRestoredTestProjectPaths()).ShouldBeNull();
    }

    [Fact]
    public async Task SingleCsFileInSourceProject_BuildsThatProject_RunsDependentTestProjects()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.IsFullRun).ShouldBeFalse();
        (result.AffectedProjectPaths).ShouldContain(_libCsproj, StringComparer.OrdinalIgnoreCase);
        (result.AffectedTestProjectPaths).ShouldContain(_testsCsproj, StringComparer.OrdinalIgnoreCase);
        (result.AffectedProjectPaths).ShouldNotContain(_testsCsproj, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnalysisPublishesCoverageInvalidationButPreviewDoesNot()
    {
        var state = new PistonState();
        using var store = new StubCoverageStore();
        var analyzer = new ImpactAnalyzer(_factory, store,
            beginCoverageUpdate: state.BeginResultsUpdate,
            endCoverageUpdate: state.EndResultsUpdate);
        await analyzer.InitializeAsync("solution.slnx", _ct);

        _ = analyzer.Preview([Change(_libCode)]);
        (state.ResultsVersion).ShouldBe(0);
        (store.MarkedStaleFiles).ShouldBeEmpty();

        _ = analyzer.Analyze([Change(_libCode)]);
        (state.ResultsVersion).ShouldBe(2);
        (state.IsPublishingResults).ShouldBeFalse();
        (store.MarkedStaleFiles).ShouldBe([_libCode]);
    }

    [Fact]
    public async Task CsFileInTestProject_RunsOnlyThatTestProject_NoBuildTargets()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_testsFile)]);

        (result.IsFullRun).ShouldBeFalse();
        (result.AffectedTestProjectPaths).ShouldContain(_testsCsproj, StringComparer.OrdinalIgnoreCase);
        (result.AffectedProjectPaths).ShouldBeEmpty();
    }

    [Fact]
    public async Task MultipleCsFilesInSameProject_DeduplicatesToOneOwningProject()
    {
        // Create a second .cs file in the same Lib project
        var libCode2 = Path.Combine(Path.GetDirectoryName(_libCode)!, "Code2.cs");
        File.WriteAllText(libCode2, "// lib2");

        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCode), Change(libCode2)]);

        (result.IsFullRun).ShouldBeFalse();
        // Both files are in Lib — the owning project deduplicates to one unique source project
        // (App.csproj also appears because it's a transitive dependent of Lib.csproj)
        (result.AffectedProjectPaths).ShouldContain(_libCsproj, StringComparer.OrdinalIgnoreCase);
        // Only one entry for Lib.csproj — no duplicates
        (result.AffectedProjectPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count()).ShouldBe(result.AffectedProjectPaths.Count);
    }

    [Fact]
    public async Task MultipleCsFilesAcrossDifferentProjects_UnionOfAffectedTestProjects()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        // Change both Lib/Code.cs and App/Program.cs
        var result = analyzer.Analyze([Change(_libCode), Change(_appProgram)]);

        (result.IsFullRun).ShouldBeFalse();
        // Both source projects should be in the build list
        (result.AffectedProjectPaths).ShouldContain(_libCsproj, StringComparer.OrdinalIgnoreCase);
        (result.AffectedProjectPaths).ShouldContain(_appCsproj, StringComparer.OrdinalIgnoreCase);
        // App.Tests depends on both
        (result.AffectedTestProjectPaths).ShouldContain(_testsCsproj, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CsprojChange_RefreshesGraphAndIncludesProjectAndDependents()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCsproj)]);

        (result.RequiresGraphRebuild).ShouldBeFalse();
        (result.AffectedProjectPaths).ShouldContain(_libCsproj, StringComparer.OrdinalIgnoreCase);

        var sourceResult = analyzer.Analyze([Change(_libCode)]);
        (sourceResult.IsFullRun).ShouldBeFalse();
        (sourceResult.AffectedProjectPaths).ShouldContain(_libCsproj, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeletedCsproj_ReturnsFullRunInsteadOfAMissingBuildTarget()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);
        File.Delete(_libCsproj);

        // Alone, and as carried forward into the run of a later, unrelated edit.
        (analyzer.Analyze([Change(_libCsproj)]).IsFullRun).ShouldBeTrue();
        (analyzer.Analyze([Change(_libCsproj), Change(_testsFile)]).IsFullRun).ShouldBeTrue();
    }

    [Fact]
    public async Task PropsChange_RefreshesGraphWithoutRequestingRedundantRebuild()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var propsPath = Path.Combine(_root, "Directory.Build.props");
        File.WriteAllText(propsPath, "<Project />");
        var result = analyzer.Analyze([Change(propsPath)]);

        (result.IsFullRun).ShouldBeTrue();
        (result.RequiresGraphRebuild).ShouldBeFalse();
        (analyzer.Analyze([Change(_libCode)]).IsFullRun).ShouldBeFalse();
    }

    [Fact]
    public async Task FileWithNoOwningProject_FallsBackToFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        // A loose .cs file at a path with no .csproj in the tree
        // Use a temp dir that has no .csproj
        var looseDir = Directory.CreateTempSubdirectory("piston-loose-").FullName;
        var looseFile = Path.Combine(looseDir, "Loose.cs");
        File.WriteAllText(looseFile, "// loose");

        try
        {
            var result = analyzer.Analyze([Change(looseFile)]);
            (result.IsFullRun).ShouldBeTrue();
        }
        finally
        {
            try { Directory.Delete(looseDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void GraphNotInitialized_ReturnsFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        // No InitializeAsync called

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.IsFullRun).ShouldBeTrue();
    }

    [Fact]
    public async Task AnalyzeFullRun_AlwaysReturnsFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.AnalyzeFullRun();

        (result.IsFullRun).ShouldBeTrue();
    }

    [Fact]
    public async Task InvalidateGraph_CausesNextAnalyzeToReturnFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        analyzer.InvalidateGraph();

        var result = analyzer.Analyze([Change(_libCode)]);
        (result.IsFullRun).ShouldBeTrue();
    }

    [Fact]
    public async Task FullRunAfterInvalidation_RebuildsGraphBeforeEnumeratingTestProjects()
    {
        ISolutionGraph graph = _graph;
        var analyzer = new ImpactAnalyzer(_ => graph);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);
        analyzer.InvalidateGraph();
        graph = new StubSolutionGraph([_appCsproj, _testsCsproj], [_appCsproj, _testsCsproj]);

        (analyzer.AnalyzeFullRun().IsFullRun).ShouldBeTrue();
        (analyzer.GetAllTestProjectPaths()).ShouldBe([_appCsproj, _testsCsproj]);
    }

    [Fact]
    public async Task FailedFullRunRefresh_DropsStaleGraphAndFallsBackToSolutionTarget()
    {
        var fail = false;
        var analyzer = new ImpactAnalyzer(_ => fail ? throw new InvalidOperationException("bad graph") : _graph);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);
        fail = true;

        (analyzer.AnalyzeFullRun().IsFullRun).ShouldBeTrue();
        (analyzer.GetAllTestProjectPaths()).ShouldBeEmpty();
    }

    [Fact]
    public async Task SlnxChange_ReturnsFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var slnxPath = Path.Combine(_root, "MySolution.slnx");
        File.WriteAllText(slnxPath, "");

        var result = analyzer.Analyze([Change(slnxPath)]);

        (result.IsFullRun).ShouldBeTrue();
    }

    // ── Tier 3 tests ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Tier3_WhenCoverageDataExistsForAllChangedFiles_ResultContainsAffectedTestFqns()
    {
        var coverageStore = new StubCoverageStore();
        var libCodeFull = Path.GetFullPath(_libCode);

        // Pre-configure coverage store to indicate libCode is covered by Test1
        _ = coverageStore.FilesWithCoverage.Add(libCodeFull);
        coverageStore.TestsCoveringFile[libCodeFull] = ["Lib.Tests.LibTests.Test1"];

        var analyzer = new ImpactAnalyzer(_factory, coverageStore);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.IsFullRun).ShouldBeFalse();
        (result.AffectedTestFqns).ShouldNotBeNull();
        (result.AffectedTestFqns!).ShouldContain("Lib.Tests.LibTests.Test1");
    }

    [Fact]
    public async Task Tier3_WhenOneCoverageFileMissing_FallsBackToNullFqns()
    {
        var coverageStore = new StubCoverageStore();
        var libCodeFull = Path.GetFullPath(_libCode);

        // Only libCode has coverage; appProgram does NOT
        _ = coverageStore.FilesWithCoverage.Add(libCodeFull);
        coverageStore.TestsCoveringFile[libCodeFull] = ["Lib.Tests.Test1"];
        // _appProgram is NOT in FilesWithCoverage

        var analyzer = new ImpactAnalyzer(_factory, coverageStore);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        // Change both files — one lacks coverage
        var result = analyzer.Analyze([Change(_libCode), Change(_appProgram)]);

        (result.IsFullRun).ShouldBeFalse();
        // Falls back to Tier 2: AffectedTestFqns should be null
        (result.AffectedTestFqns).ShouldBeNull();
    }

    [Fact]
    public async Task Tier3_WhenCoverageStoreIsNull_Tier2BehaviorUnchanged()
    {
        // No coverage store — should behave exactly like pre-coverage Tier 2
        var analyzer = new ImpactAnalyzer(_factory, coverageStore: null);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.IsFullRun).ShouldBeFalse();
        (result.AffectedTestFqns).ShouldBeNull();
        (result.AffectedTestProjectPaths).ShouldContain(_testsCsproj, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tier3_StaleMarkingCalledForChangedCsFiles()
    {
        var coverageStore = new StubCoverageStore();
        var libCodeFull = Path.GetFullPath(_libCode);

        _ = coverageStore.FilesWithCoverage.Add(libCodeFull);
        coverageStore.TestsCoveringFile[libCodeFull] = ["Lib.Tests.Test1"];

        var analyzer = new ImpactAnalyzer(_factory, coverageStore);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        _ = analyzer.Analyze([Change(_libCode)]);

        // Allow any pending async MarkFileStaleAsync to complete
        await Task.Delay(50, _ct);

        (coverageStore.MarkedStaleFiles).ShouldContain(libCodeFull, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tier3_WhenCoverageReturnsEmptyFqns_FallsBackToTier2()
    {
        var coverageStore = new StubCoverageStore();
        var libCodeFull = Path.GetFullPath(_libCode);

        // File has coverage data but no tests listed
        _ = coverageStore.FilesWithCoverage.Add(libCodeFull);
        coverageStore.TestsCoveringFile[libCodeFull] = [];

        var analyzer = new ImpactAnalyzer(_factory, coverageStore);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.IsFullRun).ShouldBeFalse();
        // Empty FQN set → falls back to Tier 2 (null)
        (result.AffectedTestFqns).ShouldBeNull();
    }

    [Fact]
    public async Task Tier3_IncompleteAffectedProjectCannotBeNarrowedAway()
    {
        var otherTests = Path.Combine(_root, "Other.Tests", "Other.Tests.csproj");
        var store = new StubCoverageStore();
        _ = store.FilesWithCoverage.Add(_libCode);
        store.TestsCoveringFile[_libCode] = ["T.A.One"];
        var analyzer = new ImpactAnalyzer(
            _ => MixedGraph(otherTests), store, project => project == _testsCsproj);
        await analyzer.InitializeAsync("solution.slnx", _ct);

        var result = analyzer.Preview([Change(_libCode)]);

        (result.IsFullRun).ShouldBeFalse();
        (result.AffectedTestProjectPaths.Order(StringComparer.Ordinal)).ShouldBe([_testsCsproj, otherTests]);
        (result.AffectedTestFqns).ShouldBeNull();
        (result.Explanation).Contains("Other.Tests.csproj", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Tier3_CoverageStorageFailureFallsBackToAffectedProjects()
    {
        var store = new StubCoverageStore();
        _ = store.FilesWithCoverage.Add(_libCode);
        store.TestsCoveringFile[_libCode] = ["T.A.One"];
        var analyzer = new ImpactAnalyzer(_factory, store, _ => true, () => "database locked");
        await analyzer.InitializeAsync("solution.slnx", _ct);

        var result = analyzer.Preview([Change(_libCode)]);

        (result.AffectedTestProjectPaths).ShouldBe([_testsCsproj]);
        (result.AffectedTestFqns).ShouldBeNull();
        (result.Explanation).Contains("database locked", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Tier3_UsesOnlyStableCoverage(bool record, bool concurrentPublication)
    {
        var state = new PistonState();
        using var store = new StubCoverageStore();
        _ = store.FilesWithCoverage.Add(_libCode);
        store.TestsCoveringFile[_libCode] = ["T.A.One"];
        var analyzer = new ImpactAnalyzer(_factory, store,
            _ =>
            {
                if (concurrentPublication)
                {
                    state.BeginResultsUpdate();
                    state.EndResultsUpdate();
                }

                return true;
            },
            endCoverageUpdate: state.EndResultsUpdate,
            readCoverage: update => update ? state.BeginResultsUpdateRead() : state.CaptureResultsRead());
        await analyzer.InitializeAsync("solution.slnx", _ct);

        var result = record ? analyzer.Analyze([Change(_libCode)]) : analyzer.Preview([Change(_libCode)]);

        (result.AffectedTestProjectPaths).ShouldBe([_testsCsproj]);
        if (concurrentPublication)
        {
            (result.AffectedTestFqns).ShouldBeNull();
            (result.Explanation).Contains("changed during analysis", StringComparison.Ordinal).ShouldBeTrue();
        }
        else
        {
            (result.AffectedTestFqns).ShouldBe(["T.A.One"]);
        }

        (state.IsPublishingResults).ShouldBeFalse();
    }

    [Fact]
    public async Task Tier3_PublicationStartingBeforeGuardFallsBackWithoutEndingTheOtherUpdate()
    {
        var state = new PistonState();
        using var store = new StubCoverageStore();
        _ = store.FilesWithCoverage.Add(_libCode);
        store.TestsCoveringFile[_libCode] = ["T.A.One"];
        var analyzer = new ImpactAnalyzer(_factory, store,
            coverageError: () =>
            {
                state.BeginResultsUpdate();
                return null;
            },
            endCoverageUpdate: state.EndResultsUpdate,
            readCoverage: update => update ? state.BeginResultsUpdateRead() : state.CaptureResultsRead());
        await analyzer.InitializeAsync("solution.slnx", _ct);

        try
        {
            var result = analyzer.Analyze([Change(_libCode)]);

            (result.AffectedTestFqns).ShouldBeNull();
            (result.Explanation).Contains("being updated", StringComparison.Ordinal).ShouldBeTrue();
            (state.IsPublishingResults).ShouldBeTrue();
        }
        finally
        {
            state.EndResultsUpdate();
        }
    }

    [Fact]
    public async Task Tier3_MissingProjectFileRecordingKeepsBothProjectsAndMarksOldEvidenceStale()
    {
        var otherTests = Path.Combine(_root, "Other.Tests", "Other.Tests.csproj");
        File.WriteAllText(_libCode, LibSource);
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_root);
        var reportA = WriteReport("a.xml", _libCode, line: 3, hits: 1);
        var reportB = WriteReport("b.xml", _appProgram, line: 1, hits: 1);
        var impact = RunImpact(otherTests, reportA, reportB);
        var processed = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [reportA, reportB], ["T.A.One", "T.B.One"], store, impact: impact);
        await store.RecordImpactAsync(new ImpactRecording(
            _testsCsproj, ImpactGranularity.Class, "T.A", store.CreateRunId(), ["T.A.One"],
            [new ImpactFile(_libCode, [new(2, 4)], LibSource)], Merge: false));
        await store.RecordImpactAsync(new ImpactRecording(
            otherTests, ImpactGranularity.Test, "T.B.One", store.CreateRunId(), ["T.B.One"],
            [new ImpactFile(_libCode, [new(3, 3)], LibSource)], Merge: false));
        (processed.Reports[reportA].FileCount).ShouldBe(1);
        (processed.Reports[reportB].FileCount).ShouldBe(1);
        (store.HasProjectFileCoverage(_testsCsproj, _libCode)).ShouldBeTrue();
        (store.HasProjectFileCoverage(otherTests, _libCode)).ShouldBeFalse();
        (store.HasCoverageData(_libCode)).ShouldBeTrue();
        var analyzer = new ImpactAnalyzer(_ => MixedGraph(otherTests), store, _ => true);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.AffectedTestProjectPaths.Order(StringComparer.Ordinal)).ShouldBe([_testsCsproj, otherTests]);
        (result.AffectedTestFqns).ShouldBeNull();
        (result.Explanation).Contains("Other.Tests.csproj", StringComparison.Ordinal).ShouldBeTrue();
        (result.Explanation).Contains("Code.cs", StringComparison.Ordinal).ShouldBeTrue();
        (store.HasCoverageData(_libCode)).ShouldBeFalse();
        ((store.GetUnits(_testsCsproj, ImpactGranularity.Class)).ShouldHaveSingleItem().IsCurrent).ShouldBeFalse();
        ((store.GetUnits(otherTests, ImpactGranularity.Test)).ShouldHaveSingleItem().IsCurrent).ShouldBeFalse();
    }

    [Fact]
    public async Task Tier3_ZeroHitProjectFileCountsAsRecordedAndAllowsSafeNarrowing()
    {
        var otherTests = Path.Combine(_root, "Other.Tests", "Other.Tests.csproj");
        File.WriteAllText(_libCode, LibSource);
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_root);
        var reportA = WriteReport("a.xml", _libCode, line: 3, hits: 1);
        var reportB = WriteReport("b.xml", _libCode, line: 3, hits: 0);
        var processed = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [reportA, reportB], ["T.A.One", "T.B.One"], store,
            impact: RunImpact(otherTests, reportA, reportB));
        (processed.Reports[reportB].FileCount).ShouldBe(1);
        (store.HasProjectFileCoverage(otherTests, _libCode)).ShouldBeTrue();
        var analyzer = new ImpactAnalyzer(_ => MixedGraph(otherTests), store, _ => true);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Preview([Change(_libCode)]);

        (result.AffectedTestFqns).ShouldBe(["T.A.One"]);
        (result.AffectedTestProjectPaths.Order(StringComparer.Ordinal)).ShouldBe([_testsCsproj, otherTests]);
        (result.AffectedTestFqns!).ShouldNotContain("T.B.One");
    }

    [Fact]
    public async Task Tier3_SkippedTestRemainsSelectableFromCoarseRunEvidence()
    {
        File.WriteAllText(_libCode, LibSource);
        using var store = new SqliteCoverageStore();
        await store.InitializeAsync(_root);
        var report = WriteReport("coarse.xml", _libCode, line: 3, hits: 1);
        var run = new CoverageImpactOptions(
            [new CoverageRunUnit(_testsCsproj, "run", [report], ["T.A.Ran", "T.A.Skipped"], Merge: false)],
            ImpactGranularity.Run,
            DateTime.UtcNow.AddMinutes(1));
        var processed = await new CoverageProcessor(new CoberturaParser()).ProcessCoverageAsync(
            store.CreateRunId(), [report], ["T.A.Ran", "T.A.Skipped"], store, impact: run);
        await store.RecordImpactAsync(new ImpactRecording(
            _testsCsproj, ImpactGranularity.Test, "T.A.Ran", store.CreateRunId(), ["T.A.Ran"],
            [new ImpactFile(_libCode, [new(10, 12)], LibSource)], Merge: false));
        (processed.Reports[report].FileCount).ShouldBe(1);
        var analyzer = new ImpactAnalyzer(_factory, store, _ => true);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Preview([Change(_libCode)]);

        (result.AffectedTestFqns).ShouldBe(["T.A.Skipped"]);
        ((result.SelectionReasons!["T.A.Skipped"]).ShouldHaveSingleItem().Granularity).ShouldBe("run");
    }

    [Fact]
    public async Task Tier3_CommentOnlyEditDoesNotSkipAnIncompleteAffectedProject()
    {
        var otherTests = Path.Combine(_root, "Other.Tests", "Other.Tests.csproj");
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(
            _ => MixedGraph(otherTests), store, project => project == _testsCsproj);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        File.WriteAllText(_libCode, "// new comment\n" + LibSource);

        var result = analyzer.Preview([Change(_libCode)]);

        (result.AffectedTestProjectPaths.Order(StringComparer.Ordinal)).ShouldBe([_testsCsproj, otherTests]);
        (result.AffectedTestFqns).ShouldBeNull();
        (result.Explanation).Contains("Other.Tests.csproj", StringComparison.Ordinal).ShouldBeTrue();
    }

    private StubSolutionGraph MixedGraph(string otherTests) => new(
        allProjects: [_libCsproj, _testsCsproj, otherTests],
        testProjects: [_testsCsproj, otherTests],
        transitiveDependents: new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [_libCsproj] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _testsCsproj, otherTests },
        },
        fileToProject: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [_libCode] = _libCsproj,
        });

    private string WriteReport(string name, string source, int line, int hits)
    {
        var report = Path.Combine(_root, name);
        var escapedSource = System.Security.SecurityElement.Escape(source);
        File.WriteAllText(report, $$"""
            <coverage><packages><package name="Lib"><classes>
              <class filename="{{escapedSource}}"><lines><line number="{{line}}" hits="{{hits}}" /></lines></class>
            </classes></package></packages></coverage>
            """);
        return report;
    }

    private CoverageImpactOptions RunImpact(string otherTests, string reportA, string reportB) => new(
        [
            new CoverageRunUnit(_testsCsproj, "run", [reportA], ["T.A.One"], Merge: false),
            new CoverageRunUnit(otherTests, "run", [reportB], ["T.B.One"], Merge: false),
        ],
        ImpactGranularity.Run,
        DateTime.UtcNow.AddMinutes(1));

    // ── Tier 3 with the impact map ─────────────────────────────────────────────

    private static readonly string LibSource = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"int line{i} = {i};"));

    private async Task<SqliteCoverageStore> ImpactStoreAsync()
    {
        File.WriteAllText(_libCode, LibSource);
        var store = new SqliteCoverageStore();
        await store.InitializeAsync(_root);
        var lib = Path.GetFullPath(_libCode);
        await store.RecordImpactAsync(new ImpactRecording(
            _testsCsproj, ImpactGranularity.Class, "T.A", store.CreateRunId(), ["T.A.One"], [new ImpactFile(lib, [new(2, 4)], LibSource)], Merge: false));
        await store.RecordImpactAsync(new ImpactRecording(
            _testsCsproj, ImpactGranularity.Class, "T.B", store.CreateRunId(), ["T.B.One"],
            [new ImpactFile(lib, [new(10, 12)], LibSource, [new(11, 1, 2)])], Merge: false));
        return store;
    }

    private void EditLibLine(int line)
    {
        var lines = SnapshotDiff.SplitLines(LibSource);
        lines[line - 1] = $"int changedLine{line} = {line};";
        File.WriteAllText(_libCode, string.Join("\n", lines));
    }

    [Fact]
    public async Task Tier3_ImpactMap_SelectsOnlyTestsWhoseExecutedLinesTheEditTouches()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(11);

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.AffectedTestFqns).ShouldBe(["T.B.One"]);
        var reason = (result.SelectionReasons!["T.B.One"]).ShouldHaveSingleItem();
        ((reason.ChangedLines, reason.ExecutedLines, reason.Granularity)).ShouldBe(("11", "10-12", "class"));
        (reason.ProjectPath).ShouldBe(_testsCsproj);
        (reason.Branches).ShouldBe([new BranchEvidence(11, 1, 2)]);
    }

    [Fact]
    public async Task Tier3_ImpactMap_AnalyzeMarksClassUnitsDirty_PreviewDoesNot()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var preview = analyzer.Preview([Change(_libCode)]);

        (preview.AffectedTestFqns).ShouldBe(["T.A.One"]);
        foreach (var u in store.GetUnits(_testsCsproj, ImpactGranularity.Class))
{
    (u.IsCurrent).ShouldBeTrue();
};

        _ = analyzer.Analyze([Change(_libCode)]);

        foreach (var u in store.GetUnits(_testsCsproj, ImpactGranularity.Class))
{
    (u.IsCurrent).ShouldBeFalse();
};
    }

    [Fact]
    public async Task Tier3_ImpactMap_CommentAndWhitespaceOnlyEditSkipsTestsAndKeepsUnitsCurrent()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        var edited = LibSource.Replace("int line11 = 11;", "int line11=11; // comment", StringComparison.Ordinal);
        File.WriteAllText(_libCode, "// heading\n" + edited);

        var result = analyzer.Analyze([Change(_libCode)]);

        (result.AffectedTestProjectPaths).ShouldBeEmpty();
        (result.AffectedTestFqns!).ShouldBeEmpty();
        (result.Explanation).Contains("Only comments or whitespace", StringComparison.Ordinal).ShouldBeTrue();
        foreach (var unit in store.GetUnits(_testsCsproj, ImpactGranularity.Class))
{
    (unit.IsCurrent).ShouldBeTrue();
};
    }

    [Fact]
    public async Task Tier3_ImpactMap_CommentOnlyTestFileEditSkipsTestsWhenMapped()
    {
        using var store = await ImpactStoreAsync();
        var testSource = "// test file";
        await store.RecordImpactAsync(new ImpactRecording(
            _testsCsproj,
            ImpactGranularity.Test,
            "T.A.One",
            store.CreateRunId(),
            ["T.A.One"],
            [new ImpactFile(Path.GetFullPath(_testsFile), [new(1, 1)], testSource)],
            Merge: false));

        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        File.WriteAllText(_testsFile, "// heading\n// updated comment");

        var result = analyzer.Analyze([Change(_testsFile)]);

        (result.AffectedTestProjectPaths).ShouldBeEmpty();
        (result.AffectedTestFqns!).ShouldBeEmpty();
        (result.Explanation).Contains("Only comments or whitespace", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Tier3_ImpactMap_UnmappedFile_FallsBackToTier2()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Analyze([Change(_libCode), Change(_appProgram)]);

        (result.AffectedTestFqns).ShouldBeNull();
        (result.AffectedTestProjectPaths).ShouldContain(_testsCsproj, StringComparer.OrdinalIgnoreCase);
        (result.Explanation).Contains("Program.cs", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Tier3_ImpactMap_TestFileChange_FallsBackToTier2()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Analyze([Change(_libCode), Change(_testsFile)]);

        (result.AffectedTestFqns).ShouldBeNull();
        (result.AffectedTestProjectPaths).ShouldContain(_testsCsproj, StringComparer.OrdinalIgnoreCase);
        (result.Explanation).Contains("test file changed", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void BuildProjectPaths_ForFullBuild_AreAllProjects()
    {
        var analyzer = CreateInitialized();

        (analyzer.GetBuildProjectPaths(null).Order()).ShouldBe(new[] { _libCsproj, _appCsproj, _testsCsproj }.Order());
    }

    [Fact]
    public void BuildProjectPaths_ForTargets_IncludeTheirReferences()
    {
        var analyzer = CreateInitialized();

        (analyzer.GetBuildProjectPaths([_appCsproj]).Order()).ShouldBe(new[] { _libCsproj, _appCsproj }.Order());
    }

    [Fact]
    public async Task BuildProjectPaths_PreserveCaseDistinctProjectsOnCaseSensitivePlatforms()
    {
        var alternateCase = Path.Combine(_root, "lib", "Lib.csproj");
        var graph = new StubSolutionGraph([_libCsproj, alternateCase], []);
        var analyzer = new ImpactAnalyzer(_ => graph);
        await analyzer.InitializeAsync("solution.slnx", _ct);

        var expectedCount = OperatingSystem.IsWindows() ? 1 : 2;
        (analyzer.GetBuildProjectPaths(null).Count).ShouldBe(expectedCount);
        (analyzer.GetBuildProjectPaths([_libCsproj, alternateCase]).Count).ShouldBe(expectedCount);
    }

    [Fact]
    public void BuildProjectPaths_WithoutGraph_AreEmpty() =>
        (new ImpactAnalyzer(_factory).GetBuildProjectPaths(null)).ShouldBeEmpty();
}
