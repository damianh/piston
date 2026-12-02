// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class CoverageTreeTests
{
    private static CoverageFileSummaryDto File(string path, string? module, int covered, int total) =>
        new($"/repo/{path}", path, module, total, covered, 0, 0, false, false, DateTimeOffset.UnixEpoch);

    private static readonly CoverageFileSummaryDto[] Files =
    [
        File("src/Lib/Core/B.cs", "Lib", 5, 10),
        File("src/Lib/Core/A.cs", "Lib", 10, 10),
        File("src/Lib/Io/C.cs", "Lib", 0, 20),
        File("src/App/Program.cs", "App", 3, 4),
        File("README.cs", null, 1, 1),
    ];

    [Fact]
    public void Build_ByModule_GroupsFilesAndTotalsTheirLines()
    {
        var root = CoverageTreeBuilder.Build(Files, CoverageGrouping.Module);

        (root.Groups.Select(g => g.Name)).ShouldBe(["(unknown)", "App", "Lib"]);
        var lib = root.Groups[2];
        (lib.Files.Select(f => f.RelativePath)).ShouldBe(["src/Lib/Core/A.cs", "src/Lib/Core/B.cs", "src/Lib/Io/C.cs"]);
        ((lib.LinesCovered, lib.LinesTotal, lib.FileCount)).ShouldBe((15, 40, 3));
        ((root.LinesCovered, root.LinesTotal, root.FileCount)).ShouldBe((19, 45, 5));
    }

    [Fact]
    public void Build_ByFolder_NestsDirectoriesAndMergesSingleChildChains()
    {
        var root = CoverageTreeBuilder.Build(Files, CoverageGrouping.Folder);

        var src = (root.Groups).ShouldHaveSingleItem();
        (src.Name).ShouldBe("src");
        (root.Files.Select(f => f.RelativePath)).ShouldBe(["README.cs"]);
        (src.Groups.Select(g => g.Name)).ShouldBe(["App", "Lib"]);
        var lib = src.Groups[1];
        (lib.Groups.Select(g => g.Name)).ShouldBe(["Core", "Io"]);
        (lib.Groups[0].Key).ShouldBe("src/Lib/Core");
        ((lib.Groups[0].LinesCovered, lib.Groups[0].LinesTotal, lib.Groups[0].FileCount)).ShouldBe((15, 20, 2));
    }

    [Fact]
    public void Build_ByFolder_MergedChainKeepsTheDeepestKey()
    {
        var root = CoverageTreeBuilder.Build([File("src/Only/Deep/X.cs", "M", 1, 2)], CoverageGrouping.Folder);

        var group = (root.Groups).ShouldHaveSingleItem();
        (group.Name).ShouldBe("src/Only/Deep");
        (group.Key).ShouldBe("src/Only/Deep");
        _ = (group.Files).ShouldHaveSingleItem();
    }

    [Fact]
    public void Build_ByCoverage_OrdersLeastCoveredFirst()
    {
        var root = CoverageTreeBuilder.Build(Files, CoverageGrouping.Module, CoverageSort.Coverage);

        (root.Groups.Select(g => g.Name)).ShouldBe(["Lib", "App", "(unknown)"]);
        (root.Groups[0].Files.Select(f => f.RelativePath)).ShouldBe(["src/Lib/Io/C.cs", "src/Lib/Core/B.cs", "src/Lib/Core/A.cs"]);
    }

    [Fact]
    public void Build_ByCoverageDescending_OrdersMostCoveredFirst()
    {
        var root = CoverageTreeBuilder.Build(Files, CoverageGrouping.Module, CoverageSort.Coverage, descending: true);

        (root.Groups.Select(g => g.Name)).ShouldBe(["(unknown)", "App", "Lib"]);
        (root.Groups[2].Files.Select(f => f.RelativePath)).ShouldBe(["src/Lib/Core/A.cs", "src/Lib/Core/B.cs", "src/Lib/Io/C.cs"]);
    }

    [Fact]
    public void Build_ByCoverage_BreaksTiesByMoreUncoveredLines()
    {
        var root = CoverageTreeBuilder.Build(
            [File("Small.cs", "M", 1, 2), File("Big.cs", "M", 50, 100), File("Empty.cs", "M", 0, 0)],
            CoverageGrouping.Flat,
            CoverageSort.Coverage);

        (root.Files.Select(f => f.RelativePath)).ShouldBe(["Big.cs", "Small.cs", "Empty.cs"]);
    }

    [Fact]
    public void Build_ByNameDescending_ReversesNames()
    {
        var root = CoverageTreeBuilder.Build(Files, CoverageGrouping.Module, CoverageSort.Name, descending: true);

        (root.Groups.Select(g => g.Name)).ShouldBe(["Lib", "App", "(unknown)"]);
        (root.Groups[0].Files.Select(f => f.RelativePath)).ShouldBe(["src/Lib/Io/C.cs", "src/Lib/Core/B.cs", "src/Lib/Core/A.cs"]);
    }

    [Fact]
    public void Build_Flat_ListsEveryFileAtTheRoot()
    {
        var root = CoverageTreeBuilder.Build(Files, CoverageGrouping.Flat);

        (root.Groups).ShouldBeEmpty();
        (root.Files.Count).ShouldBe(5);
        (root.Files[0].RelativePath).ShouldBe("README.cs");
    }
}
