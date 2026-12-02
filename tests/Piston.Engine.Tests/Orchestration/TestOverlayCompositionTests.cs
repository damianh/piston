// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class TestOverlayCompositionTests
{
    private const string ProjA = "/src/A.Tests/A.Tests.csproj";
    private const string ProjB = "/src/B.Tests/B.Tests.csproj";

    private static TestResult Test(string fqn, TestStatus status = TestStatus.NotRun) =>
        new(fqn, fqn, status, TimeSpan.Zero, null, null, null, null);

    private static TestSuite Suite(string name, params TestResult[] tests) =>
        new(name, tests, DateTimeOffset.UnixEpoch, TimeSpan.Zero);

    private static Dictionary<string, TestStatus> StatusByFqn(IReadOnlyList<TestSuite> suites) =>
        suites.SelectMany(s => s.Tests).ToDictionary(t => t.FullyQualifiedName, t => t.Status);

    [Fact]
    public void FirstRun_DiscoveredTestsAreQueuedUntilTheRunnerReportsThem()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [],
            new Dictionary<string, IReadOnlyList<TestResult>>
            {
                [ProjA] = [Test("A.One"), Test("A.Two")],
                [ProjB] = [Test("B.One")],
            },
            new Dictionary<string, IReadOnlyList<TestSuite>> { [ProjA] = [Suite("A.Tests", Test("A.One", TestStatus.Running))] },
            filtered: false);

        (overlay.Select(s => s.Name)).ShouldBe(["A.Tests", "B.Tests"]);
        var status = StatusByFqn(overlay);
        (status["A.One"]).ShouldBe(TestStatus.Running);
        (status["A.Two"]).ShouldBe(TestStatus.NotRun);
        (status["B.One"]).ShouldBe(TestStatus.NotRun);
    }

    [Fact]
    public void LiveResultsReplaceSeededAndDiscoveredTests()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("A.One", TestStatus.Failed), Test("A.Two", TestStatus.Passed))],
            new Dictionary<string, IReadOnlyList<TestResult>> { [ProjA] = [Test("A.One"), Test("A.New")] },
            new Dictionary<string, IReadOnlyList<TestSuite>> { [ProjA] = [Suite("A.Tests", Test("A.One", TestStatus.Passed))] },
            filtered: false);

        var suite = (overlay).ShouldHaveSingleItem();
        (suite.Tests.Select(t => t.FullyQualifiedName)).ShouldBe(["A.One", "A.Two", "A.New"]);
        var status = StatusByFqn(overlay);
        (status["A.One"]).ShouldBe(TestStatus.Passed);
        (status["A.Two"]).ShouldBe(TestStatus.NotRun);
        (status["A.New"]).ShouldBe(TestStatus.NotRun);
    }

    [Fact]
    public void ProjectsWithTheSameFileNameKeepTheirOwnTestsAndIdentity()
    {
        var solutionDirectory = Path.Combine(Path.GetTempPath(), "piston-overlay");
        var first = Path.Combine(solutionDirectory, "One", "Tests.csproj");
        var second = Path.Combine(solutionDirectory, "Two", "Tests.csproj");
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [
                new TestSuite("Tests", [Test("Shared.Test", TestStatus.Passed)], DateTimeOffset.UnixEpoch, TimeSpan.Zero)
                    { ProjectId = "One/Tests.csproj" },
                new TestSuite("Tests", [Test("Shared.Test", TestStatus.Passed)], DateTimeOffset.UnixEpoch, TimeSpan.Zero)
                    { ProjectId = "Two/Tests.csproj" },
            ],
            new Dictionary<string, IReadOnlyList<TestResult>>
            {
                [first] = [Test("Shared.Test")],
                [second] = [Test("Shared.Test")],
            },
            new Dictionary<string, IReadOnlyList<TestSuite>>
            {
                [first] = [Suite("Tests", Test("Shared.Test", TestStatus.Failed))],
                [second] = [Suite("Tests", Test("Shared.Test", TestStatus.Passed))],
            },
            filtered: false,
            out _,
            out _,
            solutionDirectory: solutionDirectory);

        (overlay.Select(s => s.ProjectId)).ShouldBe(["One/Tests.csproj", "Two/Tests.csproj"]);
        (overlay.Select(s => (s.Tests).ShouldHaveSingleItem().Status)).ShouldBe([TestStatus.Failed, TestStatus.Passed]);
    }

    [Fact]
    public void FilteredRun_KnownTestsOutsideTheFilterKeepTheirLastStatus()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("A.One", TestStatus.Failed), Test("A.Two", TestStatus.Passed), Test("A.Three", TestStatus.Failed))],
            new Dictionary<string, IReadOnlyList<TestResult>> { [ProjA] = [Test("A.One"), Test("A.Two")] },
            new Dictionary<string, IReadOnlyList<TestSuite>> { [ProjA] = [Suite("A.Tests", Test("A.One", TestStatus.Running))] },
            filtered: true);

        var status = StatusByFqn(overlay);
        (status["A.One"]).ShouldBe(TestStatus.Running);
        (status["A.Two"]).ShouldBe(TestStatus.NotRun);
        (status["A.Three"]).ShouldBe(TestStatus.Failed);
    }

    [Fact]
    public void UnfilteredRun_TestsWithoutLiveResultsAreNotRun()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("A.One", TestStatus.Passed), Test("A.Removed", TestStatus.Passed))],
            new Dictionary<string, IReadOnlyList<TestResult>>(),
            new Dictionary<string, IReadOnlyList<TestSuite>> { [ProjA] = [Suite("A.Tests", Test("A.One", TestStatus.Passed))] },
            filtered: false);

        var status = StatusByFqn(overlay);
        (status["A.One"]).ShouldBe(TestStatus.Passed);
        (status["A.Removed"]).ShouldBe(TestStatus.NotRun);
    }

    [Fact]
    public void LiveTestsFromSolutionRunKeepTheirSuite()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [Suite("Some.Namespace", Test("Some.Namespace.T1", TestStatus.Passed))],
            new Dictionary<string, IReadOnlyList<TestResult>>(),
            new Dictionary<string, IReadOnlyList<TestSuite>> { ["/src/All.slnx"] = [Suite("Live", Test("X.New", TestStatus.Failed))] },
            filtered: false);

        (overlay.Select(s => s.Name)).ShouldBe(["Some.Namespace", "Live"]);
        var status = StatusByFqn(overlay);
        (status["Some.Namespace.T1"]).ShouldBe(TestStatus.NotRun);
        (status["X.New"]).ShouldBe(TestStatus.Failed);
    }

    [Fact]
    public void Rerun_LiveResultWithUnqualifiedDisplayNameReplacesTheSeededTest()
    {
        // sample-mixed.trx style: display name M, TRX identity Ns.C.M; the collector reports both names.
        var live = LiveResult("M", TestStatus.Running, "Ns.C.M");
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("Ns.C.M", TestStatus.Passed), Test("Ns.C.N", TestStatus.Passed))],
            new Dictionary<string, IReadOnlyList<TestResult>>(),
            new Dictionary<string, IReadOnlyList<TestSuite>> { [ProjA] = [Suite("…", live)] },
            filtered: false,
            out var expected,
            out var completed);

        var status = StatusByFqn(overlay);
        (status).ShouldBe(new Dictionary<string, TestStatus> { ["Ns.C.M"] = TestStatus.Running, ["Ns.C.N"] = TestStatus.NotRun });
        (expected).ShouldBe(2);
        (completed).ShouldBe(0);
    }

    [Fact]
    public void UnqualifiedDiscoveredNames_StandForTheProjectsKnownTests()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [],
            new Dictionary<string, IReadOnlyList<TestResult>>
            {
                [ProjA] = [Test("M"), Test("Other")],
                [ProjB] = [Test("M")],
            },
            new Dictionary<string, IReadOnlyList<TestSuite>>
            {
                [ProjA] = [Suite("…", LiveResult("M", TestStatus.Passed, "Ns.C1.M"), LiveResult("M", TestStatus.Running, "Ns.C2.M"))],
            },
            filtered: false,
            out var expected,
            out var completed);

        // Project A's "M" is covered by both live tests; project B's "M" is a different test and stays queued.
        (overlay.Single(s => s.Name == "A.Tests").Tests.Select(t => t.FullyQualifiedName)).ShouldBe(["Other", "Ns.C1.M", "Ns.C2.M"]);
        (overlay.Single(s => s.Name == "B.Tests").Tests.Select(t => t.FullyQualifiedName)).ShouldBe(["M"]);
        (expected).ShouldBe(4);
        (completed).ShouldBe(1);
    }

    [Fact]
    public void FilteredRun_UnqualifiedDiscoveredNameSelectsTheSeededTest()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("Ns.C1.M", TestStatus.Failed), Test("Ns.C1.N", TestStatus.Passed))],
            new Dictionary<string, IReadOnlyList<TestResult>> { [ProjA] = [Test("M")] },
            new Dictionary<string, IReadOnlyList<TestSuite>>(),
            filtered: true,
            out var expected,
            out var completed);

        var status = StatusByFqn(overlay);
        (status).ShouldBe(new Dictionary<string, TestStatus> { ["Ns.C1.M"] = TestStatus.NotRun, ["Ns.C1.N"] = TestStatus.Passed });
        (expected).ShouldBe(1);
        (completed).ShouldBe(0);
    }

    [Fact]
    public void FilteredRun_KnownResultsOutsideTheRunAreNotCountedAsProgress()
    {
        // Before discovery reports which tests the filter selects, nothing has run yet.
        _ = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("A.One", TestStatus.Passed), Test("A.Two", TestStatus.Passed))],
            new Dictionary<string, IReadOnlyList<TestResult>>(),
            new Dictionary<string, IReadOnlyList<TestSuite>>(),
            filtered: true,
            out var expected,
            out var completed);

        (expected).ShouldBe(0);
        (completed).ShouldBe(0);

        _ = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("A.One", TestStatus.Passed), Test("A.Two", TestStatus.Passed))],
            new Dictionary<string, IReadOnlyList<TestResult>> { [ProjA] = [Test("A.One")] },
            new Dictionary<string, IReadOnlyList<TestSuite>> { [ProjA] = [Suite("A.Tests", Test("A.One", TestStatus.Failed))] },
            filtered: true,
            out expected,
            out completed);

        (expected).ShouldBe(1);
        (completed).ShouldBe(1);
    }

    private static TestResult LiveResult(string displayName, TestStatus status, string fqn)
    {
        var tracker = new LiveResultTracker("A.Tests");
        _ = tracker.ApplyCollectorEvent(new LiveTestEvent(displayName, status, fqn));
        return tracker.Snapshot().Single().Tests.Single();
    }

    private static TestResult Test(string fqn, string framework, TestStatus status) =>
        Test(fqn, status) with { TargetFramework = framework };

    [Fact]
    public void MultiTargeted_LiveResultWithoutFramework_StandsForEveryFrameworkRow()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [Suite("A.Tests", Test("A.One", "net8.0", TestStatus.Passed), Test("A.One", "net10.0", TestStatus.Failed))],
            new Dictionary<string, IReadOnlyList<TestResult>> { [ProjA] = [Test("A.One")] },
            new Dictionary<string, IReadOnlyList<TestSuite>> { [ProjA] = [Suite("A.Tests", Test("A.One", TestStatus.Running))] },
            filtered: false);

        var tests = (overlay).ShouldHaveSingleItem().Tests;
        (tests.Select(t => t.ResultKey)).ShouldBe(["A.One [net8.0]", "A.One [net10.0]"]);
        foreach (var t in tests)
{
    (t.Status).ShouldBe(TestStatus.Running);
};
    }

    [Fact]
    public void MultiTargeted_FrameworkResultsReplaceTheDiscoveredPlaceholder()
    {
        var overlay = PistonOrchestrator.ComposeTestOverlay(
            [],
            new Dictionary<string, IReadOnlyList<TestResult>> { [ProjA] = [Test("A.One"), Test("A.Two")] },
            new Dictionary<string, IReadOnlyList<TestSuite>>
            {
                [ProjA] = [Suite("A.Tests", Test("A.One", "net8.0", TestStatus.Passed), Test("A.One", "net10.0", TestStatus.Failed))],
            },
            filtered: false);

        var tests = (overlay).ShouldHaveSingleItem().Tests;
        (tests.Select(t => t.ResultKey)).ShouldBe(["A.Two", "A.One [net8.0]", "A.One [net10.0]"]);
        (tests[0].Status).ShouldBe(TestStatus.NotRun);
        (tests[2].Status).ShouldBe(TestStatus.Failed);
    }
}
