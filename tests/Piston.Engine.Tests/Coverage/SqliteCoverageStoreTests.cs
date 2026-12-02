// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Microsoft.Data.Sqlite;
using Piston.Engine.Coverage;
using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

/// <summary>
/// Tests for <see cref="SqliteCoverageStore"/> using a temp-file SQLite database.
/// </summary>
public sealed class SqliteCoverageStoreTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private string _tempDir = string.Empty;
    private string _dbDir = string.Empty;
    private SqliteCoverageStore _sut = null!;

    public async ValueTask InitializeAsync()
    {
        _tempDir = Directory.CreateTempSubdirectory("piston-coverage-store-test-").FullName;
        _dbDir = _tempDir; // InitializeAsync creates .piston/ inside this dir
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_dbDir);
    }

    public ValueTask DisposeAsync()
    {
        _sut.Dispose();
        Directory.Delete(_tempDir, recursive: true);
        return ValueTask.CompletedTask;
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static IReadOnlyDictionary<string, IReadOnlyList<TestLineCoverage>> MakeMap(
        string testFqn, string filePath, params int[] lines) =>
        new Dictionary<string, IReadOnlyList<TestLineCoverage>>
        {
            [testFqn] = lines.Select(l => new TestLineCoverage(filePath, l, 1)).ToList()
        };

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedPublicationRollsBackReportImpactAndTestCoverage(bool throwDuringCommit)
    {
        var file = Path.Combine(_tempDir, "Code.cs");
        const string project = "Tests.csproj";
        const string content = "class Code { }";
        File.WriteAllText(file, content);
        CoveragePublication Publication(long runId, string test, int line) => new(
            runId,
            [new CoverageReportFile(new FileCoverage(file, [new LineCoverage(line, 1)], "Lib"),
                ImpactContent.Hash(content), content)],
            true,
            [new ImpactRecording(project, ImpactGranularity.Run, "run", runId, [test],
                [new ImpactFile(file, [new LineSpan(line, line)], content)], false)],
            MakeMap(test, file, line));

        var first = _sut.CreateRunId();
        (await _sut.StorePublicationAsync(Publication(first, "Tests.Old", 1))).ShouldBeTrue();
        var second = _sut.CreateRunId();
        if (throwDuringCommit)
        {
            _ = await (() =>
                _sut.StorePublicationAsync(Publication(second, "Tests.New", 2),
                    _ => throw new InvalidOperationException("commit failed"))).ShouldThrowExactlyAsync<InvalidOperationException>();
        }
        else
        {
            (await _sut.StorePublicationAsync(Publication(second, "Tests.New", 2), _ => false)).ShouldBeFalse();
        }

        (_sut.GetReportFile(file)!.RunId).ShouldBe(first);
        ((_sut.GetReportLines(file)).ShouldHaveSingleItem().LineNumber).ShouldBe(1);
        (_sut.GetTestsCoveringFile(file)).ShouldBe(["Tests.Old"]);
        ((_sut.GetUnits(project, ImpactGranularity.Run)).ShouldHaveSingleItem().RunId).ShouldBe(first);

        (await _sut.StorePublicationAsync(Publication(second, "Tests.New", 2), commit =>
        {
            commit();
            return true;
        })).ShouldBeTrue();
        (_sut.GetReportFile(file)!.RunId).ShouldBe(second);
        (_sut.GetTestsCoveringFile(file)).ShouldBe(["Tests.New"]);
        ((_sut.GetUnits(project, ImpactGranularity.Run)).ShouldHaveSingleItem().RunId).ShouldBe(second);
    }

    [Fact]
    public async Task Clear_RemovesFreshAndStaleRowsAndSummary_PersistsAndAllowsNewCoverage()
    {
        const string freshFile = "/repo/src/Fresh.cs";
        const string staleFile = "/repo/src/Stale.cs";
        var run = _sut.CreateRunId();
        await _sut.StoreCoverageAsync(run, MakeMap("Tests.Fresh", freshFile, 1));
        await _sut.StoreCoverageAsync(run, MakeMap("Tests.Stale", staleFile, 2));
        await _sut.MarkFileStaleAsync(staleFile);

        SqliteCoverageStore.Clear(_dbDir);
        SqliteCoverageStore.Clear(_dbDir);

        (_sut.HasCoverageData(freshFile)).ShouldBeFalse();
        (_sut.GetTestsCoveringFile(freshFile)).ShouldBeEmpty();
        (_sut.GetTestsCoveringLines(staleFile, 1, 10)).ShouldBeEmpty();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_dbDir, ".piston", "piston.db"),
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync(_ct);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT COUNT(*) FROM coverage_set_lines) + (SELECT COUNT(*) FROM coverage_set_tests) + (SELECT COUNT(*) FROM coverage_sets) + (SELECT COUNT(*) FROM coverage_summary);";
            (await command.ExecuteScalarAsync(_ct)).ShouldBe(0L);
        }

        _sut.Dispose();
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_dbDir);
        (_sut.HasCoverageData(freshFile)).ShouldBeFalse();
        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.New", freshFile, 5));
        (_sut.GetTestsCoveringFile(freshFile)).ShouldBe(["Tests.New"]);
    }

    [Fact]
    public async Task Dispose_AfterClear_ReleasesDatabaseFileHandles()
    {
        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.Pass", "/repo/Code.cs", 1));
        SqliteCoverageStore.Clear(_dbDir);
        _sut.Dispose();

        var dbPath = Path.Combine(_dbDir, ".piston", "piston.db");
        using (var file = File.Open(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (file.Length > 0).ShouldBeTrue();
        }

        Directory.Delete(Path.Combine(_dbDir, ".piston"), recursive: true);
        (File.Exists(dbPath)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleStore_AllowsWorktreeRemovalAndDoesNotReadDeletedCoverage(bool afterWrite)
    {
        const string file = "/repo/Code.cs";
        if (afterWrite)
        {
            await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.Pass", file, 1));
            (_sut.GetTestsCoveringFile(file)).ShouldBe(["Tests.Pass"]);
        }

        var pistonDir = Path.Combine(_dbDir, ".piston");
        Directory.Delete(pistonDir, recursive: true);

        (Directory.Exists(pistonDir)).ShouldBeFalse();
        _ = (() => _sut.GetTestsCoveringFile(file)).ShouldThrowExactly<SqliteException>();
        (Directory.Exists(pistonDir)).ShouldBeFalse();
    }

    [Fact]
    public async Task MissingDatabase_IsNotRecreatedAndFailedOpenReleasesTheGate()
    {
        var dbPath = Path.Combine(_dbDir, ".piston", "piston.db");
        File.Delete(dbPath);

        _ = (() => _sut.GetReportFiles()).ShouldThrowExactly<SqliteException>();
        var retry = Task.Run(() => _sut.GetReportFiles(), _ct);
        _ = await (() => retry.WaitAsync(TimeSpan.FromSeconds(5), _ct)).ShouldThrowExactlyAsync<SqliteException>();
        (File.Exists(dbPath)).ShouldBeFalse();
    }

    [Fact]
    public async Task ConcurrentReadersAndWritersKeepTheirCoverageAcrossReopens()
    {
        var tasks = Enumerable.Range(0, 12).Select(index => Task.Run(async () =>
        {
            var file = $"/repo/Code{index}.cs";
            var test = $"Tests.Case{index}";
            await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap(test, file, index + 1));
            (_sut.GetTestsCoveringFile(file)).ShouldBe([test]);
        }, _ct));

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), _ct);
        for (var index = 0; index < 12; index++)
        {
            (_sut.GetTestsCoveringFile($"/repo/Code{index}.cs")).ShouldBe([$"Tests.Case{index}"]);
        }
    }

    [Fact]
    public async Task Clear_DoesNotAffectAnotherSolutionDirectory()
    {
        var otherDir = Path.Combine(_tempDir, "OtherSolution");
        using var other = new SqliteCoverageStore();
        await other.InitializeAsync(otherDir);
        const string file = "/repo/src/Shared.cs";
        await other.StoreCoverageAsync(other.CreateRunId(), MakeMap("Tests.Other", file, 1));
        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.Current", file, 1));

        SqliteCoverageStore.Clear(_dbDir);

        (_sut.HasCoverageData(file)).ShouldBeFalse();
        (other.GetTestsCoveringFile(file)).ShouldBe(["Tests.Other"]);
    }

    [Fact]
    public void InitializeAsync_CreatesDatabaseFile()
    {
        var dbPath = Path.Combine(_dbDir, ".piston", "piston.db");
        (File.Exists(dbPath)).ShouldBeTrue();
    }

    [Fact]
    public void CreateRunId_ReturnsIncreasingIds()
    {
        var id1 = _sut.CreateRunId();
        var id2 = _sut.CreateRunId();
        var id3 = _sut.CreateRunId();

        (id1 < id2).ShouldBeTrue();
        (id2 < id3).ShouldBeTrue();
    }

    [Fact]
    public async Task StoreCoverage_ThenGetTestsCoveringFile_ReturnsMatchingTests()
    {
        var runId = _sut.CreateRunId();
        var filePath = "/repo/src/Lib/Code.cs";
        var map = MakeMap("Lib.Tests.LibTests.Method1", filePath, 5, 6, 7);

        await _sut.StoreCoverageAsync(runId, map);

        var tests = _sut.GetTestsCoveringFile(filePath);

        _ = (tests).ShouldHaveSingleItem();
        (tests[0]).ShouldBe("Lib.Tests.LibTests.Method1");
    }

    [Fact]
    public async Task StoreCoverage_ThenGetTestsCoveringLines_ReturnsMatchingTests()
    {
        var runId = _sut.CreateRunId();
        var filePath = "/repo/src/Lib/Code.cs";
        var map = MakeMap("Lib.Tests.LibTests.Method1", filePath, 5, 6, 7);

        await _sut.StoreCoverageAsync(runId, map);

        var tests = _sut.GetTestsCoveringLines(filePath, 5, 6);

        _ = (tests).ShouldHaveSingleItem();
        (tests[0]).ShouldBe("Lib.Tests.LibTests.Method1");
    }

    [Fact]
    public async Task GetTestsCoveringLines_OutOfRange_ReturnsEmpty()
    {
        var runId = _sut.CreateRunId();
        var filePath = "/repo/src/Lib/Code.cs";
        var map = MakeMap("Lib.Tests.LibTests.Method1", filePath, 5, 6, 7);

        await _sut.StoreCoverageAsync(runId, map);

        var tests = _sut.GetTestsCoveringLines(filePath, 100, 200);

        (tests).ShouldBeEmpty();
    }

    [Fact]
    public async Task HasCoverageData_WhenDataExists_ReturnsTrue()
    {
        var runId = _sut.CreateRunId();
        var filePath = "/repo/src/Lib/Code.cs";
        var map = MakeMap("Lib.Tests.LibTests.Method1", filePath, 5);

        await _sut.StoreCoverageAsync(runId, map);

        (_sut.HasCoverageData(filePath)).ShouldBeTrue();
    }

    [Fact]
    public void HasCoverageData_WhenNoCoverageExists_ReturnsFalse() => (_sut.HasCoverageData("/repo/src/NoSuchFile.cs")).ShouldBeFalse();

    [Fact]
    public async Task MarkFileStale_ExcludesFromQueryResults()
    {
        var runId = _sut.CreateRunId();
        var filePath = "/repo/src/Lib/Code.cs";
        var map = MakeMap("Lib.Tests.LibTests.Method1", filePath, 5);

        await _sut.StoreCoverageAsync(runId, map);
        await _sut.MarkFileStaleAsync(filePath);

        var tests = _sut.GetTestsCoveringFile(filePath);
        var hasData = _sut.HasCoverageData(filePath);

        (tests).ShouldBeEmpty();
        (hasData).ShouldBeFalse();
    }

    [Fact]
    public async Task StoreCoverage_AfterStale_RestoresFreshData()
    {
        var filePath = "/repo/src/Lib/Code.cs";
        const string testFqn = "Lib.Tests.LibTests.Method1";

        // First run
        var run1 = _sut.CreateRunId();
        await _sut.StoreCoverageAsync(run1, MakeMap(testFqn, filePath, 5));

        // Mark stale (simulates file change)
        await _sut.MarkFileStaleAsync(filePath);
        (_sut.GetTestsCoveringFile(filePath)).ShouldBeEmpty();

        // Second run — should restore fresh data
        var run2 = _sut.CreateRunId();
        await _sut.StoreCoverageAsync(run2, MakeMap(testFqn, filePath, 5, 6));

        var tests = _sut.GetTestsCoveringFile(filePath);
        _ = (tests).ShouldHaveSingleItem();
        (tests[0]).ShouldBe(testFqn);
    }

    [Fact]
    public async Task StoreCoverage_MultipleTests_ReturnsAllDistinct()
    {
        var runId = _sut.CreateRunId();
        var filePath = "/repo/src/Lib/Code.cs";

        var map = new Dictionary<string, IReadOnlyList<TestLineCoverage>>
        {
            ["Lib.Tests.LibTests.Test1"] = [new TestLineCoverage(filePath, 5, 1)],
            ["Lib.Tests.LibTests.Test2"] = [new TestLineCoverage(filePath, 5, 1)],
            ["Lib.Tests.LibTests.Test3"] = [new TestLineCoverage(filePath, 6, 1)],
        };

        await _sut.StoreCoverageAsync(runId, map);

        var tests = _sut.GetTestsCoveringFile(filePath);

        (tests.Count).ShouldBe(3);
        (tests).ShouldContain("Lib.Tests.LibTests.Test1");
        (tests).ShouldContain("Lib.Tests.LibTests.Test2");
        (tests).ShouldContain("Lib.Tests.LibTests.Test3");
    }

    [Fact]
    public async Task StoreCoverage_DifferentFiles_QueriesIsolated()
    {
        var runId = _sut.CreateRunId();
        var file1 = "/repo/src/Lib/File1.cs";
        var file2 = "/repo/src/Lib/File2.cs";

        var map = new Dictionary<string, IReadOnlyList<TestLineCoverage>>
        {
            ["Lib.Tests.Test1"] = [new TestLineCoverage(file1, 1, 1)],
            ["Lib.Tests.Test2"] = [new TestLineCoverage(file2, 1, 1)],
        };

        await _sut.StoreCoverageAsync(runId, map);

        var file1Tests = _sut.GetTestsCoveringFile(file1);
        var file2Tests = _sut.GetTestsCoveringFile(file2);

        _ = (file1Tests).ShouldHaveSingleItem();
        (file1Tests[0]).ShouldBe("Lib.Tests.Test1");

        _ = (file2Tests).ShouldHaveSingleItem();
        (file2Tests[0]).ShouldBe("Lib.Tests.Test2");
    }

    [Fact]
    public void EmptyStore_GetTestsCoveringFile_ReturnsEmpty()
    {
        var tests = _sut.GetTestsCoveringFile("/some/file.cs");
        (tests).ShouldBeEmpty();
    }

    [Fact]
    public void EmptyStore_GetTestsCoveringLines_ReturnsEmpty()
    {
        var tests = _sut.GetTestsCoveringLines("/some/file.cs", 1, 10);
        (tests).ShouldBeEmpty();
    }

    [Fact]
    public async Task StoreCoverage_ReplacesOldDataForSameFiles()
    {
        var filePath = "/repo/src/Lib/Code.cs";
        const string testFqn = "Lib.Tests.Test1";

        // Run 1: lines 5 and 6
        var run1 = _sut.CreateRunId();
        await _sut.StoreCoverageAsync(run1, MakeMap(testFqn, filePath, 5, 6));

        // Run 2: only line 10 (lines 5 and 6 should be gone)
        var run2 = _sut.CreateRunId();
        await _sut.StoreCoverageAsync(run2, MakeMap(testFqn, filePath, 10));

        var linesRange = _sut.GetTestsCoveringLines(filePath, 5, 6);
        var line10Tests = _sut.GetTestsCoveringLines(filePath, 10, 10);

        (linesRange).ShouldBeEmpty();
        _ = (line10Tests).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RunIdPersists_ReloadedStoreSeesCorrectCounter()
    {
        // Store some data with run 1
        var run1 = _sut.CreateRunId();
        var filePath = "/repo/src/Lib/Code.cs";
        await _sut.StoreCoverageAsync(run1, MakeMap("Lib.Tests.Test1", filePath, 5));

        // Dispose and re-open the same database
        _sut.Dispose();

        var sut2 = new SqliteCoverageStore();
        try
        {
            await sut2.InitializeAsync(_dbDir);
            var run2 = sut2.CreateRunId();

            // run2 must be > run1
            (run2 > run1).ShouldBeTrue();
        }
        finally
        {
            sut2.Dispose();
        }

        // Re-init _sut for DisposeAsync
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_dbDir);
    }

    private static CoverageReportFile ReportFile(string path, string? hash, params LineCoverage[] lines) =>
        new(new FileCoverage(path, lines, "Lib"), hash);

    private CoverageReportFile ReportFileWithContent(string path, string content, params LineCoverage[] lines) =>
        new(new FileCoverage(path, lines, "Lib"), ImpactContent.Hash(content), content);

    [Fact]
    public async Task StoreReportAsync_FullRun_ReplacesWholeReportWithTotals()
    {
        var path = Path.Combine(_tempDir, "A.cs");
        const string content = "class C {}";
        File.WriteAllText(path, content);
        await _sut.StoreReportAsync(_sut.CreateRunId(), [ReportFile("/repo/Old.cs", "h0", new LineCoverage(1, 1))], isFullRun: true);
        var run = _sut.CreateRunId();

        await _sut.StoreReportAsync(run, [
            ReportFileWithContent(path, content, new LineCoverage(1, 3, 1, 2), new LineCoverage(2, 0), new LineCoverage(5, 1)),
        ], isFullRun: true);

        var file = (_sut.GetReportFiles()).ShouldHaveSingleItem();
        (file.FilePath).ShouldBe(path);
        (file.Module).ShouldBe("Lib");
        ((file.LinesTotal, file.LinesCovered, file.BranchesTotal, file.BranchesCovered)).ShouldBe((3, 2, 2, 1));
        (file.IsStale).ShouldBeFalse();
        (file.IsPartial).ShouldBeFalse();
        (file.ContentHash).ShouldBe(ImpactContent.Hash(content));
        (file.RunId).ShouldBe(run);
        (_sut.GetReportLines(path)[0]).ShouldBe(new LineCoverage(1, 3, 1, 2));
        (_sut.GetReportFile("/repo/Old.cs")).ShouldBeNull();
    }

    [Fact]
    public async Task GetReportLines_InsertingCommentsAboveMethodRemapsCoverageAndKeepsItCurrent()
    {
        const string original = "class C\n{\n    void A()\n    {\n        int x = 1;\n    }\n}";
        const string updated = "class C\n{\n    // comment\n\n    void A()\n    {\n        int x = 1;\n    }\n}";
        var path = Path.Combine(_tempDir, "Code.cs");
        File.WriteAllText(path, original);
        await _sut.StoreReportAsync(_sut.CreateRunId(), [ReportFileWithContent(path, original, new LineCoverage(5, 1))], isFullRun: true);

        File.WriteAllText(path, updated);

        (_sut.GetReportLines(path)).ShouldBe([new LineCoverage(7, 1)]);
        (_sut.GetReportStaleLines(path)).ShouldBeEmpty();
        ((_sut.GetReportFiles()).ShouldHaveSingleItem().IsStale).ShouldBeFalse();
    }

    [Fact]
    public async Task GetReportLines_MethodBodyEditDropsOldHitsAndMarksTheCurrentMethodStale()
    {
        const string original = "class C\n{\n    void A()\n    {\n        int x = 1;\n    }\n}";
        const string updated = "class C\n{\n    void A()\n    {\n        int x = 2;\n    }\n}";
        var path = Path.Combine(_tempDir, "Code.cs");
        File.WriteAllText(path, original);
        await _sut.StoreReportAsync(_sut.CreateRunId(), [ReportFileWithContent(path, original, new LineCoverage(5, 1))], isFullRun: true);

        File.WriteAllText(path, updated);

        (_sut.GetReportLines(path)).ShouldBeEmpty();
        (_sut.GetReportStaleLines(path)).ShouldBe([new LineSpan(3, 6)]);
        ((_sut.GetReportFiles()).ShouldHaveSingleItem().IsStale).ShouldBeTrue();
    }

    [Fact]
    public async Task StoreReportAsync_ChangedUsingAliasDoesNotMergeEarlierHits()
    {
        const string original = "using Value = A;\nclass C\n{\nint M() => Value.Number;\n}";
        const string updated = "using Value = B;\nclass C\n{\nint M() => Value.Number;\n}";
        var path = Path.Combine(_tempDir, "Alias.cs");
        File.WriteAllText(path, original);
        await _sut.StoreReportAsync(_sut.CreateRunId(),
            [ReportFileWithContent(path, original, new LineCoverage(4, 5, 1, 2))], isFullRun: true);
        File.WriteAllText(path, updated);

        (_sut.GetReportLines(path)).ShouldBeEmpty();
        (_sut.GetReportFile(path)!.IsStale).ShouldBeTrue();
        await _sut.StoreReportAsync(_sut.CreateRunId(),
            [ReportFileWithContent(path, updated, new LineCoverage(4, 0, 0, 2))], isFullRun: false);

        (_sut.GetReportLines(path)).ShouldBe([new LineCoverage(4, 0, 0, 2)]);
        (_sut.GetReportFile(path)!.IsPartial).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetReportLines_AmbiguousFormattingDoesNotFabricateCoverage(bool reverse)
    {
        const string singleLine = "class C\n{\nint M(bool value) { if (value) return 1; return 2; }\n}";
        const string multipleLines = "class C\n{\nint M(bool value)\n{\nif (value) return 1;\nreturn 2;\n}\n}";
        var original = reverse ? multipleLines : singleLine;
        var updated = reverse ? singleLine : multipleLines;
        var path = Path.Combine(_tempDir, "Formatting.cs");
        File.WriteAllText(path, original);
        await _sut.StoreReportAsync(_sut.CreateRunId(),
            [ReportFileWithContent(path, original, new LineCoverage(reverse ? 5 : 3, 1, 1, 2))], isFullRun: true);
        File.WriteAllText(path, updated);

        (_sut.GetReportLines(path)).ShouldBeEmpty();
        (_sut.GetReportFile(path)!.IsStale).ShouldBeTrue();
        (_sut.GetReportStaleLines(path)).ShouldBe([reverse ? new LineSpan(3, 3) : new LineSpan(3, 7)]);
    }

    [Fact]
    public async Task GetReportLines_TopLevelCommentInsertionKeepsUnmappableEvidenceStale()
    {
        const string original = "Console.WriteLine(1);";
        const string updated = "// comment\nConsole.WriteLine(1);";
        var path = Path.Combine(_tempDir, "Program.cs");
        File.WriteAllText(path, original);
        await _sut.StoreReportAsync(_sut.CreateRunId(),
            [ReportFileWithContent(path, original, new LineCoverage(1, 1))], isFullRun: true);
        File.WriteAllText(path, updated);

        (_sut.GetReportLines(path)).ShouldBeEmpty();
        (_sut.GetReportFile(path)!.IsStale).ShouldBeTrue();
        ((_sut.GetReportFiles()).ShouldHaveSingleItem().IsStale).ShouldBeTrue();
        (_sut.GetReportStaleLines(path)).ShouldBe([new LineSpan(1, 2)]);
    }

    [Fact]
    public async Task GetReportLines_CoverageSharedWithAnEditedMemberCannotBeReused()
    {
        const string original = "class C\n{\nint A() => 1; int B() => 2;\n}";
        const string updated = "class C\n{\nint A() => 1;\nint B() => 3;\n}";
        var path = Path.Combine(_tempDir, "Shared.cs");
        File.WriteAllText(path, original);
        await _sut.StoreReportAsync(_sut.CreateRunId(),
            [ReportFileWithContent(path, original, new LineCoverage(3, 1))], isFullRun: true);
        File.WriteAllText(path, updated);

        (_sut.GetReportLines(path)).ShouldBeEmpty();
        (_sut.GetReportStaleLines(path)).ShouldBe([new LineSpan(3, 4)]);
    }

    [Fact]
    public async Task StoreReportAsync_SelectiveRunOnUnchangedFile_MergesHigherCounts()
    {
        var path = Path.Combine(_tempDir, "A.cs");
        const string content = "class C {}";
        File.WriteAllText(path, content);
        await _sut.StoreReportAsync(_sut.CreateRunId(), [
            ReportFileWithContent(path, content, new LineCoverage(1, 5), new LineCoverage(2, 0, 0, 2)),
            ReportFile("/repo/B.cs", "h2", new LineCoverage(1, 1)),
        ], isFullRun: true);

        await _sut.StoreReportAsync(_sut.CreateRunId(), [
            ReportFileWithContent(path, content, new LineCoverage(1, 1), new LineCoverage(2, 2, 1, 2)),
        ], isFullRun: false);

        (_sut.GetReportLines(path)).ShouldBe([new LineCoverage(1, 5), new LineCoverage(2, 2, 1, 2)]);
        var a = _sut.GetReportFile(path)!;
        ((a.LinesCovered, a.BranchesTotal, a.BranchesCovered)).ShouldBe((2, 2, 1));
        (a.IsPartial).ShouldBeFalse();
        (_sut.GetReportFile("/repo/B.cs")).ShouldNotBeNull();
    }

    [Fact]
    public async Task StoreReportAsync_SelectiveRunOnChangedFile_ReplacesAndFlagsPartial()
    {
        var path = Path.Combine(_tempDir, "A.cs");
        const string original = "class C {}";
        const string edited = "class C { int x; }";
        File.WriteAllText(path, original);
        await _sut.StoreReportAsync(_sut.CreateRunId(), [
            ReportFileWithContent(path, original, new LineCoverage(1, 5), new LineCoverage(9, 1)),
        ], isFullRun: true);
        File.WriteAllText(path, edited);
        await _sut.MarkFileStaleAsync(path);
        (_sut.GetReportFile(path)!.IsStale).ShouldBeTrue();

        await _sut.StoreReportAsync(_sut.CreateRunId(), [
            ReportFileWithContent(path, edited, new LineCoverage(1, 1)),
        ], isFullRun: false);

        (_sut.GetReportLines(path)).ShouldBe([new LineCoverage(1, 1)]);
        var a = _sut.GetReportFile(path)!;
        (a.IsStale).ShouldBeFalse();
        (a.IsPartial).ShouldBeTrue();
        (a.ContentHash).ShouldBe(ImpactContent.Hash(edited));
    }

    [Fact]
    public async Task Clear_RemovesReport()
    {
        await _sut.StoreReportAsync(_sut.CreateRunId(), [ReportFile("/repo/A.cs", "h1", new LineCoverage(1, 1))], isFullRun: true);

        SqliteCoverageStore.Clear(_dbDir);

        (_sut.GetReportFiles()).ShouldBeEmpty();
        (_sut.GetReportLines("/repo/A.cs")).ShouldBeEmpty();
    }

    [Fact]
    public async Task InitializeAsync_DatabaseFromOlderVersion_DropsPerTestMapAndKeepsRunCounter()
    {
        _sut.Dispose();
        var dbPath = Path.Combine(_dbDir, ".piston", "piston.db");
        File.Delete(dbPath);
        using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await connection.OpenAsync(_ct);
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE coverage_map (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, run_id INTEGER NOT NULL, test_fqn TEXT NOT NULL,
                    file_path TEXT NOT NULL, line_number INTEGER NOT NULL,
                    hit_count INTEGER NOT NULL DEFAULT 0, is_stale INTEGER NOT NULL DEFAULT 0);
                INSERT INTO coverage_map (run_id, test_fqn, file_path, line_number) VALUES (7, 'T', '/repo/A.cs', 1);
                """;
            _ = await command.ExecuteNonQueryAsync(_ct);
        }

        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_dbDir);

        (_sut.CreateRunId()).ShouldBe(8);
        (_sut.GetReportFiles()).ShouldBeEmpty();
        using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await connection.OpenAsync(_ct);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE name = 'coverage_map';";
            (await command.ExecuteScalarAsync(_ct)).ShouldBe(0L);
        }
    }

    [Fact]
    public async Task Clear_DatabaseFromOlderVersion_InitializesCurrentSchema()
    {
        _sut.Dispose();
        var dbPath = Path.Combine(_dbDir, ".piston", "piston.db");
        File.Delete(dbPath);
        using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await connection.OpenAsync(_ct);
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE coverage_map (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, run_id INTEGER NOT NULL, test_fqn TEXT NOT NULL,
                    file_path TEXT NOT NULL, line_number INTEGER NOT NULL,
                    hit_count INTEGER NOT NULL DEFAULT 0, is_stale INTEGER NOT NULL DEFAULT 0);
                INSERT INTO coverage_map (run_id, test_fqn, file_path, line_number) VALUES (7, 'T', '/repo/A.cs', 1);
                """;
            _ = await command.ExecuteNonQueryAsync(_ct);
        }

        SqliteCoverageStore.Clear(_dbDir);
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_dbDir);

        (_sut.CreateRunId()).ShouldBe(1);
        (_sut.GetReportFiles()).ShouldBeEmpty();
    }

    [Fact]
    public async Task StoreCoverageAsync_TestsSharingLines_StoreTheLinesOnce()
    {
        var file = Path.Combine(_dbDir, "A.cs");
        IReadOnlyList<TestLineCoverage> lines = [.. Enumerable.Range(1, 50).Select(n => new TestLineCoverage(file, n, 1))];
        var map = Enumerable.Range(0, 100).ToDictionary(i => $"Tests.T{i}", _ => lines);

        await _sut.StoreCoverageAsync(_sut.CreateRunId(), map);

        (_sut.GetTestsCoveringLines(file, 10, 10).Count).ShouldBe(100);
        using var connection = new SqliteConnection($"Data Source={Path.Combine(_dbDir, ".piston", "piston.db")};Pooling=False");
        await connection.OpenAsync(_ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM coverage_set_lines;";
        (await command.ExecuteScalarAsync(_ct)).ShouldBe(50L);
    }

    [Fact]
    public async Task StoreCoverageAsync_RemeasuredFile_ReplacesEarlierTestsAndPrunesEmptySets()
    {
        var a = Path.Combine(_dbDir, "A.cs");
        var b = Path.Combine(_dbDir, "B.cs");
        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.Old", a, 1));
        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.Other", b, 1));

        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.New", a, 2));

        (_sut.GetTestsCoveringFile(a)).ShouldBe(["Tests.New"]);
        (_sut.GetTestsCoveringFile(b)).ShouldBe(["Tests.Other"]);
        using var connection = new SqliteConnection($"Data Source={Path.Combine(_dbDir, ".piston", "piston.db")};Pooling=False");
        await connection.OpenAsync(_ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM coverage_sets;";
        (await command.ExecuteScalarAsync(_ct)).ShouldBe(2L);
    }

    [Fact]
    public async Task StoreCoverageAsync_RemeasuredCaseDistinctFiles_ReplacesBothOnCaseSensitivePlatforms()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var upper = Path.Combine(_dbDir, "Code.cs");
        var lower = Path.Combine(_dbDir, "code.cs");
        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.OldUpper", upper, 1));
        await _sut.StoreCoverageAsync(_sut.CreateRunId(), MakeMap("Tests.OldLower", lower, 1));

        await _sut.StoreCoverageAsync(_sut.CreateRunId(), new Dictionary<string, IReadOnlyList<TestLineCoverage>>
        {
            ["Tests.NewUpper"] = [new TestLineCoverage(upper, 2, 1)],
            ["Tests.NewLower"] = [new TestLineCoverage(lower, 2, 1)],
        });

        (_sut.GetTestsCoveringFile(upper)).ShouldBe(["Tests.NewUpper"]);
        (_sut.GetTestsCoveringFile(lower)).ShouldBe(["Tests.NewLower"]);
    }
}
