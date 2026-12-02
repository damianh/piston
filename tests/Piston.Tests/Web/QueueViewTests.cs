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
        (QueueView.Worker(worker)).ShouldBe(expected);

    [Fact]
    public void ReadyItemsShowTheirDispatchPositionWithoutChangingOtherStatusSymbols()
    {
        var item = new QueueItemDto(1, "TestProject", null, null, "Ready", 12, null, "Bulk",
            new QueueOriginDto(null, [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);

        (QueueView.Symbol(item)).ShouldBe("12");
        (QueueView.State(item)).ShouldBe("Ready, queue position 12");
        (QueueView.Symbol(item with { Position = 0 })).ShouldBe("○");
        (QueueView.Symbol(item with { State = "WaitingForResource" })).ShouldBe("◆");
        (QueueView.State(item with { State = "WaitingForResource" })).ShouldBe("Waiting for a resource");
    }

    [Fact]
    public void InputStampDistinguishesMissingAndCapturedInputs()
    {
        (QueueView.InputStamp(null)).ShouldBe("Not captured");
        (QueueView.InputStamp(
            new QueueInputStampDto(new SourceFingerprintDto("test", "0123456789abcdef", 3), 9))).ShouldBe("Generation 9 · 0123456789ab");
        (QueueView.InputStamp(
            new QueueInputStampDto(new SourceFingerprintDto("test", "abc", 1), 2))).ShouldBe("Generation 2 · abc");
    }

    [Theory]
    [InlineData(@"C:\repo\tests\Example.Tests.csproj")]
    [InlineData("/repo/tests/Example.Tests.csproj")]
    public void ProjectNameHandlesDaemonPathsFromEitherPlatform(string project)
    {
        var item = new QueueItemDto(1, "TestProject", project, null, "Ready", 1, null, "Bulk",
            new QueueOriginDto(null, [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);
        (QueueView.Name(item)).ShouldBe("Example.Tests");
    }

    [Fact]
    public void QueuedSelectionWithoutOneProjectHasAnActionableName()
    {
        var item = new QueueItemDto(1, "Plan", null, null, "Ready", 1, null, "Interactive",
            new QueueOriginDto("Targeted", [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);

        (QueueView.Name(item)).ShouldBe("Selected tests");
        (QueueView.Name(item with { Origin = item.Origin with { Trigger = "Affected" } })).ShouldBe("Affected tests");
        (QueueView.Name(item with { Origin = item.Origin with { Trigger = "Verify" } })).ShouldBe("Verify");
        (QueueView.Name(item with { Origin = item.Origin with { Trigger = "Run tests" } })).ShouldBe("Run tests");
        (QueueView.Name(item with { Origin = item.Origin with { Trigger = "File change" } })).ShouldBe("File changes");
        (QueueView.Name(item with { Origin = item.Origin with { Trigger = "Backfill", RunId = "run-1" } })).ShouldBe("Impact backfill");
        (QueueView.Name(item with { Origin = item.Origin with { Trigger = "Retry failed tests", RunId = "run-1" } })).ShouldBe("Retry failed tests");
        (QueueView.Name(item with { Origin = item.Origin with { RunId = "run-1" } })).ShouldBe("Plan");
    }

    [Fact]
    public void PromotedCoverageWorkIsNotGroupedWithBackgroundMapping()
    {
        var item = new QueueItemDto(1, "MapCoverage", null, null, "Ready", 1, null, "Background",
            new QueueOriginDto(null, [], null), null, 0, null, DateTimeOffset.UtcNow, null, null, null, null, [], 0, null);

        (QueueView.IsBackgroundMapping(item)).ShouldBeTrue();
        (QueueView.IsBackgroundMapping(item with { Lane = "Interactive" })).ShouldBeFalse();
        (QueueView.IsBackgroundMapping(item with { Kind = "TestProject" })).ShouldBeFalse();
    }
}
