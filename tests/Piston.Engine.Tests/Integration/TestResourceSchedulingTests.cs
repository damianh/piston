// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Integration;

/// <summary>
/// Acceptance test for integration-test resource scheduling: the same test project, which binds a fixed port,
/// runs at the same time from two worktrees through two runners that share the machine's coordination
/// directory. The runs queue for the declared port instead of colliding, and the wait is reported.
/// </summary>
public sealed class TestResourceSchedulingTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private string _root = string.Empty;
    private int _port;
    private readonly string[] _worktrees = new string[2];

    public async ValueTask InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("piston-resources-").FullName;
        _port = FreePort();
        for (var i = 0; i < _worktrees.Length; i++)
        {
            _worktrees[i] = Directory.CreateDirectory(Path.Combine(_root, $"wt{i}")).FullName;
            var projectDir = Directory.CreateDirectory(Path.Combine(_worktrees[i], "tests", "Port.Tests")).FullName;
            await WriteFixedPortProjectAsync(projectDir, _port);
            _ = await TestProcess.RunDotnetAsync("restore", projectDir);
            _ = await TestProcess.RunDotnetAsync("build --no-restore", projectDir);
        }
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task SameFixedPortProject_InTwoWorktrees_QueuesInsteadOfColliding()
    {
        var coordination = new ExecutionCoordinationDirectory(Path.Combine(_root, "coordination"));
        coordination.EnsureReady();
        var rules = new[] { new TestResourceRule("tests/**/Port.Tests.csproj") { Exclusive = [$"port:{_port}"] } };
        var waits = new ConcurrentQueue<(string Project, TestResourceWait Wait)>();

        async Task<TestRunResult> Run(string worktree)
        {
            var solution = Path.Combine(worktree, "App.slnx");
            var project = Path.Combine(worktree, "tests", "Port.Tests", "Port.Tests.csproj");
            var resolver = new TestResourceResolver(new TestResourceInference(solution, rules, _ => null), () => [project]);
            var gate = new MachineResourceCoordinator(coordination, resolver.Resolve, worktree, TimeSpan.FromMilliseconds(50));
            await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
            var workspace = new InPlaceWorkspace(new WorkspaceId(worktree), worktree, solution, worktree, 0);
            var sut = new ScheduledTestRunnerService(
                new ProcessTestExecutionStrategy(new TrxResultParser()), scheduler, workspace, gate);
            return await sut.RunTestsAsync(
                solution,
                [project],
                filter: null,
                collectCoverage: false,
                new TestRunCallbacks { OnProjectWaiting = (p, w) => waits.Enqueue((p, w)) },
                _ct);
        }

        var results = await Task.WhenAll(_worktrees.Select(Run)).WaitAsync(TimeSpan.FromMinutes(3), _ct);

        foreach (var result in results)
        {
            var test = (result.Suites.SelectMany(s => s.Tests)).ShouldHaveSingleItem();
            (test.Status == TestStatus.Passed).ShouldBeTrue($"{test.FullyQualifiedName}: {test.ErrorMessage}");
            var project = (result.Projects).ShouldHaveSingleItem();
            (project.Resources!.Needs.Keys).ShouldBe([$"port:{_port}"]);
            (project.Resources.Wait!.State).ShouldBe(TestResourceWaitState.Acquired);
        }

        var (waiter, wait) = (waits.DistinctBy(w => w.Project)).ShouldHaveSingleItem();
        var blocker = (wait.BlockedBy).ShouldHaveSingleItem();
        (blocker.Resource).ShouldBe($"port:{_port}");
        (blocker.Kind is TestResourceBlockerKind.Held or TestResourceBlockerKind.Queued).ShouldBeTrue();
        (blocker.Worktree).ShouldNotBe(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(waiter))));
        (results).Any(r => r.Projects[0].ProjectPath == waiter && r.Projects[0].Resources!.Wait!.Waited > TimeSpan.Zero).ShouldBeTrue();
        (Directory.GetFiles(coordination.ResourceLeasesDirectory)).ShouldBeEmpty();
        (Directory.GetFiles(coordination.ResourceQueueDirectory)).ShouldBeEmpty();
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task WriteFixedPortProjectAsync(string dir, int port)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, "Port.Tests.csproj"), """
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

        // Like a test host on a fixed port: a second concurrent run fails to bind.
        await File.WriteAllTextAsync(Path.Combine(dir, "Tests.cs"), $$"""
            using System.Net;
            using System.Net.Sockets;
            using Xunit;
            namespace Port.Tests;
            public class Tests
            {
                [Fact]
                public void HoldsFixedPort()
                {
                    var listener = new TcpListener(IPAddress.Loopback, {{port}});
                    listener.Start();
                    try { Thread.Sleep(2000); }
                    finally { listener.Stop(); }
                }
            }
            """);
    }
}
