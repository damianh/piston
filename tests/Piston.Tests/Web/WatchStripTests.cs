// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class WatchStripTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static TestRunDto Run(string trigger, IReadOnlyList<string>? changedFiles = null, BuildResultDto? build = null,
        bool fullScope = false, double? elapsedMs = null) =>
        new("r1", "e1", 1, trigger, "Completed", null, fullScope ? "Full" : "Selective", false, fullScope, "Current", null,
            false, At, At, elapsedMs is { } ms ? At.AddMilliseconds(ms) : null, null, null, false, null,
            ["/repo/tests/A.Tests.csproj"], 3, 3, 0, 0, 0, Build: build, ChangedFiles: changedFiles);

    [Fact]
    public void FileChangeRun_NamesTheChangedFilesBuildAndScope()
    {
        var summary = WatchStrip.Summarize(
            Run("FileChange", ["/repo/src/Calc.cs", "/repo/src/Other.cs"],
                new BuildResultDto(BuildStatusDto.Succeeded, [], [], 4200), elapsedMs: 6000),
            "/repo");

        (summary.Trigger).ShouldBe("Calc.cs +1 saved");
        (summary.TriggerDetail).ShouldBe($"src/Calc.cs{Environment.NewLine}src/Other.cs");
        (summary.Build).ShouldBe("build 4.2s");
        (summary.BuildFailed).ShouldBeFalse();
        (summary.Scope).ShouldBe("1 project");
        (summary.Duration).ShouldBe("6.0s");
    }

    [Fact]
    public void FileChangeRun_NamesASourceFileBeforeAnAtomicSaveTempFile()
    {
        var summary = WatchStrip.Summarize(Run("FileChange", ["/repo/src/sed3xYoqV", "/repo/src/Calc.cs"]), "/repo");

        (summary.Trigger).ShouldBe("Calc.cs +1 saved");
    }

    [Theory]
    [InlineData("Startup", "startup")]
    [InlineData("Forced", "run all")]
    [InlineData("Targeted", "run requested")]
    public void OtherTriggers_HaveShortLabels(string trigger, string label)
    {
        var summary = WatchStrip.Summarize(Run(trigger, fullScope: true), "/repo");

        (summary.Trigger).ShouldBe(label);
        (summary.TriggerDetail).ShouldBeNull();
        (summary.Scope).ShouldBe("every test");
        (summary.Build).ShouldBeNull();
        (summary.Duration).ShouldBeNull();
    }

    [Fact]
    public void FailedAndSkippedBuildsAreDescribed()
    {
        var failed = WatchStrip.Summarize(Run("Forced", build: new BuildResultDto(BuildStatusDto.Failed, ["e"], [], 1500)), null);
        var skipped = WatchStrip.Summarize(Run("Forced", build: new BuildResultDto(BuildStatusDto.Skipped, [], [], 0)), null);

        (failed.Build).ShouldBe("build failed after 1.5s");
        (failed.BuildFailed).ShouldBeTrue();
        (skipped.Build).ShouldBe("build skipped");
    }

    [Fact]
    public void ShortTestName_KeepsTheMethodAndArguments() =>
        (WatchStrip.ShortTestName("App.Tests.CalcTests.Adds(a: \"x.y\")")).ShouldBe("Adds(a: \"x.y\")");

    [Theory]
    [InlineData(1, 0, "passed")]
    [InlineData(3, 0, "all 3 passed")]
    [InlineData(0, 1, "0 passed, 1 skipped")]
    [InlineData(0, 3, "0 passed, 3 skipped")]
    [InlineData(2, 1, "2 passed, 1 skipped")]
    public void PassedSkippedLabel_DoesNotDescribeSkippedTestsAsPassing(int passed, int skipped, string expected)
    {
        var run = Run("Forced") with { TotalTests = passed + skipped, Passed = passed, Skipped = skipped };

        (WatchStrip.PassedSkippedLabel(run)).ShouldBe(expected);
    }

    [Theory]
    [InlineData("Incomplete", true)]
    [InlineData("Faulted", true)]
    [InlineData("Cancelled", true)]
    [InlineData("Completed", false)]
    public void UnsuccessfulRunsKeepTheirStatusEvenWhenOutcomesChange(string status, bool expected)
    {
        var run = Run("Forced") with { Status = status, FixedTests = [new("Tests", "Fixed")], NewlyFailingTests = [new("Tests", "Broke")] };

        (WatchStrip.ShowOutcomeSummary(run)).ShouldBe(expected);
        (WatchStrip.ShowOutcomeSummary(run with { FixedTests = [], NewlyFailingTests = [] })).ShouldBeTrue();
    }
}
