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
        (TestProcessRunner.TargetFrameworkOfTrx(path)).ShouldBe(expected);

    [Fact]
    public void WorkingDirectoryFor_IsTheProjectDirectory_SoItsGlobalJsonApplies()
    {
        var dir = Directory.CreateTempSubdirectory("piston-wd-").FullName;
        try
        {
            (TestProcessRunner.WorkingDirectoryFor(Path.Combine(dir, "A.Tests.csproj"))).ShouldBe(dir);
            (TestProcessRunner.WorkingDirectoryFor(Path.Combine(dir, "missing", "A.Tests.csproj"))).ShouldBeNull();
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
            (sdkVersionResult.ExitCode == 0).ShouldBeTrue(sdkVersionResult.Output);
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

            (projectDirectory.Length > 260).ShouldBeTrue();
            var projectPath = Path.Combine(projectDirectory, "LongPathTests.csproj");
            var workingDirectory = TestProcessRunner.WorkingDirectoryFor(projectPath);
            (workingDirectory).ShouldNotBeNull();
            (workingDirectory.Length < 259).ShouldBeTrue();
            (Path.GetRelativePath(sdkDirectory, workingDirectory).StartsWith("..", StringComparison.Ordinal)).ShouldBeFalse();

            var selectedSdk = await TestProcess.RunDotnetResultAsync("--version", workingDirectory);
            (selectedSdk.ExitCode == 0).ShouldBeTrue(selectedSdk.Output);
            (selectedSdk.Output).Contains($"[stdout] {sdkVersion}", StringComparison.Ordinal).ShouldBeTrue();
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

            var args = (result.Log!.Entries).Where(entry => entry.Message.StartsWith("Args: dotnet ", StringComparison.Ordinal)).ShouldHaveSingleItem().Message;
            const string marker = "--results-directory \"";
            var start = args.IndexOf(marker, StringComparison.Ordinal);
            (start >= 0).ShouldBeTrue();
            var directory = args[(start + marker.Length)..].Split('"')[0];
            (directory).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
            (args).Contains("--collect \"XPlat Code Coverage\"", StringComparison.Ordinal).ShouldBeTrue();
            (result.CoverageReportPaths).ShouldBeEmpty();
            (result.CoverageIssue).ShouldBe("The test run produced no Cobertura coverage report.");
            (Directory.Exists(directory)).ShouldBeFalse();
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
        (startupFailure.Crashed).ShouldBeTrue();
        (startupFailure.RunnerError).ShouldContain("Unable to start testhost");
        (startupFailure.CoverageIssue).ShouldContain("net8.0");

        // Mid-run host crash (non-zero exit with only passing tests in TRX) flags Crashed + CoverageIssue.
        var midRunCrash = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net8.0", multiTargeted: true, exitCode: -1, targetSuites: [passedSuite], targetStderr: [], trxParseError: null);
        (midRunCrash.Crashed).ShouldBeTrue();
        (midRunCrash.RunnerError).ShouldNotBeNull();
        (midRunCrash.CoverageIssue).ShouldNotBeNull();

        // Unreadable TRX flags Crashed + CoverageIssue even on exit code 0.
        var badTrx = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net10.0", multiTargeted: true, exitCode: 0, targetSuites: [], targetStderr: [], trxParseError: "Invalid XML");
        (badTrx.Crashed).ShouldBeTrue();
        (badTrx.RunnerError).ShouldContain("Invalid XML");
        (badTrx.CoverageIssue).ShouldContain("net10.0");

        // Valid empty filtered run (exit code 0, no suites, no stderr, no TRX error) is NOT a crash.
        var emptyFilter = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net10.0", multiTargeted: true, exitCode: 0, targetSuites: [], targetStderr: [], trxParseError: null);
        (emptyFilter.Crashed).ShouldBeFalse();
        (emptyFilter.RunnerError).ShouldBeNull();
        (emptyFilter.CoverageIssue).ShouldBeNull();

        // Normal failing test run (exit code 1 with a Failed test in TRX) is NOT a crash.
        var normalFailure = TestProcessRunner.EvaluateShadowTargetOutcome(
            "net10.0", multiTargeted: false, exitCode: 1, targetSuites: [failedSuite], targetStderr: [], trxParseError: null);
        (normalFailure.Crashed).ShouldBeFalse();
        (normalFailure.RunnerError).ShouldBeNull();
        (normalFailure.CoverageIssue).ShouldBeNull();
    }
}
