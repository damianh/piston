// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Piston.Hosting;
using Xunit;

namespace Piston.Tests;

public sealed class StatusAllFormatterTests
{
    [Fact]
    public void Format_DoesNotClaimFailedStaleCleanupIsHarmless()
    {
        var overview = new MachineExecutionOverview(DateTimeOffset.UtcNow,
            [new OwnershipRecord("stale", OwnershipLiveness.Stale, null)], null);

        var output = StatusAllFormatter.Format(overview);

        (output).ShouldContain("diagnostic record could not be pruned");
        (output).ShouldNotContain("harmless");
    }

    [Fact]
    public void Format_UnavailableOwnersDoesNotReportNoWorktrees()
    {
        var overview = new MachineExecutionOverview(
            DateTimeOffset.UtcNow, [], "Could not read worktree ownership", OwnersAvailable: false);

        var output = StatusAllFormatter.Format(overview);

        (output).Contains("Worktree ownership is unknown.", StringComparison.Ordinal).ShouldBeTrue();
        (output).Contains("Overview error: Could not read worktree ownership", StringComparison.Ordinal).ShouldBeTrue();
        (output).Contains("No Piston process owns a worktree.", StringComparison.Ordinal).ShouldBeFalse();
    }

    [Fact]
    public void Format_ReportsLiveOwnerWithoutInferringRunState()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new OwnershipRecord(
            "worktree-key", OwnershipLiveness.Live,
            new ExecutionOwnerInfo(123, "/repo/App.slnx", "/repo", now, "daemon"));
        var overview = new MachineExecutionOverview(
            now, [owner], null);

        var output = StatusAllFormatter.Format(overview);

        (output).Contains("Live :", StringComparison.Ordinal).ShouldBeTrue();
        (output).Contains("[Idle]", StringComparison.Ordinal).ShouldBeFalse();
        (output).Contains("[Running]", StringComparison.Ordinal).ShouldBeFalse();
        (output).Contains("Budget:", StringComparison.Ordinal).ShouldBeFalse();
    }

    [Fact]
    public void Format_ReportsOwnerAndDashboard()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new OwnershipRecord(
            "worktree-key",
            OwnershipLiveness.Live,
            new ExecutionOwnerInfo(123, "/repo/App.slnx", "/repo", now, "daemon", "http://localhost:5199"));
        var overview = new MachineExecutionOverview(
            now,
            [owner],
            null);

        var output = StatusAllFormatter.Format(overview);

        (output).Contains("Live :", StringComparison.Ordinal).ShouldBeTrue();
        (output).Contains("dashboard http://localhost:5199", StringComparison.Ordinal).ShouldBeTrue();
        (output).Contains("Queue", StringComparison.Ordinal).ShouldBeFalse();
    }
}
