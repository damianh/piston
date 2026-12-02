// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.Models;

public sealed class ExecutionLogTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void Append_KeepsEntriesInOrder()
    {
        var log = new ExecutionLog("/sln/A.Tests.csproj", () => Start);

        log.Append("stdout", "one");
        log.Write("Runner", "two");

        (log.Entries.Select(e => e.Message)).ShouldBe(["one", "two"]);
        (log.Entries.Select(e => e.Category)).ShouldBe(["stdout", "Runner"]);
        (log.OmittedEntries).ShouldBe(0);
        (log.ProjectPath).ShouldBe("/sln/A.Tests.csproj");
        (log.StartedAt).ShouldBe(Start);
    }

    [Fact]
    public void Append_BeyondCapacity_KeepsHeadAndTailAndMarksTheGap()
    {
        var log = new ExecutionLog("p", () => Start);
        const int extra = 42;
        var total = ExecutionLog.HeadCapacity + ExecutionLog.TailCapacity + extra;

        for (var i = 0; i < total; i++)
        {
            log.Append("stdout", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var entries = log.Entries;
        (log.OmittedEntries).ShouldBe(extra);
        (entries.Count).ShouldBe(ExecutionLog.HeadCapacity + 1 + ExecutionLog.TailCapacity);
        (entries[0].Message).ShouldBe("0");
        (entries[ExecutionLog.HeadCapacity - 1].Message).ShouldBe((ExecutionLog.HeadCapacity - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));

        var marker = entries[ExecutionLog.HeadCapacity];
        (marker.Category).ShouldBe(ExecutionLog.OmittedCategory);
        (marker.Message).Contains($"{extra} line(s) omitted", StringComparison.Ordinal).ShouldBeTrue();

        (entries[ExecutionLog.HeadCapacity + 1].Message).ShouldBe((ExecutionLog.HeadCapacity + extra).ToString(System.Globalization.CultureInfo.InvariantCulture));
        (entries[^1].Message).ShouldBe((total - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Append_TruncatesLongMessages()
    {
        var log = new ExecutionLog("p");

        log.Append("stdout", new string('x', ExecutionLog.MaxMessageLength + 100));

        var message = (log.Entries).ShouldHaveSingleItem().Message;
        (message.Length).ShouldBe(ExecutionLog.MaxMessageLength + 2);
        (message).EndsWith(" …", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void Complete_RecordsTheFirstCompletionOnly()
    {
        var now = Start;
        var log = new ExecutionLog("p", () => now);
        (log.CompletedAt).ShouldBeNull();

        now = Start.AddSeconds(3);
        log.Complete();
        now = Start.AddSeconds(9);
        log.Complete();

        (log.CompletedAt).ShouldBe(Start.AddSeconds(3));
    }

    [Fact]
    public void AttachTo_SetsTheLogOnEverySuite()
    {
        var log = new ExecutionLog("p") { Runner = "VSTest", ExitCode = 1 };
        IReadOnlyList<TestSuite> suites =
        [
            new("A (net8.0)", [], Start, TimeSpan.Zero),
            new("A (net10.0)", [], Start, TimeSpan.Zero) { RunId = "r1" },
        ];

        var attached = log.AttachTo(suites);

        foreach (var s in attached)
{
    (s.ExecutionLog).ShouldBeSameAs(log);
};
        (attached[1].RunId).ShouldBe("r1");
        (log.AttachTo([])).ShouldBeEmpty();
    }

    [Fact]
    public async Task Append_IsSafeFromManyThreads()
    {
        var log = new ExecutionLog("p");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                log.Append("stdout", $"{t}:{i}");
            }
        }, TestContext.Current.CancellationToken)));

        (log.OmittedEntries).ShouldBe(8000 - ExecutionLog.HeadCapacity - ExecutionLog.TailCapacity);
    }
}
