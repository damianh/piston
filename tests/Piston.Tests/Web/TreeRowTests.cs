// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class TreeRowTests
{
    private static TestNode Test(string name, string? project = null) => new()
    {
        Label = name,
        Kind = TestNodeKind.Test,
        Project = project,
        Test = new TestResultDto(name, name, TestStatusDto.Passed, 1, null, null, null, null),
    };

    private static TestNode Group(string name, bool expanded, params TestNode[] children)
    {
        var node = new TestNode { Label = name, Kind = TestNodeKind.Group, ExpansionKey = name, IsExpanded = expanded };
        node.Children.AddRange(children);
        return node;
    }

    private static List<TestNode> Tree(bool innerExpanded) =>
    [
        Group("P", true,
            Group("N", innerExpanded, Test("N.A"), Test("N.B")),
            Test("P.C")),
        Group("Q", false, Test("Q.D")),
    ];

    [Fact]
    public void Flatten_ListsExpandedNodesInOrderWithDepth()
    {
        var rows = TreeRow.Flatten(Tree(innerExpanded: true));

        (rows.Select(r => $"{r.Node.Label}:{r.Depth}")).ShouldBe(["P:0", "N:1", "N.A:2", "N.B:2", "P.C:1", "Q:0"]);
    }

    [Fact]
    public void Flatten_SkipsChildrenOfCollapsedNodes()
    {
        var rows = TreeRow.Flatten(Tree(innerExpanded: false));

        (rows.Select(r => r.Node.Label)).ShouldBe(["P", "N", "P.C", "Q"]);
    }

    [Fact]
    public void Flatten_KeysRowsTheSameWhenTheTreeIsRebuilt()
    {
        var first = TreeRow.Flatten(Tree(innerExpanded: true));
        var rebuilt = TreeRow.Flatten(Tree(innerExpanded: true));

        (rebuilt[2].Node).ShouldNotBeSameAs(first[2].Node);
        (rebuilt.Select(r => r.Key)).ShouldBe(first.Select(r => r.Key));
    }

    [Fact]
    public void Flatten_KeysATestUniquelyWhereverItAppears()
    {
        var rows = TreeRow.Flatten(
        [
            Group("pinned", true, Test("N.A", "A.Tests")),
            Group("N", true, Test("N.A", "A.Tests"), Test("N.A", "B.Tests"), Test("N.A", "B.Tests")),
        ]);

        (rows.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count()).ShouldBe(rows.Count);
    }

    [Fact]
    public void Window_StaysPutWhenRowsAreAddedDuringARun()
    {
        (TreeRow.Window(100, 0, 400)).ShouldBe((0, 40));
        (TreeRow.Window(101, 0, 400)).ShouldBe((0, 40));
        (TreeRow.Window(1000, 4000, 400)).ShouldBe((180, 60));
        (TreeRow.Window(1001, 4000, 400)).ShouldBe((180, 60));
    }

    [Fact]
    public void Window_ClampsAScrollPositionPastTheEndToTheLastPage()
    {
        (TreeRow.Window(30, 2000, 400)).ShouldBe((0, 30));
        (TreeRow.Window(100, 5000, 400)).ShouldBe((60, 40));
        (TreeRow.Window(0, 300, 400)).ShouldBe((0, 0));
    }

    [Fact]
    public void IndexOfSelected_DistinguishesDuplicateTestKeysByProject()
    {
        var first = Test("Shared.Test", "A.Tests");
        var second = Test("Shared.Test", "B.Tests");
        var rows = TreeRow.Flatten([first, second]);

        (TreeRow.IndexOfSelected(rows, "Shared.Test", null, "B.Tests")).ShouldBe(1);
        (TreeRow.IndexOfSelected(rows, "Shared.Test", null, "Missing.Tests")).ShouldBe(-1);
    }

    [Fact]
    public void IndexOfSelected_FindsTheTestOrElseTheGroup()
    {
        var rows = TreeRow.Flatten(Tree(innerExpanded: true));

        (TreeRow.IndexOfSelected(rows, "N.B", null)).ShouldBe(3);
        (TreeRow.IndexOfSelected(rows, null, "N")).ShouldBe(1);
        (TreeRow.IndexOfSelected(rows, "Q.D", null)).ShouldBe(-1);
        (TreeRow.IndexOfSelected(rows, null, null)).ShouldBe(-1);
    }
}
