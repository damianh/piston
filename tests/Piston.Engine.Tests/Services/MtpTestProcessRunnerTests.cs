// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class MtpTestProcessRunnerTests
{
    [Fact]
    public void AttachArtifacts_ReportsAmbiguousMultiTargetedTestNames()
    {
        var log = new ExecutionLog("Tests.csproj");
        var test = new TestResult("Ns.Tests.Captures", "Captures", TestStatus.Passed,
            TimeSpan.Zero, null, null, null, null);

        var results = MtpTestProcessRunner.AttachArtifacts(
            [test with { TargetFramework = "net8.0" }, test with { TargetFramework = "net10.0" }],
            [new("Ns.Tests.Captures", "/tmp/report.txt")], log);

        foreach (var result in results)
{
    (result.Attachments).ShouldBeEmpty();
};
        var message = (log.Entries).ShouldHaveSingleItem().Message;
        (message).Contains("/tmp/report.txt", StringComparison.Ordinal).ShouldBeTrue();
        (message).Contains("Ns.Tests.Captures", StringComparison.Ordinal).ShouldBeTrue();
        (message).Contains("2 matching results", StringComparison.Ordinal).ShouldBeTrue();
        (message).Contains("does not identify its producing framework", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void AttachArtifacts_AttachesUniqueMatchesAndReportsUnmatchedNames()
    {
        var log = new ExecutionLog("Tests.csproj");
        var test = new TestResult("Ns.Tests.Captures", "Captures", TestStatus.Passed,
            TimeSpan.Zero, null, null, null, null);

        var results = MtpTestProcessRunner.AttachArtifacts([test],
            [new("Captures", "/tmp/first.txt"), new("Ns.Tests.Captures", "/tmp/second.txt"),
                new("Ns.Tests.Unknown", "/tmp/unknown.txt")], log);

        ((results).ShouldHaveSingleItem().Attachments.Select(attachment => attachment.Path)).ShouldBe(["/tmp/first.txt", "/tmp/second.txt"]);
        ((log.Entries).ShouldHaveSingleItem().Message).Contains("0 matching results", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_WhenCancelled_ReturnsEmptyResultWithoutThrowing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await MtpTestProcessRunner.RunAsync(
            projectPath: "nonexistent.csproj",
            solutionDirectory: Path.GetTempPath(),
            filter: null,
            appPath: null,
            onProgress: null,
            ct: cts.Token);

        (result).ShouldNotBeNull();
        (result.Suites).ShouldBeEmpty();
        (result.Crashed).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_NonExistentProject_ReturnsResultWithRunnerError()
    {
        // dotnet test on a non-existent project will fail; result should contain a runner error,
        // not throw an exception.
        var result = await MtpTestProcessRunner.RunAsync(
            projectPath: Path.Combine(Path.GetTempPath(), "piston-test-nonexistent.csproj"),
            solutionDirectory: Path.GetTempPath(),
            filter: null,
            appPath: null,
            onProgress: null,
            ct: CancellationToken.None);

        (result).ShouldNotBeNull();
        // No suites (process failed), no crash flag (handled gracefully)
        (result.Suites).ShouldBeEmpty();
        (result.Crashed).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_SurfacesProjectPath_InResult()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        const string projectPath = "my/project.csproj";
        var result = await MtpTestProcessRunner.RunAsync(
            projectPath: projectPath,
            solutionDirectory: Path.GetTempPath(),
            filter: null,
            appPath: null,
            onProgress: null,
            ct: cts.Token);

        (result.ProjectPath).ShouldBe(projectPath);
    }

    [Fact]
    public async Task RunAsync_NoCoverageReportRemovesTheResultsDirectory()
    {
        var root = Directory.CreateTempSubdirectory("piston-mtp-no-report-").FullName;
        try
        {
            var result = await MtpTestProcessRunner.RunAsync(
                projectPath: Path.Combine(root, "Missing.csproj"),
                appPath: null,
                solutionDirectory: root,
                filter: null,
                onProgress: null,
                ct: TestContext.Current.CancellationToken,
                coverage: MtpCoverage.Collect);

            var args = (result.Log!.Entries).Where(entry => entry.Message.StartsWith("Args: dotnet ", StringComparison.Ordinal)).ShouldHaveSingleItem().Message;
            const string marker = "--results-directory \"";
            var start = args.IndexOf(marker, StringComparison.Ordinal);
            (start >= 0).ShouldBeTrue();
            var directory = args[(start + marker.Length)..].Split('"')[0];
            (directory).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
            (result.CoverageReportPaths).ShouldBeEmpty();
            (result.CoverageIssue).ShouldBe("The test run produced no Cobertura coverage report.");
            (Directory.Exists(directory)).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

}
