// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class ViewStateTests
{
    private static TestResultDto Result(string? framework = null) =>
        new("Shared.Test", "Shared.Test", TestStatusDto.Passed, 1, null, null, null, null)
        {
            TargetFramework = framework,
        };

    [Theory]
    [InlineData(null)]
    [InlineData("net10.0")]
    public void RevealingATestKeepsItsProjectAcrossDuplicateNames(string? framework)
    {
        var first = Result(framework);
        var second = Result(framework);
        TestSuiteDto[] suites =
        [
            new("A.Tests", [first], DateTimeOffset.UnixEpoch, 1),
            new("B.Tests", [second], DateTimeOffset.UnixEpoch, 1),
        ];
        var view = new ViewState { SelectedTestKey = first.Key, SelectedTestProject = "A.Tests", SelectedNodeKey = "old" };

        view.RevealTest(new TestReference("B.Tests", second.Key));

        (view.SelectedNodeKey).ShouldBeNull();
        (view.RevealSelectedTest).ShouldBeTrue();
        (view.SelectedTestProject).ShouldBe("B.Tests");
        (view.FindSelectedTest(suites)).ShouldBeSameAs(second);
        (view.FindSelectedTest([suites[0]])).ShouldBeNull();
    }

    [Fact]
    public void RevealingATestNotifiesOnceAfterUpdatingTheSelection()
    {
        var view = new ViewState { SelectedNodeKey = "old" };
        view.TreeSelection.Select("row");
        var notifications = 0;
        view.TestRevealed += () =>
        {
            notifications++;
            (view.SelectedTestProject).ShouldBe("B.Tests");
            (view.SelectedTestKey).ShouldBe("Shared.Test");
            (view.SelectedNodeKey).ShouldBeNull();
            (view.TreeSelection.Count).ShouldBe(0);
            (view.RevealSelectedTest).ShouldBeTrue();
        };

        view.RevealTest(new TestReference("B.Tests", "Shared.Test"));

        (notifications).ShouldBe(1);
    }

    [Fact]
    public void ARevealedRunIsTakenOnce()
    {
        var view = new ViewState();
        view.RevealRun("r7");

        (view.TakeRevealedRun()).ShouldBe("r7");
        (view.TakeRevealedRun()).ShouldBeNull();
    }

    [Theory]
    [InlineData("Shared.Test")]
    [InlineData("Shared.Test [net9.0]")]
    public void FrameworkFallbackStaysWithinTheSelectedProject(string key)
    {
        var first = Result("net10.0");
        var second = Result("net10.0");
        var view = new ViewState();
        view.RevealTest(new TestReference("B.Tests", key));

        (view.FindSelectedTest(
        [
            new("A.Tests", [first], DateTimeOffset.UnixEpoch, 1),
            new("B.Tests", [second], DateTimeOffset.UnixEpoch, 1),
        ])).ShouldBeSameAs(second);
    }

    [Theory]
    [InlineData("/work/B.Tests/B.Tests.csproj")]
    [InlineData(@"C:\work\B.Tests\B.Tests.csproj")]
    public void CoverageReferencesUseTheSuiteNameForEitherHostPathFormat(string projectPath) =>
        (TestReference.FromProjectPath(projectPath, "Shared.Test")).ShouldBe(new TestReference("B.Tests", "Shared.Test"));

    [Theory]
    [InlineData("/repo/Two/Tests.csproj", "/repo/All.slnx")]
    [InlineData(@"C:\repo\Two\Tests.csproj", @"C:\repo\All.slnx")]
    [InlineData(@"C:\repo\Two\Tests.csproj", "C:/repo/All.slnx")]
    public void CoverageReferenceUsesSolutionRelativeProjectIdWhenAvailable(string project, string solution) =>
        (TestReference.FromProjectPath(project, "Shared.Test", solution)).ShouldBe(new TestReference("Two/Tests.csproj", "Shared.Test"));

    [Theory]
    [InlineData(@"c:\REPO\Two\Tests.csproj", @"C:\repo\All.slnx", "Two/Tests.csproj")]
    [InlineData(@"D:\tests\Tests.csproj", @"C:\repo\All.slnx", "D:/tests/Tests.csproj")]
    [InlineData(@"\\SERVER\Repo\Two\Tests.csproj", @"\\server\repo\All.slnx", "Two/Tests.csproj")]
    [InlineData(@"\\server\other\Tests.csproj", @"\\server\repo\All.slnx", "//server/other/Tests.csproj")]
    [InlineData(@"C:\other\Tests.csproj", @"C:\repo\All.slnx", "../other/Tests.csproj")]
    public void CoverageReferencesRespectDaemonPathRootsAndCase(string project, string solution, string expected) =>
        (TestReference.FromProjectPath(project, "Shared.Test", solution)).ShouldBe(new TestReference(expected, "Shared.Test"));

    [Fact]
    public void CoverageSplitLayoutIsIndependentAndRetainedAcrossOrientations()
    {
        var view = new ViewState();

        view.CoverageSplitPercent = 32;
        view.CoverageDetailPosition = DetailPosition.Bottom;
        view.CoverageSplitPercent = 68;
        view.CoverageDetailPosition = DetailPosition.Right;

        (view.CoverageSplitPercent).ShouldBe(32);
        (new ViewState().CoverageSplitPercent).ShouldBe(ViewState.DefaultCoverageSplitRightPercent);
        (view.SplitRightPercent).ShouldBe(ViewState.DefaultSplitRightPercent);
        (view.CoverageSplitBottomPercent).ShouldBe(68);
    }

    [Theory]
    [InlineData(0, ViewState.MinSplitPercent)]
    [InlineData(100, ViewState.MaxSplitPercent)]
    public void CoverageSplitPercentIsClamped(double value, double expected)
    {
        var view = new ViewState();

        view.CoverageSplitPercent = value;

        (view.CoverageSplitPercent).ShouldBe(expected);
    }

    [Fact]
    public void SortCoverageByReversesTheActiveColumnAndStartsANewOneAscending()
    {
        var view = new ViewState();

        view.SortCoverageBy(CoverageSort.Coverage);
        ((view.CoverageSort, view.CoverageSortDescending)).ShouldBe((CoverageSort.Coverage, false));

        view.SortCoverageBy(CoverageSort.Coverage);
        ((view.CoverageSort, view.CoverageSortDescending)).ShouldBe((CoverageSort.Coverage, true));

        view.SortCoverageBy(CoverageSort.Name);
        ((view.CoverageSort, view.CoverageSortDescending)).ShouldBe((CoverageSort.Name, false));
    }
}
