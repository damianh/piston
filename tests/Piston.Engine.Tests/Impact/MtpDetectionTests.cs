// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Impact;

/// <summary>
/// Integration tests for MTP v2 project detection in <see cref="MsBuildSolutionGraph"/>.
/// Verifies that each MSBuild property / PackageReference used by MTP-enabled frameworks
/// is correctly detected during graph construction.
/// </summary>
public sealed class MtpDetectionTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private string _root = string.Empty;
    private string _slnPath = string.Empty;
    private string _mtpCsproj = string.Empty;
    private string _vsTestCsproj = string.Empty;
    private string _libCsproj = string.Empty;

    public async ValueTask InitializeAsync()
    {
        MsBuildLocatorGuard.EnsureRegistered();

        _root = Directory.CreateTempSubdirectory("piston-mtp-detection-").FullName;

        var mtpDir = Directory.CreateDirectory(Path.Combine(_root, "MtpProject")).FullName;
        var vsTestDir = Directory.CreateDirectory(Path.Combine(_root, "VsTestProject")).FullName;
        var libDir = Directory.CreateDirectory(Path.Combine(_root, "Lib")).FullName;

        _mtpCsproj = Path.Combine(mtpDir, "MtpProject.csproj");
        _vsTestCsproj = Path.Combine(vsTestDir, "VsTestProject.csproj");
        _libCsproj = Path.Combine(libDir, "Lib.csproj");

        // Lib: plain class library, not a test project
        await File.WriteAllTextAsync(_libCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(libDir, "Code.cs"), "namespace Lib; public class Code {}");

        // VsTestProject: standard VSTest project
        await File.WriteAllTextAsync(_vsTestCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.12.0" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(vsTestDir, "Tests.cs"),
            "namespace VsTestProject; public class Tests {}");

        // MtpProject: placeholder; actual content set per-test in helpers below
        await File.WriteAllTextAsync(_mtpCsproj, BuildMtpCsproj("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>"));
        await File.WriteAllTextAsync(Path.Combine(mtpDir, "Tests.cs"),
            "namespace MtpProject; public class Tests {}");

        _slnPath = Path.Combine(_root, "Test.slnx");
        await WriteSolution();
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
        return ValueTask.CompletedTask;
    }

    // ── Tests ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task IsMtpProject_IsTestingPlatformApplication_ReturnsTrue()
    {
        await SetMtpProjectContent("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.IsMtpProject(_mtpCsproj)).ShouldBeTrue();
    }

    [Fact]
    public async Task IsMtpProject_EnableMSTestRunner_ReturnsTrue()
    {
        await SetMtpProjectContent("<EnableMSTestRunner>true</EnableMSTestRunner>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.IsMtpProject(_mtpCsproj)).ShouldBeTrue();
    }

    [Fact]
    public async Task IsMtpProject_UseMicrosoftTestingPlatformRunner_ReturnsTrue()
    {
        await SetMtpProjectContent("<UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.IsMtpProject(_mtpCsproj)).ShouldBeTrue();
    }

    [Fact]
    public async Task IsMtpProject_EnableNUnitRunner_ReturnsTrue()
    {
        await SetMtpProjectContent("<EnableNUnitRunner>true</EnableNUnitRunner>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.IsMtpProject(_mtpCsproj)).ShouldBeTrue();
    }

    [Fact]
    public async Task IsMtpProject_MicrosoftTestingPlatformPackageReference_ReturnsTrue()
    {
        await SetMtpProjectContent(null, packageRef: "Microsoft.Testing.Platform");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.IsMtpProject(_mtpCsproj)).ShouldBeTrue();
    }

    [Fact]
    public async Task IsMtpProject_VsTestProject_ReturnsFalse()
    {
        await SetMtpProjectContent("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.IsMtpProject(_vsTestCsproj)).ShouldBeFalse();
    }

    [Fact]
    public async Task IsMtpProject_PlainLibrary_ReturnsFalse()
    {
        await SetMtpProjectContent("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.IsMtpProject(_libCsproj)).ShouldBeFalse();
    }

    [Fact]
    public async Task GetMtpOutputPath_MtpProject_ReturnsNonNullPath()
    {
        await SetMtpProjectContent("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        var path = sut.GetMtpOutputPath(_mtpCsproj);
        (path).ShouldNotBeNull();
        (path).EndsWith(".dll", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
    }

    [Fact]
    public async Task GetMtpOutputPath_VsTestProject_ReturnsNull()
    {
        await SetMtpProjectContent("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        (sut.GetMtpOutputPath(_vsTestCsproj)).ShouldBeNull();
    }

    [Fact]
    public async Task GetMtpOutputPath_IsFullPath()
    {
        await SetMtpProjectContent("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>");
        var sut = new MsBuildSolutionGraph(_slnPath);
        var path = sut.GetMtpOutputPath(_mtpCsproj);
        (path).ShouldNotBeNull();
        (Path.IsPathRooted(path)).ShouldBeTrue("MTP output path should be a full (rooted) path");
    }

    [Fact]
    public async Task IsMultiTargeted_ReflectsTargetFrameworks()
    {
        await SetMtpProjectContent("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>");
        (new MsBuildSolutionGraph(_slnPath).IsMultiTargeted(_mtpCsproj)).ShouldBeFalse();

        await File.WriteAllTextAsync(_mtpCsproj, BuildMtpCsproj("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>")
            .Replace("<TargetFramework>net10.0</TargetFramework>", "<TargetFrameworks>net10.0;net9.0</TargetFrameworks>", StringComparison.Ordinal), _ct);
        var sut = new MsBuildSolutionGraph(_slnPath);

        (sut.IsMultiTargeted(_mtpCsproj)).ShouldBeTrue();
        (sut.IsMtpProject(_mtpCsproj)).ShouldBeTrue();
        (sut.IsMultiTargeted(_libCsproj)).ShouldBeFalse();
    }

    [Fact]
    public async Task GetMtpTargetOutputs_MultiTarget_ReturnsEveryFrameworkOutput()
    {
        await File.WriteAllTextAsync(_mtpCsproj,
            BuildMtpCsproj("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>")
                .Replace("<TargetFramework>net10.0</TargetFramework>",
                    "<TargetFrameworks>net8.0;net9.0;net10.0</TargetFrameworks>", StringComparison.Ordinal), _ct);
        var graph = new MsBuildSolutionGraph(_slnPath);
        var outputRoot = Path.Combine(Path.GetDirectoryName(_mtpCsproj)!, "bin", "Debug");

        (graph.IsMultiTargeted(_mtpCsproj)).ShouldBeTrue();
        (graph.GetTargetFrameworkCount(_mtpCsproj)).ShouldBe(3);
        (graph.GetTargetFrameworkCount(_vsTestCsproj)).ShouldBe(1);
        (graph.GetTargetFrameworkCount(Path.Combine(_root, "Unknown.csproj"))).ShouldBe(0);
        _ = (graph.AllProjectPaths).Where(path => path == _mtpCsproj).ShouldHaveSingleItem();
        _ = (graph.TestProjectPaths).Where(path => path == _mtpCsproj).ShouldHaveSingleItem();
        (graph.GetMtpTargetOutputs(_mtpCsproj)).ShouldBe(new[] { "net8.0", "net9.0", "net10.0" }
                .Select(framework => (framework, Path.Combine(outputRoot, framework, "MtpProject.dll"))));
    }

    [Fact]
    public async Task GetMtpTargetOutputs_UsesEvaluatedCustomOutputPaths()
    {
        const string properties = """
            <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
            <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
            <OutputPath Condition="'$(TargetFramework)' == 'net9.0'">$(MSBuildProjectDirectory)/custom/older/</OutputPath>
            <OutputPath Condition="'$(TargetFramework)' == 'net10.0'">$(MSBuildProjectDirectory)/custom/newer/</OutputPath>
            """;
        await File.WriteAllTextAsync(_mtpCsproj, BuildMtpCsproj(properties)
            .Replace("<TargetFramework>net10.0</TargetFramework>",
                "<TargetFrameworks>net9.0;net10.0</TargetFrameworks>", StringComparison.Ordinal), _ct);
        var graph = new MsBuildSolutionGraph(_slnPath);
        var projectDirectory = Path.GetDirectoryName(_mtpCsproj)!;

        (graph.GetMtpTargetOutputs(_mtpCsproj)).ShouldBe([("net9.0", Path.Combine(projectDirectory, "custom", "older", "MtpProject.dll")),
                ("net10.0", Path.Combine(projectDirectory, "custom", "newer", "MtpProject.dll"))]);
    }

    [Theory]
    [InlineData("non-mtp-target")]
    [InlineData("shared-output")]
    public async Task GetMtpTargetOutputs_IncompleteOrAmbiguousTargetsReturnNoVerifiedSet(string scenario)
    {
        var marker = scenario == "non-mtp-target"
            ? """<IsTestingPlatformApplication Condition="'$(TargetFramework)' == 'net10.0'">true</IsTestingPlatformApplication>"""
            : "<IsTestingPlatformApplication>true</IsTestingPlatformApplication><AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>";
        await File.WriteAllTextAsync(_mtpCsproj, BuildMtpCsproj(marker)
            .Replace("<TargetFramework>net10.0</TargetFramework>",
                "<TargetFrameworks>net9.0;net10.0</TargetFrameworks>", StringComparison.Ordinal), _ct);
        var graph = new MsBuildSolutionGraph(_slnPath);

        (graph.IsMtpProject(_mtpCsproj)).ShouldBeTrue();
        (graph.IsMultiTargeted(_mtpCsproj)).ShouldBeTrue();
        (graph.GetTargetFrameworkCount(_mtpCsproj)).ShouldBe(2);
        (graph.GetMtpTargetOutputs(_mtpCsproj)).ShouldBeEmpty();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task SetMtpProjectContent(string? property, string? packageRef = null)
    {
        var content = BuildMtpCsproj(property, packageRef);
        await File.WriteAllTextAsync(_mtpCsproj, content);
        // Re-write solution to ensure it picks up the updated project
        await WriteSolution();
    }

    private Task WriteSolution() =>
        File.WriteAllTextAsync(_slnPath, $"""
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="VsTestProject/VsTestProject.csproj" />
              <Project Path="MtpProject/MtpProject.csproj" />
            </Solution>
            """);

    private static string BuildMtpCsproj(string? property, string? packageRef = null)
    {
        var propBlock = property is not null ? $"    {property}" : string.Empty;
        var pkgBlock = packageRef is not null
            ? $"""
              <ItemGroup>
                <PackageReference Include="{packageRef}" Version="1.0.0" />
              </ItemGroup>
            """
            : string.Empty;

        return $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
            {propBlock}
              </PropertyGroup>
            {pkgBlock}
            </Project>
            """;
    }
}
