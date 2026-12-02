// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class TreeSelectionTests
{
    private static TestNode Test(string fqn, string project, TestStatusDto status = TestStatusDto.Passed) => new()
    {
        Label = fqn[(fqn.LastIndexOf('.') + 1)..],
        Kind = TestNodeKind.Test,
        Project = project,
        Test = new TestResultDto(fqn, fqn, status, 1, null, null, null, null),
    };

    private static TestNode Group(string key, string label, bool expanded, params TestNode[] children)
    {
        var node = new TestNode
        {
            Label = label,
            Kind = TestNodeKind.Group,
            ExpansionKey = key,
            GroupKey = key.Contains(':') ? key[(key.IndexOf(':') + 1)..] : null,
            IsExpanded = expanded,
        };
        node.Children.AddRange(children);
        return node;
    }

    private static TestNode Project(string id, bool expanded, params TestNode[] children)
    {
        var node = new TestNode { Label = id, Kind = TestNodeKind.Suite, ExpansionKey = $"suite:{id}", IsExpanded = expanded };
        node.Children.AddRange(children);
        return node;
    }

    // A.Tests ▸ ns:N (collapsed) ▸ N.One (failed), N.Two; B.Tests ▸ N.Three
    private static List<TestNode> Tree() =>
    [
        Project("A.Tests", true,
            Group("ns:N", "N", false, Test("N.One", "A.Tests", TestStatusDto.Failed), Test("N.Two", "A.Tests"))),
        Project("B.Tests", true, Test("N.Three", "B.Tests")),
    ];

    [Fact]
    public void Toggle_AddsThenRemovesARow()
    {
        var selection = new TreeSelection();

        (selection.Toggle("a")).ShouldBeTrue();
        (selection.Toggle("b")).ShouldBeTrue();
        (selection.Toggle("a")).ShouldBeFalse();

        (selection.Contains("a")).ShouldBeFalse();
        (selection.Contains("b")).ShouldBeTrue();
    }

    [Fact]
    public void ExtendTo_SelectsTheVisibleRangeFromAFixedAnchor()
    {
        var rows = TreeRow.Flatten(Tree());
        var selection = new TreeSelection();
        selection.Select(rows[3].Key);

        selection.ExtendTo(rows, rows[1].Key);
        (selection.Resolve(Tree())).SequenceEqual([rows[1].Node, rows[2].Node, rows[3].Node], NodeByLabel).ShouldBeTrue();

        selection.ExtendTo(rows, rows[0].Key);
        (selection.Count).ShouldBe(4);
    }

    [Fact]
    public void ExtendTo_WithoutAnAnchorSelectsOnlyTheRow()
    {
        var rows = TreeRow.Flatten(Tree());
        var selection = new TreeSelection();

        selection.ExtendTo(rows, rows[2].Key);

        (selection.Count).ShouldBe(1);
        (selection.Anchor).ShouldBe(rows[2].Key);
    }

    [Fact]
    public void FlattenAll_KeysCollapsedRowsAsFlattenWouldWhenExpanded()
    {
        var collapsed = TreeRow.FlattenAll(Tree());
        var expanded = Tree();
        expanded[0].Children[0].IsExpanded = true;

        (collapsed.Select(r => r.Key)).ShouldBe(TreeRow.Flatten(expanded).Select(r => r.Key));
    }

    [Fact]
    public void Resolve_FindsRowsInsideCollapsedGroupsAndPruneDropsRemovedOnes()
    {
        var all = TreeRow.FlattenAll(Tree());
        var hidden = all.Single(r => r.Node.Label == "One").Key;
        var selection = new TreeSelection();
        selection.Select(hidden);
        _ = selection.Toggle(all[0].Key);

        (selection.Resolve(Tree()).Select(n => n.Label)).ShouldBe(["A.Tests", "One"]);

        selection.Prune([Project("B.Tests", true, Test("N.Three", "B.Tests"))]);

        (selection.Count).ShouldBe(0);
        (selection.Anchor).ShouldBeNull();
    }

    [Fact]
    public void RunFor_RunsSelectedProjectsWhole()
    {
        var tree = Tree();

        var command = TreeSelection.RunFor([tree[1], tree[0]]);

        (command!.ProjectIds).ShouldBe(["A.Tests", "B.Tests"]);
        (command.Tests).ShouldBeNull();
    }

    [Fact]
    public void RunFor_UnionsTheTestsOfAMixedSelection()
    {
        var tree = Tree();
        var ns = tree[0].Children[0];

        var command = TreeSelection.RunFor([ns, ns.Children[0], tree[1]]);

        (command!.ProjectIds).ShouldBe(["A.Tests", "B.Tests"]);
        (command.Tests).ShouldBe(["N.One", "N.Two", "N.Three"]);
    }

    [Fact]
    public void RunFor_FailedOnlyRunsJustTheFailedTestsOrNothing()
    {
        var tree = Tree();

        var command = TreeSelection.RunFor(tree, failedOnly: true);

        (command!.ProjectIds).ShouldBe(["A.Tests"]);
        (command.Tests).ShouldBe(["N.One"]);
        (TreeSelection.RunFor([tree[1]], failedOnly: true)).ShouldBeNull();
    }

    [Fact]
    public void TestCount_CountsATestOnceWhenItsGroupIsAlsoSelected()
    {
        var tree = Tree();

        (TreeSelection.TestCount([.. tree, tree[0].Children[0].Children[1]])).ShouldBe(3);
        (TreeSelection.TestCount(tree, failedOnly: true)).ShouldBe(1);
    }

    [Fact]
    public void ItemsFor_OffersRunFailedOnlyForAMixOfResultsAndNoFullNamesForProjects()
    {
        var tree = Tree();

        var items = TreeContextMenu.ItemsFor(tree, canRun: true);

        (items.Select(i => i.Label)).ShouldBe(["Run 3 tests", "Run 1 failed", "Copy names", "Expand all below", "Collapse all below"]);
        (TreeContextMenu.ItemsFor([tree[1]], canRun: true)).Any(i => i.Action == TreeMenuAction.RunFailed).ShouldBeFalse();
    }

    [Fact]
    public void ItemsFor_OffersCopyFullNamesForSeveralTests()
    {
        var tree = Tree();
        var tests = new[] { tree[0].Children[0].Children[0], tree[1].Children[0] };

        var items = TreeContextMenu.ItemsFor(tests, canRun: true);

        (items.Select(i => i.Label)).ShouldBe(["Run 2 tests", "Run 1 failed", "Copy names", "Copy full names"]);
        (TreeContextMenu.CopyText(tests, fullName: false)).ShouldBe("One\nThree");
        (TreeContextMenu.CopyText(tests, fullName: true)).ShouldBe("N.One\nN.Three");
    }

    [Fact]
    public void ItemsFor_ASingleTestHasNoExpandItems()
    {
        var test = Tree()[1].Children[0];

        var items = TreeContextMenu.ItemsFor([test], canRun: true);

        (items.Select(i => i.Label)).ShouldBe(["Run test", "Copy name", "Copy full name"]);
        (TreeContextMenu.CopyText([test], fullName: true)).ShouldBe("N.Three");
    }

    [Fact]
    public void ItemsFor_DisablesRunningWhenPistonIsUnavailable()
    {
        var items = TreeContextMenu.ItemsFor(Tree(), canRun: false);

        foreach (var i in items.Where(i => i.Action is TreeMenuAction.Run or TreeMenuAction.RunFailed))
{
    {
            (i.Enabled).ShouldBeFalse();
            (i.Hint).ShouldBe(TreeContextMenu.UnavailableHint);
        }
};
        (items.Single(i => i.Action == TreeMenuAction.CopyName).Enabled).ShouldBeTrue();
    }

    [Fact]
    public void StopProject_UsesTheSelectedRunningProjectsPath_EvenWhenRunIsDisabled()
    {
        const string solution = @"C:\repo\App.slnx";
        const string first = @"C:\repo\One\Tests.csproj";
        const string second = @"C:\repo\Two\Tests.csproj";
        var statuses = new Dictionary<string, ProjectRunStatusDto>
        {
            [first] = ProjectRunStatusDto.Running,
            [second] = ProjectRunStatusDto.Running,
        };
        var selected = Project("two/Tests.csproj", true);

        (TreeContextMenu.RunningProjectPath([selected], statuses, solution)).ShouldBe(second);
        var items = TreeContextMenu.ItemsFor([selected], false, statuses, solution);
        ((items).Where(i => i.Action == TreeMenuAction.StopProject).ShouldHaveSingleItem().Enabled).ShouldBeTrue();

        statuses[second] = ProjectRunStatusDto.Completed;
        (TreeContextMenu.RunningProjectPath([selected], statuses, solution)).ShouldBeNull();
        (TreeContextMenu.ItemsFor([selected], false, statuses, solution)).Any(i => i.Action == TreeMenuAction.StopProject).ShouldBeFalse();
    }

    [Fact]
    public void StopProject_IsNotOfferedForTestRowsOrMultipleProjects()
    {
        const string solution = "/repo/App.slnx";
        var statuses = new Dictionary<string, ProjectRunStatusDto>
        {
            ["/repo/A.csproj"] = ProjectRunStatusDto.Running,
            ["/repo/B.csproj"] = ProjectRunStatusDto.Running,
        };
        var test = Test("N.One", "A.csproj", TestStatusDto.Running);

        (TreeContextMenu.RunningProjectPath([test], statuses, solution)).ShouldBeNull();
        (TreeContextMenu.RunningProjectPath([Project("A.csproj", true), Project("B.csproj", true)], statuses, solution)).ShouldBeNull();
    }

    [Theory]
    [InlineData(@"C:\Repo\App.slnx", @"\\?\C:\Repo\CON.Tests.csproj", "CON.Tests.csproj")]
    [InlineData(@"\\server\share\Repo\App.slnx", @"\\?\UNC\server\share\Repo\CON.Tests.csproj", "CON.Tests.csproj")]
    [InlineData(@"\\?\C:\Repo\literal.\App.slnx", @"C:\Repo\Normal.csproj", "../Normal.csproj")]
    [InlineData(@"\\?\UNC\server\share\Repo\literal.\App.slnx", @"\\server\share\Repo\Normal.csproj", "../Normal.csproj")]
    [InlineData(@"\\?\C:\Repo\literal.\App.slnx", @"D:\Repo\Normal.csproj", "//?/D:/Repo/Normal.csproj")]
    [InlineData(@"\\?\UNC\server\share\Repo\App.slnx", @"\\?\UNC\server\other\Repo\CON.Tests.csproj", "//?/UNC/server/other/Repo/CON.Tests.csproj")]
    public void StopProject_MatchesNamespaceVariantsButSendsTheOriginalPath(string solution, string path, string id)
    {
        var statuses = new Dictionary<string, ProjectRunStatusDto> { [path] = ProjectRunStatusDto.Running };
        (TreeContextMenu.RunningProjectPath([Project(id, true)], statuses, solution)).ShouldBe(path);
    }

    [Fact]
    public void SetExpandedBelow_ExpandsEveryGroupUnderTheNode()
    {
        var tree = Tree();
        var changed = new List<string>();

        TreeContextMenu.SetExpandedBelow(tree[0], expanded: true, n => changed.Add(n.Label));

        (tree[0].Children[0].IsExpanded).ShouldBeTrue();
        (changed).ShouldBe(["A.Tests", "N"]);
    }

    private static readonly IEqualityComparer<TestNode> NodeByLabel =
        EqualityComparer<TestNode>.Create((a, b) => a?.Label == b?.Label, n => n.Label.GetHashCode(StringComparison.Ordinal));
}
