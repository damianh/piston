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
        (gate.State).ShouldBe(EngineAvailabilityState.Available);
        (gate.Reason).ShouldBeNull();
        gate.ThrowIfUnavailable();
    }

    [Fact]
    public void OwnedElsewhere_NamesOwnerWithoutRequestingAnotherTestRun()
    {
        var gate = new EngineAvailability();
        gate.SetOwnedElsewhere(Worktree,
            new ExecutionOwnerInfo(4242, "/work/wt/App.slnx", "/work/wt", DateTimeOffset.UnixEpoch, "daemon"));

        var ex = (gate.ThrowIfUnavailable).ShouldThrowExactly<McpException>();
        (ex.Message).ShouldStartsWith("Piston owned by another process (PID 4242, daemon, solution '/work/wt/App.slnx'");
        (ex.Message).ShouldContain("/work/wt");
        (ex.Message).ShouldEndsWith("This MCP server started no engine and will not run tests here.");
    }

    [Fact]
    public void OwnedElsewhere_WithoutDetails_StillActionable()
    {
        var gate = new EngineAvailability();
        gate.SetOwnedElsewhere(Worktree, null);
        (gate.Reason).ShouldContain("details unavailable");
        (gate.Reason).ShouldNotContain("dotnet test");
    }

    [Fact]
    public void WorktreeDeletedAndFaulted_AreActionable()
    {
        var deleted = new EngineAvailability();
        deleted.SetWorktreeDeleted("/work/gone");
        (deleted.State).ShouldBe(EngineAvailabilityState.WorktreeDeleted);
        (deleted.Reason).ShouldContain("'/work/gone' no longer exists");

        var faulted = new EngineAvailability();
        faulted.SetFaulted("No solution found.");
        (faulted.Reason).ShouldBe("Piston could not start: No solution found.");
    }

    [Fact]
    public void Stopped_DoesNotOverrideSpecificReason()
    {
        var gate = new EngineAvailability();
        gate.SetWorktreeDeleted("/work/gone");
        gate.SetStopped();
        (gate.State).ShouldBe(EngineAvailabilityState.WorktreeDeleted);

        var running = new EngineAvailability();
        running.SetStopped();
        (running.State).ShouldBe(EngineAvailabilityState.Stopped);
        _ = (running.ThrowIfUnavailable).ShouldThrowExactly<McpException>();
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
            var ex = await (call).ShouldThrowExactlyAsync<McpException>();
            (ex.Message).ShouldBe(gate.Reason);
        }

        (engine.ForceRunCalled).ShouldBeFalse();
        (engine.ClearResultsCalled).ShouldBeFalse();
        (engine.LastFilter).ShouldBeNull();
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

        (text).ShouldStartsWith("Verdict: Passed");
        (text).ShouldContain($"Solution: {engine.State.SolutionPath}");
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

        var ex = await (() =>
            tools.VerifyAsync(5, Path.Combine(Path.GetTempPath(), "wt-b"), CancellationToken.None)).ShouldThrowExactlyAsync<McpException>();
        (ex.Message).ShouldContain("Solution mismatch");
        (ex.Message).ShouldNotContain("dotnet test");
        (engine.LastVerifyTimeout).ShouldBeNull();

        // The worktree directory or the solution itself both match.
        (await tools.VerifyAsync(5, root, CancellationToken.None)).ShouldContain("Verdict: Passed");
        (await tools.VerifyAsync(5, engine.State.SolutionPath, CancellationToken.None)).ShouldContain("Verdict: Passed");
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

        (TestTools.SolutionMatches(actual, worktreeRoot, expected)).ShouldBe(matches);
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

            (TestTools.SolutionMatches(solution, upper, lower)).ShouldBe(!distinct);
            (TestTools.SolutionMatches(solution, upper, Path.Combine(lower, "App.slnx"))).ShouldBe(!distinct);
            (TestTools.SolutionMatches(solution, upper, upper)).ShouldBeTrue();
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

            (TestTools.SolutionMatches(solution, real, alias)).ShouldBeTrue();
            (TestTools.SolutionMatches(solution, real, fileAlias)).ShouldBeTrue();
            (TestTools.SolutionMatches(solution, real, root)).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
