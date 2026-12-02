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
        _ = Assert.Single(raised);

        _graph.SourceScope = SourceInputScope.ForProjects(solution, [_libCsproj], []);
        Assert.True(analyzer.RefreshGraphIfEvaluatedBeforeRestore());
        _ = Assert.Single(raised);

        var widened = SourceInputScope.ForProjects(solution, [_libCsproj, _appCsproj], []);
        _graph.SourceScope = widened;
        Assert.True(analyzer.RefreshGraphIfEvaluatedBeforeRestore());
        Assert.Equal(2, raised.Count);
        Assert.Same(widened, analyzer.SourceScope);
    }

    [Fact]
    public async Task RestoredTestProjectListIsUnavailableUntilTheGraphIsComplete()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        Assert.Null(analyzer.GetRestoredTestProjectPaths());
        _graph.EvaluatedBeforeRestore = true;
        await analyzer.InitializeAsync("solution.slnx", _ct);
        Assert.Null(analyzer.GetRestoredTestProjectPaths());
        Assert.Equal([_testsCsproj], analyzer.GetAllTestProjectPaths());

        _graph.EvaluatedBeforeRestore = false;
        Assert.Equal([_testsCsproj], analyzer.GetRestoredTestProjectPaths());
        analyzer.InvalidateGraph();
        Assert.Null(analyzer.GetRestoredTestProjectPaths());
    }

    [Fact]
    public async Task SingleCsFileInSourceProject_BuildsThatProject_RunsDependentTestProjects()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCode)]);

        Assert.False(result.IsFullRun);
        Assert.Contains(_libCsproj, result.AffectedProjectPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(_testsCsproj, result.AffectedTestProjectPaths, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(_testsCsproj, result.AffectedProjectPaths, StringComparer.OrdinalIgnoreCase);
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
        Assert.Equal(0, state.ResultsVersion);
        Assert.Empty(store.MarkedStaleFiles);

        _ = analyzer.Analyze([Change(_libCode)]);
        Assert.Equal(2, state.ResultsVersion);
        Assert.False(state.IsPublishingResults);
        Assert.Equal([_libCode], store.MarkedStaleFiles);
    }

    [Fact]
    public async Task CsFileInTestProject_RunsOnlyThatTestProject_NoBuildTargets()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_testsFile)]);

        Assert.False(result.IsFullRun);
        Assert.Contains(_testsCsproj, result.AffectedTestProjectPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(result.AffectedProjectPaths);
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

        Assert.False(result.IsFullRun);
        // Both files are in Lib — the owning project deduplicates to one unique source project
        // (App.csproj also appears because it's a transitive dependent of Lib.csproj)
        Assert.Contains(_libCsproj, result.AffectedProjectPaths, StringComparer.OrdinalIgnoreCase);
        // Only one entry for Lib.csproj — no duplicates
        Assert.Equal(
            result.AffectedProjectPaths.Count,
            result.AffectedProjectPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task MultipleCsFilesAcrossDifferentProjects_UnionOfAffectedTestProjects()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        // Change both Lib/Code.cs and App/Program.cs
        var result = analyzer.Analyze([Change(_libCode), Change(_appProgram)]);

        Assert.False(result.IsFullRun);
        // Both source projects should be in the build list
        Assert.Contains(_libCsproj, result.AffectedProjectPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(_appCsproj, result.AffectedProjectPaths, StringComparer.OrdinalIgnoreCase);
        // App.Tests depends on both
        Assert.Contains(_testsCsproj, result.AffectedTestProjectPaths, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CsprojChange_RefreshesGraphAndIncludesProjectAndDependents()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCsproj)]);

        Assert.False(result.RequiresGraphRebuild);
        Assert.Contains(_libCsproj, result.AffectedProjectPaths, StringComparer.OrdinalIgnoreCase);

        var sourceResult = analyzer.Analyze([Change(_libCode)]);
        Assert.False(sourceResult.IsFullRun);
        Assert.Contains(_libCsproj, sourceResult.AffectedProjectPaths, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeletedCsproj_ReturnsFullRunInsteadOfAMissingBuildTarget()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);
        File.Delete(_libCsproj);

        // Alone, and as carried forward into the run of a later, unrelated edit.
        Assert.True(analyzer.Analyze([Change(_libCsproj)]).IsFullRun);
        Assert.True(analyzer.Analyze([Change(_libCsproj), Change(_testsFile)]).IsFullRun);
    }

    [Fact]
    public async Task PropsChange_RefreshesGraphWithoutRequestingRedundantRebuild()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var propsPath = Path.Combine(_root, "Directory.Build.props");
        File.WriteAllText(propsPath, "<Project />");
        var result = analyzer.Analyze([Change(propsPath)]);

        Assert.True(result.IsFullRun);
        Assert.False(result.RequiresGraphRebuild);
        Assert.False(analyzer.Analyze([Change(_libCode)]).IsFullRun);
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
            Assert.True(result.IsFullRun);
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

        Assert.True(result.IsFullRun);
    }

    [Fact]
    public async Task AnalyzeFullRun_AlwaysReturnsFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.AnalyzeFullRun();

        Assert.True(result.IsFullRun);
    }

    [Fact]
    public async Task InvalidateGraph_CausesNextAnalyzeToReturnFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        analyzer.InvalidateGraph();

        var result = analyzer.Analyze([Change(_libCode)]);
        Assert.True(result.IsFullRun);
    }

    [Fact]
    public async Task FullRunAfterInvalidation_RebuildsGraphBeforeEnumeratingTestProjects()
    {
        ISolutionGraph graph = _graph;
        var analyzer = new ImpactAnalyzer(_ => graph);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);
        analyzer.InvalidateGraph();
        graph = new StubSolutionGraph([_appCsproj, _testsCsproj], [_appCsproj, _testsCsproj]);

        Assert.True(analyzer.AnalyzeFullRun().IsFullRun);
        Assert.Equal([_appCsproj, _testsCsproj], analyzer.GetAllTestProjectPaths());
    }

    [Fact]
    public async Task FailedFullRunRefresh_DropsStaleGraphAndFallsBackToSolutionTarget()
    {
        var fail = false;
        var analyzer = new ImpactAnalyzer(_ => fail ? throw new InvalidOperationException("bad graph") : _graph);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);
        fail = true;

        Assert.True(analyzer.AnalyzeFullRun().IsFullRun);
        Assert.Empty(analyzer.GetAllTestProjectPaths());
    }

    [Fact]
    public async Task SlnxChange_ReturnsFullRun()
    {
        var analyzer = new ImpactAnalyzer(_factory);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var slnxPath = Path.Combine(_root, "MySolution.slnx");
        File.WriteAllText(slnxPath, "");

        var result = analyzer.Analyze([Change(slnxPath)]);

        Assert.True(result.IsFullRun);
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

        Assert.False(result.IsFullRun);
        Assert.NotNull(result.AffectedTestFqns);
        Assert.Contains("Lib.Tests.LibTests.Test1", result.AffectedTestFqns!);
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

        Assert.False(result.IsFullRun);
        // Falls back to Tier 2: AffectedTestFqns should be null
        Assert.Null(result.AffectedTestFqns);
    }

    [Fact]
    public async Task Tier3_WhenCoverageStoreIsNull_Tier2BehaviorUnchanged()
    {
        // No coverage store — should behave exactly like pre-coverage Tier 2
        var analyzer = new ImpactAnalyzer(_factory, coverageStore: null);
        await analyzer.InitializeAsync("solution.slnx", CancellationToken.None);

        var result = analyzer.Analyze([Change(_libCode)]);

        Assert.False(result.IsFullRun);
        Assert.Null(result.AffectedTestFqns);
        Assert.Contains(_testsCsproj, result.AffectedTestProjectPaths, StringComparer.OrdinalIgnoreCase);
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

        Assert.Contains(libCodeFull, coverageStore.MarkedStaleFiles, StringComparer.OrdinalIgnoreCase);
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

        Assert.False(result.IsFullRun);
        // Empty FQN set → falls back to Tier 2 (null)
        Assert.Null(result.AffectedTestFqns);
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

        Assert.False(result.IsFullRun);
        Assert.Equal([_testsCsproj, otherTests], result.AffectedTestProjectPaths.Order(StringComparer.Ordinal));
        Assert.Null(result.AffectedTestFqns);
        Assert.Contains("Other.Tests.csproj", result.Explanation, StringComparison.Ordinal);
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

        Assert.Equal([_testsCsproj], result.AffectedTestProjectPaths);
        Assert.Null(result.AffectedTestFqns);
        Assert.Contains("database locked", result.Explanation, StringComparison.Ordinal);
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

        Assert.Equal([_testsCsproj], result.AffectedTestProjectPaths);
        if (concurrentPublication)
        {
            Assert.Null(result.AffectedTestFqns);
            Assert.Contains("changed during analysis", result.Explanation, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(["T.A.One"], result.AffectedTestFqns);
        }

        Assert.False(state.IsPublishingResults);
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

            Assert.Null(result.AffectedTestFqns);
            Assert.Contains("being updated", result.Explanation, StringComparison.Ordinal);
            Assert.True(state.IsPublishingResults);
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
        Assert.Equal(1, processed.Reports[reportA].FileCount);
        Assert.Equal(1, processed.Reports[reportB].FileCount);
        Assert.True(store.HasProjectFileCoverage(_testsCsproj, _libCode));
        Assert.False(store.HasProjectFileCoverage(otherTests, _libCode));
        Assert.True(store.HasCoverageData(_libCode));
        var analyzer = new ImpactAnalyzer(_ => MixedGraph(otherTests), store, _ => true);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Analyze([Change(_libCode)]);

        Assert.Equal([_testsCsproj, otherTests], result.AffectedTestProjectPaths.Order(StringComparer.Ordinal));
        Assert.Null(result.AffectedTestFqns);
        Assert.Contains("Other.Tests.csproj", result.Explanation, StringComparison.Ordinal);
        Assert.Contains("Code.cs", result.Explanation, StringComparison.Ordinal);
        Assert.False(store.HasCoverageData(_libCode));
        Assert.False(Assert.Single(store.GetUnits(_testsCsproj, ImpactGranularity.Class)).IsCurrent);
        Assert.False(Assert.Single(store.GetUnits(otherTests, ImpactGranularity.Test)).IsCurrent);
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
        Assert.Equal(1, processed.Reports[reportB].FileCount);
        Assert.True(store.HasProjectFileCoverage(otherTests, _libCode));
        var analyzer = new ImpactAnalyzer(_ => MixedGraph(otherTests), store, _ => true);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Preview([Change(_libCode)]);

        Assert.Equal(["T.A.One"], result.AffectedTestFqns);
        Assert.Equal([_testsCsproj, otherTests], result.AffectedTestProjectPaths.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("T.B.One", result.AffectedTestFqns!);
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
        Assert.Equal(1, processed.Reports[report].FileCount);
        var analyzer = new ImpactAnalyzer(_factory, store, _ => true);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Preview([Change(_libCode)]);

        Assert.Equal(["T.A.Skipped"], result.AffectedTestFqns);
        Assert.Equal("run", Assert.Single(result.SelectionReasons!["T.A.Skipped"]).Granularity);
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

        Assert.Equal([_testsCsproj, otherTests], result.AffectedTestProjectPaths.Order(StringComparer.Ordinal));
        Assert.Null(result.AffectedTestFqns);
        Assert.Contains("Other.Tests.csproj", result.Explanation, StringComparison.Ordinal);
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

        Assert.Equal(["T.B.One"], result.AffectedTestFqns);
        var reason = Assert.Single(result.SelectionReasons!["T.B.One"]);
        Assert.Equal(("11", "10-12", "class"), (reason.ChangedLines, reason.ExecutedLines, reason.Granularity));
        Assert.Equal(_testsCsproj, reason.ProjectPath);
        Assert.Equal([new BranchEvidence(11, 1, 2)], reason.Branches);
    }

    [Fact]
    public async Task Tier3_ImpactMap_AnalyzeMarksClassUnitsDirty_PreviewDoesNot()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var preview = analyzer.Preview([Change(_libCode)]);

        Assert.Equal(["T.A.One"], preview.AffectedTestFqns);
        Assert.All(store.GetUnits(_testsCsproj, ImpactGranularity.Class), u => Assert.True(u.IsCurrent));

        _ = analyzer.Analyze([Change(_libCode)]);

        Assert.All(store.GetUnits(_testsCsproj, ImpactGranularity.Class), u => Assert.False(u.IsCurrent));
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

        Assert.Empty(result.AffectedTestProjectPaths);
        Assert.Empty(result.AffectedTestFqns!);
        Assert.Contains("Only comments or whitespace", result.Explanation, StringComparison.Ordinal);
        Assert.All(store.GetUnits(_testsCsproj, ImpactGranularity.Class), unit => Assert.True(unit.IsCurrent));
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

        Assert.Empty(result.AffectedTestProjectPaths);
        Assert.Empty(result.AffectedTestFqns!);
        Assert.Contains("Only comments or whitespace", result.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tier3_ImpactMap_UnmappedFile_FallsBackToTier2()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Analyze([Change(_libCode), Change(_appProgram)]);

        Assert.Null(result.AffectedTestFqns);
        Assert.Contains(_testsCsproj, result.AffectedTestProjectPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Program.cs", result.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tier3_ImpactMap_TestFileChange_FallsBackToTier2()
    {
        using var store = await ImpactStoreAsync();
        var analyzer = new ImpactAnalyzer(_factory, store);
        await analyzer.InitializeAsync("solution.slnx", _ct);
        EditLibLine(3);

        var result = analyzer.Analyze([Change(_libCode), Change(_testsFile)]);

        Assert.Null(result.AffectedTestFqns);
        Assert.Contains(_testsCsproj, result.AffectedTestProjectPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("test file changed", result.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildProjectPaths_ForFullBuild_AreAllProjects()
    {
        var analyzer = CreateInitialized();

        Assert.Equal(
            new[] { _libCsproj, _appCsproj, _testsCsproj }.Order(),
            analyzer.GetBuildProjectPaths(null).Order());
    }

    [Fact]
    public void BuildProjectPaths_ForTargets_IncludeTheirReferences()
    {
        var analyzer = CreateInitialized();

        Assert.Equal(
            new[] { _libCsproj, _appCsproj }.Order(),
            analyzer.GetBuildProjectPaths([_appCsproj]).Order());
    }

    [Fact]
    public async Task BuildProjectPaths_PreserveCaseDistinctProjectsOnCaseSensitivePlatforms()
    {
        var alternateCase = Path.Combine(_root, "lib", "Lib.csproj");
        var graph = new StubSolutionGraph([_libCsproj, alternateCase], []);
        var analyzer = new ImpactAnalyzer(_ => graph);
        await analyzer.InitializeAsync("solution.slnx", _ct);

        var expectedCount = OperatingSystem.IsWindows() ? 1 : 2;
        Assert.Equal(expectedCount, analyzer.GetBuildProjectPaths(null).Count);
        Assert.Equal(expectedCount, analyzer.GetBuildProjectPaths([_libCsproj, alternateCase]).Count);
    }

    [Fact]
    public void BuildProjectPaths_WithoutGraph_AreEmpty() =>
        Assert.Empty(new ImpactAnalyzer(_factory).GetBuildProjectPaths(null));
}
