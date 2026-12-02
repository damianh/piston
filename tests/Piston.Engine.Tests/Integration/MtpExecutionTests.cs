// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Coverage;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Integration;

/// <summary>
/// End-to-end integration test for MTP v2 test execution via
/// <see cref="MtpTestProcessRunner"/>. Creates a minimal xUnit v3 project in a temp
/// directory with a <c>global.json</c> that enables MTP mode for <c>dotnet test</c>,
/// builds it, and verifies that the runner returns correctly parsed results
/// for both passing and failing tests.
/// </summary>
/// <remarks>
/// The test project uses explicit package versions and lives outside the repo root so
/// it does not inherit the solution's <c>Directory.Packages.props</c> (which does not
/// include xUnit v3 or MTP packages). If packages cannot be restored (e.g. offline
/// CI environment), existing tests return early; the coverage-attribution tests report a skip.
/// </remarks>
public sealed class MtpExecutionTests : IAsyncLifetime
{
    private string _root = string.Empty;
    private string _testCsproj = string.Empty;
    private bool _restored;
    private bool _available;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("piston-mtp-e2e-").FullName;

        // global.json to enable MTP mode for dotnet test
        await File.WriteAllTextAsync(Path.Combine(_root, "global.json"), """
            {
              "test": {
                "runner": "Microsoft.Testing.Platform"
              }
            }
            """);

        _testCsproj = Path.Combine(_root, "MtpE2E.csproj");
        await File.WriteAllTextAsync(_testCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <OutputType>Exe</OutputType>
                <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
                <NoWarn>$(NoWarn);NU1507</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="xunit.v3.mtp-v2" Version="4.0.2" />
                <PackageReference Include="Microsoft.Testing.Extensions.CodeCoverage" Version="18.12.0" />
              </ItemGroup>
              <ItemGroup>
                <ProjectReference Include="Lib/Lib.csproj" />
                <Compile Remove="Lib/**/*.cs" />
              </ItemGroup>
            </Project>
            """);

        var library = Directory.CreateDirectory(Path.Combine(_root, "Lib")).FullName;
        await File.WriteAllTextAsync(Path.Combine(library, "Lib.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(library, "CoveredCode.cs"), """
            namespace MtpE2E.Library;

            public static class CoveredCode
            {
                public static int Passing()
                {
                    return 11;
                }

                public static int Failing()
                {
                    return 22;
                }

                public static int Select(bool first)
                {
                    if (first)
                    {
                        return 11;
                    }

                    return 22;
                }
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(_root, "Tests.cs"), """
            namespace MtpE2E;

            internal static class LaunchDirectory
            {
                internal static string Value = "";

                // Runs before the test framework starts (and may change the current directory).
                [System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Capture() => Value = System.Environment.CurrentDirectory;
            }

            public class SampleTests
            {
                [Xunit.Fact]
                public async System.Threading.Tasks.Task PassingTest()
                {
                    Xunit.TestContext.Current.TestOutputHelper?.WriteLine("hello from PassingTest");
                    Xunit.Assert.Equal(11, MtpE2E.Library.CoveredCode.Passing());
                    Xunit.Assert.Equal(11, MtpE2E.Library.CoveredCode.Select(true));

                    var gate = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.AppContext.BaseDirectory, "../../../progress-gate"));
                    while (System.IO.File.Exists(gate))
                    {
                        await System.Threading.Tasks.Task.Delay(50, Xunit.TestContext.Current.CancellationToken);
                    }

                    // Server mode and dotnet test must both start the app in the solution directory, so
                    // solution-relative paths resolve identically on either path.
                    if (!System.IO.File.Exists(System.IO.Path.Combine(LaunchDirectory.Value, "global.json")))
                    {
                        throw new System.InvalidOperationException($"Started in {LaunchDirectory.Value}, not the solution directory.");
                    }
                }
            }

            public class FailingTests
            {
                [Xunit.Fact]
                public void FailingTest()
                {
                    Xunit.Assert.Equal(22, MtpE2E.Library.CoveredCode.Failing());
                    Xunit.Assert.Equal(22, MtpE2E.Library.CoveredCode.Select(false));
                    throw new System.InvalidOperationException("expected failure");
                }
            }
            """);

        // Restore packages; skip test gracefully if packages are unavailable.
        if (!await TryRunDotnetAsync("restore", _root))
        {
            _available = false;
            return;
        }

        _restored = true;
        if (!await TryRunDotnetAsync("build --configuration Debug --no-restore", _root))
        {
            _available = false;
            return;
        }

        _available = true;
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
        return ValueTask.CompletedTask;
    }

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CoordinatedProject_DoesNotRetainAHost_AfterDiscoveryOrExecution()
    {
        (_available).ShouldBeTrue("The MTP fixture must restore and build.");
        await using var warmHosts = new MtpWarmHostPool();
        var app = Path.Combine(_root, "bin", "Debug", "net10.0", "MtpE2E.dll");
        var strategy = new MtpTestExecutionStrategy(
            _ => app, _root, warmHosts: warmHosts, requiresResources: _ => true);
        const string filter = "FullyQualifiedName=MtpE2E.SampleTests.PassingTest";

        var discovered = await strategy.DiscoverAsync(_testCsproj, filter, null, _ct);
        _ = (discovered).ShouldHaveSingleItem();
        (warmHosts.Count).ShouldBe(0);

        var result = await strategy.ExecuteAsync(new ProjectTestRequest(_testCsproj, filter, false), null, _ct);

        (result.RunnerError).ShouldBeNull();
        ((result.Suites.SelectMany(s => s.Tests)).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Passed);
        (warmHosts.Count).ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_ReturnsOnePassAndOneFail(bool serverMode)
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode, filter: null);

        (result).ShouldNotBeNull();
        (result.Crashed).ShouldBeFalse();

        var allTests = result.Suites.SelectMany(s => s.Tests).ToList();

        var passing = allTests.Where(t => t.Status == TestStatus.Passed).ToList();
        var failing = allTests.Where(t => t.Status == TestStatus.Failed).ToList();

        _ = (passing).ShouldHaveSingleItem();
        _ = (failing).ShouldHaveSingleItem();

        (passing).Any(t => t.FullyQualifiedName.Contains("PassingTest", StringComparison.Ordinal)).ShouldBeTrue();
        (failing).Any(t => t.FullyQualifiedName.Contains("FailingTest", StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_FailingTest_HasNonEmptyErrorMessage(bool serverMode)
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode, filter: null);

        var failing = result.Suites
            .SelectMany(s => s.Tests)
            .Single(t => t.Status == TestStatus.Failed);

        (failing.ErrorMessage).ShouldNotBeNull();
        (string.IsNullOrWhiteSpace(failing.ErrorMessage)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_AllTests_HaveNonNegativeDuration(bool serverMode)
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode, filter: null);

        var allTests = result.Suites.SelectMany(s => s.Tests).ToList();
        (allTests).ShouldNotBeEmpty();

        foreach (var test in allTests)
        {
            (test.Duration >= TimeSpan.Zero).ShouldBeTrue($"Expected non-negative duration for {test.FullyQualifiedName}");
        }
    }

    [Fact]
    public async Task RunAsync_ServerModeWithFilter_RunsOnlyMatchingTest()
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode: true, filter: "PassingTest");

        var test = (result.Suites.SelectMany(s => s.Tests)).ShouldHaveSingleItem();
        (test.FullyQualifiedName).Contains("PassingTest", StringComparison.Ordinal).ShouldBeTrue();
        (test.Status).ShouldBe(TestStatus.Passed);
    }

    [Fact]
    public async Task RunAsync_ServerModeFilterMatchingNothing_RunsNoTests()
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode: true, filter: "FullyQualifiedName=Nope");

        (result.Suites.SelectMany(s => s.Tests)).ShouldBeEmpty();
        (result.RunnerError).ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_ServerMode_StreamsProgressAndEndsWithNoRunningTests()
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var snapshots = new List<IReadOnlyList<TestResult>>();
        var suiteNames = new List<string>();
        var result = await MtpTestProcessRunner.RunAsync(
            projectPath: _testCsproj,
            appPath: AppPath,
            solutionDirectory: _root,
            filter: null,
            onProgress: suites =>
            {
                lock (snapshots)
                {
                    suiteNames.AddRange(suites.Select(s => s.Name));
                    snapshots.Add([.. suites.SelectMany(s => s.Tests)]);
                }
            },
            ct: CancellationToken.None);

        (result.Suites.SelectMany(s => s.Tests).Count()).ShouldBe(2);
        (snapshots).ShouldNotBeEmpty();
        foreach (var name in suiteNames)
{
    (name).ShouldBe("MtpE2E");
};
        foreach (var t in snapshots[^1])
{
    (t.Status).ShouldNotBe(TestStatus.Running);
};
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoverAsync_ListsTheSameNamesTheRunReports(bool serverMode)
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        (!serverMode || File.Exists(AppPath)).ShouldBeTrue($"Test app not found: {AppPath}");
        var partials = new List<int>();
        var discovered = await MtpTestProcessRunner.DiscoverAsync(
            _testCsproj, serverMode ? AppPath : null, _root, filter: null, tests => partials.Add(tests.Count), CancellationToken.None);
        var result = await RunAsync(serverMode, filter: null);

        (discovered.Count).ShouldBe(2);
        (partials).ShouldNotBeEmpty();
        foreach (var t in discovered)
{
    (t.Status).ShouldBe(TestStatus.NotRun);
};
        (discovered.Select(t => t.FullyQualifiedName).Order(StringComparer.Ordinal)).ShouldBe(result.Suites.SelectMany(s => s.Tests).Select(t => t.FullyQualifiedName).Order(StringComparer.Ordinal));

        var suite = (result.Suites).ShouldHaveSingleItem();
        (suite.Name).ShouldBe("MtpE2E");
    }

    [Fact]
    public async Task DiscoverAsync_ServerModeWithFilter_ListsOnlyMatchingTests()
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var discovered = await MtpTestProcessRunner.DiscoverAsync(
            _testCsproj, AppPath, _root, filter: "Name=FailingTest", onPartial: null, CancellationToken.None);

        var test = (discovered).ShouldHaveSingleItem();
        (test.FullyQualifiedName).Contains("FailingTest", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_CapturesTestOutput(bool serverMode)
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode, filter: null);

        var passing = result.Suites.SelectMany(s => s.Tests).Single(t => t.Status == TestStatus.Passed);
        (passing.Output).Contains("hello from PassingTest", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, "MTP server")]
    [InlineData(false, "MTP dotnet test")]
    public async Task RunAsync_AttachesTheRunLogToTheSuite(bool serverMode, string runner)
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode, filter: null);

        var log = (result.Suites).ShouldHaveSingleItem().ExecutionLog;
        (log).ShouldNotBeNull();
        (log.Runner).ShouldBe(runner);
        (log.ProjectPath).ShouldBe(_testCsproj);
        _ = (log.CompletedAt).ShouldNotBeNull();
        (log.Entries).Any(e => e.Message.Contains(_testCsproj, StringComparison.Ordinal)).ShouldBeTrue();
        if (!serverMode)
        {
            _ = (log.ExitCode).ShouldNotBeNull();
        }
    }

    [Theory]
    [InlineData(true, "MTP server")]
    [InlineData(false, "MTP dotnet test")]
    public async Task RunAsync_WithCoverage_WritesCoberturaReports(bool serverMode, string runner)
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        (MtpTestExecutionStrategy.HasCoverageExtension(AppPath)).ShouldBeTrue();
        var result = await RunAsync(serverMode, filter: null, MtpCoverage.Collect);
        try
        {
            (result.Suites.SelectMany(s => s.Tests).Count()).ShouldBe(2);
            ((result.Suites).ShouldHaveSingleItem().ExecutionLog!.Runner).ShouldBe(runner);
            var report = (result.CoverageReportPaths).ShouldHaveSingleItem();
            (await File.ReadAllTextAsync(report, _ct)).Contains("<coverage", StringComparison.Ordinal).ShouldBeTrue();
            var directory = (result.TemporaryDirectories).ShouldHaveSingleItem();
            (Path.GetRelativePath(directory, report).StartsWith("..", StringComparison.Ordinal)).ShouldBeFalse();
        }
        finally
        {
            foreach (var dir in result.TemporaryDirectories.Distinct())
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task MultiTargetCoverageProducesDistinctReportsAndFrameworkQualifiedResults()
    {
        Assert.SkipUnless(_restored, "MTP fixture packages could not be restored.");
        (_available).ShouldBeTrue("The MTP fixture must restore and build.");
        var runtimes = await TestProcess.RunDotnetResultAsync("--list-runtimes", _root);
        (runtimes.ExitCode == 0).ShouldBeTrue(runtimes.Output);
        Assert.SkipUnless(runtimes.Output.Split('\n')
            .Any(line => line.Contains("Microsoft.NETCore.App 9.", StringComparison.Ordinal)),
            "The .NET 9 runtime is not installed.");

        var libraryProject = Path.Combine(_root, "Lib", "Lib.csproj");
        foreach (var project in new[] { _testCsproj, libraryProject })
        {
            var content = await File.ReadAllTextAsync(project, _ct);
            await File.WriteAllTextAsync(project, content.Replace(
                "<TargetFramework>net10.0</TargetFramework>",
                "<TargetFrameworks>net9.0;net10.0</TargetFrameworks>",
                StringComparison.Ordinal), _ct);
        }

        var restore = await TestProcess.RunDotnetResultAsync("restore", _root);
        Assert.SkipUnless(restore.ExitCode == 0, $"Multi-target fixture restore failed: {restore.Output}");
        _ = await TestProcess.RunDotnetAsync("build --no-restore", _root);
        var runtimeProbe = await TestProcess.RunDotnetResultAsync(
            $"test --project \"{_testCsproj}\" --framework net9.0 --no-build --no-ansi --output Detailed", _root);
        Assert.SkipWhen(runtimeProbe.ExitCode == 150
            && runtimeProbe.Output.Contains("You must install or update .NET to run this application.", StringComparison.Ordinal),
            "The .NET 9 runtime is unavailable to the test host.");
        (runtimeProbe.ExitCode == 2 && runtimeProbe.Output.Contains("PassingTest", StringComparison.Ordinal)).ShouldBeTrue(runtimeProbe.Output);
        var outputs = new[]
        {
            Path.Combine(_root, "bin", "Debug", "net9.0", "MtpE2E.dll"),
            AppPath,
        };
        foreach (var output in outputs)
{
    (MtpTestExecutionStrategy.HasCoverageExtension(output)).ShouldBeTrue();
};
        var strategy = new MtpTestExecutionStrategy(_ => AppPath, _root,
            isMultiTargeted: _ => true,
            getMtpTargetOutputs: _ => [("net9.0", outputs[0]), ("net10.0", outputs[1])]);

        var snapshots = new ConcurrentQueue<IReadOnlyList<TestResult>>();
        var result = await strategy.ExecuteAsync(new ProjectTestRequest(_testCsproj, null, CollectCoverage: true),
            suites => snapshots.Enqueue(suites.SelectMany(suite => suite.Tests).ToArray()), _ct);
        var results = new List<ProjectTestResult> { result };
        try
        {
            (result.RunnerError is null).ShouldBeTrue($"{result.RunnerError}\n{string.Join("\n", result.Log!.Entries.Select(entry => entry.Message))}");
            (result.CoverageIssue).ShouldBeNull();
            (result.CoverageReportPaths.Count).ShouldBe(2);
            var tests = result.Suites.SelectMany(suite => suite.Tests).ToList();
            (tests.Count).ShouldBe(4);
            (tests.Select(test => test.TargetFramework).Distinct().Order(StringComparer.Ordinal)).ShouldBe(["net10.0", "net9.0"]);
            foreach (var framework in new[] { "net9.0", "net10.0" })
{
    {
                (tests).Any(test => test.TargetFramework == framework && test.Status == TestStatus.Passed).ShouldBeTrue();
                (tests).Any(test => test.TargetFramework == framework && test.Status == TestStatus.Failed).ShouldBeTrue();
            }
};
            (snapshots).Any(snapshot =>
                snapshot.Any(test => test.TargetFramework == "net9.0")
                && snapshot.Any(test => test.TargetFramework == "net10.0")).ShouldBeTrue();
            foreach (var report in result.CoverageReportPaths)
{
    {
                var coverage = new CoberturaParser().Parse(report);
                var source = Path.Combine(_root, "Lib", "CoveredCode.cs");
                var file = (coverage.Files).Where(file => file.FilePath == source).ShouldHaveSingleItem();
                (file.Lines).Any(line => line.BranchesTotal > 0).ShouldBeTrue();
            }
};

            var filtered = await strategy.ExecuteAsync(new ProjectTestRequest(
                _testCsproj, "FullyQualifiedName=MtpE2E.SampleTests.PassingTest", CollectCoverage: true), null, _ct);
            results.Add(filtered);
            (filtered.RunnerError is null).ShouldBeTrue($"{filtered.RunnerError}\n{string.Join("\n", filtered.Log!.Entries.Select(entry => entry.Message))}");
            (filtered.CoverageIssue).ShouldBeNull();
            (filtered.CoverageReportPaths.Count).ShouldBe(2);
            var filteredTests = filtered.Suites.SelectMany(suite => suite.Tests).ToList();
            (filteredTests.Count).ShouldBe(2);
            foreach (var test in filteredTests)
{
    (test.Status).ShouldBe(TestStatus.Passed);
};
            (filteredTests.Select(test => test.TargetFramework).Order(StringComparer.Ordinal)).ShouldBe(["net10.0", "net9.0"]);

            var projectContent = await File.ReadAllTextAsync(_testCsproj, _ct);
            var conditionalCollector = projectContent.Replace(
                """<PackageReference Include="Microsoft.Testing.Extensions.CodeCoverage" Version="18.12.0" />""",
                """<PackageReference Include="Microsoft.Testing.Extensions.CodeCoverage" Version="18.12.0" Condition="'$(TargetFramework)' == 'net10.0'" />""",
                StringComparison.Ordinal);
            (conditionalCollector).ShouldNotBe(projectContent);
            await File.WriteAllTextAsync(_testCsproj, conditionalCollector, _ct);
            _ = await TestProcess.RunDotnetAsync("restore", _root);
            _ = await TestProcess.RunDotnetAsync("build --no-restore", _root);
            File.Delete(Path.Combine(Path.GetDirectoryName(outputs[0])!, MtpTestExecutionStrategy.CoverageExtensionAssembly));
            (MtpTestExecutionStrategy.HasCoverageExtension(outputs[0])).ShouldBeFalse();
            (MtpTestExecutionStrategy.HasCoverageExtension(outputs[1])).ShouldBeTrue();

            var withoutCollector = await strategy.ExecuteAsync(new ProjectTestRequest(
                _testCsproj, "FullyQualifiedName=MtpE2E.SampleTests.PassingTest", CollectCoverage: true), null, _ct);
            (withoutCollector.RunnerError is null).ShouldBeTrue($"{withoutCollector.RunnerError}\n{string.Join("\n", withoutCollector.Log!.Entries.Select(entry => entry.Message))}");
            (withoutCollector.CoverageReportPaths).ShouldBeEmpty();
            (withoutCollector.CoverageIssue).Contains("coverage was skipped", StringComparison.Ordinal).ShouldBeTrue();
            var unmeasuredTests = withoutCollector.Suites.SelectMany(suite => suite.Tests).ToList();
            (unmeasuredTests.Count).ShouldBe(2);
            foreach (var test in unmeasuredTests)
{
    (test.Status).ShouldBe(TestStatus.Passed);
};
            (unmeasuredTests.Select(test => test.TargetFramework).Order(StringComparer.Ordinal)).ShouldBe(["net10.0", "net9.0"]);
        }
        finally
        {
            foreach (var dir in results.SelectMany(run => run.TemporaryDirectories).Distinct())
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task MultiTargetMissingAReportPreservesOtherFrameworkResults()
    {
        Assert.SkipUnless(_restored, "MTP fixture packages could not be restored.");
        (_available).ShouldBeTrue("The MTP fixture must restore and build.");
        var result = await MtpTestProcessRunner.RunAsync(
            _testCsproj, appPath: null, _root, "FullyQualifiedName=MtpE2E.SampleTests.PassingTest",
            onProgress: null, _ct, MtpCoverage.Collect, expectedCoverageReports: 2,
            targetOutputs: [("net10.0", AppPath), ("net9.0", Path.Combine(_root, "bin", "Debug", "net9.0", "MtpE2E.dll"))]);
        try
        {
            var tests = result.Suites.SelectMany(suite => suite.Tests).ToList();
            (tests.Count == 1).ShouldBeTrue($"{result.RunnerError}\n{string.Join("\n", result.Log!.Entries.Select(entry => entry.Message))}");
            var test = (tests).ShouldHaveSingleItem();
            (test.Status).ShouldBe(TestStatus.Passed);
            (test.TargetFramework).ShouldBe("net10.0");
            (result.RunnerError).ShouldNotBeNull();
            (result.RunnerError).Contains("net9.0", StringComparison.Ordinal).ShouldBeTrue();
            (result.CoverageIssue).Contains("no Cobertura coverage report for net9.0", StringComparison.Ordinal).ShouldBeTrue();
            var report = (result.CoverageReportPaths).ShouldHaveSingleItem();
            (File.Exists(report)).ShouldBeTrue();
            (result.Log!.Entries).Any(entry => entry.Message == "Running target framework net10.0").ShouldBeTrue();
            (result.Log.Entries).Any(entry => entry.Message == "Running target framework net9.0").ShouldBeTrue();
        }
        finally
        {
            foreach (var dir in result.TemporaryDirectories.Distinct())
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task DotnetTestFallbackParsesStdoutResults()
    {
        Assert.SkipUnless(_restored, "MTP fixture packages could not be restored.");
        (_available).ShouldBeTrue("The MTP fixture must restore and build.");
        var result = await MtpTestProcessRunner.RunAsync(
            _testCsproj, appPath: null, _root, "FullyQualifiedName=MtpE2E.SampleTests.PassingTest",
            onProgress: null, _ct);

        (result.RunnerError).ShouldBeNull();
        (result.Log!.ExitCode).ShouldBe(0);
        ((result.Suites.SelectMany(s => s.Tests)).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Passed);
    }

    [Fact]
    public async Task SequentialFilteredCoverage_ReusesDiscoveryAndKeepsReportsSeparate()
    {
        Assert.SkipUnless(_restored, "MTP fixture packages could not be restored.");
        (_available).ShouldBeTrue("The MTP fixture must restore and build.");
        var cache = new MtpDiscoveryCache();
        var strategy = new MtpTestExecutionStrategy(_ => AppPath, _root, discoveryCache: cache);
        const string passing = "FullyQualifiedName=MtpE2E.SampleTests.PassingTest";
        const string failing = "FullyQualifiedName=MtpE2E.FailingTests.FailingTest";
        var results = new List<ProjectTestResult>();
        try
        {
            var passResult = await strategy.ExecuteAsync(
                new ProjectTestRequest(_testCsproj, passing, true) { ReuseDiscovery = true }, null, _ct);
            results.Add(passResult);
            var failResult = await strategy.ExecuteAsync(
                new ProjectTestRequest(_testCsproj, failing, true) { ReuseDiscovery = true }, null, _ct);
            results.Add(failResult);

            var passed = (passResult.Suites.SelectMany(suite => suite.Tests)).ShouldHaveSingleItem();
            (passed.Status == TestStatus.Passed).ShouldBeTrue($"{passed.Status}: {passed.ErrorMessage}");
            ((failResult.Suites.SelectMany(suite => suite.Tests)).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);
            foreach (var result in new[] { passResult, failResult })
{
    {
                (result.RunnerError).ShouldBeNull();
                (result.Crashed).ShouldBeFalse();
                (result.Log!.Runner).ShouldBe("MTP server");
                _ = (result.CoverageReportPaths).ShouldHaveSingleItem();
            }
};
            (failResult.Log!.Entries).Any(entry => entry.Message.Contains("(cached discovery)", StringComparison.Ordinal)).ShouldBeTrue();

            var source = Path.Combine(_root, "Lib", "CoveredCode.cs");
            var lines = await File.ReadAllLinesAsync(source, _ct);
            var passLine = Array.FindIndex(lines, line => line.Contains("return 11;", StringComparison.Ordinal)) + 1;
            var failLine = Array.FindIndex(lines, line => line.Contains("return 22;", StringComparison.Ordinal)) + 1;
            (passLine > 0 && failLine > 0).ShouldBeTrue();

            var passHits = CoverageHits(passResult, source);
            var failHits = CoverageHits(failResult, source);
            var passReport = new CoberturaParser().Parse((passResult.CoverageReportPaths).ShouldHaveSingleItem());
            var libraryCoverage = (passReport.Files).Where(file => file.FilePath == source).ShouldHaveSingleItem();
            (libraryCoverage.Lines).Any(line => line.BranchesTotal > 0 && line.BranchesCovered > 0).ShouldBeTrue();
            (passHits).ShouldContain(passLine);
            (passHits).ShouldNotContain(failLine);
            (failHits).ShouldContain(failLine);
            (failHits).ShouldNotContain(passLine);

            var foreground = await strategy.ExecuteAsync(new ProjectTestRequest(_testCsproj, passing, false), null, _ct);
            (foreground.Log!.Entries).Any(entry => entry.Message.Contains("(cached discovery)", StringComparison.Ordinal)).ShouldBeFalse();
            var cachedRun = await strategy.ExecuteAsync(
                new ProjectTestRequest(_testCsproj, passing, false) { ReuseDiscovery = true }, null, _ct);
            (cachedRun.Log!.Entries).Any(entry => entry.Message.Contains("(cached discovery)", StringComparison.Ordinal)).ShouldBeTrue();
            var build = await new BuildService(warmHosts: null, discoveryCache: cache).BuildAsync(_testCsproj, _ct);
            (build.Status == BuildStatus.Succeeded).ShouldBeTrue(string.Join(Environment.NewLine, build.Errors));
            var afterBuild = await strategy.ExecuteAsync(
                new ProjectTestRequest(_testCsproj, passing, false) { ReuseDiscovery = true }, null, _ct);
            (afterBuild.Log!.Entries).Any(entry => entry.Message.Contains("(cached discovery)", StringComparison.Ordinal)).ShouldBeFalse();
            ((afterBuild.Suites.SelectMany(suite => suite.Tests)).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Passed);
        }
        finally
        {
            foreach (var dir in results.SelectMany(result => result.TemporaryDirectories).Distinct())
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task ParallelCoverageFromDifferentOutputs_RecordsOnlyEachProjectsHits()
    {
        Assert.SkipUnless(_restored, "MTP fixture packages could not be restored.");
        (_available).ShouldBeTrue("The MTP fixture must restore and build.");
        var otherRoot = Directory.CreateTempSubdirectory("piston-mtp-other-").FullName;
        var otherProject = Path.Combine(otherRoot, "OtherTests.csproj");
        var otherApp = Path.Combine(otherRoot, "bin", "Debug", "net10.0", "OtherTests.dll");
        var gate = Path.Combine(_root, "progress-gate");
        var tasks = new List<Task<ProjectTestResult>>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        try
        {
            var tests = System.Security.SecurityElement.Escape(Path.Combine(_root, "Tests.cs"));
            var library = System.Security.SecurityElement.Escape(Path.Combine(_root, "Lib", "Lib.csproj"));
            await File.WriteAllTextAsync(otherProject, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <OutputType>Exe</OutputType>
                    <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
                    <NoWarn>$(NoWarn);NU1507</NoWarn>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="xunit.v3.mtp-v2" Version="4.0.2" />
                    <PackageReference Include="Microsoft.Testing.Extensions.CodeCoverage" Version="18.12.0" />
                    <ProjectReference Include="{{library}}" />
                    <Compile Include="{{tests}}" Link="Tests.cs" />
                  </ItemGroup>
                </Project>
                """, _ct);
            (await TryRunDotnetAsync("restore", otherRoot)).ShouldBeTrue();
            (await TryRunDotnetAsync("build --configuration Debug --no-restore", otherRoot)).ShouldBeTrue();
            await File.WriteAllTextAsync(gate, "", _ct);

            var strategy = new MtpTestExecutionStrategy(
                project => project == otherProject ? otherApp : AppPath, _root);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var passTask = strategy.ExecuteAsync(
                new ProjectTestRequest(_testCsproj, "FullyQualifiedName=MtpE2E.SampleTests.PassingTest", true),
                suites =>
                {
                    if (suites.SelectMany(suite => suite.Tests).Any(test => test.Status == TestStatus.Running))
                    {
                        _ = started.TrySetResult();
                    }
                },
                stop.Token);
            tasks.Add(passTask);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60), _ct);

            var failTask = strategy.ExecuteAsync(
                new ProjectTestRequest(otherProject, "FullyQualifiedName=MtpE2E.FailingTests.FailingTest", true),
                null,
                stop.Token);
            tasks.Add(failTask);
            var failResult = await failTask.WaitAsync(TimeSpan.FromSeconds(60), _ct);
            (passTask.IsCompleted).ShouldBeFalse();
            File.Delete(gate);
            var passResult = await passTask.WaitAsync(TimeSpan.FromSeconds(60), _ct);

            var passed = (passResult.Suites.SelectMany(suite => suite.Tests)).ShouldHaveSingleItem();
            (passed.Status == TestStatus.Passed).ShouldBeTrue($"{passed.Status}: {passed.ErrorMessage}");
            ((failResult.Suites.SelectMany(suite => suite.Tests)).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);
            foreach (var result in new[] { passResult, failResult })
{
    {
                (result.RunnerError).ShouldBeNull();
                (result.Crashed).ShouldBeFalse();
                _ = (result.CoverageReportPaths).ShouldHaveSingleItem();
            }
};
            (failResult.CoverageReportPaths[0]).ShouldNotBe(passResult.CoverageReportPaths[0]);

            var source = Path.Combine(_root, "Lib", "CoveredCode.cs");
            var lines = await File.ReadAllLinesAsync(source, _ct);
            var passLine = Array.FindIndex(lines, line => line.Contains("return 11;", StringComparison.Ordinal)) + 1;
            var failLine = Array.FindIndex(lines, line => line.Contains("return 22;", StringComparison.Ordinal)) + 1;
            (passLine > 0 && failLine > 0).ShouldBeTrue();
            var passHits = CoverageHits(passResult, source);
            var failHits = CoverageHits(failResult, source);
            (passHits).ShouldContain(passLine);
            (passHits).ShouldNotContain(failLine);
            (failHits).ShouldContain(failLine);
            (failHits).ShouldNotContain(passLine);
        }
        finally
        {
            File.Delete(gate);
            await stop.CancelAsync();
            try
            {
                _ = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60), _ct);
            }
            finally
            {
                foreach (var task in tasks.Where(task => task.IsCompletedSuccessfully))
                {
                    var result = await task;
                    foreach (var dir in result.TemporaryDirectories.Distinct())
                    {
                        try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
                    }
                }

                try { Directory.Delete(otherRoot, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task ParallelCoverageFromSameOutputOnWindows_RecordsOnlyEachRunsHits()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(),
            "Concurrent same-output MTP dynamic code coverage is verified on Windows.");
        Assert.SkipUnless(_restored, "MTP fixture packages could not be restored.");
        (_available).ShouldBeTrue("The MTP fixture must restore and build.");
        var gate = Path.Combine(_root, "progress-gate");
        var tasks = new List<Task<ProjectTestResult>>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        try
        {
            await File.WriteAllTextAsync(gate, "", _ct);
            var strategy = new MtpTestExecutionStrategy(_ => AppPath, _root);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var passTask = strategy.ExecuteAsync(
                new ProjectTestRequest(_testCsproj, "FullyQualifiedName=MtpE2E.SampleTests.PassingTest", true),
                suites =>
                {
                    if (suites.SelectMany(suite => suite.Tests).Any(test => test.Status == TestStatus.Running))
                    {
                        _ = started.TrySetResult();
                    }
                },
                stop.Token);
            tasks.Add(passTask);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60), _ct);

            var failTask = strategy.ExecuteAsync(
                new ProjectTestRequest(_testCsproj, "FullyQualifiedName=MtpE2E.FailingTests.FailingTest", true),
                null,
                stop.Token);
            tasks.Add(failTask);
            var failResult = await failTask.WaitAsync(TimeSpan.FromSeconds(60), _ct);
            (passTask.IsCompleted).ShouldBeFalse();
            File.Delete(gate);
            var passResult = await passTask.WaitAsync(TimeSpan.FromSeconds(60), _ct);

            var passed = (passResult.Suites.SelectMany(suite => suite.Tests)).ShouldHaveSingleItem();
            (passed.Status == TestStatus.Passed).ShouldBeTrue($"{passed.Status}: {passed.ErrorMessage}");
            ((failResult.Suites.SelectMany(suite => suite.Tests)).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);
            foreach (var result in new[] { passResult, failResult })
{
    {
                (result.RunnerError).ShouldBeNull();
                (result.Crashed).ShouldBeFalse();
                _ = (result.CoverageReportPaths).ShouldHaveSingleItem();
            }
};
            (failResult.CoverageReportPaths[0]).ShouldNotBe(passResult.CoverageReportPaths[0]);

            var source = Path.Combine(_root, "Lib", "CoveredCode.cs");
            var lines = await File.ReadAllLinesAsync(source, _ct);
            var passLine = Array.FindIndex(lines, line => line.Contains("return 11;", StringComparison.Ordinal)) + 1;
            var failLine = Array.FindIndex(lines, line => line.Contains("return 22;", StringComparison.Ordinal)) + 1;
            (passLine > 0 && failLine > 0).ShouldBeTrue();
            var passHits = CoverageHits(passResult, source);
            var failHits = CoverageHits(failResult, source);
            (passHits).ShouldContain(passLine);
            (passHits).ShouldNotContain(failLine);
            (failHits).ShouldContain(failLine);
            (failHits).ShouldNotContain(passLine);
        }
        finally
        {
            if (File.Exists(gate))
            {
                File.Delete(gate);
            }

            await stop.CancelAsync();
            try
            {
                _ = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60), _ct);
            }
            finally
            {
                foreach (var task in tasks.Where(task => task.IsCompletedSuccessfully))
                {
                    var result = await task;
                    foreach (var dir in result.TemporaryDirectories.Distinct())
                    {
                        try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
                    }
                }
            }
        }
    }

    [Fact]
    public async Task RunAsync_WithCoverage_ServerModeStreamsProgress()
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var snapshots = new List<IReadOnlyList<TestResult>>();
        var partialResults = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = Path.Combine(_root, "progress-gate");
        await File.WriteAllTextAsync(gate, "", _ct);
        using var stopRun = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var runTask = MtpTestProcessRunner.RunAsync(
            projectPath: _testCsproj,
            appPath: AppPath,
            solutionDirectory: _root,
            filter: null,
            onProgress: suites =>
            {
                lock (snapshots)
                {
                    snapshots.Add([.. suites.SelectMany(s => s.Tests)]);
                    if (snapshots[^1].Any(t => t.Status == TestStatus.Running)
                        || snapshots[^1] is { Count: 1 } partial && partial[0].Status == TestStatus.Failed)
                    {
                        _ = partialResults.TrySetResult();
                    }
                }
            },
            ct: stopRun.Token,
            MtpCoverage.Collect);
        ProjectTestResult? result = null;
        try
        {
            await partialResults.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            (runTask.IsCompleted).ShouldBeFalse();
            File.Delete(gate);
            result = await runTask.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            ((result.Suites).ShouldHaveSingleItem().ExecutionLog!.Runner).ShouldBe("MTP server");
            (snapshots).Any(s => s.Any(t => t.Status == TestStatus.Running)
                || s.Count == 1 && s[0].Status == TestStatus.Failed).ShouldBeTrue();
            foreach (var t in snapshots[^1])
{
    (t.Status).ShouldNotBe(TestStatus.Running);
};
            _ = (result.CoverageReportPaths).ShouldHaveSingleItem();
        }
        finally
        {
            File.Delete(gate);
            await stopRun.CancelAsync();
            result ??= await runTask;
            foreach (var dir in result.TemporaryDirectories.Distinct())
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task RunAsync_CoverageExtensionMissing_RunsWithoutCoverageAndSaysWhy()
    {
        if (!_available)
        {
            return; // packages unavailable — skip gracefully
        }

        var result = await RunAsync(serverMode: true, filter: null, MtpCoverage.ExtensionMissing);

        (result.CoverageReportPaths).ShouldBeEmpty();
        (result.Suites.SelectMany(s => s.Tests).Count()).ShouldBe(2);
        (result.RunnerError).ShouldBeNull();
        (result.CoverageIssue).ShouldBe("The test app does not include Microsoft.Testing.Extensions.CodeCoverage.");
        ((result.Suites).ShouldHaveSingleItem().ExecutionLog!.Entries).Any(e => e.Message == result.CoverageIssue).ShouldBeTrue();
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private string AppPath => Path.Combine(_root, "bin", "Debug", "net10.0", "MtpE2E.dll");

    private static HashSet<int> CoverageHits(ProjectTestResult result, string source) => new CoberturaParser()
        .Parse((result.CoverageReportPaths).ShouldHaveSingleItem()).Files
        .Where(file => string.Equals(file.FilePath, source, StringComparison.OrdinalIgnoreCase))
        .SelectMany(file => file.Lines)
        .Where(line => line.HitCount > 0)
        .Select(line => line.LineNumber)
        .ToHashSet();

    // Server mode needs the built test app; without it the runner falls back to dotnet test.
    private Task<ProjectTestResult> RunAsync(bool serverMode, string? filter, MtpCoverage coverage = MtpCoverage.Off)
    {
        (!serverMode || File.Exists(AppPath)).ShouldBeTrue($"Test app not found: {AppPath}");
        return MtpTestProcessRunner.RunAsync(
            projectPath: _testCsproj,
            appPath: serverMode ? AppPath : null,
            solutionDirectory: _root,
            filter: filter,
            onProgress: null,
            ct: CancellationToken.None,
            coverage);
    }

    private static async Task<bool> TryRunDotnetAsync(string args, string workDir)
    {
        var result = await TestProcess.RunDotnetResultAsync(args, workDir);
        return result.ExitCode == 0;
    }
}
