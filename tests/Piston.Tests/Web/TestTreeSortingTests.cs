// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class TestTreeSortingTests
{
    private static TestResultDto Test(string name, double duration, TestStatusDto status = TestStatusDto.Passed) =>
        new(name, name, status, duration, null, null, null, null);

    private static TestSuiteDto Suite(string name, params TestResultDto[] tests) =>
        new(name, tests, DateTimeOffset.UnixEpoch, tests.Sum(t => t.DurationMs));

    [Fact]
    public void ColumnChangesChooseDefaultDirectionAndRepeatedClicksReverseIt()
    {
        var view = new ViewState();
        ((view.TestSort, view.TestSortDescending)).ShouldBe((TestSort.Name, false));

        view.SortTestsBy(TestSort.Duration);
        ((view.TestSort, view.TestSortDescending)).ShouldBe((TestSort.Duration, true));
        view.SortTestsBy(TestSort.Duration);
        ((view.TestSort, view.TestSortDescending)).ShouldBe((TestSort.Duration, false));
        view.SortTestsBy(TestSort.Name);
        ((view.TestSort, view.TestSortDescending)).ShouldBe((TestSort.Name, false));
        view.SortTestsBy(TestSort.Name);
        ((view.TestSort, view.TestSortDescending)).ShouldBe((TestSort.Name, true));
    }

    [Theory]
    [InlineData(GroupingMode.Flat)]
    [InlineData(GroupingMode.ByStatus)]
    [InlineData(GroupingMode.ProjectNamespaceClass)]
    public void ColumnsSortTestsInBothDirectionsInEveryGrouping(GroupingMode grouping)
    {
        var view = new ViewState { Grouping = grouping };
        TestSuiteDto[] suites = [Suite("Tests", Test("N.C.Alpha", 10), Test("N.C.Beta", 50), Test("N.C.Gamma", 20))];
        string[] Names() => TestTreeBuilder.Build(suites, null, view, null)
            .SelectMany(n => n.Tests()).Select(t => t.FullyQualifiedName).ToArray();

        (Names()).ShouldBe(["N.C.Alpha", "N.C.Beta", "N.C.Gamma"]);
        view.SortTestsBy(TestSort.Name);
        (Names()).ShouldBe(["N.C.Gamma", "N.C.Beta", "N.C.Alpha"]);
        view.SortTestsBy(TestSort.Duration);
        (Names()).ShouldBe(["N.C.Beta", "N.C.Gamma", "N.C.Alpha"]);
        view.SortTestsBy(TestSort.Duration);
        (Names()).ShouldBe(["N.C.Alpha", "N.C.Gamma", "N.C.Beta"]);
    }

    [Fact]
    public void DurationSortUsesGroupTotalsAndKeepsPinnedSectionFirst()
    {
        var view = new ViewState();
        _ = view.PinnedTestFqns.Add("N.C.Pinned");
        view.SortTestsBy(TestSort.Duration);
        TestSuiteDto[] suites =
        [
            Suite("Alpha", Test("N.C.One", 40), Test("N.C.Two", 40), Test("N.C.Pinned", 0)),
            Suite("Beta", Test("N.C.Three", 60)),
        ];

        var roots = TestTreeBuilder.Build(suites, null, view, null);
        (roots.Select(n => n.ExpansionKey)).ShouldBe(["pinned", "suite:Alpha", "suite:Beta"]);
        view.SortTestsBy(TestSort.Duration);
        roots = TestTreeBuilder.Build(suites, null, view, null);
        (roots.Select(n => n.ExpansionKey)).ShouldBe(["pinned", "suite:Beta", "suite:Alpha"]);
    }

    [Fact]
    public void DuplicateShortNamesHaveSeparateNodesAndDisambiguatedLabels()
    {
        TestSuiteDto[] suites =
        [
            Suite("Tests", Test("N.C.One", 1)) with { ProjectId = "One/Tests.csproj" },
            Suite("Tests", Test("N.C.Two", 1)) with { ProjectId = "Two/Tests.csproj" },
        ];

        var roots = TestTreeBuilder.Build(suites, null, new ViewState(), null);

        (roots.Select(node => node.ExpansionKey)).ShouldBe(["suite:One/Tests.csproj", "suite:Two/Tests.csproj"]);
        (roots.Select(node => node.Label)).ShouldBe(["Tests (One/Tests.csproj)", "Tests (Two/Tests.csproj)"]);
        var detail = NodeDetail.For(roots[1].ExpansionKey!, suites, suites, roots);
        (detail!.Title).ShouldBe("Tests (Two/Tests.csproj)");
        (detail.Run!.ProjectIds).ShouldBe(["Two/Tests.csproj"]);
    }

    [Fact]
    public void LiveOverlayPreservesSharedTestsInOtherProjects()
    {
        var first = Suite("Tests", Test("Shared.Test", 1)) with { ProjectId = "One/Tests.csproj" };
        var second = first with { ProjectId = "Two/Tests.csproj" };
        var live = first with { Tests = [Test("Shared.Test", 0, TestStatusDto.Running)] };

        var overlay = TestTreeBuilder.WithLiveOverlay([first, second], [live]);
        var roots = TestTreeBuilder.Build(overlay, null, new ViewState(), null);

        (roots.Select(n => n.ExpansionKey)).ShouldBe(["suite:One/Tests.csproj", "suite:Two/Tests.csproj"]);
        (roots.Select(n => (n.Tests()).ShouldHaveSingleItem().Status)).ShouldBe([TestStatusDto.Running, TestStatusDto.Passed]);
        var view = new ViewState { SelectedTestProject = second.ProjectId, SelectedTestKey = "Shared.Test" };
        (view.FindSelectedTest(overlay)).ShouldBeSameAs(second.Tests[0]);
    }

    [Fact]
    public void DurationSortOrdersNestedGroupsAndIgnoresRunningDurations()
    {
        var view = new ViewState();
        view.SortTestsBy(TestSort.Duration);
        var suites = new[]
        {
            Suite("Tests", Test("A.C.One", 40), Test("B.C.Two", 60), Test("A.C.Running", 1000, TestStatusDto.Running)),
        };

        var root = (TestTreeBuilder.Build(suites, null, view, null)).ShouldHaveSingleItem();
        (root.Children.Select(n => n.Label)).ShouldBe(["B", "A"]);
        var runningGroup = root.Children[1].Children[0];
        (runningGroup.Children.Select(n => n.Label)).ShouldBe(["One", "Running"]);
    }

    [Fact]
    public void StatusGroupsKeepFailureFirstWhileChildrenSort()
    {
        var view = new ViewState { Grouping = GroupingMode.ByStatus };
        view.SortTestsBy(TestSort.Duration);
        var roots = TestTreeBuilder.Build(
            [Suite("Tests", Test("N.C.Passed", 100), Test("N.C.Failed", 1, TestStatusDto.Failed))],
            null, view, null);

        (roots.Select(n => (n.Tests()).ShouldHaveSingleItem().Status)).ShouldBe([TestStatusDto.Failed, TestStatusDto.Passed]);
    }
}
