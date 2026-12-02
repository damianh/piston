// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class SolutionFilterBuilderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("piston-slnf-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private string P(params string[] parts) => Path.GetFullPath(Path.Combine([_root, .. parts]));

    [Fact]
    public void ReadSolution_Slnx_ReturnsProjectsIncludingThoseInFolders()
    {
        var slnx = P("All.slnx");
        File.WriteAllText(slnx, """
            <Solution>
              <Folder Name="/src/">
                <Project Path="src/Lib/Lib.csproj" />
              </Folder>
              <Project Path="tests\Lib.Tests\Lib.Tests.csproj" />
            </Solution>
            """);

        var result = SolutionFilterBuilder.ReadSolution(slnx);

        _ = (result).ShouldNotBeNull();
        (result.Value.SolutionPath).ShouldBe(slnx);
        (result.Value.Projects.Count).ShouldBe(2);
        (result.Value.Projects).ShouldContain(P("src", "Lib", "Lib.csproj"));
        (result.Value.Projects).ShouldContain(P("tests", "Lib.Tests", "Lib.Tests.csproj"));
    }

    [Fact]
    public void ReadSolution_UsesPlatformCaseRulesForProjectPaths()
    {
        var slnx = P("All.slnx");
        File.WriteAllText(slnx, """<Solution><Project Path="Lib/Lib.csproj" /><Project Path="lib/Lib.csproj" /></Solution>""");

        var result = SolutionFilterBuilder.ReadSolution(slnx);

        _ = (result).ShouldNotBeNull();
        (result.Value.Projects.Count).ShouldBe(OperatingSystem.IsWindows() ? 1 : 2);
    }

    [Fact]
    public void ReadSolution_Sln_ReturnsProjectsButNotSolutionFolders()
    {
        var sln = P("All.sln");
        File.WriteAllText(sln, """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "src", "src", "{AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Lib", "src\Lib\Lib.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Global
            EndGlobal
            """);

        var result = SolutionFilterBuilder.ReadSolution(sln);

        _ = (result).ShouldNotBeNull();
        (result.Value.Projects).ShouldBe([P("src", "Lib", "Lib.csproj")]);
    }

    [Fact]
    public void ReadSolution_Slnf_ResolvesUnderlyingSolutionAndFilteredProjects()
    {
        _ = Directory.CreateDirectory(P("sub"));
        var slnx = P("All.slnx");
        File.WriteAllText(slnx, """<Solution><Project Path="A/A.csproj" /><Project Path="B/B.csproj" /></Solution>""");
        var slnf = P("sub", "Only.slnf");
        File.WriteAllText(slnf, """{"solution":{"path":"..\\All.slnx","projects":["A\\A.csproj"]}}""");

        var result = SolutionFilterBuilder.ReadSolution(slnf);

        _ = (result).ShouldNotBeNull();
        (result.Value.SolutionPath).ShouldBe(slnx);
        (result.Value.Projects).ShouldBe([P("A", "A.csproj")]);
    }

    [Theory]
    [InlineData("missing.slnx")]
    [InlineData("project.csproj")]
    public void ReadSolution_UnsupportedOrMissing_ReturnsNull(string name)
    {
        var path = P(name);
        if (name.EndsWith(".csproj"))
        {
            File.WriteAllText(path, "<Project />");
        }

        (SolutionFilterBuilder.ReadSolution(path)).ShouldBeNull();
    }

    [Fact]
    public void WriteTemporaryFilter_RoundTripsThroughReadSolution()
    {
        var slnx = P("All.slnx");
        File.WriteAllText(slnx, """<Solution><Project Path="A/A.csproj" /><Project Path="B/B.csproj" /></Solution>""");

        var filter = SolutionFilterBuilder.WriteTemporaryFilter(slnx, [P("B", "B.csproj")]);
        try
        {
            (filter.StartsWith(_root, StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();

            var result = SolutionFilterBuilder.ReadSolution(filter);
            _ = (result).ShouldNotBeNull();
            (result.Value.SolutionPath).ShouldBe(slnx);
            (result.Value.Projects).ShouldBe([P("B", "B.csproj")]);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(filter)!, recursive: true);
        }
    }

    [Fact]
    public void WriteTemporaryFilter_NamespaceDependentSolutionName_UsesRelativeProjectPaths()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var solution = @"\\?\" + P("CON.slnx");
        var project = P("Project", "Project.csproj");
        var filter = SolutionFilterBuilder.WriteTemporaryFilter(solution, [project]);
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(filter));
            var entry = json.RootElement.GetProperty("solution").GetProperty("projects")[0].GetString();
            (entry).ShouldBe(Path.Combine("Project", "Project.csproj"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(filter)!, recursive: true);
        }
    }
}
