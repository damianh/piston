// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Microsoft.Data.Sqlite;
using Piston.Engine.Coverage;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

public sealed class ImpactMapStoreTests : IAsyncLifetime
{
    private const string Project = "/repo/tests/Lib.Tests/Lib.Tests.csproj";
    private const string File = "/repo/src/Lib/Code.cs";

    private static readonly string Original = Source(30);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private string _tempDir = string.Empty;
    private SqliteCoverageStore _sut = null!;

    public async ValueTask InitializeAsync()
    {
        _tempDir = Directory.CreateTempSubdirectory("piston-impact-store-test-").FullName;
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_tempDir);
    }

    public ValueTask DisposeAsync()
    {
        _sut.Dispose();
        Directory.Delete(_tempDir, recursive: true);
        return ValueTask.CompletedTask;
    }

    private static string Source(int lines) => string.Join("\n", Enumerable.Range(1, lines).Select(i => $"int line{i} = {i};"));

    private static string Edit(string content, int line, string replacement)
    {
        var lines = SnapshotDiff.SplitLines(content);
        var identifier = string.Concat(replacement.Where(char.IsLetterOrDigit));
        lines[line - 1] = $"int changed_{identifier} = {line};";
        return string.Join("\n", lines);
    }

    private Task Record(
        ImpactGranularity granularity,
        string unitKey,
        string[] tests,
        LineSpan[] spans,
        string? content = null,
        bool merge = false,
        bool methodsComplete = false,
        BranchLine[]? branches = null,
        string[]? testResultKeys = null) =>
        _sut.RecordImpactAsync(new ImpactRecording(
            Project, granularity, unitKey, _sut.CreateRunId(), tests,
            [new ImpactFile(File, spans, content ?? Original, branches)], merge, methodsComplete)
        {
            TestResultKeys = testResultKeys ?? tests,
        });

    [Fact]
    public async Task SelectTests_ChangeInsideAnExecutedSpan_SelectsTheUnitsTestsWithTheSpan()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A", "T.B"], [new(3, 5), new(10, 12)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 4, "changed"))]);

        Assert.Equal(["T.A", "T.B"], selection.Tests.Keys.Order());
        var reason = Assert.Single(selection.Tests["T.A"]);
        Assert.Equal(new LineSpan(4, 4), reason.ChangedLines);
        Assert.Equal(new LineSpan(3, 5), reason.ExecutedSpan);
        Assert.Equal(ImpactGranularity.Run, reason.Granularity);
        Assert.Equal(Project, reason.ProjectPath);
        Assert.Empty(selection.UnmappedFiles);
    }

    [Fact]
    public async Task SelectTests_ChangeOutsideEveryExecutedSpan_FallsBackToEveryTestThatRanTheFile()
    {
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One"], [new(10, 12)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 20, "new member"))]);

        Assert.Equal(["T.A.One", "T.B.One"], selection.Tests.Keys.Order());
        Assert.All(selection.Tests.Values, r => Assert.Null(Assert.Single(r).ExecutedSpan));
    }

    [Fact]
    public async Task SelectTests_UnchangedContent_SelectsNothing()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Original)]);

        Assert.Empty(selection.Tests);
        Assert.Empty(selection.UnmappedFiles);
    }

    [Fact]
    public async Task SelectTests_CommentsAndWhitespaceOnly_MarksFileUnchangedWithoutSelectingTests()
    {
        const string original = "class C\n{\n    void M() { int x = 1; }\n}";
        const string edited = "class C\n{\n    // comment\n\n    void M(){int x=1;}\n}";
        var path = Path.Combine(_tempDir, "Code.cs");
        System.IO.File.WriteAllText(path, edited);
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project,
            ImpactGranularity.Test,
            "T.A.One",
            _sut.CreateRunId(),
            ["T.A.One"],
            [new ImpactFile(path, [new(3, 3)], original, [new BranchLine(3, 1, 2)])],
            Merge: false));

        var selection = _sut.SelectTests([new ChangedFile(path, edited)]);

        Assert.Empty(selection.Tests);
        Assert.Empty(selection.UnmappedFiles);
        Assert.Equal([path], selection.UnchangedFiles);
        var executor = Assert.Single(_sut.GetTestsExecuting(path));
        Assert.True(executor.IsUnitCurrent);
        Assert.True(executor.IsContentCurrent);
        Assert.Equal([new LineSpan(5, 5)], executor.Spans);
        Assert.Equal([new BranchLine(5, 1, 2)], executor.Branches);
    }

    [Fact]
    public async Task SelectTests_FileWithNoRecording_IsUnmapped()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);

        var selection = _sut.SelectTests([new ChangedFile("/repo/src/Lib/Other.cs", "x")]);

        Assert.Empty(selection.Tests);
        Assert.Equal(["/repo/src/Lib/Other.cs"], selection.UnmappedFiles);
    }

    [Fact]
    public async Task SelectTests_DeletedFile_SelectsEveryTestThatRanIt()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(3, 5)]);

        var selection = _sut.SelectTests([new ChangedFile(File, null)]);

        var reason = Assert.Single(selection.Tests["T.A"]);
        Assert.Null(reason.ExecutedSpan);
    }

    [Fact]
    public async Task SelectTests_CurrentClassUnits_OverrideTheRunUnit()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One"], [new(10, 12)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 11, "changed"))]);

        var (fqn, reasons) = Assert.Single(selection.Tests);
        Assert.Equal("T.B.One", fqn);
        Assert.Equal(ImpactGranularity.Class, Assert.Single(reasons).Granularity);
    }

    [Fact]
    public async Task MarkChangedAsync_MakesClassUnitsDirtySoTheRunUnitDecides()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        var edited = new ChangedFile(File, Edit(Original, 11, "changed"));

        await _sut.MarkChangedAsync([edited]);

        Assert.False(Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Class)).IsCurrent);
        Assert.True(Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Run)).IsCurrent);
        Assert.Equal(["T.A.One", "T.B.One"], _sut.SelectTests([edited]).Tests.Keys.Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FrameworkChangesInvalidateFineEvidenceBeforeItCanSuppressRunCoverage(bool added)
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)],
            testResultKeys: added ? ["T.A.One [net8.0]"] : ["T.A.One [net8.0]", "T.A.One [net9.0]"]);
        await Record(ImpactGranularity.Test, "T.B.One", ["T.B.One"], [new(10, 12)],
            testResultKeys: ["T.B.One [net8.0]", "T.B.One [net9.0]"]);
        var changed = new ChangedFile(File, Edit(Original, 11, "changed"));
        Assert.Equal(["T.B.One"], _sut.SelectTests([changed]).Tests.Keys);

        var results = added
            ? new[] { Result("T.A.One", "net8.0"), Result("T.A.One", "net9.0"), Result("T.B.One", "net8.0"), Result("T.B.One", "net9.0") }
            : new[] { Result("T.A.One", "net8.0"), Result("T.B.One", "net8.0"), Result("T.B.One", "net9.0") };
        await ImpactBackfill.InvalidateOutdatedAsync(_sut, Project, results, complete: true, _ct);

        Assert.Equal("T.B.One", Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Test)).UnitKey);
        var selection = _sut.SelectTests([changed]);
        Assert.Equal(["T.A.One", "T.B.One"], selection.Tests.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(ImpactGranularity.Run, Assert.Single(selection.Tests["T.A.One"]).Granularity);
        Assert.Equal(ImpactGranularity.Test, Assert.Single(selection.Tests["T.B.One"]).Granularity);
    }

    [Theory]
    [InlineData(true, true, TestStatus.Skipped)]
    [InlineData(false, true, TestStatus.Skipped)]
    [InlineData(true, false, TestStatus.Skipped)]
    [InlineData(false, false, TestStatus.Skipped)]
    [InlineData(true, false, TestStatus.NotRun)]
    [InlineData(false, false, TestStatus.Running)]
    public async Task UnexecutedResultsInvalidateFineEvidenceAndRestoreRunSelection(
        bool classGranularity, bool complete, TestStatus status)
    {
        var granularity = classGranularity ? ImpactGranularity.Class : ImpactGranularity.Test;
        var aKey = granularity == ImpactGranularity.Class ? "T.A" : "T.A.One";
        var bKey = granularity == ImpactGranularity.Class ? "T.B" : "T.B.One";
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(granularity, aKey, ["T.A.One"], [new(3, 5)],
            testResultKeys: ["T.A.One [net8.0]", "T.A.One [net9.0]"]);
        await Record(granularity, bKey, ["T.B.One"], [new(10, 12)],
            testResultKeys: ["T.B.One [net8.0]", "T.B.One [net9.0]"]);
        var changed = new ChangedFile(File, Edit(Original, 11, "changed"));
        Assert.Equal(["T.B.One"], _sut.SelectTests([changed]).Tests.Keys);

        var unexecuted = Result("T.A.One", "net9.0") with { Status = status };
        var results = complete
            ? new[]
            {
                Result("T.A.One", "net8.0"), unexecuted,
                Result("T.B.One", "net8.0") with { Status = TestStatus.Failed }, Result("T.B.One", "net9.0"),
            }
            : [unexecuted];
        await ImpactBackfill.InvalidateOutdatedAsync(_sut, Project, results, complete, _ct);

        Assert.Equal(bKey, Assert.Single(_sut.GetUnits(Project, granularity)).UnitKey);
        var selection = _sut.SelectTests([changed]);
        Assert.Equal(["T.A.One", "T.B.One"], selection.Tests.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(ImpactGranularity.Run, Assert.Single(selection.Tests["T.A.One"]).Granularity);
        Assert.Equal(granularity, Assert.Single(selection.Tests["T.B.One"]).Granularity);
    }

    [Fact]
    public async Task FrameworkResultKeysAreNormalizedAndPersistedAcrossReopen()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)],
            testResultKeys: ["T.A.One [net9.0]", "T.A.One [net8.0]", "T.A.One [net8.0]"]);
        _sut.Dispose();
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_tempDir);

        var unit = Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Test));
        Assert.True(unit.IsCurrent);
        Assert.Equal(["T.A.One [net8.0]", "T.A.One [net9.0]"], unit.TestResultKeys);
    }

    [Fact]
    public async Task FilteredResultsPreserveKnownInstancesButInvalidateAnUnseenFramework()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)],
            testResultKeys: ["T.A.One [net8.0]", "T.A.One [net9.0]"]);

        await ImpactBackfill.InvalidateOutdatedAsync(
            _sut, Project, [Result("T.A.One", "net8.0")], complete: false, _ct);
        _ = Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Test));

        await ImpactBackfill.InvalidateOutdatedAsync(
            _sut, Project, [Result("T.A.One", "net10.0")], complete: false, _ct);
        Assert.Empty(_sut.GetUnits(Project, ImpactGranularity.Test));
    }

    private static TestResult Result(string name, string framework) =>
        new(name, name, TestStatus.Passed, TimeSpan.Zero, null, null, null, null) { TargetFramework = framework };

    [Fact]
    public async Task MarkChangedAsync_InsertingMemberAboveExecutedMethod_DirtiesBindingEvidence()
    {
        const string original = "class C\n{\n    void A() { int x = 1; }\n}";
        const string inserted = "class C\n{\n    void Added() { }\n    void A() { int x = 1; }\n}";
        var member = Assert.Single(SourceMembers.Parse(original).Members);
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Class, "C", _sut.CreateRunId(), ["T.C.A"],
            [new ImpactFile(File, [member.Lines], original)], Merge: false));

        await _sut.MarkChangedAsync([new ChangedFile(File, inserted)]);

        Assert.False(Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Class)).IsCurrent);
    }

    [Fact]
    public async Task MarkChangedAsync_AddedOverloadCannotSuppressNewerRunEvidence()
    {
        const string original = "class C\n{\nint M(object value) => 1;\n}";
        const string added = "class C\n{\nint M(object value) => 1;\nint M(string value) => 2;\n}";
        const string edited = "class C\n{\nint M(object value) => 1;\nint M(string value) => 3;\n}";
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [new(3, 3)], original);

        await _sut.MarkChangedAsync([new ChangedFile(File, added)]);
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(4, 4)], added);

        Assert.False(Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Test)).IsCurrent);
        var reason = Assert.Single(_sut.SelectTests([new ChangedFile(File, edited)]).Tests["T.A"]);
        Assert.Equal(ImpactGranularity.Run, reason.Granularity);
    }

    [Fact]
    public async Task SelectTests_WildcardRunEvidenceIsSelectedAlongsideMemberHits()
    {
        const string original = "class C\n{\nvoid A() { int x = 1; }\nvoid B() { int y = 2; }\n}";
        const string partial = "class C\n{\nvoid A() { int x = 3; }\nvoid B() { int y = 2; }\n}";
        const string edited = "class C\n{\nvoid A() { int x = 3; }\nvoid B() { int y = 4; }\n}";
        await Record(ImpactGranularity.Run, "run", ["T.A", "T.B"], [new(3, 3)], original);
        await Record(ImpactGranularity.Run, "run", ["T.B"], [new(4, 4)], partial, merge: true);
        await Record(ImpactGranularity.Test, "T.B", ["T.B"], [new(4, 4)], partial);

        var selection = _sut.SelectTests([new ChangedFile(File, edited)]);

        Assert.Equal(["T.A", "T.B"], selection.Tests.Keys.Order());
        Assert.Equal(ImpactGranularity.Run, Assert.Single(selection.Tests["T.A"]).Granularity);
        Assert.Equal(ImpactGranularity.Test, Assert.Single(selection.Tests["T.B"]).Granularity);
    }

    [Fact]
    public async Task GetTestsExecuting_MovedExecutedMethodsDoNotCoverTheMethodBetweenThem()
    {
        const string original = "class C\n{\nvoid A() { }\nvoid B() { }\nvoid Cc() { }\n}";
        const string reordered = "class C\n{\nvoid A() { }\nvoid Cc() { }\nvoid B() { }\n}";
        var path = Path.Combine(_tempDir, "Methods.cs");
        System.IO.File.WriteAllText(path, reordered);
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Test, "T.A", _sut.CreateRunId(), ["T.A"],
            [new ImpactFile(path, [new(3, 4)], original)], Merge: false));

        var executor = Assert.Single(_sut.GetTestsExecuting(path));

        Assert.True(executor.IsContentCurrent);
        Assert.Equal([new LineSpan(3, 3), new LineSpan(5, 5)], executor.Spans);
    }

    [Fact]
    public async Task SelectTests_ReorderingInitializedEventsSelectsTheirTests()
    {
        const string original = "class C\n{\nevent Action A = Create(\"A\");\nevent Action B = Create(\"B\");\n}";
        const string reordered = "class C\n{\nevent Action B = Create(\"B\");\nevent Action A = Create(\"A\");\n}";
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [new(3, 3)], original);

        var selection = _sut.SelectTests([new ChangedFile(File, reordered)]);

        Assert.Equal(["T.A"], selection.Tests.Keys);
        Assert.Empty(selection.UnchangedFiles);
    }

    [Fact]
    public async Task SelectTests_MethodBodyEdit_SelectsItsRecordedTestAndReportsMember()
    {
        const string original = "class C\n{\n    void A() { int x = 1; }\n    void B() { int y = 2; }\n}";
        const string edited = "class C\n{\n    void A() { int x = 3; }\n    void B() { int y = 2; }\n}";
        var members = SourceMembers.Parse(original).Members.ToDictionary(member => member.Key, StringComparer.Ordinal);
        var methodA = members.Values.Single(member => member.Key.StartsWith("C.A`", StringComparison.Ordinal));
        var methodB = members.Values.Single(member => member.Key.StartsWith("C.B`", StringComparison.Ordinal));
        var path = Path.Combine(_tempDir, "Methods.cs");
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Test, "C.A", _sut.CreateRunId(), ["T.C.A"],
            [new ImpactFile(path, [methodA.Lines], original)], Merge: false));
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Test, "C.B", _sut.CreateRunId(), ["T.C.B"],
            [new ImpactFile(path, [methodB.Lines], original)], Merge: false));

        var selection = _sut.SelectTests([new ChangedFile(path, edited)]);

        Assert.Equal(["T.C.A"], selection.Tests.Keys);
        Assert.Equal(methodA.Key, Assert.Single(selection.Tests["T.C.A"]).Member);
    }

    [Fact]
    public async Task RecordImpactAsync_Replace_MakesTheUnitCurrentAndDropsOldTests()
    {
        await Record(ImpactGranularity.Class, "T.A", ["T.A.Old"], [new(3, 5)]);
        var edited = Edit(Original, 4, "changed");
        await _sut.MarkChangedAsync([new ChangedFile(File, edited)]);

        await Record(ImpactGranularity.Class, "T.A", ["T.A.New"], [new(3, 5)], edited);

        var unit = Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Class));
        Assert.True(unit.IsCurrent);
        var selection = _sut.SelectTests([new ChangedFile(File, Edit(edited, 4, "again"))]);
        Assert.Equal(["T.A.New"], selection.Tests.Keys);
    }

    [Fact]
    public async Task RecordImpactAsync_MergeAfterAnEdit_RemapsTheEarlierSpans()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(3, 5)]);
        var shifted = "new 1\nnew 2\n" + Original;

        await Record(ImpactGranularity.Run, "run", ["T.B"], [new(25, 26)], shifted, merge: true);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(shifted, 6, "changed"))]);
        Assert.Equal(["T.A", "T.B"], selection.Tests.Keys.Order());
        Assert.Equal(new LineSpan(5, 7), Assert.Single(selection.Tests["T.A"]).ExecutedSpan);
    }

    [Fact]
    public async Task RecordImpactAsync_MergeOnUnchangedTopLevelFilePreservesEarlierSpans()
    {
        var path = Path.Combine(_tempDir, "Program.cs");
        System.IO.File.WriteAllText(path, Original);
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Run, "run", _sut.CreateRunId(), ["T.A"],
            [new ImpactFile(path, [new(3, 5)], Original)], Merge: false));
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Run, "run", _sut.CreateRunId(), ["T.B"],
            [new ImpactFile(path, [new(10, 12)], Original)], Merge: true));

        var executors = _sut.GetTestsExecuting(path);

        Assert.Equal(["T.A", "T.B"], executors.Select(executor => executor.TestFqn));
        Assert.All(executors, executor =>
        {
            Assert.True(executor.IsContentCurrent);
            Assert.Equal([new LineSpan(3, 5), new LineSpan(10, 12)], executor.Spans);
        });
    }

    [Fact]
    public async Task RecordImpactAsync_MergeWithCompleteMethods_RemovesRenamedCasesOfThoseMethods()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:00)", "T.A.Other", "T.B.Theory(at: 10:00)"], [new(3, 5)]);

        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:05)"], [new(3, 5)], merge: true, methodsComplete: true);

        Assert.Equal(
            ["T.A.Other", "T.A.Theory(at: 10:05)", "T.B.Theory(at: 10:00)"],
            Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Run)).Tests.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RecordImpactAsync_MergeWithIncompleteMethods_KeepsEarlierCases()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:00)"], [new(3, 5)]);

        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:05)"], [new(3, 5)], merge: true);

        Assert.Equal(
            ["T.A.Theory(at: 10:00)", "T.A.Theory(at: 10:05)"],
            Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Run)).Tests.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task GetUnits_ListsEachUnitsTests()
    {
        await Record(ImpactGranularity.Class, "T.B", ["T.B.Two", "T.B.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);

        var units = _sut.GetUnits(Project, ImpactGranularity.Class).OrderBy(u => u.UnitKey, StringComparer.Ordinal).ToList();

        Assert.Equal(["T.A", "T.B"], units.Select(u => u.UnitKey));
        Assert.Equal(["T.A.One"], units[0].Tests);
        Assert.Equal(["T.B.One", "T.B.Two"], units[1].Tests);
    }

    [Fact]
    public async Task GetUnits_IdentifiesUnitsWithoutBranchEvidence()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Test, "T.B.One", ["T.B.One"], [new(3, 5)], branches: [new(4, 1, 2)]);

        var units = _sut.GetUnits(Project, ImpactGranularity.Test).ToDictionary(u => u.UnitKey);

        Assert.False(units["T.A.One"].HasBranches);
        Assert.True(units["T.B.One"].HasBranches);
    }

    [Fact]
    public async Task BranchOnlyFile_DoesNotSelectTestsOrDirtyTheUnit_AndRemainsUnmapped()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [], branches: [new(4, 0, 2)]);
        var changes = new[] { new ChangedFile(File, Edit(Original, 4, "changed")) };

        var selection = _sut.SelectTests(changes);
        await _sut.MarkChangedAsync(changes);

        Assert.Empty(selection.Tests);
        Assert.Equal([File], selection.UnmappedFiles);
        Assert.Empty(_sut.GetTestsExecuting(File));
        var unit = Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Test));
        Assert.True(unit.IsCurrent);
        Assert.True(unit.HasBranches);
        Assert.True(_sut.GetStats().BranchBytes > 0);
    }

    [Fact]
    public async Task ZeroHitMerge_PreservesHistoricalExecutorAfterMemberEdit()
    {
        const string original = "class C\n{\n int A() => 1;\n int B() => 2;\n}";
        var edited = original.Replace("=> 1", "=> 3", StringComparison.Ordinal);
        var later = edited.Replace("=> 3", "=> 4", StringComparison.Ordinal);
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [new(3, 3)], original);
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [], edited, merge: true, branches: [new(3, 0, 2)]);
        await Record(ImpactGranularity.Test, "T.B", ["T.B"], [new(4, 4)], edited);

        Assert.Contains(_sut.GetTestsExecuting(File), executor => executor.TestFqn == "T.A");
        var changes = new[] { new ChangedFile(File, later) };
        var selection = _sut.SelectTests(changes);
        Assert.Contains("T.A", selection.Tests.Keys);
        Assert.Empty(selection.UnmappedFiles);
        await _sut.MarkChangedAsync(changes);
        Assert.False(_sut.GetUnits(Project, ImpactGranularity.Test).Single(unit => unit.UnitKey == "T.A").IsCurrent);
    }

    [Fact]
    public async Task BranchOnlyMerge_DoesNotCreateHistoricalExecutionEvidence()
    {
        const string original = "class C { int A() => 1; }";
        const string edited = "class D { int A() => 2; }";
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [], original, branches: [new(1, 0, 2)]);
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [], edited, merge: true, branches: [new(1, 0, 2)]);

        var changes = new[] { new ChangedFile(File, edited.Replace("=> 2", "=> 3", StringComparison.Ordinal)) };
        Assert.Empty(_sut.GetTestsExecuting(File));
        Assert.Equal([File], _sut.SelectTests(changes).UnmappedFiles);
        await _sut.MarkChangedAsync(changes);
        Assert.True(Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Test)).IsCurrent);
    }

    [Fact]
    public async Task BranchOnlyFile_DoesNotWidenSelectionFromAnExecutedRecording()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)], branches: [new(4, 1, 2)]);
        await Record(ImpactGranularity.Test, "T.B.One", ["T.B.One"], [], branches: [new(4, 0, 2)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 20, "outside executed spans"))]);

        Assert.Equal(["T.A.One"], selection.Tests.Keys);
    }

    [Theory]
    [InlineData("class C\n{\n void M()\n {\n  if (true) A();\n }\n void A() { }\n}",
        "class C\n{\n void M()\n {\n  // comment\n    if (true) A();\n }\n void A() { }\n}", 5, 6)]
    [InlineData("int x = true ? 1 : 2;\n", "// comment\n    int x = true ? 1 : 2;\n", 1, 2)]
    public async Task RecordImpactAsync_MergeAfterFormatting_PreservesEarlierBranchCounts(
        string original, string formatted, int oldLine, int newLine)
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(oldLine, oldLine)], original, branches: [new(oldLine, 1, 2)]);

        await Record(ImpactGranularity.Run, "run", ["T.B"], [], formatted, merge: true, branches: [new(newLine, 0, 2)]);

        var changed = formatted.Replace("true", "false", StringComparison.Ordinal);
        var reason = Assert.Single(_sut.SelectTests([new ChangedFile(File, changed)]).Tests["T.A"]);
        Assert.Equal([new BranchLine(newLine, 1, 2)], reason.Branches);
    }

    [Theory]
    [InlineData("class C\n{\n void M() { if (true) A(); }\n void A() { }\n}",
        "class C\n{\n void M()\n {\n  if (true) A();\n }\n void A() { }\n}", 3)]
    [InlineData("class C\n{\n void M() {\n  if (true) A();\n  if (false) A();\n }\n void A() { }\n}",
        "class C\n{\n void M() {\n  if (true) A(); if (false) A();\n }\n void A() { }\n}", 4)]
    public async Task BranchRemapping_DropsAmbiguousSplitOrJoinedLines(string original, string formatted, int branchLine)
    {
        var path = Path.Combine(_tempDir, "Formatted.cs");
        System.IO.File.WriteAllText(path, formatted);
        var branches = new[] { new BranchLine(branchLine, 1, 2) };
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Test, "T.A", _sut.CreateRunId(), ["T.A"],
            [new ImpactFile(path, [new(branchLine, branchLine)], original, branches)], Merge: false));

        var executor = Assert.Single(_sut.GetTestsExecuting(path));

        Assert.True(executor.IsContentCurrent);
        Assert.Empty(executor.Branches!);
        Assert.Empty(BranchLine.RemapEquivalent(branches, original, formatted));
    }

    [Fact]
    public async Task SelectTests_AttachesBranchCountsOnChangedLines()
    {
        await Record(
            ImpactGranularity.Test,
            "T.A.One",
            ["T.A.One"],
            [new(3, 5)],
            branches: [new(4, 1, 2), new(5, 0, 2)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 4, "changed"))]);

        Assert.Equal([new BranchLine(4, 1, 2)], Assert.Single(selection.Tests["T.A.One"]).Branches);
    }

    [Fact]
    public async Task RecordImpactAsync_MergeAfterAnEdit_RemapsEarlierBranchLines()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(3, 8)], branches: [new(4, 1, 2)]);
        var shifted = "new 1\nnew 2\n" + Original;

        await Record(ImpactGranularity.Run, "run", ["T.B"], [new(25, 26)], shifted, merge: true);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(shifted, 6, "changed"))]);
        Assert.Equal([new BranchLine(6, 1, 2)], Assert.Single(selection.Tests["T.A"]).Branches);
    }

    [Fact]
    public async Task InitializeAsync_AddsBranchesColumnToAnExistingImpactMap()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)], branches: [new(4, 1, 2)]);
        _sut.Dispose();
        var database = Path.Combine(_tempDir, ".piston", "piston.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync(_ct);
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE impact_unit_files DROP COLUMN branches;";
            _ = await command.ExecuteNonQueryAsync(_ct);
        }

        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_tempDir);

        var stats = _sut.GetStats();
        Assert.Equal(0, stats.BranchBytes);
        Assert.False(Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Test)).HasBranches);
        Assert.Equal(
            ["T.A.One"],
            _sut.SelectTests([new ChangedFile(File, Edit(Original, 4, "changed"))]).Tests.Keys);
    }

    [Fact]
    public async Task InitializeAsync_InvalidatesLegacyFineUnitsWithoutDiscardingRunEvidence()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Test, "T.B.One", ["T.B.One"], [new(10, 12)]);
        _sut.Dispose();
        var database = Path.Combine(_tempDir, ".piston", "piston.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync(_ct);
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE impact_units DROP COLUMN test_result_keys;";
            _ = await command.ExecuteNonQueryAsync(_ct);
        }

        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_tempDir);

        Assert.All(_sut.GetUnits(Project, ImpactGranularity.Test), unit => Assert.False(unit.IsCurrent));
        Assert.True(Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Run)).IsCurrent);
        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 11, "changed"))]);
        Assert.Equal(["T.A.One", "T.B.One"], selection.Tests.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(ImpactGranularity.Run, Assert.Single(selection.Tests["T.A.One"]).Granularity);
    }

    [Fact]
    public async Task RemoveUnitsAsync_ForgetsOnlyTheNamedUnits()
    {
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One"], [new(3, 5)]);

        await _sut.RemoveUnitsAsync(Project, ImpactGranularity.Class, ["T.A"]);

        Assert.Equal("T.B", Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Class)).UnitKey);
        Assert.Equal(["T.B.One"], _sut.SelectTests([new ChangedFile(File, Edit(Original, 4, "changed"))]).Tests.Keys);
    }

    [Fact]
    public async Task GetTestsExecuting_CurrentClassEvidence_OverridesTheRunUnit()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);

        var executors = _sut.GetTestsExecuting(File);

        Assert.Equal(["T.A.One", "T.B.One"], executors.Select(e => e.TestFqn));
        Assert.Equal(ImpactGranularity.Class, executors[0].Granularity);
        Assert.Equal([new LineSpan(3, 5)], executors[0].Spans);
        Assert.Equal(ImpactGranularity.Run, executors[1].Granularity);
        Assert.All(executors, e => Assert.True(e.IsUnitCurrent));
    }

    [Fact]
    public async Task GetTestsExecuting_DirtyClassEvidence_FallsBackToTheCurrentRunUnit()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await _sut.MarkChangedAsync([new ChangedFile(File, Edit(Original, 11, "changed"))]);

        var executor = Assert.Single(_sut.GetTestsExecuting(File));

        Assert.Equal(ImpactGranularity.Run, executor.Granularity);
        Assert.True(executor.IsUnitCurrent);
    }

    [Fact]
    public async Task RecordImpactAsync_NewMergedFinerUnit_IsDirtyAndDoesNotOverrideRunSelection()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.A.Two"], [new(3, 5), new(10, 12)]);

        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Class, "T.A", _sut.CreateRunId(), ["T.A.One"],
            [new ImpactFile(File, [new(3, 5)], Original)], Merge: true)
        {
            TestResultKeys = null,
        });

        var classUnit = Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Class));
        Assert.False(classUnit.IsCurrent);
        Assert.Null(classUnit.TestResultKeys);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 11, "changed"))]);
        Assert.Equal(["T.A.One", "T.A.Two"], selection.Tests.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(ImpactGranularity.Run, Assert.Single(selection.Tests["T.A.One"]).Granularity);

        // Merging a partial update into an existing clean finer unit preserves its TestResultKeys.
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One", "T.B.Two"], [new(3, 5)], testResultKeys: ["k1", "k2"]);
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Class, "T.B", _sut.CreateRunId(), ["T.B.One"],
            [new ImpactFile(File, [new(6, 7)], Original)], Merge: true)
        {
            TestResultKeys = null,
        });

        var mergedUnit = Assert.Single(_sut.GetUnits(Project, ImpactGranularity.Class), u => u.UnitKey == "T.B");
        Assert.Equal(["k1", "k2"], mergedUnit.TestResultKeys);
    }

    [Fact]
    public async Task GetTestsExecuting_FileWithNoRecording_IsEmpty()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);

        Assert.Empty(_sut.GetTestsExecuting("/repo/src/Lib/Other.cs"));
    }

    [Fact]
    public async Task Clear_RemovesTheImpactMap()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);
        _sut.Dispose();

        SqliteCoverageStore.Clear(_tempDir);
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_tempDir);

        Assert.Empty(_sut.GetUnits(Project, ImpactGranularity.Run));
        Assert.Equal([File], _sut.SelectTests([new ChangedFile(File, "x")]).UnmappedFiles);
    }
}
