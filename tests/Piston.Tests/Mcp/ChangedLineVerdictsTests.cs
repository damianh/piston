// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine;
using Piston.Engine.Coverage;
using Piston.Engine.Models;
using Piston.Mcp.Tools;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class ChangedLineVerdictsTests
{
    private const string File = "/src/A.cs";
    private const string Project = "/tests/A.Tests/A.Tests.csproj";

    private readonly Dictionary<string, FileCoverageSnapshot> _coverage = [];
    private readonly Dictionary<string, IReadOnlyList<CoveringTest>> _tests = [];
    private readonly Dictionary<string, CoveringTestOutcome> _outcomes = new(StringComparer.Ordinal);

    // Lines 1-4 executable: 1 and 2 ran, 3 did not, 4 ran with half its branches; line 5 has no code.
    private void Measure(bool stale = false, bool partial = false, params (int Start, int End)[] staleLines) =>
        _coverage[File] = new FileCoverageSnapshot(
            new CoverageFileSummary(File, "A", 4, 3, 2, 1, stale, partial, "hash", 1, DateTimeOffset.UnixEpoch),
            [new(1, 3), new(2, 1), new(3, 0), new(4, 1, 1, 2)])
        {
            StaleLines = [.. staleLines.Select(r => new CoveredLineRange(r.Start, r.End))],
        };

    private void Covers(string fqn, CoveringTestOutcome outcome, bool current = true, params (int Start, int End)[] lines)
    {
        var tests = _tests.TryGetValue(File, out var existing) ? existing.ToList() : [];
        tests.Add(new CoveringTest(fqn, Project, "test", [.. lines.Select(l => new CoveredLineRange(l.Start, l.End))], current));
        _tests[File] = tests;
        _outcomes[fqn] = outcome;
    }

    private ChangedLineCoverageResult Classify(params int[] lines) =>
        ChangedLineVerdicts.Classify(
            new ChangedLinesResult("working tree", new Dictionary<string, SortedSet<int>> { [File] = [.. lines] }),
            _coverage.GetValueOrDefault,
            _tests.GetValueOrDefault,
            t => _outcomes.GetValueOrDefault(t.TestFqn, CoveringTestOutcome.NoResult));

    private ChangedLineResult Line(int line) =>
        ((Classify(line).Files).ShouldHaveSingleItem().Lines).ShouldHaveSingleItem();

    [Fact]
    public void LineExecutedOnlyByPassingTests_IsCoveredByPassing()
    {
        Measure();
        Covers("T.Pass1", CoveringTestOutcome.Passed, lines: (1, 2));
        Covers("T.Pass2", CoveringTestOutcome.Passed, lines: (1, 1));

        var line = Line(1);

        (line.Verdict).ShouldBe(ChangedLineVerdict.CoveredByPassing);
        (line.Reason).ShouldBe(UnknownReason.None);
        (line.Coverage!.HitCount).ShouldBe(3);
    }

    [Fact]
    public void LinesCreditedToTheSameFailingTests_ShareOneFailingTestList()
    {
        Measure();
        Covers("T.Fail1", CoveringTestOutcome.Failed, lines: (1, 2));
        Covers("T.Fail2", CoveringTestOutcome.Failed, lines: [(1, 2), (4, 4)]);
        Covers("T.Fail3", CoveringTestOutcome.Failed, lines: (4, 4));

        var lines = (Classify(1, 2, 4).Files).ShouldHaveSingleItem().Lines;

        foreach (var l in lines)
{
    (l.Verdict).ShouldBe(ChangedLineVerdict.CoveredOnlyByFailing);
};
        (lines[1].FailingTests).ShouldBeSameAs(lines[0].FailingTests);
        (lines[0].FailingTests!).ShouldBe(["T.Fail1", "T.Fail2"]);
        (lines[2].FailingTests!).ShouldBe(["T.Fail2", "T.Fail3"]);
    }

    [Fact]
    public void FileFailingTests_MergesTheLinesSharedListsIntoOneOrderedList()
    {
        Measure();
        Covers("T.Fail2", CoveringTestOutcome.Failed, lines: [(1, 2), (4, 4)]);
        Covers("T.Fail1", CoveringTestOutcome.Failed, lines: (1, 2));
        Covers("T.Fail3", CoveringTestOutcome.Failed, lines: (4, 4));

        var file = (Classify(1, 2, 4).Files).ShouldHaveSingleItem();

        (file.FailingTests()).ShouldBe(["T.Fail1", "T.Fail2", "T.Fail3"]);
    }

    [Fact]
    public void LineExecutedOnlyByFailingTests_IsCoveredOnlyByFailing_AndNamesThem()
    {
        Measure();
        Covers("T.FailB", CoveringTestOutcome.Failed, lines: (1, 2));
        Covers("T.FailA", CoveringTestOutcome.Failed, lines: (2, 2));
        Covers("T.Elsewhere", CoveringTestOutcome.Passed, lines: (4, 4));

        var line = Line(2);

        (line.Verdict).ShouldBe(ChangedLineVerdict.CoveredOnlyByFailing);
        (line.FailingTests).ShouldBe(["T.FailA", "T.FailB"]);
    }

    [Fact]
    public void SkippedTestsAreIgnoredWhenOthersDecide()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 1));
        Covers("T.Skip", CoveringTestOutcome.Skipped, lines: (1, 1));

        (Line(1).Verdict).ShouldBe(ChangedLineVerdict.CoveredByPassing);
    }

    [Fact]
    public void ExecutableLineNoTestRan_IsUncovered()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 4));

        var line = Line(3);

        (line.Verdict).ShouldBe(ChangedLineVerdict.Uncovered);
        (line.Coverage!.HitCount).ShouldBe(0);
    }

    [Fact]
    public void LineWithoutCodeInMeasuredFile_IsNonExecutable()
    {
        Measure();

        var line = Line(5);

        (line.Verdict).ShouldBe(ChangedLineVerdict.NonExecutable);
        (line.Coverage).ShouldBeNull();
    }

    [Fact]
    public void UnmeasuredFile_IsUnknownNotMeasured()
    {
        var file = (Classify(1, 2).Files).ShouldHaveSingleItem();

        (file.IsMeasured).ShouldBeFalse();
        foreach (var l in file.Lines)
{
    ((l.Verdict, l.Reason)).ShouldBe((ChangedLineVerdict.Unknown, UnknownReason.NotMeasured));
};
    }

    [Fact]
    public void StaleFile_IsNeverCovered()
    {
        Measure(stale: true);
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 5));

        var file = (Classify(1, 3, 5).Files).ShouldHaveSingleItem();

        (file.IsStale).ShouldBeTrue();
        foreach (var l in file.Lines)
{
    ((l.Verdict, l.Reason)).ShouldBe((ChangedLineVerdict.Unknown, UnknownReason.Stale));
};
        foreach (var l in file.Lines)
{
    (l.Coverage).ShouldBeNull();
};
    }

    [Fact]
    public void StaleFile_LinesOutsideItsStaleLines_UseTheRemappedCoverage()
    {
        // Lines 1-3 are in unchanged members, so the store remapped their coverage; line 4's member changed.
        Measure(stale: true, staleLines: (4, 5));
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 2));

        var file = (Classify(1, 3, 4, 5, 6).Files).ShouldHaveSingleItem();

        (file.IsStale).ShouldBeTrue();
        (file.Lines.Select(l => (l.Line, l.Verdict, l.Reason))).ShouldBe([
                (1, ChangedLineVerdict.CoveredByPassing, UnknownReason.None),
                (3, ChangedLineVerdict.Uncovered, UnknownReason.None),
                (4, ChangedLineVerdict.Unknown, UnknownReason.Stale),
                (5, ChangedLineVerdict.Unknown, UnknownReason.Stale),
                (6, ChangedLineVerdict.NonExecutable, UnknownReason.None),
            ]);
        (file.Lines[2].Coverage).ShouldBeNull();
    }

    [Fact]
    public void RangeFileThatDiffersFromTheWorkingTree_IsNeverCovered()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 5));
        var changes = new ChangedLinesResult("main..HEAD", new Dictionary<string, SortedSet<int>> { [File] = [1, 3, 5] })
        {
            DivergedFiles = new HashSet<string> { File },
        };

        var file = (ChangedLineVerdicts.Classify(
            changes, _coverage.GetValueOrDefault, _tests.GetValueOrDefault, t => _outcomes[t.TestFqn]).Files).ShouldHaveSingleItem();

        (file.IsMeasured).ShouldBeTrue();
        (file.IsStale).ShouldBeTrue();
        foreach (var l in file.Lines)
{
    ((l.Verdict, l.Reason)).ShouldBe((ChangedLineVerdict.Unknown, UnknownReason.Stale));
};
    }

    [Fact]
    public void ExecutedLineWithoutImpactEvidence_IsUnknownNoTestEvidence()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (2, 2));

        var line = Line(1);

        ((line.Verdict, line.Reason)).ShouldBe((ChangedLineVerdict.Unknown, UnknownReason.NoTestEvidence));
    }

    [Fact]
    public void ExecutedLineWhoseOnlyEvidenceIsOutdated_IsUnknownNoTestEvidence()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, current: false, lines: (1, 1));

        (Line(1).Reason).ShouldBe(UnknownReason.NoTestEvidence);
    }

    [Fact]
    public void LineExecutedByPassingAndFailingTests_IsUnknownMixedEvidence()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 1));
        Covers("T.Fail", CoveringTestOutcome.Failed, lines: (1, 1));

        var line = Line(1);

        ((line.Verdict, line.Reason)).ShouldBe((ChangedLineVerdict.Unknown, UnknownReason.MixedEvidence));
    }

    [Fact]
    public void LineExecutedByTestWithoutResult_IsUnknownTestsNotRun()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 1));
        Covers("T.Pending", CoveringTestOutcome.NoResult, lines: (1, 1));

        ((Line(1).Verdict, Line(1).Reason)).ShouldBe((ChangedLineVerdict.Unknown, UnknownReason.TestsNotRun));
    }

    [Fact]
    public void LineExecutedOnlyBySkippedTests_IsUnknownTestsNotRun()
    {
        Measure();
        Covers("T.Skip", CoveringTestOutcome.Skipped, lines: (1, 1));

        (Line(1).Reason).ShouldBe(UnknownReason.TestsNotRun);
    }

    [Fact]
    public void OutdatedEvidenceWithAnotherOutcome_IsUnknownOutdatedEvidence()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 1));
        Covers("T.OldFail", CoveringTestOutcome.Failed, current: false, lines: (10, 12));

        var line = Line(1);

        ((line.Verdict, line.Reason)).ShouldBe((ChangedLineVerdict.Unknown, UnknownReason.OutdatedEvidence));
    }

    [Fact]
    public void OutdatedEvidenceAgreeingWithTheVerdict_DoesNotBlockIt()
    {
        Measure();
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 1));
        Covers("T.OldPass", CoveringTestOutcome.Passed, current: false, lines: (10, 12));
        Covers("T.OldSkip", CoveringTestOutcome.Skipped, current: false, lines: (10, 12));
        Covers("T.OldDeleted", CoveringTestOutcome.NoResult, current: false, lines: (10, 12));

        (Line(1).Verdict).ShouldBe(ChangedLineVerdict.CoveredByPassing);
    }

    [Fact]
    public void Totals_CountEveryVerdictAndUnknownReason()
    {
        Measure(partial: true);
        Covers("T.Pass", CoveringTestOutcome.Passed, lines: (1, 1));
        Covers("T.Fail", CoveringTestOutcome.Failed, lines: (2, 2));
        Covers("T.Mixed", CoveringTestOutcome.Passed, lines: (4, 4));
        Covers("T.Mixed2", CoveringTestOutcome.Failed, lines: (4, 4));
        var changes = new ChangedLinesResult(
            "HEAD",
            new Dictionary<string, SortedSet<int>>
            {
                [File] = [1, 2, 3, 4, 5],
                ["/src/New.cs"] = [1],
                ["/docs/README.md"] = [1],
            });

        var result = ChangedLineVerdicts.Classify(
            changes, _coverage.GetValueOrDefault, _tests.GetValueOrDefault, t => _outcomes[t.TestFqn]);

        (result.Files.Select(f => f.FilePath)).ShouldBe(["/src/A.cs", "/src/New.cs"]);
        (result.Files[0].IsPartial).ShouldBeTrue();
        (result.Files[0].Lines[3].HasPartialBranches).ShouldBeTrue();
        (result.Totals).ShouldBe(new ChangedLineTotals(6, 1, 1, 1, 1, 2));
        (result.UnknownReasons[UnknownReason.MixedEvidence]).ShouldBe(1);
        (result.UnknownReasons[UnknownReason.NotMeasured]).ShouldBe(1);
        (result.UnknownReasons[UnknownReason.Stale]).ShouldBe(0);
        (result.UnknownReasons.Keys).ShouldNotContain(UnknownReason.None);
    }

    [Fact]
    public void OutcomeLookup_CombinesFrameworksAndUsesOnlyTheTestsOwnSuite()
    {
        var state = new PistonState
        {
            TestSuites =
            [
                Suite("A.Tests", ("T.Pass", TestStatus.Passed), ("T.Pass", TestStatus.Skipped),
                    ("T.Tfm", TestStatus.Passed), ("T.Tfm", TestStatus.Failed),
                    ("T.Skip", TestStatus.Skipped), ("T.Skip", TestStatus.Skipped),
                    ("T.Running", TestStatus.Running), ("T.Shared", TestStatus.Passed)),
                Suite("B.Tests", ("T.Shared", TestStatus.Failed), ("T.OnlyInB", TestStatus.Failed)),
            ],
        };
        var lookup = ChangedLineVerdicts.OutcomeLookup(state);
        CoveringTestOutcome Outcome(string fqn) => lookup(new CoveringTest(fqn, Project, "test", [], true));

        (Outcome("T.Pass")).ShouldBe(CoveringTestOutcome.Passed);
        (Outcome("T.Tfm")).ShouldBe(CoveringTestOutcome.Failed);
        (Outcome("T.Skip")).ShouldBe(CoveringTestOutcome.Skipped);
        (Outcome("T.Running")).ShouldBe(CoveringTestOutcome.NoResult);
        (Outcome("T.Shared")).ShouldBe(CoveringTestOutcome.Passed);
        (Outcome("T.OnlyInB")).ShouldBe(CoveringTestOutcome.NoResult);
        (Outcome("T.Missing")).ShouldBe(CoveringTestOutcome.NoResult);
    }

    [Fact]
    public void OutcomeLookup_ProjectsSharingAFileName_HaveNoResult()
    {
        var state = new PistonState { TestSuites = [Suite("A.Tests", ("T.Pass", TestStatus.Passed))] };
        var lookup = ChangedLineVerdicts.OutcomeLookup(state, [Project, "/other/A.Tests/A.Tests.csproj", "/tests/B.Tests/B.Tests.csproj"]);

        // The other A.Tests project's results land in the same suite, so this one's cannot be told apart.
        (lookup(new CoveringTest("T.Pass", Project, "test", [], true))).ShouldBe(CoveringTestOutcome.NoResult);
        (ChangedLineVerdicts.OutcomeLookup(state, [Project, "/tests/B.Tests/B.Tests.csproj"])(
                new CoveringTest("T.Pass", Project, "test", [], true))).ShouldBe(CoveringTestOutcome.Passed);
    }

    [Fact]
    public void OutcomeLookup_MatchesResultsByProjectIdentity()
    {
        var other = "/other/A.Tests/A.Tests.csproj";
        var state = new PistonState
        {
            SolutionPath = "/App.slnx",
            TestSuites =
            [
                Suite("A.Tests", ("T.Pass", TestStatus.Passed)) with { ProjectId = "tests/A.Tests/A.Tests.csproj" },
                Suite("A.Tests", ("T.Pass", TestStatus.Failed), ("T.OnlyInOther", TestStatus.Passed))
                    with { ProjectId = "other/A.Tests/A.Tests.csproj" },
                Suite("A.Tests", ("T.Legacy", TestStatus.Passed)),
            ],
        };
        var lookup = ChangedLineVerdicts.OutcomeLookup(state, [Project, other]);
        CoveringTestOutcome Outcome(string fqn, string project) => lookup(new CoveringTest(fqn, project, "test", [], true));

        // Projects that share a file name are told apart by their solution-relative paths.
        (Outcome("T.Pass", Project)).ShouldBe(CoveringTestOutcome.Passed);
        (Outcome("T.Pass", other)).ShouldBe(CoveringTestOutcome.Failed);
        (Outcome("T.OnlyInOther", Project)).ShouldBe(CoveringTestOutcome.NoResult);
        (Outcome("T.Legacy", Project)).ShouldBe(CoveringTestOutcome.NoResult);

        // Results recorded without a project identity fall back to the suite name when it is unambiguous.
        var legacy = new CoveringTest("T.Legacy", "/legacy/A.Tests/A.Tests.csproj", "test", [], true);
        (lookup(legacy)).ShouldBe(CoveringTestOutcome.NoResult);
        (ChangedLineVerdicts.OutcomeLookup(state, [legacy.ProjectPath])(legacy)).ShouldBe(CoveringTestOutcome.Passed);
    }

    private static TestSuite Suite(string name, params (string Fqn, TestStatus Status)[] tests) =>
        new(name, [.. tests.Select(t => new TestResult(t.Fqn, t.Fqn, t.Status, TimeSpan.Zero, null, null, null, null))],
            DateTimeOffset.UnixEpoch, TimeSpan.Zero);
}
