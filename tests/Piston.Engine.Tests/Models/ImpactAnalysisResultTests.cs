// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.Models;

public sealed class ImpactAnalysisResultTests
{
    private static ImpactAnalysisResult WithTests(int count) =>
        new([], ["/t/T.csproj"], RequiresGraphRebuild: false, IsFullRun: false)
        {
            AffectedTestFqns = count < 0 ? null : [.. Enumerable.Range(0, count).Select(i => $"T.Test{i}")],
            Explanation = "Selected by changed lines.",
        };

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(ImpactAnalysisResult.MaxFilteredTests, true)]
    [InlineData(ImpactAnalysisResult.MaxFilteredTests + 1, false)]
    public void NarrowsToTests_OnlyForASelectionARunCanNameTestByTest(int count, bool narrows) =>
        (WithTests(count).NarrowsToTests).ShouldBe(narrows);

    [Fact]
    public void RunExplanation_WithinTheLimit_IsTheExplanation() =>
        (WithTests(3).RunExplanation).ShouldBe("Selected by changed lines.");

    [Fact]
    public void RunExplanation_OverTheLimit_SaysTheProjectsRunWhole()
    {
        var explanation = WithTests(ImpactAnalysisResult.MaxFilteredTests + 1).RunExplanation;

        (explanation).ShouldBe($"{ImpactAnalysisResult.MaxFilteredTests + 1} tests were selected, more than the {ImpactAnalysisResult.MaxFilteredTests} a run narrows to, so tests are selected by project.");
    }

    [Fact]
    public void BuildTargetPaths_UsePlatformCaseRules()
    {
        var result = new ImpactAnalysisResult(["Lib/Lib.csproj"], ["lib/Lib.csproj"],
            RequiresGraphRebuild: false, IsFullRun: false);

        (result.BuildTargetPaths.Count).ShouldBe(OperatingSystem.IsWindows() ? 1 : 2);
    }
}
