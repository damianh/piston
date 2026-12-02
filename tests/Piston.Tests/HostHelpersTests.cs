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

        (result.SolutionPath).ShouldBe(explicitPath);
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

        (result.SolutionPath).ShouldBe(configuredPath);
        (result.Config.PipeName).ShouldBe("configured-pipe");
        (result.Config.Stdio).ShouldBeTrue();
    }

    [Fact]
    public void ConfiguredSolutionDoesNotRequireSolutionInCurrentDirectory()
    {
        var path = WriteSolution(Path.Combine("nested", "Configured.slnx"));
        WriteConfig("nested/Configured.slnx");

        (HostHelpers.ResolveSolutionPath(null, _root)).ShouldBe(path);
    }

    [Fact]
    public void MissingConfiguredSolutionReportsConfigAndPathInsteadOfDiscovering()
    {
        _ = WriteSolution("Discovered.slnx");
        WriteConfig("nested/Missing.slnx");

        var error = (() => HostHelpers.ResolveSolutionPath(null, _root)).ShouldThrowExactly<InvalidOperationException>();

        (error.Message).ShouldContain(Path.Combine(_root, ".piston.json"));
        (error.Message).ShouldContain(Path.Combine(_root, "nested", "Missing.slnx"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Wrong.csproj")]
    public void InvalidConfiguredSolutionReportsConfig(string value)
    {
        _ = WriteSolution("Wrong.csproj");
        WriteConfig(value);

        var error = (() => HostHelpers.ResolveSolutionPath(null, _root)).ShouldThrowExactly<InvalidOperationException>();

        (error.Message).ShouldContain(".piston.json");
    }

    [Fact]
    public void MalformedConfigReportsErrorRatherThanIgnoringSolution()
    {
        _ = WriteSolution("Discovered.slnx");
        File.WriteAllText(Path.Combine(_root, ".piston.json"), "{ malformed");

        var error = (() => HostHelpers.ResolveSolutionPath(null, _root)).ShouldThrowExactly<InvalidOperationException>();

        (error.Message).ShouldContain("Could not load configuration");
        (error.Message).ShouldContain(".piston.json");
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

        (result.SolutionPath).ShouldBe(path);
        (result.Config.DebounceMs).ShouldBe(500);
    }

    [Fact]
    public void NoConfigFallsBackToUniqueDiscovery()
    {
        var path = WriteSolution("Discovered.slnx");
        (HostHelpers.ResolveSolutionPath(null, _root)).ShouldBe(path);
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
        (HostHelpers.ResolveSolutionPath(new FileInfo(@"\\?\" + path))).ShouldBe(path);
        (HostHelpers.ResolveSolutionPath(null, cwd)).ShouldBe(path);
        _ = Directory.CreateDirectory(Path.Combine(_root, "nested", "inner"));
        WriteConfig(@"nested\inner\..\..\App.slnx");
        (HostHelpers.ResolveSolutionPath(null, cwd)).ShouldBe(path);
        WriteConfig(@"\\?\" + path);
        (HostHelpers.ResolveSolutionPath(null, cwd)).ShouldBe(path);
    }

    [Fact]
    public void DiscoveryStillRejectsMissingOrAmbiguousSolutions()
    {
        ((() => HostHelpers.ResolveSolutionPath(null, _root)).ShouldThrowExactly<InvalidOperationException>().Message).ShouldContain("No .sln");
        _ = WriteSolution("First.slnx");
        _ = WriteSolution("Second.sln");
        ((() => HostHelpers.ResolveSolutionPath(null, _root)).ShouldThrowExactly<InvalidOperationException>().Message).ShouldContain("Multiple solution files");
    }

    [Fact]
    public void InvalidExplicitArgumentDoesNotFallBackToConfig()
    {
        WriteConfig("Configured.slnx");
        _ = WriteSolution("Configured.slnx");
        ((() => HostHelpers.ResolveSolutionPath(new FileInfo(Path.Combine(_root, "Missing.slnx")), _root)).ShouldThrowExactly<InvalidOperationException>().Message).ShouldContain("Solution file not found");
        var wrongPath = WriteSolution("Wrong.csproj");
        ((() => HostHelpers.ResolveSolutionPath(new FileInfo(wrongPath), _root)).ShouldThrowExactly<InvalidOperationException>().Message).ShouldContain("Expected a .sln");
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

        var ex = (() => HostHelpers.BuildOptions(resolved, 0, null, false, 0, config)).ShouldThrowExactly<InvalidOperationException>();

        (ex.Message).ShouldContain("execution.memoryMb");
        (ex.Message).ShouldContain(configPath);
        (ex.Message).ShouldContain("Remove");
        (File.ReadAllText(configPath)).ShouldBe(json);
    }

    [Fact]
    public void RemovingLegacyExecutionMemoryAllowsStartupOptions()
    {
        var configPath = Path.Combine(_root, ".piston.json");
        File.WriteAllText(configPath, """{"execution":{"memoryMb":2048}}""");
        var solution = WriteSolution("App.slnx");
        var config = HostHelpers.LoadConfig(_root);
        _ = (() => HostHelpers.BuildOptions(solution, 0, null, false, 0, config)).ShouldThrowExactly<InvalidOperationException>();

        File.WriteAllText(configPath, "{}");
        var recovered = HostHelpers.LoadConfig(_root);
        (HostHelpers.BuildOptions(solution, 0, null, false, 0, recovered).SolutionPath).ShouldBe(solution);
    }

    [Fact]
    public void InaccessibleConfigIsReportedInsteadOfTreatedAsMissing()
    {
        var configPath = Path.Combine(_root, ".piston.json");
        _ = Directory.CreateDirectory(configPath);

        var error = (() => HostHelpers.LoadConfig(_root)).ShouldThrowExactly<InvalidOperationException>();

        (error.Message).ShouldContain(configPath);
        (error.Message).ShouldContain("Could not load configuration");
    }

    [Fact]
    public void EngineOptionsEnableCoverageAndTestAttributionByDefault()
    {
        var options = new PistonOptions { SolutionPath = "/w/App.slnx" };

        (options.CoverageEnabled).ShouldBeTrue();
        (options.ImpactBackfill).ShouldBe(ImpactBackfillMode.Test);
        (options.BackfillConcurrency).ShouldBe(0);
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

        (options.CoverageEnabled).ShouldBe(expected);
        (options.ImpactBackfill).ShouldBe(expected ? ImpactBackfillMode.Test : ImpactBackfillMode.Off);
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

        (config.CoverageEnabled).ShouldBe(configured);
        (options.CoverageEnabled).ShouldBe(configured);
    }

    [Fact]
    public void BuildOptions_RequiresMcpTrustAndRecordsExplicitDaemonTrust()
    {
        var config = new Piston.Hosting.Configuration.PistonConfig();

        var mcp = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config, "mcp");
        var daemon = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config, "daemon");
        var embedded = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config);

        (mcp.RequireTrust).ShouldBeTrue();
        (mcp.TrustOnStart).ShouldBeFalse();
        (daemon.RequireTrust).ShouldBeFalse();
        (daemon.TrustOnStart).ShouldBeTrue();
        (embedded.RequireTrust).ShouldBeFalse();
        (embedded.TrustOnStart).ShouldBeFalse();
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

        (HostHelpers.BuildOptions("/w/App.slnx", 0, null, coverage, 0, config).ImpactBackfill).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(6, 6)]
    public void BackfillParallelismIsReadFromConfig(int? configured, int expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { BackfillParallelism = configured };

        (HostHelpers.BuildOptions("/w/App.slnx", 0, null, true, 0, config).BackfillConcurrency).ShouldBe(expected);
    }

    [Fact]
    public void NegativeBackfillParallelismIsRejected()
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { BackfillParallelism = -1 };

        var ex = (() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, true, 0, config)).ShouldThrowExactly<InvalidOperationException>();

        (ex.Message).ShouldContain("backfillParallelism");
    }

    [Theory]
    [InlineData("method")]
    [InlineData("2")]
    public void UnknownImpactBackfillIsRejected(string configured)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { ImpactBackfill = configured };

        var ex = (() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, true, 0, config)).ShouldThrowExactly<InvalidOperationException>();

        (ex.Message).ShouldContain("impactBackfill");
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

        (options.HangThreshold).ShouldBe(expectedSeconds is { } s ? TimeSpan.FromSeconds(s) : null);
    }

    [Fact]
    public void TestTimeoutComesFromTheProvider()
    {
        var options = HostHelpers.BuildOptions(
            "/w/App.slnx", 0, null, false, 0, new Piston.Hosting.Configuration.PistonConfig(),
            testTimeoutProvider: () => TimeSpan.FromMinutes(5));

        (options.TestTimeoutProvider!()).ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void ConfiguredTestTimeoutIsIgnoredWithAWarning()
    {
        var warnings = new List<string>();
        var config = new Piston.Hosting.Configuration.PistonConfig { TestTimeout = "soon" };

        _ = HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config, warn: warnings.Add);

        var warning = (warnings).ShouldHaveSingleItem();
        (warning).ShouldContain("testTimeout");
        (warning).ShouldContain("Settings");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void HistoryIsOnUnlessConfiguredOff(bool? configured, bool expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { History = configured };

        (HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).HistoryEnabled).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ResultsArePersistedUnlessConfiguredOff(bool? configured, bool expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { PersistResults = configured };

        (HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).PersistResults).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(0, 0)]
    [InlineData(2, 2)]
    public void ExpressSlotsDefaultsAndOverrides(int? configured, int expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { ExpressSlots = configured };

        (HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).ExpressSlots).ShouldBe(expected);
    }

    [Fact]
    public void NegativeExpressSlotsAreRejected()
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { ExpressSlots = -1 };

        var error = (() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config)).ShouldThrowExactly<InvalidOperationException>();
        (error.Message).ShouldContain("expressSlots");
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    public void RetryFailuresIsOffUnlessConfigured(int? configured, int expected)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { RetryFailures = configured };

        (HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config).RetryFailedTests).ShouldBe(expected);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void RetryFailuresOutOfRangeIsRejected(int configured)
    {
        var config = new Piston.Hosting.Configuration.PistonConfig { RetryFailures = configured };

        var ex = (() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config)).ShouldThrowExactly<InvalidOperationException>();

        (ex.Message).ShouldContain("retryFailures");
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

        (rules.Count).ShouldBe(2);
        (rules[0].Projects).ShouldBe("tests/**/*.IntegrationTests.csproj");
        (rules[0].Exclusive).ShouldBe(["port:5432", "container:pg"]);
        (rules[0].Isolation).ShouldBe(Piston.Engine.Execution.TestResourceIsolation.None);
        (rules[0].Containers).ShouldBeNull();
        (rules[1].Containers).ShouldBe(false);
        (rules[1].Exclusive).ShouldBeEmpty();
        (HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, new()).TestResourceRules).ShouldBeEmpty();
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

        var ex = (() => HostHelpers.LoadConfig(_root)).ShouldThrowExactly<InvalidOperationException>();

        (ex.Message).Contains(expected, StringComparison.Ordinal).ShouldBeTrue();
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

        var ex = (() => HostHelpers.BuildOptions("/w/App.slnx", 0, null, false, 0, config)).ShouldThrowExactly<InvalidOperationException>();

        (ex.Message).Contains(expected, StringComparison.Ordinal).ShouldBeTrue();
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
