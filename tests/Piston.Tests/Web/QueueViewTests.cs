// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public class QueueViewTests
{
    [Theory]
    [InlineData(1, "W1")]
    [InlineData(-1, "Express")]
    [InlineData(-2, "Express 2")]
    [InlineData(0, "Control")]
    [InlineData(null, "Waiting")]
    public void WorkerDistinguishesExpressControlAndSharedSlots(int? worker, string expected) =>
        Assert.Equal(expected, QueueView.Worker(worker));

    [Fact]
    public void ReadyItemsShowTheirDispatchPositionWithoutChangingOtherStatusSymbols()
    {
        var item = new QueueItemDto(1, "TestProject", null, null, "Ready", 12, null, "Bulk",
            new QueueOriginDto(null, [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);

        Assert.Equal("12", QueueView.Symbol(item));
        Assert.Equal("Ready, queue position 12", QueueView.State(item));
        Assert.Equal("○", QueueView.Symbol(item with { Position = 0 }));
        Assert.Equal("◆", QueueView.Symbol(item with { State = "WaitingForResource" }));
        Assert.Equal("Waiting for a resource", QueueView.State(item with { State = "WaitingForResource" }));
    }

    [Fact]
    public void AcceptedCancellationIsVisibleEvenBeforeTheItemStops()
    {
        var item = new QueueItemDto(1, "TestProject", "Example.Tests.csproj", null, "Running", 0, 1, "Bulk",
            new QueueOriginDto("File change", [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null)
        {
            IsCancelling = true,
        };

        Assert.Equal("Cancelling", QueueView.State(item));
        Assert.Equal("Cancelling", QueueView.Why(item));
        Assert.False(QueueView.IsTerminal(item));
    }

    [Fact]
    public void InputStampDistinguishesMissingAndCapturedInputs()
    {
        Assert.Equal("Not captured", QueueView.InputStamp(null));
        Assert.Equal("Generation 9 · 0123456789ab", QueueView.InputStamp(
            new QueueInputStampDto(new SourceFingerprintDto("test", "0123456789abcdef", 3), 9)));
        Assert.Equal("Generation 2 · abc", QueueView.InputStamp(
            new QueueInputStampDto(new SourceFingerprintDto("test", "abc", 1), 2)));
    }

    [Theory]
    [InlineData(@"C:\repo\tests\Example.Tests.csproj")]
    [InlineData("/repo/tests/Example.Tests.csproj")]
    public void ProjectNameHandlesDaemonPathsFromEitherPlatform(string project)
    {
        var item = new QueueItemDto(1, "TestProject", project, null, "Ready", 1, null, "Bulk",
            new QueueOriginDto(null, [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);
        Assert.Equal("Example.Tests", QueueView.Name(item));
    }

    [Fact]
    public void QueuedSelectionWithoutOneProjectHasAnActionableName()
    {
        var item = new QueueItemDto(1, "Plan", null, null, "Ready", 1, null, "Interactive",
            new QueueOriginDto("Targeted", [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);

        Assert.Equal("Selected tests", QueueView.Name(item));
        Assert.Equal("Affected tests", QueueView.Name(item with { Origin = item.Origin with { Trigger = "Affected" } }));
        Assert.Equal("Verify", QueueView.Name(item with { Origin = item.Origin with { Trigger = "Verify" } }));
        Assert.Equal("Run tests", QueueView.Name(item with { Origin = item.Origin with { Trigger = "Run tests" } }));
        Assert.Equal("File changes", QueueView.Name(item with { Origin = item.Origin with { Trigger = "File change" } }));
        Assert.Equal("Impact backfill", QueueView.Name(item with { Origin = item.Origin with { Trigger = "Backfill", RunId = "run-1" } }));
        Assert.Equal("Retry failed tests", QueueView.Name(item with { Origin = item.Origin with { Trigger = "Retry failed tests", RunId = "run-1" } }));
        Assert.Equal("Plan", QueueView.Name(item with { Origin = item.Origin with { RunId = "run-1" } }));
    }

    [Fact]
    public void PromotedCoverageWorkIsNotGroupedWithBackgroundMapping()
    {
        var item = new QueueItemDto(1, "MapCoverage", null, null, "Ready", 1, null, "Background",
            new QueueOriginDto(null, [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);

        Assert.True(QueueView.IsBackgroundMapping(item));
        Assert.False(QueueView.IsBackgroundMapping(item with { Lane = "Interactive" }));
        Assert.False(QueueView.IsBackgroundMapping(item with { Kind = "TestProject" }));
    }
}
