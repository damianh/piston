// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Integration;

/// <summary>
/// Integration tests for scheduler-managed parallel execution of real test projects.
/// </summary>
public sealed class ParallelExecutionTests : IAsyncLifetime
{
    private string _root = string.Empty;

    // Project 1: Alpha.Tests
    private string _alphaTestsDir = string.Empty;
    private string _alphaTestsCsproj = string.Empty;

    // Project 2: Beta.Tests
    private string _betaTestsDir = string.Empty;
    private string _betaTestsCsproj = string.Empty;

    // Project 3: Gamma.Tests
    private string _gammaTestsDir = string.Empty;
    private string _gammaTestsCsproj = string.Empty;

    public async ValueTask InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("piston-parallel-").FullName;

        _alphaTestsDir = Directory.CreateDirectory(Path.Combine(_root, "Alpha.Tests")).FullName;
        _betaTestsDir = Directory.CreateDirectory(Path.Combine(_root, "Beta.Tests")).FullName;
        _gammaTestsDir = Directory.CreateDirectory(Path.Combine(_root, "Gamma.Tests")).FullName;

        _alphaTestsCsproj = Path.Combine(_alphaTestsDir, "Alpha.Tests.csproj");
        _betaTestsCsproj = Path.Combine(_betaTestsDir, "Beta.Tests.csproj");
        _gammaTestsCsproj = Path.Combine(_gammaTestsDir, "Gamma.Tests.csproj");

        await WriteTestProject(_alphaTestsCsproj, _alphaTestsDir, "Alpha", passCount: 2);
        await WriteTestProject(_betaTestsCsproj, _betaTestsDir, "Beta", passCount: 3);
        await WriteTestProject(_gammaTestsCsproj, _gammaTestsDir, "Gamma", passCount: 1);

        // Restore and build all projects
        foreach (var dir in new[] { _alphaTestsDir, _betaTestsDir, _gammaTestsDir })
        {
            _ = await RunDotnetAsync("restore", dir);
            _ = await RunDotnetAsync("build --no-restore", dir);
        }
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ScheduledRun_AllProjectsResults_AreIncluded()
    {
        var parser = new TrxResultParser();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var sut = new ScheduledTestRunnerService(new ProcessTestExecutionStrategy(parser), scheduler, Workspace(), null);

        var projectPaths = new[] { _alphaTestsCsproj, _betaTestsCsproj, _gammaTestsCsproj }.ToList();

        var result = await sut.RunTestsAsync(
            solutionPath: _root,
            testProjectPaths: projectPaths,
            filter: null,
            collectCoverage: false,
            onProgress: null,
            onProjectCompleted: null,
            CancellationToken.None);

        Assert.NotEmpty(result.Suites);
        var allTests = result.Suites.SelectMany(s => s.Tests).ToList();

        // 2 + 3 + 1 = 6 tests total
        Assert.Equal(6, allTests.Count);
        Assert.All(allTests, t => Assert.Equal(TestStatus.Passed, t.Status));
    }

    [Fact]
    public async Task ScheduledRun_PerProjectCallback_FiresForEachProject()
    {
        var completedProjects = new System.Collections.Concurrent.ConcurrentBag<string>();
        var parser = new TrxResultParser();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var sut = new ScheduledTestRunnerService(new ProcessTestExecutionStrategy(parser), scheduler, Workspace(), null);

        var projectPaths = new[] { _alphaTestsCsproj, _betaTestsCsproj, _gammaTestsCsproj }.ToList();

        _ = await sut.RunTestsAsync(
            solutionPath: _root,
            testProjectPaths: projectPaths,
            filter: null,
            collectCoverage: false,
            onProgress: null,
            onProjectCompleted: r => completedProjects.Add(r.ProjectPath),
            CancellationToken.None);

        Assert.Equal(3, completedProjects.Count);
        Assert.Contains(_alphaTestsCsproj, completedProjects);
        Assert.Contains(_betaTestsCsproj, completedProjects);
        Assert.Contains(_gammaTestsCsproj, completedProjects);
    }

    [Fact]
    public async Task ScheduledRun_WithOneWorker_ProducesIdenticalResultsToTwoWorkers()
    {
        var parser = new TrxResultParser();
        var projectPaths = new[] { _alphaTestsCsproj, _betaTestsCsproj, _gammaTestsCsproj }.ToList();

        await using var sequentialScheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var sequentialSut = new ScheduledTestRunnerService(
            new ProcessTestExecutionStrategy(parser), sequentialScheduler, Workspace(), null);
        var sequentialResult = await sequentialSut.RunTestsAsync(
            solutionPath: _root,
            testProjectPaths: projectPaths,
            filter: null,
            collectCoverage: false,
            onProgress: null,
            CancellationToken.None);

        await using var parallelScheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var parallelSut = new ScheduledTestRunnerService(
            new ProcessTestExecutionStrategy(parser), parallelScheduler, Workspace(), null);
        var parallelResult = await parallelSut.RunTestsAsync(
            solutionPath: _root,
            testProjectPaths: projectPaths,
            filter: null,
            collectCoverage: false,
            onProgress: null,
            onProjectCompleted: null,
            CancellationToken.None);

        var seqTests = sequentialResult.Suites.SelectMany(s => s.Tests).ToList();
        var parallelTests = parallelResult.Suites.SelectMany(s => s.Tests).ToList();
        Assert.Equal(6, seqTests.Count);
        Assert.Equal(seqTests.Select(t => t.FullyQualifiedName).Order(StringComparer.Ordinal),
            parallelTests.Select(t => t.FullyQualifiedName).Order(StringComparer.Ordinal));

        Assert.All(seqTests, t => Assert.Equal(TestStatus.Passed, t.Status));
        Assert.All(parallelTests, t => Assert.Equal(TestStatus.Passed, t.Status));
    }

    // ── Error isolation test ──────────────────────────────────────────────────

    [Fact]
    public async Task ScheduledRun_CrashedProject_DoesNotPreventHealthyProjectsFromCompleting()
    {
        var parser = new TrxResultParser();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var sut = new ScheduledTestRunnerService(new ProcessTestExecutionStrategy(parser), scheduler, Workspace(), null);

        // nonexistent.csproj will cause dotnet test to fail with no TRX output
        var nonExistentProject = Path.Combine(_root, "NonExistent", "NonExistent.csproj");
        var projectPaths = new[] { nonExistentProject, _alphaTestsCsproj }.ToList();

        var completedProjects = new System.Collections.Concurrent.ConcurrentBag<ProjectTestResult>();

        var result = await sut.RunTestsAsync(
            solutionPath: _root,
            testProjectPaths: projectPaths,
            filter: null,
            collectCoverage: false,
            onProgress: null,
            onProjectCompleted: r => completedProjects.Add(r),
            CancellationToken.None);

        // Alpha.Tests should still produce results
        var allTests = result.Suites.SelectMany(s => s.Tests).ToList();
        Assert.True(allTests.Count > 0, "Healthy project should have produced test results.");

        // Both callbacks should have fired
        Assert.Equal(2, completedProjects.Count);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private InPlaceWorkspace Workspace() => new(new WorkspaceId(_root), _root, _root, _root, 0);

    private static async Task WriteTestProject(string csprojPath, string dir, string namespaceName, int passCount)
    {
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.*" />
                <PackageReference Include="xunit" Version="2.*" />
                <PackageReference Include="xunit.runner.visualstudio" Version="2.*" />
              </ItemGroup>
            </Project>
            """);

        var sb = new System.Text.StringBuilder();
        _ = sb.AppendLine("using Xunit;");
        _ = sb.AppendLine($"namespace {namespaceName}.Tests;");
        _ = sb.AppendLine("public class Tests {");
        for (var i = 1; i <= passCount; i++)
        {
            _ = sb.AppendLine($"    [Fact] public void Passes{i}() => Assert.True(true);");
        }

        _ = sb.AppendLine("}");

        await File.WriteAllTextAsync(Path.Combine(dir, "Tests.cs"), sb.ToString());
    }

    private static Task<int> RunDotnetAsync(string args, string workDir) =>
        TestProcess.RunDotnetAsync(args, workDir);
}
