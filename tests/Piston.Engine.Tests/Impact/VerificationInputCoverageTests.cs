// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using Microsoft.Build.Construction;
using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Impact;

public sealed class VerificationInputCoverageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("piston-input-coverage-").FullName;
    private readonly string _solution;
    private readonly string _project;

    public VerificationInputCoverageTests()
    {
        MsBuildLocatorGuard.EnsureRegistered();
        var directory = Directory.CreateDirectory(Path.Combine(_root, "solution")).FullName;
        _solution = Path.Combine(directory, "Test.slnx");
        _project = Path.Combine(directory, "Test.csproj");
        File.WriteAllText(_solution, """<Solution><Project Path="Test.csproj" /></Solution>""");
        File.WriteAllText(Path.Combine(directory, "Test.cs"), "class Test {}");
        File.WriteAllText(Path.Combine(directory, ".editorconfig"), "root = true\n");
        WriteProject("");
    }

    private void WriteProject(string extra) => File.WriteAllText(_project, $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
          {{extra}}
        </Project>
        """);

    [Fact]
    public void InTreeInputsAndSdkImportsAreCovered()
    {
        var issue = new MsBuildSolutionGraph(_solution).VerificationCoverageIssue;
        (issue is null).ShouldBeTrue(issue);
    }

    [Fact]
    public void ProjectReferenceOutsideSolutionIsNotCovered()
    {
        File.WriteAllText(Path.Combine(_root, "External.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteProject("""<ItemGroup><ProjectReference Include="../External.csproj" /></ItemGroup>""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("outside the source fingerprint");
    }

    [Fact]
    public void ExternalImportIncludingTransitiveImportIsNotCovered()
    {
        File.WriteAllText(Path.Combine(_root, "External.targets"), "<Project />");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_project)!, "InTree.targets"),
            """<Project><Import Project="../External.targets" /></Project>""");
        WriteProject("""<Import Project="InTree.targets" />""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("External.targets");
    }

    [Fact]
    public void UserLinkerArgumentImportOutsideSdkRemainsNotCovered()
    {
        File.WriteAllText(Path.Combine(_root, "User.targets"),
            """<Project><ItemGroup><CustomLinkerArg Include="-Wl,--as-needed" /></ItemGroup></Project>""");
        WriteProject("""<Import Project="../User.targets" />""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("User.targets");
    }

    [Fact]
    public void UserSdkExtensionWithOnlyLinkerArgumentsRemainsNotCovered()
    {
        var targets = Path.Combine(_root, "User.After.targets");
        File.WriteAllText(targets,
            """<Project><ItemGroup><CustomLinkerArg Include="-Wl,--as-needed" /></ItemGroup></Project>""");
        WriteProject($"""
            <PropertyGroup>
              <CustomAfterMicrosoftCommonTargets>{targets}</CustomAfterMicrosoftCommonTargets>
            </PropertyGroup>
            """);

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("User.After.targets");
    }

    [Fact]
    public void NixLinkerItemGroupWithoutConditionIsTrusted()
    {
        var target = ProjectRootElement.Create();
        _ = target.AddItemGroup().AddItem("CustomLinkerArg", "-Wl,--as-needed");

        (VerificationInputCoverage.HasOnlyUnconditionalLinkerArguments(target)).ShouldBeTrue();
    }

    [Fact]
    public void NixLinkerItemGroupWithConditionIsNotTrusted()
    {
        var target = ProjectRootElement.Create();
        var group = target.AddItemGroup();
        group.Condition = "Exists('/outside/enable-linker-flag')";
        _ = group.AddItem("CustomLinkerArg", "-Wl,--as-needed");

        (VerificationInputCoverage.HasOnlyUnconditionalLinkerArguments(target)).ShouldBeFalse();
    }

    [Fact]
    public void NixLinkerItemWithConditionIsNotTrusted()
    {
        var target = ProjectRootElement.Create();
        var item = target.AddItemGroup().AddItem("CustomLinkerArg", "-Wl,--as-needed");
        item.Condition = "Exists('/outside/enable-linker-flag')";

        (VerificationInputCoverage.HasOnlyUnconditionalLinkerArguments(target)).ShouldBeFalse();
    }

    [Fact]
    public void NixLinkerItemWithPropertyFunctionIncludeIsNotTrusted()
    {
        var target = ProjectRootElement.Create();
        _ = target.AddItemGroup().AddItem(
            "CustomLinkerArg",
            "$([System.IO.File]::ReadAllText('/outside/linker-flags.txt'))");

        (VerificationInputCoverage.HasOnlyUnconditionalLinkerArguments(target)).ShouldBeFalse();
    }

    [Fact]
    public void NixLinkerItemWithWildcardIncludeIsNotTrusted()
    {
        var target = ProjectRootElement.Create();
        _ = target.AddItemGroup().AddItem("CustomLinkerArg", "-Wl,-rpath,/nix/store/*/lib");

        (VerificationInputCoverage.HasOnlyUnconditionalLinkerArguments(target)).ShouldBeFalse();
    }

    [Fact]
    public void LinkedCompileFileOutsideSolutionIsNotCovered()
    {
        File.WriteAllText(Path.Combine(_root, "Linked.cs"), "class Linked {}");
        WriteProject("""<ItemGroup><Compile Include="../Linked.cs" /></ItemGroup>""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("Linked.cs");
    }

    [Fact]
    public void AncestorEditorConfigOutsideSolutionIsNotCovered()
    {
        File.Delete(Path.Combine(Path.GetDirectoryName(_solution)!, ".editorconfig"));
        var editorConfig = Path.Combine(_root, ".editorconfig");
        File.WriteAllText(editorConfig, "root = true\n");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain(".editorconfig");
    }

    [Fact]
    public void EditorConfigInsideSolutionIsCovered()
    {
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_solution)!, ".editorconfig"), "root = true\n");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldBeNull();
    }

    [Fact]
    public void UsingTaskAssemblyOutsideSolutionIsNotCovered()
    {
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        File.WriteAllBytes(Path.Combine(build, "Tasks.dll"), [1, 2, 3]);
        WriteProject("""<UsingTask TaskName="CustomTask" AssemblyFile="../build/Tasks.dll" />""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("Tasks.dll");
    }

    [Fact]
    public void UsingTaskAssemblyPathIsResolvedFromImportedTargetsDirectory()
    {
        var solutionDirectory = Path.GetDirectoryName(_solution)!;
        var nestedDirectory = Directory.CreateDirectory(Path.Combine(solutionDirectory, "nested")).FullName;
        var nestedProject = Path.Combine(nestedDirectory, "Test.csproj");
        File.WriteAllText(nestedProject, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(_solution, """<Solution><Project Path="nested/Test.csproj" /></Solution>""");
        var targets = Path.Combine(solutionDirectory, "Directory.Build.targets");
        File.WriteAllText(targets, """<Project><UsingTask TaskName="CustomTask" AssemblyFile="../build/Tasks.dll" /></Project>""");
        var externalBuild = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        File.WriteAllBytes(Path.Combine(externalBuild, "Tasks.dll"), [1, 2, 3]);
        _ = Directory.CreateDirectory(Path.Combine(solutionDirectory, "build"));

        var issue = new MsBuildSolutionGraph(_solution).VerificationCoverageIssue;

        (issue).ShouldContain(Path.Combine(externalBuild, "Tasks.dll"));
    }

    [Fact]
    public void RestoredPackageTargetsAreExcludedButUserImportsUnderPackageRootAreNot()
    {
        var packageRoot = Path.Combine(_root, "packages");
        var packageDirectory = Path.Combine(packageRoot, "sample.package", "1.0.0");
        var targetPath = Path.Combine(packageDirectory, "build", "Package.targets");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.WriteAllText(targetPath, "<Project />");

        var extensions = Path.Combine(Path.GetDirectoryName(_project)!, "obj");
        _ = Directory.CreateDirectory(extensions);
        File.WriteAllText(Path.Combine(extensions, "Test.csproj.nuget.g.targets"),
            """<Project><Import Project="$(NuGetPackageRoot)sample.package/1.0.0/build/Package.targets" /></Project>""");
        File.WriteAllText(Path.Combine(extensions, "project.assets.json"), JsonSerializer.Serialize(new
        {
            packageFolders = new Dictionary<string, object> { [packageRoot] = new { } },
            libraries = new Dictionary<string, object>
            {
                ["sample.package/1.0.0"] = new { type = "package", path = "sample.package/1.0.0" },
            },
        }));

        var packageProperties = $$"""
            <PropertyGroup>
              <NuGetPackageRoot>{{packageRoot}}{{Path.DirectorySeparatorChar}}</NuGetPackageRoot>
              <MSBuildProjectExtensionsPath>{{extensions}}{{Path.DirectorySeparatorChar}}</MSBuildProjectExtensionsPath>
              <ProjectAssetsFile>{{Path.Combine(extensions, "project.assets.json")}}</ProjectAssetsFile>
            </PropertyGroup>
            """;
        WriteProject(packageProperties);

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldBeNull();

        WriteProject(packageProperties +
            """<Import Project="$(NuGetPackageRoot)sample.package/1.0.0/build/Package.targets" />""");
        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("cannot safely apply the package/targeting-pack exclusion");
    }

    [Fact]
    public void InstalledWorkloadImportRequiresToolchainProvenance()
    {
        var dotnetRoot = Path.Combine(_root, "dotnet");
        var sdkRoot = Path.Combine(dotnetRoot, "sdk", "10.0.100");
        var userDotnetRoot = Path.Combine(_root, "user", ".dotnet");
        var workloadImport = Path.Combine(dotnetRoot, "packs", "Microsoft.Android.Sdk.Windows",
            "36.1.69", "Sdk", "AutoImport.props");

        (VerificationInputCoverage.IsInstalledPackInput(workloadImport,
            Path.Combine(sdkRoot, "Sdks", "Microsoft.NET.Sdk", "targets", "Microsoft.NET.Sdk.ImportWorkloads.props"),
            sdkRoot, userDotnetRoot)).ShouldBeTrue();
        (VerificationInputCoverage.IsInstalledPackInput(workloadImport, _project, sdkRoot, userDotnetRoot)).ShouldBeFalse();
        (VerificationInputCoverage.IsInstalledPackInput(
            Path.Combine(dotnetRoot, "sdk", "packs", "User.props"), _project, sdkRoot, userDotnetRoot)).ShouldBeFalse();
    }

    [Fact]
    public void RepositorySolutionCoverage()
    {
        var solution = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../Piston.slnx"));
        var issue = new MsBuildSolutionGraph(solution).VerificationCoverageIssue;
        (issue is null).ShouldBeTrue(issue);
    }

    [Theory]
    [InlineData("NuGetPackageRoot")]
    [InlineData("NetCoreTargetingPackRoot")]
    public void ExclusionRootContainingUserInputFailsClosed(string propertyName)
    {
        var externalDirectory = Directory.CreateDirectory(Path.Combine(_root, "external-inputs")).FullName;
        var source = Path.Combine(externalDirectory, "External.cs");
        File.WriteAllText(source, "class External {}");
        WriteProject($$"""
            <PropertyGroup>
              <{{propertyName}}>{{externalDirectory}}</{{propertyName}}>
            </PropertyGroup>
            <ItemGroup><Compile Include="../external-inputs/External.cs" /></ItemGroup>
            """);

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("cannot safely apply the package/targeting-pack exclusion");
    }

    [Theory]
    [InlineData("NuGetPackageRoot")]
    [InlineData("NetCoreTargetingPackRoot")]
    public void ExclusionRootContainingExternalProjectFailsClosed(string propertyName)
    {
        var externalDirectory = Directory.CreateDirectory(Path.Combine(_root, "external-inputs")).FullName;
        File.WriteAllText(Path.Combine(externalDirectory, "External.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteProject($$"""
            <PropertyGroup>
              <{{propertyName}}>{{externalDirectory}}</{{propertyName}}>
            </PropertyGroup>
            <ItemGroup><ProjectReference Include="../external-inputs/External.csproj" /></ItemGroup>
            """);

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldNotBeNull();
    }

    [Fact]
    public void AncestorPropsAreCoveredButTheirExternalImportsAreNot()
    {
        var props = Path.Combine(_root, "Directory.Build.props");
        File.WriteAllText(props, "<Project />");
        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldBeNull();
        File.WriteAllText(Path.Combine(_root, "External.targets"), "<Project />");
        File.WriteAllText(props, """<Project><Import Project="External.targets" /></Project>""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("External.targets");
    }

    [Theory]
    [InlineData("Content", "obj")]
    [InlineData("None", "obj")]
    [InlineData("EmbeddedResource", "obj")]
    [InlineData("Content", "bin")]
    [InlineData("None", "bin")]
    [InlineData("EmbeddedResource", "bin")]
    public void ExplicitDataInputInExcludedDirectoryIsNotCovered(string itemType, string excludedDirectory)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_project)!, excludedDirectory));
        File.WriteAllText(Path.Combine(directory.FullName, "config.json"), "{}");
        WriteProject($"""<ItemGroup><{itemType} Include="{excludedDirectory}/config.json" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("config.json");
    }

    [Fact]
    public void RuntimeConfigProducedByReferencedProjectIsCovered()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_project)!, "Host"));
        File.WriteAllText(Path.Combine(directory.FullName, "Host.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GenerateRuntimeConfigurationFiles>true</GenerateRuntimeConfigurationFiles>
              </PropertyGroup>
            </Project>
            """);
        var outputDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "bin", "Debug", "net10.0"));
        File.WriteAllText(Path.Combine(outputDirectory.FullName, "Host.runtimeconfig.json"), "{}");
        WriteProject("""
            <ItemGroup>
              <ProjectReference Include="Host/Host.csproj" />
              <None Include="Host/bin/Debug/net10.0/Host.runtimeconfig.json" CopyToOutputDirectory="PreserveNewest" />
            </ItemGroup>
            """);

        var issue = new MsBuildSolutionGraph(_solution).VerificationCoverageIssue;
        (issue is null).ShouldBeTrue(issue);
    }

    [Theory]
    [InlineData(".piston")]
    [InlineData("obj")]
    public void ExplicitSourceInExcludedDirectoryIsNotCovered(string directory)
    {
        var hidden = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_project)!, directory));
        File.WriteAllText(Path.Combine(hidden.FullName, "Hidden.cs"), "class Hidden {}");
        WriteProject($"""<ItemGroup><Compile Include="{directory}/Hidden.cs" /></ItemGroup>""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("Hidden.cs");
    }

    [Theory]
    [InlineData("Content", true)]
    [InlineData("Content", false)]
    [InlineData("None", false)]
    [InlineData("EmbeddedResource", false)]
    [InlineData("AdditionalFiles", false)]
    [InlineData("SplashScreen", false)]
    public void ExternalDeclaredFileItemIsNotCoveredWhetherOrNotItExists(string itemType, bool exists)
    {
        var external = Path.Combine(_root, "config.json");
        if (exists)
        {
            File.WriteAllText(external, "{}");
        }

        WriteProject($"""<ItemGroup><{itemType} Include="../config.json" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""");

        (new MsBuildSolutionGraph(_solution).VerificationCoverageIssue).ShouldContain("config.json");
    }

    [Fact]
    public void MissingInTreeDeclaredFileItemIsCovered()
    {
        WriteProject("""<ItemGroup><Content Include="missing.json" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""");

        var issue = new MsBuildSolutionGraph(_solution).VerificationCoverageIssue;
        (issue is null).ShouldBeTrue(issue);
    }

    [Fact]
    public void MissingRuntimeConfigProducedByReferencedProjectIsCovered()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_project)!, "Host"));
        File.WriteAllText(Path.Combine(directory.FullName, "Host.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GenerateRuntimeConfigurationFiles>true</GenerateRuntimeConfigurationFiles>
              </PropertyGroup>
            </Project>
            """);
        WriteProject("""
            <ItemGroup>
              <ProjectReference Include="Host/Host.csproj" />
              <None Include="Host/bin/Debug/net10.0/Host.runtimeconfig.json" CopyToOutputDirectory="PreserveNewest" />
            </ItemGroup>
            """);

        var issue = new MsBuildSolutionGraph(_solution).VerificationCoverageIssue;
        (issue is null).ShouldBeTrue(issue);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
