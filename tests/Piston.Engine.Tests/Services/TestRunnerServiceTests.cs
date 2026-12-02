// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

/// <summary>
/// Integration tests that run dotnet test against a real minimal xUnit project
/// and verify the scheduled runner picks up the TRX results correctly.
/// </summary>
public sealed class TestRunnerServiceTests : IAsyncLifetime
{
    private string _projectDir = string.Empty;
    private string _projectFile = string.Empty;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _projectDir = Directory.CreateTempSubdirectory("piston-runner-test-").FullName;
        _projectFile = Path.Combine(_projectDir, "RunnerTest.csproj");

        await File.WriteAllTextAsync(_projectFile, """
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

        await File.WriteAllTextAsync(Path.Combine(_projectDir, "Tests.cs"), """
            using Xunit;
            namespace RunnerTest;
            public class Tests
            {
                [Fact] public void Passes() => Assert.True(true);
                [Fact] public void Fails() => Assert.Fail("intentional failure");
            }
            """);

        // Restore + build first so RunTestsAsync can use --no-build
        _ = await RunDotnetAsync("restore", _projectDir);
        _ = await RunDotnetAsync("build --no-restore", _projectDir);
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_projectDir, recursive: true); } catch { /* ignore */ }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task RunTestsAsync_ReturnsResults_WithPassedAndFailed()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var sut = CreateRunner(scheduler);

        var result = await sut.RunTestsAsync(_projectFile, filter: null, onProgress: null, CancellationToken.None);

        Assert.NotEmpty(result.Suites);
        var allTests = result.Suites.SelectMany(s => s.Tests).ToList();
        Assert.Contains(allTests, t => t.Status == TestStatus.Passed);
        Assert.Contains(allTests, t => t.Status == TestStatus.Failed);
    }

    [Fact]
    public async Task RunTestsAsync_WhenCancelled_ReturnsEmpty()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var sut = CreateRunner(scheduler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await sut.RunTestsAsync(_projectFile, filter: null, onProgress: null, cts.Token);

        Assert.Empty(result.Suites);
    }

    [Fact]
    public async Task RunTestsAsync_FullyQualifiedNames_IncludeClassName()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var sut = CreateRunner(scheduler);

        var result = await sut.RunTestsAsync(_projectFile, filter: null, onProgress: null, CancellationToken.None);

        var allTests = result.Suites.SelectMany(s => s.Tests).ToList();
        Assert.All(allTests, t =>
            Assert.Contains("RunnerTest.Tests.", t.FullyQualifiedName));
    }

    [Fact]
    public async Task RunTestsAsync_WithNullTestProjectPaths_RunsAllTestsInTarget()
    {
        // null testProjectPaths → runs the target path as-is (backward compat)
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var sut = CreateRunner(scheduler);

        var result = await sut.RunTestsAsync(
            solutionPath: _projectFile,
            testProjectPaths: null,
            filter: null,
            collectCoverage: false,
            onProgress: null,
            CancellationToken.None);

        Assert.NotEmpty(result.Suites);
    }

    [Fact]
    public async Task RunTestsAsync_WithExplicitTestProjectPath_RunsOnlyThatProject()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var sut = CreateRunner(scheduler);

        var result = await sut.RunTestsAsync(
            solutionPath: _projectFile,
            testProjectPaths: [_projectFile],
            filter: null,
            collectCoverage: false,
            onProgress: null,
            CancellationToken.None);

        Assert.NotEmpty(result.Suites);
        var allTests = result.Suites.SelectMany(s => s.Tests).ToList();
        Assert.Contains(allTests, t => t.Status == TestStatus.Passed);
        Assert.Contains(allTests, t => t.Status == TestStatus.Failed);
    }

    [Fact]
    public async Task RunTestsAsync_WithoutCoverageCollector_StillRunsTestsAndReportsMissingCoverage()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var sut = CreateRunner(scheduler);

        var result = await sut.RunTestsAsync(
            _projectFile, [_projectFile], filter: null, collectCoverage: true, onProgress: null, _ct);

        var project = Assert.Single(result.Projects);
        Assert.Null(project.RunnerError);
        Assert.Empty(project.CoverageReportPaths);
        Assert.Contains("no Cobertura coverage report", project.CoverageIssue, StringComparison.Ordinal);
        var tests = project.Suites.SelectMany(suite => suite.Tests).ToList();
        Assert.Contains(tests, test => test.Status == TestStatus.Passed);
        Assert.Contains(tests, test => test.Status == TestStatus.Failed);
    }

    private ScheduledTestRunnerService CreateRunner(EngineScheduler scheduler)
    {
        var workspace = new InPlaceWorkspace(new WorkspaceId(_projectDir), _projectDir, _projectFile, _projectDir, 0);
        return new ScheduledTestRunnerService(new ProcessTestExecutionStrategy(new TrxResultParser()), scheduler, workspace, null);
    }

    private static Task<int> RunDotnetAsync(string args, string workDir) =>
        TestProcess.RunDotnetAsync(args, workDir);
}
