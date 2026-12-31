// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using ModelContextProtocol;
using Piston.Engine;
using Piston.Engine.Execution;
using Piston.Engine.Verification;
using Piston.Mcp;
using Piston.Mcp.Tools;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class EngineAvailabilityTests
{
    private static readonly WorktreeIdentity Worktree = new("/work/wt", "0123456789abcdef0123456789abcdef");

    [Fact]
    public void Available_ByDefault()
    {
        var gate = new EngineAvailability();
        Assert.Equal(EngineAvailabilityState.Available, gate.State);
        Assert.Null(gate.Reason);
        gate.ThrowIfUnavailable();
    }

    [Fact]
    public void OwnedElsewhere_NamesOwnerWithoutRequestingAnotherTestRun()
    {
        var gate = new EngineAvailability();
        gate.SetOwnedElsewhere(Worktree,
            new ExecutionOwnerInfo(4242, "/work/wt/App.slnx", "/work/wt", DateTimeOffset.UnixEpoch, "daemon"));

        var ex = Assert.Throws<McpException>(gate.ThrowIfUnavailable);
        Assert.StartsWith("Piston owned by another process (PID 4242, daemon, solution '/work/wt/App.slnx'", ex.Message);
        Assert.Contains("/work/wt", ex.Message);
        Assert.EndsWith("This MCP server started no engine and will not run tests here.", ex.Message);
    }

    [Fact]
    public void OwnedElsewhere_WithoutDetails_StillActionable()
    {
        var gate = new EngineAvailability();
        gate.SetOwnedElsewhere(Worktree, null);
        Assert.Contains("details unavailable", gate.Reason);
        Assert.DoesNotContain("dotnet test", gate.Reason);
    }

    [Fact]
    public void WorktreeDeletedAndFaulted_AreActionable()
    {
        var deleted = new EngineAvailability();
        deleted.SetWorktreeDeleted("/work/gone");
        Assert.Equal(EngineAvailabilityState.WorktreeDeleted, deleted.State);
        Assert.Contains("'/work/gone' no longer exists", deleted.Reason);

        var faulted = new EngineAvailability();
        faulted.SetFaulted("No solution found.");
        Assert.Equal("Piston could not start: No solution found.", faulted.Reason);
    }

    [Fact]
    public void Stopped_DoesNotOverrideSpecificReason()
    {
        var gate = new EngineAvailability();
        gate.SetWorktreeDeleted("/work/gone");
        gate.SetStopped();
        Assert.Equal(EngineAvailabilityState.WorktreeDeleted, gate.State);

        var running = new EngineAvailability();
        running.SetStopped();
        Assert.Equal(EngineAvailabilityState.Stopped, running.State);
        _ = Assert.Throws<McpException>(running.ThrowIfUnavailable);
    }

    [Fact]
    public void InjectedEngine_WithAvailabilityButNoRecorder_RecordsToNullRecorder()
    {
        var tools = new TestTools(new StubEngine(), availability: new EngineAvailability());

        _ = tools.GetTestResults();
        _ = tools.ClearResults();
    }

    [Fact]
    public async Task EveryTool_FailsWithReason_WhenUnavailable()
    {
        var engine = new StubEngine();
        var gate = new EngineAvailability();
        gate.SetOwnedElsewhere(Worktree, null);
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance, gate);

        var calls = new Func<Task>[]
        {
            () => tools.VerifyAsync(ct: CancellationToken.None),
            () => tools.RunTestsAsync(ct: CancellationToken.None),
            () => Task.FromResult(tools.GetTestResults()),
            () => Task.FromResult(tools.GetTestRun()),
            () => Task.FromResult(tools.SetTestFilter("x")),
            () => Task.FromResult(tools.ClearResults()),
        };

        foreach (var call in calls)
        {
            var ex = await Assert.ThrowsAsync<McpException>(call);
            Assert.Equal(gate.Reason, ex.Message);
        }

        Assert.False(engine.ForceRunCalled);
        Assert.False(engine.ClearResultsCalled);
        Assert.Null(engine.LastFilter);
    }

    [Fact]
    public async Task Verify_ReportsSolution()
    {
        var engine = new StubEngine
        {
            NextVerification = new VerificationResult(VerificationVerdict.Passed, null, VerificationSource.Reused, 1, null, null),
        };
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "wt", "App.slnx");
        var text = await new TestTools(engine, NullMcpCallRecorder.Instance).VerifyAsync(5, ct: CancellationToken.None);

        Assert.StartsWith("Verdict: Passed", text);
        Assert.Contains($"Solution: {engine.State.SolutionPath}", text);
    }

    [Fact]
    public async Task Verify_ExpectedSolutionMismatch_Fails()
    {
        var engine = new StubEngine
        {
            NextVerification = new VerificationResult(VerificationVerdict.Passed, null, VerificationSource.Reused, 1, null, null),
        };
        var root = Path.Combine(Path.GetTempPath(), "wt-a");
        engine.State.SolutionPath = Path.Combine(root, "App.slnx");
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance);

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            tools.VerifyAsync(5, Path.Combine(Path.GetTempPath(), "wt-b"), CancellationToken.None));
        Assert.Contains("Solution mismatch", ex.Message);
        Assert.DoesNotContain("dotnet test", ex.Message);
        Assert.Null(engine.LastVerifyTimeout);

        // The worktree directory or the solution itself both match.
        Assert.Contains("Verdict: Passed", await tools.VerifyAsync(5, root, CancellationToken.None));
        Assert.Contains("Verdict: Passed", await tools.VerifyAsync(5, engine.State.SolutionPath, CancellationToken.None));
    }

    [Theory]
    [InlineData("/w/a/App.slnx", "/w/a", "/w/a/App.slnx", true)]
    [InlineData("/w/a/App.slnx", "/w/a", "/w/a", true)]
    [InlineData("/w/a/App.slnx", "/w/a", "/w/a/", true)]
    [InlineData("/w/a/src/App.slnx", "/w/a", "/w/a", true)]
    [InlineData("/w/a/src/App.slnx", "/w/a", "/w/a/src", true)]
    [InlineData("/w/a/src/App.slnx", null, "/w/a", false)]
    [InlineData("/w/a/App.slnx", "/w/a", "/w/ab", false)]
    [InlineData("/w/a/App.slnx", "/w/a", "/w/b/App.slnx", false)]
    [InlineData("/w/a/App.slnx", "/w/a", "/w", false)]
    // A parent repository never matches a nested worktree's solution.
    [InlineData("/repo/.worktrees/feat/App.slnx", "/repo/.worktrees/feat", "/repo", false)]
    [InlineData("/repo/.worktrees/feat/src/App.slnx", "/repo/.worktrees/feat", "/repo/.worktrees", false)]
    [InlineData("/repo/.worktrees/feat/src/App.slnx", "/repo/.worktrees/feat", "/repo/.worktrees/feat", true)]
    [InlineData(null, "/w/a", "/w/a", false)]
    public void SolutionMatches(string? actual, string? worktreeRoot, string expected, bool matches)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix-style fixtures.
        }

        Assert.Equal(matches, TestTools.SolutionMatches(actual, worktreeRoot, expected));
    }

    [Fact]
    public void SolutionMatches_RespectsVolumeCaseSensitivity()
    {
        var root = Path.Combine(Path.GetTempPath(), $"piston-path-case-{Guid.NewGuid():N}");
        try
        {
            var upper = Directory.CreateDirectory(Path.Combine(root, "Case")).FullName;
            var lower = Directory.CreateDirectory(Path.Combine(root, "case")).FullName;
            var solution = Path.Combine(upper, "App.slnx");
            File.WriteAllText(solution, "<Solution />");
            File.WriteAllText(Path.Combine(lower, "App.slnx"), "<Solution />");
            var distinct = Directory.GetDirectories(root).Length == 2;

            Assert.Equal(!distinct, TestTools.SolutionMatches(solution, upper, lower));
            Assert.Equal(!distinct, TestTools.SolutionMatches(solution, upper, Path.Combine(lower, "App.slnx")));
            Assert.True(TestTools.SolutionMatches(solution, upper, upper));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SolutionMatches_ResolvesSolutionAndDirectoryAliases()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Creating symlinks may require elevation.
        }

        var root = Path.Combine(Path.GetTempPath(), $"piston-path-links-{Guid.NewGuid():N}");
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            var solution = Path.Combine(real, "App.slnx");
            File.WriteAllText(solution, "<Solution />");
            var alias = Path.Combine(root, "alias");
            _ = Directory.CreateSymbolicLink(alias, real);
            var fileAlias = Path.Combine(root, "alias.slnx");
            _ = File.CreateSymbolicLink(fileAlias, solution);

            Assert.True(TestTools.SolutionMatches(solution, real, alias));
            Assert.True(TestTools.SolutionMatches(solution, real, fileAlias));
            Assert.False(TestTools.SolutionMatches(solution, real, root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
