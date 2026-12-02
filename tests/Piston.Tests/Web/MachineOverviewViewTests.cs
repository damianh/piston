// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class MachineOverviewViewTests
{
    [Fact]
    public void Worktrees_OrdersLiveOwnersBeforeStale()
    {
        var items = new[]
        {
            Worktree("stale", "Stale"),
            Worktree("second", "Live"),
            Worktree("first", "Live"),
        };

        var ordered = MachineOverviewView.Worktrees(new MachineOverviewDto(DateTimeOffset.UtcNow, items, null));

        (ordered.Select(item => item.Key)).ShouldBe(["first", "second", "stale"]);
    }

    [Fact]
    public void DashboardLinkLabel_IdentifiesLocalAndMcpSessions()
    {
        (MachineOverviewView.DashboardLinkLabel(Worktree("current", "Live", isCurrent: true))).ShouldBe("This dashboard");
        (MachineOverviewView.DashboardLinkLabel(Worktree("other", "Live", url: "http://localhost:5200"))).ShouldBe("Open dashboard");
        (MachineOverviewView.DashboardLinkLabel(Worktree("mcp", "Live", host: "mcp"))).ShouldBe("MCP session");
        (MachineOverviewView.DashboardLinkLabel(Worktree("unknown", "Live"))).ShouldBe("Unavailable");
        (MachineOverviewView.DashboardLinkLabel(Worktree("stale", "Stale", url: "http://localhost:5200", isCurrent: true))).ShouldBe("Unavailable");
    }

    private static MachineWorktreeDto Worktree(
        string key, string liveness, bool isCurrent = false, string? url = null, string? host = null) =>
        new(key, liveness, 123, $"/{key}/App.slnx", $"/{key}", DateTimeOffset.UtcNow,
            host, url, isCurrent);
}
