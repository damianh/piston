// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestProcessRunnerTrxNameTests
{
    [Theory]
    [InlineData("/tmp/r/piston-results_net8.0_20261011101112.trx", "net8.0")]
    [InlineData("/tmp/r/piston-results_net10.0-windows_20261011101112.trx", "net10.0-windows")]
    [InlineData("/tmp/r/piston-results_netstandard2.0_20261011101112.trx", "netstandard2.0")]
    [InlineData("/tmp/r/piston-results.trx", null)]
    [InlineData("/tmp/r/other_net8.0_20261011101112.trx", null)]
    public void TargetFrameworkOfTrx_ReadsTheFrameworkFromTheLoggerFileName(string path, string? expected) =>
        Assert.Equal(expected, TestProcessRunner.TargetFrameworkOfTrx(path));

    [Fact]
    public void WorkingDirectoryFor_IsTheProjectDirectory_SoItsGlobalJsonApplies()
    {
        var dir = Directory.CreateTempSubdirectory("piston-wd-").FullName;
        try
        {
            Assert.Equal(dir, TestProcessRunner.WorkingDirectoryFor(Path.Combine(dir, "A.Tests.csproj")));
            Assert.Null(TestProcessRunner.WorkingDirectoryFor(Path.Combine(dir, "missing", "A.Tests.csproj")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task WorkingDirectoryFor_LongProjectDirectoryIsStartableAndPreservesSdkSelection()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var temporary = Directory.CreateTempSubdirectory("piston-vstest-long-").FullName;
        var sdkDirectory = temporary;
        try
        {
            var sdkVersionResult = await TestProcess.RunDotnetResultAsync("--version", Environment.CurrentDirectory);
            Assert.True(sdkVersionResult.ExitCode == 0, sdkVersionResult.Output);
            var sdkVersion = sdkVersionResult.Output
                .Split(Environment.NewLine)
                .Single(line => line.StartsWith("[stdout] ", StringComparison.Ordinal))["[stdout] ".Length..];

            while (sdkDirectory.Length < 220)
            {
                sdkDirectory = Path.Combine(sdkDirectory, "sdk-scope");
                _ = Directory.CreateDirectory(sdkDirectory);
            }

            await File.WriteAllTextAsync(Path.Combine(sdkDirectory, "global.json"),
                $$"""
                {
                  "sdk": {
                    "version": "{{sdkVersion}}",
                    "rollForward": "disable"
                  },
                  "test": {
                    "runner": "VSTest"
                  }
                }
                """, TestContext.Current.CancellationToken);

            var projectDirectory = sdkDirectory;
            while (projectDirectory.Length <= 280)
            {
                projectDirectory = Path.Combine(projectDirectory, "nested-directory");
                _ = Directory.CreateDirectory(projectDirectory);
            }

            Assert.True(projectDirectory.Length > 260);
            var projectPath = Path.Combine(projectDirectory, "LongPathTests.csproj");
            var workingDirectory = TestProcessRunner.WorkingDirectoryFor(projectPath);
            Assert.NotNull(workingDirectory);
            Assert.True(workingDirectory.Length < 259);
            Assert.False(Path.GetRelativePath(sdkDirectory, workingDirectory).StartsWith("..", StringComparison.Ordinal));

            var selectedSdk = await TestProcess.RunDotnetResultAsync("--version", workingDirectory);
            Assert.True(selectedSdk.ExitCode == 0, selectedSdk.Output);
            Assert.Contains($"[stdout] {sdkVersion}", selectedSdk.Output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public async Task CoverageRequestedWithoutAReportRemovesTheVSTestResultsDirectory()
    {
        var root = Directory.CreateTempSubdirectory("piston-vstest-no-report-").FullName;
        try
        {
            var result = await TestProcessRunner.RunAsync(
                Path.Combine(root, "Missing.csproj"), filter: null, collectCoverage: true,
                onProgress: null, parser: new TrxResultParser(), ct: TestContext.Current.CancellationToken);

            var args = Assert.Single(result.Log!.Entries,
                entry => entry.Message.StartsWith("Args: dotnet ", StringComparison.Ordinal)).Message;
            const string marker = "--results-directory \"";
            var start = args.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(start >= 0);
            var directory = args[(start + marker.Length)..].Split('"')[0];
            Assert.StartsWith(Path.GetTempPath(), directory, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("--collect \"XPlat Code Coverage\"", args, StringComparison.Ordinal);
            Assert.Empty(result.CoverageReportPaths);
            Assert.Equal("The test run produced no Cobertura coverage report.", result.CoverageIssue);
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EvaluateShadowTargetOutcome_DistinguishesHostFailuresFromValidRuns()
    {
        var passedSuite = new TestSuite("Tests", [new TestResult("T.A", "A", TestStatus.Passed, TimeSpan.Zero, null, null, null, null)], DateTimeOffset.UtcNow, TimeSpan.Zero);
        var failedSuite = new TestSuite("Tests", [new TestResult("T.B", "B", TestStatus.Failed, TimeSpan.Zero, "boom", null, null, null)], DateTimeOffset.UtcNow, TimeSpan.Zero);

        // Host startup failure (non-zero exit, no TRX) flags Crashed + RunnerError + CoverageIssue.
        var startupFailure = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net8.0", multiTargeted: true, exitCode: 1, targetSuites: [], targetStderr: ["Unable to start testhost"], trxParseError: null);
        Assert.True(startupFailure.Crashed);
        Assert.Contains("Unable to start testhost", startupFailure.RunnerError);
        Assert.Contains("net8.0", startupFailure.CoverageIssue);

        // Mid-run host crash (non-zero exit with only passing tests in TRX) flags Crashed + CoverageIssue.
        var midRunCrash = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net8.0", multiTargeted: true, exitCode: -1, targetSuites: [passedSuite], targetStderr: [], trxParseError: null);
        Assert.True(midRunCrash.Crashed);
        Assert.NotNull(midRunCrash.RunnerError);
        Assert.NotNull(midRunCrash.CoverageIssue);

        // Unreadable TRX flags Crashed + CoverageIssue even on exit code 0.
        var badTrx = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net10.0", multiTargeted: true, exitCode: 0, targetSuites: [], targetStderr: [], trxParseError: "Invalid XML");
        Assert.True(badTrx.Crashed);
        Assert.Contains("Invalid XML", badTrx.RunnerError);
        Assert.Contains("net10.0", badTrx.CoverageIssue);

        // Valid empty filtered run (exit code 0, no suites, no stderr, no TRX error) is NOT a crash.
        var emptyFilter = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net10.0", multiTargeted: true, exitCode: 0, targetSuites: [], targetStderr: [], trxParseError: null);
        Assert.False(emptyFilter.Crashed);
        Assert.Null(emptyFilter.RunnerError);
        Assert.Null(emptyFilter.CoverageIssue);

        // Normal failing test run (exit code 1 with a Failed test in TRX) is NOT a crash.
        var normalFailure = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net10.0", multiTargeted: false, exitCode: 1, targetSuites: [failedSuite], targetStderr: [], trxParseError: null);
        Assert.False(normalFailure.Crashed);
        Assert.Null(normalFailure.RunnerError);
        Assert.Null(normalFailure.CoverageIssue);
    }
}
