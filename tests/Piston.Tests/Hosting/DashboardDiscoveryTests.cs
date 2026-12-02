// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Piston.Hosting;
using Xunit;

namespace Piston.Tests.Hosting;

public sealed class DashboardDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-dashboard-{Guid.NewGuid():N}");
    private readonly ExecutionCoordinationDirectory _directory;
    private string OwnersDirectory => Path.Combine(_directory.BaseDirectory, "v1", "owners");

    public DashboardDiscoveryTests()
    {
        _directory = new ExecutionCoordinationDirectory(Path.Combine(_root, "coordination"));
        _directory.EnsureReady();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Solution(string name)
    {
        var root = Path.Combine(_root, name);
        _ = Directory.CreateDirectory(Path.Combine(root, ".git"));
        var path = Path.Combine(root, "App.slnx");
        File.WriteAllText(path, "<Solution />");
        return path;
    }

    [Fact]
    public void Discovery_IgnoresInvalidEndpointsFromOtherAndStaleOwners()
    {
        var current = Solution("current");
        var other = Solution("other");
        using var owner = WorktreeOwnership.Acquire(_directory, current);
        using var otherOwner = WorktreeOwnership.Acquire(_directory, other);
        owner.PublishDashboardUrl("http://127.0.0.1:12345");
        otherOwner.PublishDashboardUrl("http://localhost:1234");
        var infoPath = Path.Combine(OwnersDirectory, $"{otherOwner.Worktree.Key}.json");
        File.WriteAllText(infoPath, File.ReadAllText(infoPath)
            .Replace("http://localhost:1234", "http://evil.example:1234", StringComparison.Ordinal));
        (DashboardDiscovery.Inspect(current, _directory).State).ShouldBe("connected");
        (DashboardDiscovery.Inspect(other, _directory).State).ShouldBe("error");

        var metadata = File.ReadAllText(infoPath);
        otherOwner.Dispose();
        File.WriteAllText(infoPath, metadata);
        (DashboardDiscovery.Inspect(current, _directory).State).ShouldBe("connected");
        (DashboardDiscovery.Inspect(other, _directory).State).ShouldBe("disconnected");
    }

    [Fact]
    public void Discovery_UsesOnlyTheCurrentWorktreeAndLiveOwnership()
    {
        var a = Solution("a");
        var b = Solution("b");
        using var owner = WorktreeOwnership.Acquire(_directory, a, "mcp");
        (DashboardDiscovery.Inspect(a, _directory).State).ShouldBe("disabled");
        owner.PublishDashboardUrl("http://127.0.0.1:12345");
        var endpoint = DashboardDiscovery.Inspect(Path.GetDirectoryName(a)!, _directory);
        (endpoint.State).ShouldBe("connected");
        (endpoint.ProcessId).ShouldBe(owner.Owner.ProcessId);
        (endpoint.AcquiredAt).ShouldBe(owner.Owner.AcquiredAt);
        (endpoint.Url).ShouldBe(owner.Owner.DashboardUrl);
        (DashboardDiscovery.Inspect(b, _directory).State).ShouldBe("disconnected");
        var metadata = File.ReadAllText(Path.Combine(OwnersDirectory, $"{owner.Worktree.Key}.json"));
        owner.Dispose();
        File.WriteAllText(Path.Combine(OwnersDirectory, $"{owner.Worktree.Key}.json"), metadata);
        (DashboardDiscovery.Inspect(a, _directory).State).ShouldBe("disconnected");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Discovery_WindowsPathForms_FindTheSameOwner(bool extendedOwner)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var solution = Solution("windows");
        var extended = @"\\?\" + solution;
        using var owner = WorktreeOwnership.Acquire(_directory, extendedOwner ? extended : solution, "daemon");
        owner.PublishDashboardUrl("http://localhost:5199");

        var ordinaryState = DashboardDiscovery.Inspect(Path.GetDirectoryName(solution)!, _directory);
        var extendedState = DashboardDiscovery.Inspect(Path.GetDirectoryName(extended)!, _directory);
        (ordinaryState.State).ShouldBe("connected");
        (extendedState).ShouldBe(ordinaryState);
        (extendedState.Worktree).ShouldBe(owner.Worktree.RootPath);
        (extendedState.ProcessId).ShouldBe(owner.Owner.ProcessId);
        (extendedState.AcquiredAt).ShouldBe(owner.Owner.AcquiredAt);
    }

    [Fact]
    public void Disconnected_SuggestsConfiguredSolutionOrExplainsResolutionFailure()
    {
        var root = Path.Combine(_root, "nested");
        var nested = Directory.CreateDirectory(Path.Combine(root, "apps")).FullName;
        var solution = Path.Combine(nested, "App.slnx");
        File.WriteAllText(solution, "<Solution />");
        File.WriteAllText(Path.Combine(root, ".piston.json"), """{ "solution": "apps/App.slnx" }""");

        var configured = DashboardDiscovery.Inspect(root, _directory);
        (configured.State).ShouldBe("disconnected");
        (configured.Solution).ShouldBe(solution);
        (configured.SolutionError).ShouldBeNull();

        File.WriteAllText(Path.Combine(root, ".piston.json"), """{ "solution": "missing.slnx" }""");
        var missing = DashboardDiscovery.Inspect(root, _directory);
        (missing.State).ShouldBe("disconnected");
        (missing.Solution).ShouldBeNull();
        (missing.SolutionError).ShouldContain("missing.slnx");
    }

    [Fact]
    public void Discovery_WindowsExtendedWorktree_FindsOrdinaryPathOwner()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var solution = Solution("extended");
        using var owner = WorktreeOwnership.Acquire(_directory, solution, "mcp");
        var endpoint = DashboardDiscovery.Inspect(@"\\?\" + Path.GetDirectoryName(solution)!, _directory);
        (endpoint.State).ShouldBe("disabled");
        (endpoint.Worktree).ShouldBe(owner.Worktree.RootPath);
    }

    [Fact]
    public void EndpointUpdates_AreAtomicAndPreserveOwnership()
    {
        var solution = Solution("updates");
        using var owner = WorktreeOwnership.Acquire(_directory, solution);
        var generation = owner.Owner.AcquiredAt;
        owner.PublishDashboardUrl("http://localhost:5199");
        _ = (() =>
            WorktreeOwnership.Acquire(_directory, solution, contentionRetry: TimeSpan.Zero)).ShouldThrowExactly<WorktreeOwnershipConflictException>();
        owner.PublishDashboardUrl(null);
        (owner.Owner.AcquiredAt).ShouldBe(generation);
        (DashboardDiscovery.Inspect(solution, _directory).State).ShouldBe("disabled");
        (Directory.GetFiles(OwnersDirectory, "*.tmp")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("http://evil.example:1234")]
    [InlineData("https://127.0.0.1:1234")]
    [InlineData("http://127.0.0.1:1234/path")]
    [InlineData("http://user:pass@127.0.0.1:1234")]
    [InlineData("http://127.0.0.1:1234/?target=x")]
    public void Discovery_RejectsInvalidEndpoints(string url)
    {
        var solution = Solution("invalid");
        using var owner = WorktreeOwnership.Acquire(_directory, solution);
        owner.PublishDashboardUrl(url);
        (DashboardDiscovery.Inspect(solution, _directory).State).ShouldBe("error");
    }

    [Fact]
    public void OlderOwnersWithoutEndpointMetadata_AreExplicitlyUnavailable()
    {
        var solution = Solution("old");
        using var owner = WorktreeOwnership.Acquire(_directory, solution);
        var state = DashboardDiscovery.Inspect(solution, _directory);
        (state.State).ShouldBe("disabled");
        (state.Message).ShouldContain("restart");
        (state.Url).ShouldBeNull();
    }
}
