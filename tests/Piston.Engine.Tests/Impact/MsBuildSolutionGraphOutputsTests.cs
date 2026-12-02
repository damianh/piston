// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Impact;

public sealed class MsBuildSolutionGraphOutputsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("piston-graph-outputs-").FullName;

    public MsBuildSolutionGraphOutputsTests() => MsBuildLocatorGuard.EnsureRegistered();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    [Fact]
    public void GetTestTargetOutputsAndClosureAssemblyNames_ResolveSingleAndMultiTargetProjects()
    {
        var sln = Path.Combine(_root, "Sample.slnx");
        var libDir = Directory.CreateDirectory(Path.Combine(_root, "Lib")).FullName;
        var vstestDir = Directory.CreateDirectory(Path.Combine(_root, "VsTests")).FullName;
        var multiDir = Directory.CreateDirectory(Path.Combine(_root, "MultiTests")).FullName;
        var runtimeDir = Directory.CreateDirectory(Path.Combine(_root, "Runtime")).FullName;

        File.WriteAllText(Path.Combine(libDir, "Lib.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(runtimeDir, "Piston.CoverageRuntime.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        var vstestCsproj = Path.Combine(vstestDir, "VsTests.csproj");
        File.WriteAllText(vstestCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Lib/Lib.csproj" />
                <ProjectReference Include="../Runtime/Piston.CoverageRuntime.csproj" ReferenceOutputAssembly="false" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(vstestDir, "RealTest.cs"), "class RealTest {}");
        var shadowDir = Directory.CreateDirectory(Path.Combine(vstestDir, "out", ".piston-cov-net10.0")).FullName;
        File.WriteAllText(Path.Combine(shadowDir, "ShadowIgnored.cs"), "class ShadowIgnored {}");

        var multiCsproj = Path.Combine(multiDir, "MultiTests.csproj");
        File.WriteAllText(multiCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net9.0;net10.0</TargetFrameworks>
                <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(sln, """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="Runtime/Piston.CoverageRuntime.csproj" />
              <Project Path="VsTests/VsTests.csproj" />
              <Project Path="MultiTests/MultiTests.csproj" />
            </Solution>
            """);

        var graph = new MsBuildSolutionGraph(sln);

        var singleOutputs = graph.GetTestTargetOutputs(vstestCsproj);
        var single = (singleOutputs).ShouldHaveSingleItem();
        (single.Framework).ShouldBe("net10.0");
        (single.OutputPath).EndsWith("VsTests.dll", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();

        var multiOutputs = graph.GetTestTargetOutputs(multiCsproj);
        (multiOutputs.Count).ShouldBe(2);
        (multiOutputs).Any(item => item.Framework == "net9.0" && item.OutputPath.EndsWith("MultiTests.dll", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();
        (multiOutputs).Any(item => item.Framework == "net10.0" && item.OutputPath.EndsWith("MultiTests.dll", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();

        var closure = graph.GetClosureAssemblyNames(vstestCsproj);
        (closure).ShouldContain("VsTests.dll");
        (closure).ShouldContain("Lib.dll");
        (closure).ShouldNotContain("Piston.CoverageRuntime.dll");

        var sources = graph.GetSourceFiles(vstestCsproj);
        _ = (sources).ShouldHaveSingleItem();
        (sources).Any(file => file.Contains(".piston-cov", StringComparison.Ordinal)).ShouldBeFalse();
    }

    [Fact]
    public void GetTestProjectFacts_ResolvesRunSettingsAndFlagsUnsupportedVsTestProperties()
    {
        var sln = Path.Combine(_root, "SettingsSample.slnx");
        var validDir = Directory.CreateDirectory(Path.Combine(_root, "ValidSettings")).FullName;
        var missingDir = Directory.CreateDirectory(Path.Combine(_root, "MissingSettings")).FullName;
        var cliDir = Directory.CreateDirectory(Path.Combine(_root, "CliSettings")).FullName;

        var runsettingsPath = Path.Combine(validDir, "custom.runsettings");
        File.WriteAllText(runsettingsPath, "<RunSettings />");

        var validCsproj = Path.Combine(validDir, "ValidSettings.csproj");
        File.WriteAllText(validCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
                <RunSettingsFilePath>custom.runsettings</RunSettingsFilePath>
              </PropertyGroup>
            </Project>
            """);

        var missingCsproj = Path.Combine(missingDir, "MissingSettings.csproj");
        File.WriteAllText(missingCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
                <RunSettingsFilePath>does-not-exist.runsettings</RunSettingsFilePath>
              </PropertyGroup>
            </Project>
            """);

        var cliCsproj = Path.Combine(cliDir, "CliSettings.csproj");
        File.WriteAllText(cliCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
                <VSTestCLIRunSettings>TestRunParameters.Parameter(name="k", value="v")</VSTestCLIRunSettings>
              </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(sln, """
            <Solution>
              <Project Path="ValidSettings/ValidSettings.csproj" />
              <Project Path="MissingSettings/MissingSettings.csproj" />
              <Project Path="CliSettings/CliSettings.csproj" />
            </Solution>
            """);

        var graph = new MsBuildSolutionGraph(sln);

        var validFacts = graph.GetTestProjectFacts(validCsproj);
        (validFacts).ShouldNotBeNull();
        (validFacts.HasUnsupportedVsTestProperties).ShouldBeFalse();
        validFacts.VsTestRunSettingsPath.Equals(Path.GetFullPath(runsettingsPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal).ShouldBeTrue();

        var missingFacts = graph.GetTestProjectFacts(missingCsproj);
        (missingFacts).ShouldNotBeNull();
        (missingFacts.HasUnsupportedVsTestProperties).ShouldBeTrue();
        (missingFacts.VsTestRunSettingsPath).ShouldBeNull();

        var cliFacts = graph.GetTestProjectFacts(cliCsproj);
        (cliFacts).ShouldNotBeNull();
        (cliFacts.HasUnsupportedVsTestProperties).ShouldBeTrue();
        (cliFacts.VsTestRunSettingsPath).ShouldBeNull();
    }
}
