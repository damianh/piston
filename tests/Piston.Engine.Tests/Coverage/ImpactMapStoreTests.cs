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

        (selection.Tests.Keys.Order()).ShouldBe(["T.A", "T.B"]);
        var reason = (selection.Tests["T.A"]).ShouldHaveSingleItem();
        (reason.ChangedLines).ShouldBe(new LineSpan(4, 4));
        (reason.ExecutedSpan).ShouldBe(new LineSpan(3, 5));
        (reason.Granularity).ShouldBe(ImpactGranularity.Run);
        (reason.ProjectPath).ShouldBe(Project);
        (selection.UnmappedFiles).ShouldBeEmpty();
    }

    [Fact]
    public async Task SelectTests_ChangeOutsideEveryExecutedSpan_FallsBackToEveryTestThatRanTheFile()
    {
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One"], [new(10, 12)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 20, "new member"))]);

        (selection.Tests.Keys.Order()).ShouldBe(["T.A.One", "T.B.One"]);
        foreach (var r in selection.Tests.Values)
{
    ((r).ShouldHaveSingleItem().ExecutedSpan).ShouldBeNull();
};
    }

    [Fact]
    public async Task SelectTests_UnchangedContent_SelectsNothing()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Original)]);

        (selection.Tests).ShouldBeEmpty();
        (selection.UnmappedFiles).ShouldBeEmpty();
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

        (selection.Tests).ShouldBeEmpty();
        (selection.UnmappedFiles).ShouldBeEmpty();
        (selection.UnchangedFiles).ShouldBe([path]);
        var executor = (_sut.GetTestsExecuting(path)).ShouldHaveSingleItem();
        (executor.IsUnitCurrent).ShouldBeTrue();
        (executor.IsContentCurrent).ShouldBeTrue();
        (executor.Spans).ShouldBe([new LineSpan(5, 5)]);
        (executor.Branches).ShouldBe([new BranchLine(5, 1, 2)]);
    }

    [Fact]
    public async Task SelectTests_FileWithNoRecording_IsUnmapped()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);

        var selection = _sut.SelectTests([new ChangedFile("/repo/src/Lib/Other.cs", "x")]);

        (selection.Tests).ShouldBeEmpty();
        (selection.UnmappedFiles).ShouldBe(["/repo/src/Lib/Other.cs"]);
    }

    [Fact]
    public async Task SelectTests_DeletedFile_SelectsEveryTestThatRanIt()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(3, 5)]);

        var selection = _sut.SelectTests([new ChangedFile(File, null)]);

        var reason = (selection.Tests["T.A"]).ShouldHaveSingleItem();
        (reason.ExecutedSpan).ShouldBeNull();
    }

    [Fact]
    public async Task SelectTests_CurrentClassUnits_OverrideTheRunUnit()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One"], [new(10, 12)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 11, "changed"))]);

        var (fqn, reasons) = (selection.Tests).ShouldHaveSingleItem();
        (fqn).ShouldBe("T.B.One");
        ((reasons).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Class);
    }

    [Fact]
    public async Task MarkChangedAsync_MakesClassUnitsDirtySoTheRunUnitDecides()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        var edited = new ChangedFile(File, Edit(Original, 11, "changed"));

        await _sut.MarkChangedAsync([edited]);

        ((_sut.GetUnits(Project, ImpactGranularity.Class)).ShouldHaveSingleItem().IsCurrent).ShouldBeFalse();
        ((_sut.GetUnits(Project, ImpactGranularity.Run)).ShouldHaveSingleItem().IsCurrent).ShouldBeTrue();
        (_sut.SelectTests([edited]).Tests.Keys.Order()).ShouldBe(["T.A.One", "T.B.One"]);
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
        (_sut.SelectTests([changed]).Tests.Keys).ShouldBe(["T.B.One"]);

        var results = added
            ? new[] { Result("T.A.One", "net8.0"), Result("T.A.One", "net9.0"), Result("T.B.One", "net8.0"), Result("T.B.One", "net9.0") }
            : new[] { Result("T.A.One", "net8.0"), Result("T.B.One", "net8.0"), Result("T.B.One", "net9.0") };
        await ImpactBackfill.InvalidateOutdatedAsync(_sut, Project, results, complete: true, _ct);

        ((_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldHaveSingleItem().UnitKey).ShouldBe("T.B.One");
        var selection = _sut.SelectTests([changed]);
        (selection.Tests.Keys.Order(StringComparer.Ordinal)).ShouldBe(["T.A.One", "T.B.One"]);
        ((selection.Tests["T.A.One"]).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Run);
        ((selection.Tests["T.B.One"]).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Test);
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
        (_sut.SelectTests([changed]).Tests.Keys).ShouldBe(["T.B.One"]);

        var unexecuted = Result("T.A.One", "net9.0") with { Status = status };
        var results = complete
            ? new[]
            {
                Result("T.A.One", "net8.0"), unexecuted,
                Result("T.B.One", "net8.0") with { Status = TestStatus.Failed }, Result("T.B.One", "net9.0"),
            }
            : [unexecuted];
        await ImpactBackfill.InvalidateOutdatedAsync(_sut, Project, results, complete, _ct);

        ((_sut.GetUnits(Project, granularity)).ShouldHaveSingleItem().UnitKey).ShouldBe(bKey);
        var selection = _sut.SelectTests([changed]);
        (selection.Tests.Keys.Order(StringComparer.Ordinal)).ShouldBe(["T.A.One", "T.B.One"]);
        ((selection.Tests["T.A.One"]).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Run);
        ((selection.Tests["T.B.One"]).ShouldHaveSingleItem().Granularity).ShouldBe(granularity);
    }

    [Fact]
    public async Task FrameworkResultKeysAreNormalizedAndPersistedAcrossReopen()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)],
            testResultKeys: ["T.A.One [net9.0]", "T.A.One [net8.0]", "T.A.One [net8.0]"]);
        _sut.Dispose();
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_tempDir);

        var unit = (_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldHaveSingleItem();
        (unit.IsCurrent).ShouldBeTrue();
        (unit.TestResultKeys).ShouldBe(["T.A.One [net8.0]", "T.A.One [net9.0]"]);
    }

    [Fact]
    public async Task FilteredResultsPreserveKnownInstancesButInvalidateAnUnseenFramework()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)],
            testResultKeys: ["T.A.One [net8.0]", "T.A.One [net9.0]"]);

        await ImpactBackfill.InvalidateOutdatedAsync(
            _sut, Project, [Result("T.A.One", "net8.0")], complete: false, _ct);
        _ = (_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldHaveSingleItem();

        await ImpactBackfill.InvalidateOutdatedAsync(
            _sut, Project, [Result("T.A.One", "net10.0")], complete: false, _ct);
        (_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldBeEmpty();
    }

    private static TestResult Result(string name, string framework) =>
        new(name, name, TestStatus.Passed, TimeSpan.Zero, null, null, null, null) { TargetFramework = framework };

    [Fact]
    public async Task MarkChangedAsync_InsertingMemberAboveExecutedMethod_DirtiesBindingEvidence()
    {
        const string original = "class C\n{\n    void A() { int x = 1; }\n}";
        const string inserted = "class C\n{\n    void Added() { }\n    void A() { int x = 1; }\n}";
        var member = (SourceMembers.Parse(original).Members).ShouldHaveSingleItem();
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Class, "C", _sut.CreateRunId(), ["T.C.A"],
            [new ImpactFile(File, [member.Lines], original)], Merge: false));

        await _sut.MarkChangedAsync([new ChangedFile(File, inserted)]);

        ((_sut.GetUnits(Project, ImpactGranularity.Class)).ShouldHaveSingleItem().IsCurrent).ShouldBeFalse();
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

        ((_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldHaveSingleItem().IsCurrent).ShouldBeFalse();
        var reason = (_sut.SelectTests([new ChangedFile(File, edited)]).Tests["T.A"]).ShouldHaveSingleItem();
        (reason.Granularity).ShouldBe(ImpactGranularity.Run);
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

        (selection.Tests.Keys.Order()).ShouldBe(["T.A", "T.B"]);
        ((selection.Tests["T.A"]).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Run);
        ((selection.Tests["T.B"]).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Test);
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

        var executor = (_sut.GetTestsExecuting(path)).ShouldHaveSingleItem();

        (executor.IsContentCurrent).ShouldBeTrue();
        (executor.Spans).ShouldBe([new LineSpan(3, 3), new LineSpan(5, 5)]);
    }

    [Fact]
    public async Task SelectTests_ReorderingInitializedEventsSelectsTheirTests()
    {
        const string original = "class C\n{\nevent Action A = Create(\"A\");\nevent Action B = Create(\"B\");\n}";
        const string reordered = "class C\n{\nevent Action B = Create(\"B\");\nevent Action A = Create(\"A\");\n}";
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [new(3, 3)], original);

        var selection = _sut.SelectTests([new ChangedFile(File, reordered)]);

        (selection.Tests.Keys).ShouldBe(["T.A"]);
        (selection.UnchangedFiles).ShouldBeEmpty();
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

        (selection.Tests.Keys).ShouldBe(["T.C.A"]);
        ((selection.Tests["T.C.A"]).ShouldHaveSingleItem().Member).ShouldBe(methodA.Key);
    }

    [Fact]
    public async Task RecordImpactAsync_Replace_MakesTheUnitCurrentAndDropsOldTests()
    {
        await Record(ImpactGranularity.Class, "T.A", ["T.A.Old"], [new(3, 5)]);
        var edited = Edit(Original, 4, "changed");
        await _sut.MarkChangedAsync([new ChangedFile(File, edited)]);

        await Record(ImpactGranularity.Class, "T.A", ["T.A.New"], [new(3, 5)], edited);

        var unit = (_sut.GetUnits(Project, ImpactGranularity.Class)).ShouldHaveSingleItem();
        (unit.IsCurrent).ShouldBeTrue();
        var selection = _sut.SelectTests([new ChangedFile(File, Edit(edited, 4, "again"))]);
        (selection.Tests.Keys).ShouldBe(["T.A.New"]);
    }

    [Fact]
    public async Task RecordImpactAsync_MergeAfterAnEdit_RemapsTheEarlierSpans()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(3, 5)]);
        var shifted = "new 1\nnew 2\n" + Original;

        await Record(ImpactGranularity.Run, "run", ["T.B"], [new(25, 26)], shifted, merge: true);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(shifted, 6, "changed"))]);
        (selection.Tests.Keys.Order()).ShouldBe(["T.A", "T.B"]);
        ((selection.Tests["T.A"]).ShouldHaveSingleItem().ExecutedSpan).ShouldBe(new LineSpan(5, 7));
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

        (executors.Select(executor => executor.TestFqn)).ShouldBe(["T.A", "T.B"]);
        foreach (var executor in executors)
{
    {
            (executor.IsContentCurrent).ShouldBeTrue();
            (executor.Spans).ShouldBe([new LineSpan(3, 5), new LineSpan(10, 12)]);
        }
};
    }

    [Fact]
    public async Task RecordImpactAsync_MergeWithCompleteMethods_RemovesRenamedCasesOfThoseMethods()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:00)", "T.A.Other", "T.B.Theory(at: 10:00)"], [new(3, 5)]);

        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:05)"], [new(3, 5)], merge: true, methodsComplete: true);

        ((_sut.GetUnits(Project, ImpactGranularity.Run)).ShouldHaveSingleItem().Tests.Order(StringComparer.Ordinal)).ShouldBe(["T.A.Other", "T.A.Theory(at: 10:05)", "T.B.Theory(at: 10:00)"]);
    }

    [Fact]
    public async Task RecordImpactAsync_MergeWithIncompleteMethods_KeepsEarlierCases()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:00)"], [new(3, 5)]);

        await Record(ImpactGranularity.Run, "run", ["T.A.Theory(at: 10:05)"], [new(3, 5)], merge: true);

        ((_sut.GetUnits(Project, ImpactGranularity.Run)).ShouldHaveSingleItem().Tests.Order(StringComparer.Ordinal)).ShouldBe(["T.A.Theory(at: 10:00)", "T.A.Theory(at: 10:05)"]);
    }

    [Fact]
    public async Task GetUnits_ListsEachUnitsTests()
    {
        await Record(ImpactGranularity.Class, "T.B", ["T.B.Two", "T.B.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);

        var units = _sut.GetUnits(Project, ImpactGranularity.Class).OrderBy(u => u.UnitKey, StringComparer.Ordinal).ToList();

        (units.Select(u => u.UnitKey)).ShouldBe(["T.A", "T.B"]);
        (units[0].Tests).ShouldBe(["T.A.One"]);
        (units[1].Tests).ShouldBe(["T.B.One", "T.B.Two"]);
    }

    [Fact]
    public async Task GetUnits_IdentifiesUnitsWithoutBranchEvidence()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Test, "T.B.One", ["T.B.One"], [new(3, 5)], branches: [new(4, 1, 2)]);

        var units = _sut.GetUnits(Project, ImpactGranularity.Test).ToDictionary(u => u.UnitKey);

        (units["T.A.One"].HasBranches).ShouldBeFalse();
        (units["T.B.One"].HasBranches).ShouldBeTrue();
    }

    [Fact]
    public async Task BranchOnlyFile_DoesNotSelectTestsOrDirtyTheUnit_AndRemainsUnmapped()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [], branches: [new(4, 0, 2)]);
        var changes = new[] { new ChangedFile(File, Edit(Original, 4, "changed")) };

        var selection = _sut.SelectTests(changes);
        await _sut.MarkChangedAsync(changes);

        (selection.Tests).ShouldBeEmpty();
        (selection.UnmappedFiles).ShouldBe([File]);
        (_sut.GetTestsExecuting(File)).ShouldBeEmpty();
        var unit = (_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldHaveSingleItem();
        (unit.IsCurrent).ShouldBeTrue();
        (unit.HasBranches).ShouldBeTrue();
        (_sut.GetStats().BranchBytes > 0).ShouldBeTrue();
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

        (_sut.GetTestsExecuting(File)).Any(executor => executor.TestFqn == "T.A").ShouldBeTrue();
        var changes = new[] { new ChangedFile(File, later) };
        var selection = _sut.SelectTests(changes);
        (selection.Tests.Keys).ShouldContain("T.A");
        (selection.UnmappedFiles).ShouldBeEmpty();
        await _sut.MarkChangedAsync(changes);
        (_sut.GetUnits(Project, ImpactGranularity.Test).Single(unit => unit.UnitKey == "T.A").IsCurrent).ShouldBeFalse();
    }

    [Fact]
    public async Task BranchOnlyMerge_DoesNotCreateHistoricalExecutionEvidence()
    {
        const string original = "class C { int A() => 1; }";
        const string edited = "class D { int A() => 2; }";
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [], original, branches: [new(1, 0, 2)]);
        await Record(ImpactGranularity.Test, "T.A", ["T.A"], [], edited, merge: true, branches: [new(1, 0, 2)]);

        var changes = new[] { new ChangedFile(File, edited.Replace("=> 2", "=> 3", StringComparison.Ordinal)) };
        (_sut.GetTestsExecuting(File)).ShouldBeEmpty();
        (_sut.SelectTests(changes).UnmappedFiles).ShouldBe([File]);
        await _sut.MarkChangedAsync(changes);
        ((_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldHaveSingleItem().IsCurrent).ShouldBeTrue();
    }

    [Fact]
    public async Task BranchOnlyFile_DoesNotWidenSelectionFromAnExecutedRecording()
    {
        await Record(ImpactGranularity.Test, "T.A.One", ["T.A.One"], [new(3, 5)], branches: [new(4, 1, 2)]);
        await Record(ImpactGranularity.Test, "T.B.One", ["T.B.One"], [], branches: [new(4, 0, 2)]);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 20, "outside executed spans"))]);

        (selection.Tests.Keys).ShouldBe(["T.A.One"]);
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
        var reason = (_sut.SelectTests([new ChangedFile(File, changed)]).Tests["T.A"]).ShouldHaveSingleItem();
        (reason.Branches).ShouldBe([new BranchLine(newLine, 1, 2)]);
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

        var executor = (_sut.GetTestsExecuting(path)).ShouldHaveSingleItem();

        (executor.IsContentCurrent).ShouldBeTrue();
        (executor.Branches!).ShouldBeEmpty();
        (BranchLine.RemapEquivalent(branches, original, formatted)).ShouldBeEmpty();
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

        ((selection.Tests["T.A.One"]).ShouldHaveSingleItem().Branches).ShouldBe([new BranchLine(4, 1, 2)]);
    }

    [Fact]
    public async Task RecordImpactAsync_MergeAfterAnEdit_RemapsEarlierBranchLines()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(3, 8)], branches: [new(4, 1, 2)]);
        var shifted = "new 1\nnew 2\n" + Original;

        await Record(ImpactGranularity.Run, "run", ["T.B"], [new(25, 26)], shifted, merge: true);

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(shifted, 6, "changed"))]);
        ((selection.Tests["T.A"]).ShouldHaveSingleItem().Branches).ShouldBe([new BranchLine(6, 1, 2)]);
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
        (stats.BranchBytes).ShouldBe(0);
        ((_sut.GetUnits(Project, ImpactGranularity.Test)).ShouldHaveSingleItem().HasBranches).ShouldBeFalse();
        (_sut.SelectTests([new ChangedFile(File, Edit(Original, 4, "changed"))]).Tests.Keys).ShouldBe(["T.A.One"]);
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

        foreach (var unit in _sut.GetUnits(Project, ImpactGranularity.Test))
{
    (unit.IsCurrent).ShouldBeFalse();
};
        ((_sut.GetUnits(Project, ImpactGranularity.Run)).ShouldHaveSingleItem().IsCurrent).ShouldBeTrue();
        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 11, "changed"))]);
        (selection.Tests.Keys.Order(StringComparer.Ordinal)).ShouldBe(["T.A.One", "T.B.One"]);
        ((selection.Tests["T.A.One"]).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Run);
    }

    [Fact]
    public async Task RemoveUnitsAsync_ForgetsOnlyTheNamedUnits()
    {
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One"], [new(3, 5)]);

        await _sut.RemoveUnitsAsync(Project, ImpactGranularity.Class, ["T.A"]);

        ((_sut.GetUnits(Project, ImpactGranularity.Class)).ShouldHaveSingleItem().UnitKey).ShouldBe("T.B");
        (_sut.SelectTests([new ChangedFile(File, Edit(Original, 4, "changed"))]).Tests.Keys).ShouldBe(["T.B.One"]);
    }

    [Fact]
    public async Task GetTestsExecuting_CurrentClassEvidence_OverridesTheRunUnit()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One", "T.B.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);

        var executors = _sut.GetTestsExecuting(File);

        (executors.Select(e => e.TestFqn)).ShouldBe(["T.A.One", "T.B.One"]);
        (executors[0].Granularity).ShouldBe(ImpactGranularity.Class);
        (executors[0].Spans).ShouldBe([new LineSpan(3, 5)]);
        (executors[1].Granularity).ShouldBe(ImpactGranularity.Run);
        foreach (var e in executors)
{
    (e.IsUnitCurrent).ShouldBeTrue();
};
    }

    [Fact]
    public async Task GetTestsExecuting_DirtyClassEvidence_FallsBackToTheCurrentRunUnit()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A.One"], [new(1, 30)]);
        await Record(ImpactGranularity.Class, "T.A", ["T.A.One"], [new(3, 5)]);
        await _sut.MarkChangedAsync([new ChangedFile(File, Edit(Original, 11, "changed"))]);

        var executor = (_sut.GetTestsExecuting(File)).ShouldHaveSingleItem();

        (executor.Granularity).ShouldBe(ImpactGranularity.Run);
        (executor.IsUnitCurrent).ShouldBeTrue();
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

        var classUnit = (_sut.GetUnits(Project, ImpactGranularity.Class)).ShouldHaveSingleItem();
        (classUnit.IsCurrent).ShouldBeFalse();
        (classUnit.TestResultKeys).ShouldBeNull();

        var selection = _sut.SelectTests([new ChangedFile(File, Edit(Original, 11, "changed"))]);
        (selection.Tests.Keys.Order(StringComparer.Ordinal)).ShouldBe(["T.A.One", "T.A.Two"]);
        ((selection.Tests["T.A.One"]).ShouldHaveSingleItem().Granularity).ShouldBe(ImpactGranularity.Run);

        // Merging a partial update into an existing clean finer unit preserves its TestResultKeys.
        await Record(ImpactGranularity.Class, "T.B", ["T.B.One", "T.B.Two"], [new(3, 5)], testResultKeys: ["k1", "k2"]);
        await _sut.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Class, "T.B", _sut.CreateRunId(), ["T.B.One"],
            [new ImpactFile(File, [new(6, 7)], Original)], Merge: true)
        {
            TestResultKeys = null,
        });

        var mergedUnit = (_sut.GetUnits(Project, ImpactGranularity.Class)).Where(u => u.UnitKey == "T.B").ShouldHaveSingleItem();
        (mergedUnit.TestResultKeys).ShouldBe(["k1", "k2"]);
    }

    [Fact]
    public async Task GetTestsExecuting_FileWithNoRecording_IsEmpty()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);

        (_sut.GetTestsExecuting("/repo/src/Lib/Other.cs")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Clear_RemovesTheImpactMap()
    {
        await Record(ImpactGranularity.Run, "run", ["T.A"], [new(1, 30)]);
        _sut.Dispose();

        SqliteCoverageStore.Clear(_tempDir);
        _sut = new SqliteCoverageStore();
        await _sut.InitializeAsync(_tempDir);

        (_sut.GetUnits(Project, ImpactGranularity.Run)).ShouldBeEmpty();
        (_sut.SelectTests([new ChangedFile(File, "x")]).UnmappedFiles).ShouldBe([File]);
    }
}
