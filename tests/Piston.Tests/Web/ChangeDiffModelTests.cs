// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Components;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class ChangeDiffModelTests
{
    private static readonly ChangedLineTotalsDto NoTotals = new(0, 0, 0, 0, 0, 0);

    private static DiffLineDto Added(int line, string? verdict, string text = "x") =>
        new("added", null, line, text, verdict);

    private static ChangeDiffFileDto File(string path, params DiffHunkDto[] hunks) =>
        new(path, path, "modified", IsCode: true, IsMeasured: true, IsStale: false, IsPartial: false, NoTotals, hunks, HunksOmitted: false);

    private static DiffHunkDto Hunk(params DiffLineDto[] lines) => new(1, lines.Length, 1, lines.Length, lines);

    [Theory]
    [InlineData("added", "uncovered", true)]
    [InlineData("added", "coveredOnlyByFailing", true)]
    [InlineData("added", "unknown", true)]
    [InlineData("added", "coveredByPassing", false)]
    [InlineData("added", "nonExecutable", false)]
    [InlineData("added", null, false)]
    [InlineData("context", "uncovered", false)]
    public void OnlyAddedLinesNoPassingTestProvesAreUnproven(string kind, string? verdict, bool expected) =>
        (ChangeDiffModel.IsUnproven(new DiffLineDto(kind, null, 1, "x", verdict))).ShouldBe(expected);

    [Fact]
    public void UnprovenLinesFollowFileAndLineOrderAndOnlyUnprovenHunksAreVisible()
    {
        var proven = Hunk(Added(1, "coveredByPassing"), new DiffLineDto("context", 1, 2, "c"));
        var unproven = Hunk(Added(5, "uncovered"), Added(6, "unknown"));
        var files = new[] { File("A.cs", proven, unproven), File("B.cs", Hunk(Added(2, "coveredOnlyByFailing"))) };

        (ChangeDiffModel.UnprovenLines(files)).ShouldBe([new ChangeLineRef("A.cs", 5), new ChangeLineRef("A.cs", 6), new ChangeLineRef("B.cs", 2)]);
        (ChangeDiffModel.VisibleHunks(files[0], onlyUnproven: true)).ShouldBe([unproven]);
        (ChangeDiffModel.VisibleHunks(files[0], onlyUnproven: false)).ShouldBe([proven, unproven]);
    }

    [Fact]
    public void HasUnprovenUsesTheTotalsSoFilesWithoutHunksStillCount()
    {
        var file = File("A.cs") with { Totals = new ChangedLineTotalsDto(3, 2, 0, 0, 0, 1), HunksOmitted = true };

        (ChangeDiffModel.HasUnproven(file)).ShouldBeTrue();
        (ChangeDiffModel.HasUnproven(file with { Totals = new ChangedLineTotalsDto(3, 2, 0, 0, 1, 0) })).ShouldBeFalse();
    }

    [Fact]
    public void StepWrapsAroundAndFallsBackToTheNearestLineWhenTheCurrentOneIsGone()
    {
        string[] order = ["A.cs", "B.cs"];
        ChangeLineRef[] lines = [new("A.cs", 5), new("A.cs", 9), new("B.cs", 2)];

        (ChangeDiffModel.Step(lines, null, forward: true, order)).ShouldBe(lines[0]);
        (ChangeDiffModel.Step(lines, null, forward: false, order)).ShouldBe(lines[2]);
        (ChangeDiffModel.Step(lines, lines[0], forward: true, order)).ShouldBe(lines[1]);
        (ChangeDiffModel.Step(lines, lines[2], forward: true, order)).ShouldBe(lines[0]);
        (ChangeDiffModel.Step(lines, lines[0], forward: false, order)).ShouldBe(lines[2]);
        (ChangeDiffModel.Step(lines, new("A.cs", 7), forward: true, order)).ShouldBe(lines[1]);
        (ChangeDiffModel.Step(lines, new("A.cs", 7), forward: false, order)).ShouldBe(lines[0]);
        (ChangeDiffModel.Step(lines, new("B.cs", 50), forward: true, order)).ShouldBe(lines[0]);
        (ChangeDiffModel.Step([], lines[0], forward: true, order)).ShouldBeNull();
    }

    [Fact]
    public void TestsForLineSplitsCreditedFromOutdatedAndOrdersByPrecision()
    {
        CoveringTestDto Test(string name, string granularity, bool current, int start, int end) =>
            new(name, "/t/T.csproj", granularity, [new LineRangeDto(start, end)], current);
        CoveringTestDto[] tests =
        [
            Test("Z.Run", "run", true, 1, 100),
            Test("B.Test", "test", true, 4, 6),
            Test("A.Class", "class", true, 1, 10),
            Test("A.Test", "test", true, 5, 5),
            Test("Old.Test", "test", false, 5, 5),
            Test("Elsewhere", "test", true, 20, 30),
        ];

        var result = ChangeDiffModel.TestsForLine(tests, 5);

        (result.Credited.Select(t => t.TestFqn)).ShouldBe(["A.Test", "B.Test", "A.Class", "Z.Run"]);
        (result.Outdated.Select(t => t.TestFqn)).ShouldBe(["Old.Test"]);
        (ChangeDiffModel.TestsForLine(tests, 200).Credited).ShouldBeEmpty();
    }

    [Fact]
    public void TestsForLineWithOutdatedEvidenceListsEveryOutdatedTestThatPassedOrFailed()
    {
        CoveringTestDto Test(string name, bool current, int start, string outcome) =>
            new(name, "/t/T.csproj", "test", [new LineRangeDto(start, start)], current, outcome);
        CoveringTestDto[] tests =
        [
            Test("Current", true, 5, "passed"),
            Test("OldElsewhere", false, 40, "failed"),
            Test("OldSkipped", false, 40, "skipped"),
            Test("OldHere", false, 5, "passed"),
        ];

        var result = ChangeDiffModel.TestsForLine(tests, 5, "outdatedEvidence");

        (result.Credited.Select(t => t.TestFqn)).ShouldBe(["Current"]);
        (result.Outdated.Select(t => t.TestFqn)).ShouldBe(["OldElsewhere", "OldHere"]);
        (ChangeDiffModel.TestsForLine(tests, 5).Outdated.Select(t => t.TestFqn)).ShouldBe(["OldHere"]);
    }

    [Fact]
    public void HighlightKeepsOneTokenListPerLineAndHighlightsEachSideSeparately()
    {
        var hunk = Hunk(
            new DiffLineDto("context", 1, 1, "/* start"),
            new DiffLineDto("removed", 2, null, "end */ var a = 1;"),
            new DiffLineDto("added", null, 2, "still comment */ var b = 2;"));

        var tokens = ChangeDiffModel.Highlight(hunk);

        (tokens.Count).ShouldBe(3);
        (tokens.Select(t => string.Concat(t.Select(s => s.Text)))).ShouldBe(hunk.Lines.Select(l => l.Text));
        (tokens[1][0].Kind).ShouldBe(SourceTokenKind.Comment);
        (tokens[1]).Any(t => t.Kind == SourceTokenKind.Keyword && t.Text == "var").ShouldBeTrue();
        (tokens[2]).Any(t => t.Kind == SourceTokenKind.Keyword && t.Text == "var").ShouldBeTrue();
    }

    [Theory]
    [InlineData("working", "main", "working", null)]
    [InlineData("branch", " main ", "branch", "main")]
    [InlineData("branch", "", "branch", null)]
    [InlineData("range", "HEAD~2..HEAD", "range", "HEAD~2..HEAD")]
    [InlineData("staged", "x", "working", null)]
    [InlineData(null, null, "working", null)]
    public void RequestSendsARefOnlyForBranchAndRange(string? @base, string? baseRef, string expectedBase, string? expectedRef) =>
        (ChangeDiffModel.Request(@base, baseRef)).ShouldBe((expectedBase, expectedRef));

    [Fact]
    public void EveryVerdictHasADistinctStyleAndLinesWithoutOneAreUnmarked()
    {
        var styles = ChangeDiffModel.Verdicts.Select(ChangeDiffModel.Style).ToList();

        (styles.Select(s => s.Glyph).Distinct().Count()).ShouldBe(styles.Count);
        foreach (var s in styles)
{
    (s.Glyph).ShouldNotBeEmpty();
};
        (ChangeDiffModel.Style(null).Glyph).ShouldBe("");
        (ChangeDiffModel.Style(null).RowClass).ShouldBe("");
    }

    [Fact]
    public void ParsesADeepLinkAndIgnoresInvalidValues()
    {
        var link = DashboardLink.Parse("?pistonCanvas=1&owner=a%3Ab&tab=Coverage&mode=changes&base=range&ref=HEAD%7E3..HEAD");

        (link).ShouldBe(new DashboardLink("coverage", CoverageMode.Changes, "range", "HEAD~3..HEAD") { IsCanvas = true });
        (DashboardLink.Parse("tab=cov%20erage&mode=1&base=staged&ref=" + new string('x', 201))).ShouldBe(new DashboardLink(null, null, null, null));
        (DashboardLink.Parse("ref=a%0Ab&mode=%ZZ")).ShouldBe(new DashboardLink(null, null, null, null));
        (DashboardLink.Parse(null)).ShouldBe(new DashboardLink(null, null, null, null));
    }

    [Theory]
    [InlineData("?pistonCanvas=1&tab=machine", true)]
    [InlineData("?pistonCanvas=%31&tab=Machine", true)]
    [InlineData("?pistonCanvas=1&pistonCanvas=0", true)]
    [InlineData("?pistonCanvas=0&pistonCanvas=1", false)]
    [InlineData("?pistonCanvas=true", false)]
    [InlineData("?pistonCanvas=01", false)]
    [InlineData("?pistonCanvas=%ZZ", false)]
    [InlineData("?pistonCanvas", false)]
    [InlineData("?owner=1", false)]
    [InlineData(null, false)]
    public void CanvasMarkerScopesNavigationBeforeRendering(string? query, bool isCanvas)
    {
        var link = DashboardLink.Parse(query);

        (link.IsCanvas).ShouldBe(isCanvas);
        (link.Tabs.Contains(DashboardTab.Machine)).ShouldBe(!isCanvas);
        (link.SelectTab(DashboardTab.Machine)).ShouldBe(isCanvas ? DashboardTab.Tests : DashboardTab.Machine);
        (link.Tabs).ShouldBe(isCanvas
                ? [DashboardTab.Tests, DashboardTab.Coverage, DashboardTab.Queue, DashboardTab.Runs, DashboardTab.Timeline]
                : new[] { DashboardTab.Tests, DashboardTab.Coverage, DashboardTab.Queue, DashboardTab.Runs, DashboardTab.Timeline, DashboardTab.Machine });
    }

    [Theory]
    [InlineData("?pistonCanvas=1&tab=machine", DashboardTab.Tests)]
    [InlineData("?pistonCanvas=1&tab=machine&mode=changes", DashboardTab.Tests)]
    [InlineData("?tab=machine", DashboardTab.Machine)]
    [InlineData("?pistonCanvas=1&tab=coverage&mode=changes&base=branch&ref=main", DashboardTab.Coverage)]
    [InlineData("?pistonCanvas=1&mode=changes", DashboardTab.Coverage)]
    [InlineData("?pistonCanvas=1&tab=timeline", DashboardTab.Timeline)]
    [InlineData("?pistonCanvas=1&tab=queue", DashboardTab.Queue)]
    [InlineData("?pistonCanvas=1&tab=runs", DashboardTab.Runs)]
    [InlineData("?pistonCanvas=1&tab=tests&mode=changes", DashboardTab.Tests)]
    [InlineData("?pistonCanvas=1&tab=unknown", DashboardTab.Tests)]
    public void InitialTabRespectsPresentationScopeAndDeepLinks(string query, DashboardTab expected) =>
        (DashboardLink.Parse(query).InitialTab).ShouldBe(expected);

    [Fact]
    public void ApplyingALinkSetsTheChangesView()
    {
        var view = new ViewState();

        view.ApplyLink(DashboardLink.Parse("mode=changes&ref=main"));
        ((view.CoverageMode, view.ChangeBase, view.ChangeBaseRef)).ShouldBe((CoverageMode.Changes, "branch", "main"));

        view.ApplyLink(DashboardLink.Parse("base=working&ref=main"));
        ((view.ChangeBase, view.ChangeBaseRef)).ShouldBe(("working", (string?)null));

        view.ApplyLink(DashboardLink.Parse("tab=tests"));
        ((view.CoverageMode, view.ChangeBase)).ShouldBe((CoverageMode.Changes, "working"));
    }
}
