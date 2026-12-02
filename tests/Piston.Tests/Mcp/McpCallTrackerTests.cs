// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using Piston.Hosting.Services;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class McpCallTrackerTests
{
    [Fact]
    public void Record_EmitsWireEvent_AndKeepsCallLog()
    {
        var events = new List<ActivityEvent>();
        var tracker = new McpCallTracker(events.Add, "/repo/Test.slnx");

        tracker.Record("run_tests", null, "passed", 12.5, true);

        var activity = (events).ShouldHaveSingleItem();
        (activity.Type).ShouldBe(ActivityEventTypes.McpToolCall);
        (activity.SolutionPath).ShouldBe("/repo/Test.slnx");
        (activity.Data).ShouldNotBeNull();
        var data = activity.Data.Deserialize<McpToolCallData>(JsonRpcSerializer.Options)!;
        (data).ShouldBe(new McpToolCallData("run_tests", null, "passed", 12.5, true));
        ((tracker.GetCallLog()).ShouldHaveSingleItem()).ShouldBe(data);
        (activity.Data["paramsSummary"]).ShouldBeNull();
    }

    [Fact]
    public void Record_RetainsTheLast200Calls_InChronologicalOrder()
    {
        var events = new List<ActivityEvent>();
        var tracker = new McpCallTracker(events.Add, null);

        for (var i = 0; i < 205; i++)
        {
            tracker.Record($"Tool{i}", null, null, i, false);
        }

        var log = tracker.GetCallLog();
        (log.Count).ShouldBe(200);
        (log.Select(e => e.ToolName)).ShouldBe(Enumerable.Range(5, 200).Select(i => $"Tool{i}"));
        (events.Count).ShouldBe(205);
    }
}
