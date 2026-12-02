// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using Piston.Engine;
using Piston.Hosting;
using Xunit;

namespace Piston.Tests;

public sealed class HostHelpersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("piston-config-test-").FullName;

    [Theory]
    [InlineData(".sln")]
    [InlineData(".slnx")]
    [InlineData(".slnf")]
    public void ExplicitArgumentWinsOverConfiguredSolution(string extension)
    {
        WriteConfig("missing.slnx");
        var explicitPath = WriteSolution("Explicit" + extension);

        var result = HostHelpers.ResolveSolution(new FileInfo(explicitPath), _root);

        Assert.Equal(explicitPath, result.SolutionPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfiguredSolutionWinsOverDiscoveryAndKeepsItsConfig(bool absolute)
    {
        _ = WriteSolution("Other.slnx");
        _ = WriteSolution("Another.sln");
        var configuredPath = WriteSolution(Path.Combine("nested", "Configured.slnx"));
        WriteConfig(absolute ? configuredPath : Path.GetRelativePath(_root, configuredPath));
        File.WriteAllText(Path.Combine(_root, "nested", ".piston.json"), """{"pipeName":"wrong-config"}""");

        var result = HostHelpers.ResolveSolution(null, _root);

        Assert.Equal(configuredPath, result.SolutionPath);
        Assert.Equal("configured-pipe", result.Config.PipeName);
        Assert.True(result.Config.Stdio);
    }

    [Fact]
    public void ConfiguredSolutionDoesNotRequireSolutionInCurrentDirectory()
    {
        var path = WriteSolution(Path.Combine("nested", "Configured.slnx"));
        WriteConfig("nested/Configured.slnx");

        Assert.Equal(path, HostHelpers.ResolveSolutionPath(null, _root));
    }

    [Fact]
    public void MissingConfiguredSolutionReportsConfigAndPathInsteadOfDiscovering()
    {
        _ = WriteSolution("Discovered.slnx");
        WriteConfig("nested/Missing.slnx");

        var error = Assert.Throws<InvalidOperationException>(() => HostHelpers.ResolveSolutionPath(null, _root));

        Assert.Contains(Path.Combine(_root, ".piston.json"), error.Message);
        Assert.Contains(Path.Combine(_root, "nested", "Missing.slnx"), error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Wrong.csproj")]
    public void InvalidConfiguredSolutionReportsConfig(string value)
    {
        _ = WriteSolution("Wrong.csproj");
        WriteConfig(value);

        var error = Assert.Throws<InvalidOperationException>(() => HostHelpers.ResolveSolutionPath(null, _root));

        Assert.Contains(".piston.json", error.Message);
    }

    [Fact]
    public void MalformedConfigReportsErrorRatherThanIgnoringSolution()
    {
        _ = WriteSolution("Discovered.slnx");
        File.WriteAllText(Path.Combine(_root, ".piston.json"), "{ malformed");

        var error = Assert.Throws<InvalidOperationException>(() => HostHelpers.ResolveSolutionPath(null, _root));

        Assert.Contains("Could not load configuration", error.Message);
        Assert.Contains(".piston.json", error.Message);
    }

    [Theory]
    [InlineData(".sln")]
    [InlineData(".slnx")]
    [InlineData(".slnf")]
    public void NoConfiguredSolutionFallsBackToUniqueDiscovery(string extension)
    {
        var path = WriteSolution("Discovered" + extension);
        File.WriteAllText(Path.Combine(_root, ".piston.json"), """{"debounceMs":500}""");

        var result = HostHelpers.ResolveSolution(null, _root);

        Assert.Equal(path, result.SolutionPath);
        Assert.Equal(500, result.Config.DebounceMs);
    }

    [Fact]
    public void NoConfigFallsBackToUniqueDiscovery()
    {
        var path = WriteSolution("Discovered.slnx");
        Assert.Equal(path, HostHelpers.ResolveSolutionPath(null, _root));
    }

    [Fact]
    public void WindowsExtendedPaths_NormalizeExplicitConfiguredAndDiscoveredSolutions()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = WriteSolution("App.slnx");
        var cwd = @"\\?\" + _root;
        Assert.Equal(path, HostHelpers.ResolveSolutionPath(new FileInfo(@"\\?\" + path)));
        Assert.Equal(path, HostHelpers.ResolveSolutionPath(null, cwd));
        _ = Directory.CreateDirectory(Path.Combine(_root, "nested", "inner"));
        WriteConfig(@"nested\inner\..\..\App.slnx");
        Assert.Equal(path, HostHelpers.ResolveSolutionPath(null, cwd));
        WriteConfig(@"\\?\" + path);
        Assert.Equal(path, HostHelpers.ResolveSolutionPath(null, cwd));
    }

    [Fact]
    public void DiscoveryStillRejectsMissingOrAmbiguousSolutions()
    {
        Assert.Contains("No .sln", Assert.Throws<InvalidOperationException>(
            () => HostHelpers.ResolveSolutionPath(null, _root)).Message);
        _ = WriteSolution("First.slnx");
        _ = WriteSolution("Second.sln");
        Assert.Contains("Multiple solution files", Assert.Throws<InvalidOperationException>(
            () => HostHelpers.ResolveSolutionPath(null, _root)).Message);
    }

    [Fact]
    public void InvalidExplicitArgumentDoesNotFallBackToConfig()
    {
        WriteConfig("Configured.slnx");
        _ = WriteSolution("Configured.slnx");
        Assert.Contains("Solution file not found", Assert.Throws<InvalidOperationException>(
            () => HostHelpers.ResolveSolutionPath(new FileInfo(Path.Combine(_root, "Missing.slnx")), _root)).Message);
        var wrongPath = WriteSolution("Wrong.csproj");
        Assert.Contains("Expected a .sln", Assert.Throws<InvalidOperationException>(
            () => HostHelpers.ResolveSolutionPath(new FileInfo(wrongPath), _root)).Message);
    }

    [Theory]
    [InlineData("""{"execution":{"memoryMb":2048}}""")]
    [InlineData("""{"Execution":{"MemoryMB":0}}""")]
    [InlineData("""{"execution":{"memoryMb":"invalid"}}""")]
    [InlineData("""{"execution":{"memoryMb":null}}""")]
    [InlineData("""{"execution":{"memoryMb":{"unexpected":1}}}""")]
    public void LegacyExecutionMemoryIsRejectedOnlyWhenStarting(string json)
    {
        var configPath = Path.Combine(_root, ".piston.json");
        File.WriteAllText(configPath, json);
        var solution = WriteSolution("App.slnx");
        var (resolved, config) = HostHelpers.ResolveSolution(new FileInfo(solution), _root);

        var ex = Assert.Throws<InvalidOperationException>(() => HostHelpers.BuildOptions(resolved, 0, null, false, 0, config));

        Assert.Contains("execution.memoryMb", ex.Message);
        Assert.Contains(configPath, ex.Message);
        Assert.Contains("Remove", ex.Message);
        Assert.Equal(json, File.ReadAllText(configPath));
    }

    [Fact]
    public void RemovingLegacyExecutionMemoryAllowsStartupOptions()
    {
        var configPath = Path.Combine(_root, ".piston.json");
        File.WriteAllText(configPath, """{"execution":{"memoryMb":2048}}""");
        var solution = WriteSolution("App.slnx");
        var config = HostHelpers.LoadConfig(_root);
        _ = Assert.Throws<InvalidOperationException>(() => HostHelpers.BuildOptions(solution, 0, null, false, 0, config));

        File.WriteAllText(configPath, "{}");
        var recovered = HostHelpers.LoadConfig(_root);
        Assert.Equal(solution, HostHelpers.BuildOptions(solution, 0, null, false, 0, recovered).SolutionPath);
    }

    [Fact]
    public void InaccessibleConfigIsReportedInsteadOfTreatedAsMissing()
    {
        var configPath = Path.Combine(_root, ".piston.json");
        _ = Directory.CreateDirectory(configPath);

        var error = Assert.Throws<InvalidOperationException>(() => HostHelpers.LoadConfig(_root));

        Assert.Contains(configPath, error.Message);
        Assert.Contains("Could not load configuration", error.Message);
    }

    [Fact]
    public void EngineOptionsEnableCoverageAndTestAttributionByDefault()
    {
        var options = new PistonOptions { SolutionPath = "/w/App.slnx" };

        Assert.True(options.CoverageEnabled);
        Assert.Equal(ImpactBackfillMode.Test, options.ImpactBackfill);
        Assert.Equal(0, options.BackfillConcurrency);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(true, null, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, null, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void CoverageCliOverridesConfigAndDefaultsOn(bool? configured, bool? cli, bool expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { CoverageEnabled = configured };

        var options = HostHelpers.BuildOptions("/w/App.slnx", 0, null, cli, 0, config);

        Assert.Equal(expected, options.CoverageEnabled);
        Assert.Equal(expected ? ImpactBackfillMode.Test : ImpactBackfillMode.Off, options.ImpactBackfill);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CoverageEnabledIsReadFromConfigFile(bool configured)
    {
        File.WriteAllText(Path.Combine(_root, ".piston.json"),
            $$"""{"coverageEnabled":{{configured.ToString().ToLowerInvariant()}}}""");

        var config = HostHelpers.LoadConfig(_root);
        var options = HostHelpers.BuildOptions("/w/App.slnx", 0, null, null, 0, config);

        Assert.Equal(configured, config.CoverageEnabled);
        Assert.Equal(configured, options.CoverageEnabled);
    }

    [Fact]
    public void BuildOptions_RequiresMcpTrustAndRecordsExplicitDaemonTrust()
    {
        var config = new Piston.Hosting.Configuration.PistonConfig();

        var mcp = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config, "mcp");
        var daemon = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config, "daemon");
        var embedded = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config);

        Assert.True(mcp.RequireTrust);
        Assert.False(mcp.TrustOnStart);
        Assert.False(daemon.RequireTrust);
        Assert.True(daemon.TrustOnStart);
        Assert.False(embedded.RequireTrust);
        Assert.False(embedded.TrustOnStart);
    }

    [Theory]
    [InlineData(null, true, ImpactBackfillMode.Test)]
    [InlineData("test", true, ImpactBackfillMode.Test)]
    [InlineData("class", true, ImpactBackfillMode.Class)]
    [InlineData("OFF", true, ImpactBackfillMode.Off)]
    [InlineData("class", false, ImpactBackfillMode.Off)]
    [InlineData("test", false, ImpactBackfillMode.Off)]
    [InlineData("off", false, ImpactBackfillMode.Off)]
    public void ImpactBackfillDefaultsToTestWhenCoverageIsEnabled(string? configured, bool coverage, ImpactBackfillMode expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { ImpactBackfill = configured };

        Assert.Equal(expected, HostHelpers.BuildOptions("/w/App.slnx", 0, null, coverage, 0, config).ImpactBackfill);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(6, 6)]
    public void BackfillParallelismIsReadFromConfig(int? configured, int expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { BackfillParallelism = configured };

        Assert.Equal(expected, HostHelpers.BuildOptions("/w/App.slnx", 0, null, true, 0, config).BackfillConcurrency);
    }

    [Fact]
    public void NegativeBackfillParallelismIsRejected()
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { BackfillParallelism = -1 };

        var ex = Assert.Throws<InvalidOperationException>(() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, true, 0, config));

        Assert.Contains("backfillParallelism", ex.Message);
    }

    [Theory]
    [InlineData("method")]
    [InlineData("2")]
    public void UnknownImpactBackfillIsRejected(string configured)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { ImpactBackfill = configured };

        var ex = Assert.Throws<InvalidOperationException>(() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, true, 0, config));

        Assert.Contains("impactBackfill", ex.Message);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("off", 0d)]
    [InlineData("0", 0d)]
    [InlineData("90", 90d)]
    public void HangThresholdIsDerivedUnlessConfigured(string? configured, double? expectedSeconds)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { HangThreshold = configured };

        var options = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config);

        Assert.Equal(expectedSeconds is { } s ? TimeSpan.FromSeconds(s) : null, options.HangThreshold);
    }

    [Fact]
    public void TestTimeoutComesFromTheProvider()
    {
        var options = HostHelpers.BuildOptions(
            "/w/App.slnx", 0, null, false, 0, new Piston.Hosting.Configuration.PistonConfig(),
            testTimeoutProvider: () => TimeSpan.FromMinutes(5));

        Assert.Equal(TimeSpan.FromMinutes(5), options.TestTimeoutProvider!());
    }

    [Fact]
    public void ConfiguredTestTimeoutIsIgnoredWithAWarning()
    {
        var warnings = new List<string>();
        var config = new Piston.Hosting.Configuration.PistonConfig { TestTimeout = "soon" };

        _ = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config, warn: warnings.Add);

        var warning = Assert.Single(warnings);
        Assert.Contains("testTimeout", warning);
        Assert.Contains("Settings", warning);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void HistoryIsOnUnlessConfiguredOff(bool? configured, bool expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { History = configured };

        Assert.Equal(expected, HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).HistoryEnabled);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ResultsArePersistedUnlessConfiguredOff(bool? configured, bool expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { PersistResults = configured };

        Assert.Equal(expected, HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).PersistResults);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(0, 0)]
    [InlineData(2, 2)]
    public void ExpressSlotsDefaultsAndOverrides(int? configured, int expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { ExpressSlots = configured };

        Assert.Equal(expected, HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).ExpressSlots);
    }

    [Fact]
    public void NegativeExpressSlotsAreRejected()
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { ExpressSlots = -1 };

        var error = Assert.Throws<InvalidOperationException>(() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config));
        Assert.Contains("expressSlots", error.Message);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    public void RetryFailuresIsOffUnlessConfigured(int? configured, int expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { RetryFailures = configured };

        Assert.Equal(expected, HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).RetryFailedTests);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void RetryFailuresOutOfRangeIsRejected(int configured)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { RetryFailures = configured };

        var ex = Assert.Throws<InvalidOperationException>(() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config));

        Assert.Contains("retryFailures", ex.Message);
    }

    [Fact]
    public void TestResourcesAreLoadedAndNormalized()
    {
        File.WriteAllText(Path.Combine(_root, ".piston.json"), """
            {
              "testResources": [
                { "projects": " tests/**/*.IntegrationTests.csproj ", "exclusive": ["Port:5432", "container:pg"], "isolation": "None" },
                { "projects": "tests/Unit.Tests.csproj", "containers": false }
              ]
            }
            """);

        var config = HostHelpers.LoadConfig(_root);
        var rules = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).TestResourceRules;

        Assert.Equal(2, rules.Count);
        Assert.Equal("tests/**/*.IntegrationTests.csproj", rules[0].Projects);
        Assert.Equal(["port:5432", "container:pg"], rules[0].Exclusive);
        Assert.Equal(Piston.Engine.Execution.TestResourceIsolation.None, rules[0].Isolation);
        Assert.Null(rules[0].Containers);
        Assert.Equal(false, rules[1].Containers);
        Assert.Empty(rules[1].Exclusive);
        Assert.Empty(HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, new()).TestResourceRules);
    }

    public static TheoryDataRow<string, string>[] MalformedTestResourceCases =>
    [
        new TheoryDataRow<string, string>("""{ "testResources": { "projects": "a" } }""", "expected an array").WithTestDisplayName("Object instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": "port:5432" }""", "expected an array").WithTestDisplayName("String instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": 42 }""", "expected an array").WithTestDisplayName("Number instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": true }""", "expected an array").WithTestDisplayName("Boolean instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a", "exclusive": "port:5432" } ] }""", "testResources[0].exclusive")
            .WithTestDisplayName("Exclusive string instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a", "exclusive": 5432 } ] }""", "testResources[0].exclusive")
            .WithTestDisplayName("Exclusive number instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a", "exclusive": true } ] }""", "testResources[0].exclusive")
            .WithTestDisplayName("Exclusive boolean instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a", "exclusive": { "port": 5432 } } ] }""", "testResources[0].exclusive")
            .WithTestDisplayName("Exclusive object instead of array"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a", "exclusiv": ["port:1"] } ] }""", "unknown property 'exclusiv'")
            .WithTestDisplayName("Unknown property"),
    ];

    [Theory]
    [MemberData(nameof(MalformedTestResourceCases))]
    public void MalformedTestResourcesAreRejectedOnLoad(string json, string expected)
    {
        File.WriteAllText(Path.Combine(_root, ".piston.json"), json);

        var ex = Assert.Throws<InvalidOperationException>(() => HostHelpers.LoadConfig(_root));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    public static TheoryDataRow<string, string>[] InvalidTestResourceCases =>
    [
        new TheoryDataRow<string, string>("""{ "testResources": [ { "exclusive": ["port:1"] } ] }""", "testResources[0]' in .piston.json: 'projects'")
            .WithTestDisplayName("Missing projects"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a", "exclusive": ["port:99999"] } ] }""", "testResources[0].exclusive")
            .WithTestDisplayName("Port out of range"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a", "exclusive": ["db"] } ] }""", "testResources[0].exclusive")
            .WithTestDisplayName("Malformed resource key"),
        new TheoryDataRow<string, string>("""{ "testResources": [ { "projects": "a" }, { "projects": "b", "isolation": "machine" } ] }""", "testResources[1].isolation")
            .WithTestDisplayName("Invalid isolation"),
    ];

    [Theory]
    [MemberData(nameof(InvalidTestResourceCases))]
    public void InvalidTestResourcesAreRejected(string json, string expected)
    {
        File.WriteAllText(Path.Combine(_root, ".piston.json"), json);
        var config = HostHelpers.LoadConfig(_root);

        var ex = Assert.Throws<InvalidOperationException>(() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    private string WriteSolution(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    private void WriteConfig(string solution) =>
        File.WriteAllText(Path.Combine(_root, ".piston.json"),
            JsonSerializer.Serialize(new { solution, pipeName = "configured-pipe", stdio = true }));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
