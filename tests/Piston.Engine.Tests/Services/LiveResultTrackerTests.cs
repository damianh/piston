// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class LiveResultTrackerTests
{
    private static Dictionary<string, TestStatus> Results(LiveResultTracker tracker) =>
        tracker.Snapshot().SelectMany(s => s.Tests).ToDictionary(t => t.FullyQualifiedName, t => t.Status);

    [Fact]
    public void CollectorEvents_AreKeyedByQualifiedIdentity()
    {
        var tracker = new LiveResultTracker("MyProject.Tests");

        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Running, "Ns.C.M"));

        var suite = (tracker.Snapshot()).ShouldHaveSingleItem();
        (suite.Name).ShouldBe("MyProject.Tests");
        var test = (suite.Tests).ShouldHaveSingleItem();
        (test.FullyQualifiedName).ShouldBe("Ns.C.M");
        (test.DisplayName).ShouldBe("M");
        (test.Status).ShouldBe(TestStatus.Running);
    }

    [Fact]
    public void IdenticalMethodNamesInDifferentClasses_AreTrackedSeparately()
    {
        var tracker = new LiveResultTracker("MyProject.Tests");

        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Running, "Ns.C1.M"));
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Running, "Ns.C2.M"));
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Failed, "Ns.C1.M"));

        (Results(tracker)).ShouldBe(new Dictionary<string, TestStatus> { ["Ns.C1.M"] = TestStatus.Failed, ["Ns.C2.M"] = TestStatus.Running });
    }

    [Fact]
    public void ConsoleResult_IsMappedToTheIdentityTheCollectorReported()
    {
        var tracker = new LiveResultTracker("MyProject.Tests");

        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Running, "Ns.C.M"));
        _ = tracker.ApplyConsoleResult("M", TestStatus.Passed);
        // The collector's end event does not override the console result.
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Failed, "Ns.C.M"));

        (Results(tracker)).ShouldBe(new Dictionary<string, TestStatus> { ["Ns.C.M"] = TestStatus.Passed });
    }

    [Fact]
    public void ConsoleResult_BeforeTheCollectorNamesTheTest_MovesToItsIdentity()
    {
        var tracker = new LiveResultTracker("MyProject.Tests");

        _ = tracker.ApplyConsoleResult("M", TestStatus.Passed);
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Running, "Ns.C.M"));

        (Results(tracker)).ShouldBe(new Dictionary<string, TestStatus> { ["Ns.C.M"] = TestStatus.Passed });
    }

    [Fact]
    public void ConsoleResult_ForAnAmbiguousDisplayName_IsLeftToTheCollector()
    {
        var tracker = new LiveResultTracker("MyProject.Tests");
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Running, "Ns.C1.M"));
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Running, "Ns.C2.M"));

        (tracker.ApplyConsoleResult("M", TestStatus.Passed)).ShouldBeFalse();
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent("M", TestStatus.Passed, "Ns.C2.M"));

        (Results(tracker)).ShouldBe(new Dictionary<string, TestStatus> { ["Ns.C1.M"] = TestStatus.Running, ["Ns.C2.M"] = TestStatus.Passed });
    }

    [Fact]
    public void WithoutTheCollector_ConsoleResultsAreKeyedByDisplayName()
    {
        var tracker = new LiveResultTracker("MyProject.Tests");

        _ = tracker.ApplyConsoleResult("Ns.C.M", TestStatus.Failed);

        (Results(tracker)).ShouldBe(new Dictionary<string, TestStatus> { ["Ns.C.M"] = TestStatus.Failed });
    }
}
