// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorSelectiveBuildTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-selective-{Guid.NewGuid():N}");

    private const string Lib = "/repo/Lib/Lib.csproj";
    private const string LibTests = "/repo/Lib.Tests/Lib.Tests.csproj";
    private const string LibTestsId = "Lib.Tests/Lib.Tests.csproj";

    [Fact]
    public void BuildTargetPaths_IncludesAffectedTestProjects()
    {
        var result = new ImpactAnalysisResult([Lib], [LibTests], RequiresGraphRebuild: false, IsFullRun: false);

        (result.BuildTargetPaths).ShouldBe([Lib, LibTests]);
    }

    [Fact]
    public void BuildTargetPaths_TestOnlyChange_IsTheTestProject()
    {
        var result = new ImpactAnalysisResult([], [LibTests], RequiresGraphRebuild: false, IsFullRun: false);

        (result.BuildTargetPaths).ShouldBe([LibTests]);
    }

    [Fact]
    public void BuildTargetPaths_FullRun_IsEmpty()
    {
        var result = new ImpactAnalysisResult([], [], RequiresGraphRebuild: false, IsFullRun: true);

        (result.BuildTargetPaths).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullRunPreservesOnlyResultsOfInterruptedProjects(bool superseded)
    {
        var oldA = new TestSuite("A", [], DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = LibTestsId };
        var oldB = new TestSuite("B", [], DateTimeOffset.UnixEpoch, TimeSpan.Zero) { ProjectId = "Other.csproj" };
        var newB = oldB with { Timestamp = DateTimeOffset.UtcNow };
        var projects = new[] { new ProjectTestResult(LibTests, [], null, [], false) { Superseded = superseded, Cancelled = !superseded } };

        var merged = PistonOrchestrator.MergeUnfinishedFullRunResults([oldA, oldB], [newB], projects, "/repo");

        (merged).ShouldBe([oldA, newB]);
    }

    [Fact]
    public void SupersededSolutionRunPreservesPreviouslyKnownResults()
    {
        var old = new TestSuite("A", [], DateTimeOffset.UnixEpoch, TimeSpan.Zero);
        var projects = new[] { new ProjectTestResult("/repo/s.slnx", [], null, [], false) { Superseded = true } };

        var merged = PistonOrchestrator.MergeUnfinishedFullRunResults([old], [], projects, "/repo");

        (merged).ShouldBe([old]);
    }

    [Fact]
    public void MergeTestSuites_ReplacesADiscoveryOnlySuite_WhoseTestNamesDifferFromTheResults()
    {
        static TestResult T(string fqn, TestStatus status) =>
            new(fqn, fqn, status, TimeSpan.Zero, null, null, null, null);

        var existing = new[]
        {
            new TestSuite("LibTests", [T("A", TestStatus.NotRun)], DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = LibTestsId, DiscoveryOnly = true },
            new TestSuite("Other", [T("Other.T.C", TestStatus.Passed)], DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = "Other.csproj", DiscoveryOnly = true },
        };
        var results = new[]
        {
            new TestSuite("LibTests", [T("Lib.T.A", TestStatus.Passed)], DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = LibTestsId },
        };

        var merged = PistonOrchestrator.MergeTestSuites(existing, results).SelectMany(s => s.Tests).Select(t => t.FullyQualifiedName);

        (merged).ShouldBe(["Other.T.C", "Lib.T.A"]);
    }

    [Fact]
    public void MergeTestSuites_ReplacesRerunTestsByFqn_EvenWhenSuiteNamesDiffer()
    {
        static TestResult T(string fqn, TestStatus status) =>
            new(fqn, fqn, status, TimeSpan.Zero, null, null, null, null);

        var existing = new[]
        {
            new TestSuite("@machine 10:00:00", [T("Lib.T.A", TestStatus.Passed), T("Lib.T.B", TestStatus.Passed)], DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = LibTestsId },
            new TestSuite("@machine 10:00:01", [T("Other.T.C", TestStatus.Passed)], DateTimeOffset.UtcNow, TimeSpan.Zero),
        };
        var rerun = new[]
        {
            new TestSuite("@machine 10:05:00", [T("Lib.T.A", TestStatus.Failed)], DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = LibTestsId },
        };

        var merged = PistonOrchestrator.MergeTestSuites(existing, rerun).SelectMany(s => s.Tests).ToList();

        (merged.Count).ShouldBe(3);
        ((merged).Where(t => t.FullyQualifiedName == "Lib.T.A").ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);
        (merged).Any(t => t.FullyQualifiedName == "Lib.T.B" && t.Status == TestStatus.Passed).ShouldBeTrue();
        (merged).Any(t => t.FullyQualifiedName == "Other.T.C" && t.Status == TestStatus.Passed).ShouldBeTrue();
    }

    [Fact]
    public void MergeTestSuites_PartialRerunsKeepOnlyLatestLogPerProject()
    {
        static TestResult T(string fqn) =>
            new(fqn, fqn, TestStatus.Passed, TimeSpan.Zero, null, null, null, null);

        var untouched = T("Lib.T.Untouched") with { Output = "retained output" };
        var otherLog = new ExecutionLog("/repo/Other.Tests/Other.Tests.csproj");
        IReadOnlyList<TestSuite> merged =
        [
            new TestSuite("original", [T("Lib.T.A"), T("Lib.T.B"), untouched], DateTimeOffset.UtcNow, TimeSpan.Zero)
            {
                ProjectId = LibTestsId,
                ExecutionLog = new ExecutionLog(LibTests),
            },
            new TestSuite("Other.Tests", [T("Other.T.C")], DateTimeOffset.UtcNow, TimeSpan.Zero)
            {
                ExecutionLog = otherLog,
            },
        ];

        for (var i = 0; i < PistonState.MaxRecentRuns + 2; i++)
        {
            var latestLog = new ExecutionLog(LibTests);
            merged = PistonOrchestrator.MergeTestSuites(merged,
                [new TestSuite($"partial-{i}", [T(i % 2 == 0 ? "Lib.T.A" : "Lib.T.B")],
                    DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = LibTestsId, ExecutionLog = latestLog }]);

            var retainedLog = (merged).Where(s => s.ExecutionLog?.ProjectPath == LibTests).ShouldHaveSingleItem();
            (retainedLog.ExecutionLog).ShouldBeSameAs(latestLog);
            (merged.Single(s => s.Name == "Other.Tests").ExecutionLog).ShouldBeSameAs(otherLog);
            (merged.Sum(s => s.Tests.Count)).ShouldBe(4);
            (merged.SelectMany(s => s.Tests).Single(t => t.FullyQualifiedName == untouched.FullyQualifiedName)).ShouldBeSameAs(untouched);
        }
    }

    [Fact]
    public void MergeTestSuites_FrameworkResultReplacesOnlyThatFramework()
    {
        static TestResult T(string fqn, string? framework, TestStatus status) =>
            new(fqn, fqn, status, TimeSpan.Zero, null, null, null, null) { TargetFramework = framework };

        var existing = new[]
        {
            new TestSuite("Lib.Tests", [T("Lib.T.A", "net8.0", TestStatus.Passed), T("Lib.T.A", "net10.0", TestStatus.Passed)], DateTimeOffset.UtcNow, TimeSpan.Zero),
        };

        var oneFramework = PistonOrchestrator.MergeTestSuites(
            existing,
            [new TestSuite("Lib.Tests", [T("Lib.T.A", "net10.0", TestStatus.Failed)], DateTimeOffset.UtcNow, TimeSpan.Zero)])
            .SelectMany(s => s.Tests).ToList();
        ((oneFramework).Where(t => t.TargetFramework == "net8.0").ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Passed);
        ((oneFramework).Where(t => t.TargetFramework == "net10.0").ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);

        var anyFramework = PistonOrchestrator.MergeTestSuites(
            existing,
            [new TestSuite("Lib.Tests", [T("Lib.T.A", null, TestStatus.Failed)], DateTimeOffset.UtcNow, TimeSpan.Zero)])
            .SelectMany(s => s.Tests).ToList();
        ((anyFramework).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("net10.0", "net10.0")]
    [InlineData("net10.0", null)]
    [InlineData(null, "net10.0")]
    public void MergeTestSuites_SharedTestNamesOnlyReplaceResultsInTheirOwnProject(string? oldFramework, string? newFramework)
    {
        var oldResult = new TestResult("Shared.Test", "Shared.Test", TestStatus.Passed, TimeSpan.Zero, null, null, null, null)
        {
            TargetFramework = oldFramework,
        };
        var first = new TestSuite("Tests", [oldResult], DateTimeOffset.UnixEpoch, TimeSpan.Zero)
        {
            ProjectId = "One/Tests.csproj",
        };
        var second = first with { ProjectId = "Two/Tests.csproj", RunId = "untouched" };
        var rerun = first with { Tests = [oldResult with { Status = TestStatus.Failed, TargetFramework = newFramework }] };

        var merged = PistonOrchestrator.MergeTestSuites([first, second], [rerun]);

        (merged.Count).ShouldBe(2);
        var untouched = (merged).Where(s => s.Key == second.Key).ShouldHaveSingleItem();
        (untouched.Tests).ShouldBe(second.Tests);
        (untouched.RunId).ShouldBe(second.RunId);
        (((merged).Where(s => s.Key == first.Key).ShouldHaveSingleItem().Tests).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Failed);
    }

    [Fact]
    public async Task RunSelected_PreservesTheOtherProjectsSharedTestAndRunLog()
    {
        const string firstPath = "/repo/One/Tests.csproj";
        const string secondPath = "/repo/Two/Tests.csproj";
        var result = new TestResult("Shared.Test", "Shared.Test", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
        var suite = new TestSuite("Tests", [result], DateTimeOffset.UnixEpoch, TimeSpan.Zero);
        var runner = new RecordingTestRunner
        {
            ResultsByProject = new() { [firstPath] = [suite], [secondPath] = [suite] },
        };
        var state = new PistonState();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(), runner,
            new FixedImpactAnalyzer(new([], [], false, false)) { TestProjects = [firstPath, secondPath] }, state);
        await orchestrator.StartAsync("/repo/All.slnx");
        await WaitForAsync(() => state.LastRun is not null);
        var untouched = (state.TestSuites).Where(s => s.Key == "Two/Tests.csproj").ShouldHaveSingleItem();

        var run = await orchestrator.RunSelectedAsync(new TestSelection(["One/Tests.csproj"], ["Shared.Test"]));

        (state.TestSuites.Count).ShouldBe(2);
        var preserved = (state.TestSuites).Where(s => s.Key == "Two/Tests.csproj").ShouldHaveSingleItem();
        (preserved.Tests).ShouldBe(untouched.Tests);
        (preserved.RunId).ShouldBe(untouched.RunId);
        (untouched.RunId).ShouldNotBe(run.RunId);
        (state.FindRun(untouched.RunId!)).ShouldNotBeNull();
    }

    [Fact]
    public async Task SolutionFallback_PreservesDistinctSuiteIdentitiesDuringAndAfterTheRun()
    {
        var test = new TestResult("Shared.Test", "Shared.Test", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
        TestSuite[] suites =
        [
            new("One", [test], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
            new("Two", [test], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
        ];
        var state = new PistonState();
        var overlays = new List<IReadOnlyList<TestSuite>>();
        state.StateChanged += () =>
        {
            if (state.InProgressSuites.Count > 0)
            {
                overlays.Add(state.InProgressSuites);
            }
        };
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            new RecordingTestRunner { ResultsByProject = new() { ["/repo/All.slnx"] = suites } },
            new FixedImpactAnalyzer(new([], [], false, false)) { TestProjects = [] }, state);

        await orchestrator.StartAsync("/repo/All.slnx");
        await WaitForAsync(() => state.LastRun is not null);

        (state.LastRun!.Suites.Select(s => s.Key)).ShouldBe(["One", "Two"]);
        (overlays).ShouldNotBeEmpty();
        foreach (var overlay in overlays)
{
    (overlay.Select(s => s.Key)).ShouldBe(["One", "Two"]);
};
    }

    [Theory]
    [InlineData(new[] { Lib }, new[] { LibTests }, new[] { Lib, LibTests })]
    [InlineData(new string[0], new[] { LibTests }, new[] { LibTests })]
    public async Task SelectiveRun_BuildsAffectedTestProjects_BeforeRunningThem(
        string[] affected, string[] affectedTests, string[] expectedBuildTargets)
    {
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var build = new RecordingBuildService();
        var runner = SuccessfulRunner(LibTests);
        var analyzer = new FixedImpactAnalyzer(
            new ImpactAnalysisResult(affected, affectedTests, RequiresGraphRebuild: false, IsFullRun: false));

        using var orchestrator = new PistonOrchestrator(watcher, build, runner, analyzer, state);
        await orchestrator.StartAsync("/repo/All.slnx");
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent("/repo/x.cs", WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow));
        await runner.WaitForCallsAsync(2);

        (build.Calls[0]).ShouldBeNull();
        (build.Calls[1]).ShouldBe(expectedBuildTargets);
        (runner.Calls[1]).ShouldBe(affectedTests);
    }

    [Fact]
    public async Task SelectiveRun_WithNoAffectedTestProjects_BuildsButSkipsTests()
    {
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var build = new RecordingBuildService();
        var runner = SuccessfulRunner(LibTests);
        var analyzer = new FixedImpactAnalyzer(
            new ImpactAnalysisResult([Lib], [], RequiresGraphRebuild: false, IsFullRun: false));

        using var orchestrator = new PistonOrchestrator(watcher, build, runner, analyzer, state);
        await orchestrator.StartAsync("/repo/All.slnx");
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent("/repo/Lib/x.cs", WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow));
        await build.WaitForCallsAsync(2);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (state.Phase != PistonPhase.Watching && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, _ct);
        }

        (state.Phase).ShouldBe(PistonPhase.Watching);
        (build.Calls[1]).ShouldBe([Lib]);
        _ = (runner.Calls).ShouldHaveSingleItem(); // only the initial full run executed tests
    }

    [Fact]
    public async Task RunSelected_BuildsAndRunsTheSelection_IgnoringTheUserFilter()
    {
        var state = new PistonState { TestFilter = "Category=Slow" };
        var build = new RecordingBuildService();
        var runner = new RecordingTestRunner();
        var analyzer = new FixedImpactAnalyzer(
            new ImpactAnalysisResult([], [], RequiresGraphRebuild: false, IsFullRun: false));

        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), build, runner, analyzer, state);
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);

        var run = await orchestrator.RunSelectedAsync(
            new TestSelection([LibTestsId], ["Lib.T.A(x: 1)", "Lib.T.A(x: 2)", "Lib.T.B"]));

        (run.Trigger).ShouldBe(TestRunTrigger.Targeted);
        (run.Scope).ShouldBe(TestRunScope.Selective);
        (run.Context!.UserFilter).ShouldBeNull();
        (run.Context.EffectiveFilter).ShouldBe("FullyQualifiedName=Lib.T.A|FullyQualifiedName=Lib.T.B");
        (build.Calls[1]).ShouldBe([LibTests]);
        (runner.Calls[1]).ShouldBe([LibTests]);
        (runner.Filters[1]).ShouldBe(run.Context.EffectiveFilter);
    }

    [Fact]
    public async Task RunSelected_TestWithACustomDisplayName_IsFilteredByItsMethod()
    {
        var state = new PistonState();
        var runner = new RecordingTestRunner();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            runner, new FixedImpactAnalyzer(new([], [], false, false)), state);
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (state.LastRun is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, _ct);
        }

        state.TestSuites =
        [
            new TestSuite("Lib.Tests",
                [new("Lib.T.nice name", "nice name", TestStatus.Passed, TimeSpan.Zero, null, null, null, null) { Method = "Lib.T.M" }],
                DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = LibTestsId },
        ];

        var run = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId], ["Lib.T.nice name"]));

        (run.Context!.EffectiveFilter).ShouldBe("FullyQualifiedName=Lib.T.M");
    }

    [Fact]
    public async Task RunSelected_TestNameWithADoubleQuote_IsRejected()
    {
        var runner = new RecordingTestRunner();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            runner, new FixedImpactAnalyzer(new([], [], false, false)), new PistonState());
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);

        _ = await (() => orchestrator.RunSelectedAsync(
            new TestSelection([LibTestsId], ["X\" --settings \"/tmp/extra.runsettings"]))).ShouldThrowExactlyAsync<ArgumentException>();
        _ = (runner.Calls).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RunSelected_WholeProject_RunsWithoutAFilter()
    {
        var runner = new RecordingTestRunner();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            runner, new FixedImpactAnalyzer(new([], [], false, false)), new PistonState());
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);

        var run = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));

        (run.Context!.EffectiveFilter).ShouldBeNull();
        (runner.Filters[1]).ShouldBeNull();
    }

    [Fact]
    public async Task RunSelected_ProjectsSharingAName_RunsOnlyTheSelectedProject()
    {
        const string otherTests = "/repo/Other/Lib.Tests.csproj";
        var runner = new RecordingTestRunner();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            runner, new FixedImpactAnalyzer(new([], [], false, false)) { TestProjects = [LibTests, otherTests] },
            new PistonState());
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);

        _ = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId], ["Lib.T.A"]));

        (runner.Calls[1]).ShouldBe([LibTests]);
        var otherProjectId = "Other/Lib.Tests.csproj";
        _ = await orchestrator.RunSelectedAsync(new TestSelection([otherProjectId], ["Lib.T.A"]));
        (runner.Calls[2]).ShouldBe([otherTests]);
    }

    [Fact]
    public async Task RunSelected_ShortNameIsRejected()
    {
        var runner = new RecordingTestRunner();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            runner, new FixedImpactAnalyzer(new([], [], false, false)) { TestProjects = [LibTests] }, new PistonState());
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);

        var ex = await (() =>
            orchestrator.RunSelectedAsync(new TestSelection(["Lib.Tests"]))).ShouldThrowExactlyAsync<ArgumentException>();
        (ex.Message).Contains("not a test project", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task RunSelected_UnknownProject_IsRejected()
    {
        var runner = new RecordingTestRunner();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            runner, new FixedImpactAnalyzer(new([], [], false, false)), new PistonState());
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);

        var ex = await (() => orchestrator.RunSelectedAsync(new TestSelection(["Nope.Tests/Nope.Tests.csproj"]))).ShouldThrowExactlyAsync<ArgumentException>();
        (ex.Message).Contains("Nope.Tests", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task RunSelected_ReturnsTheAcceptedRunBeforePublishingSlowPipelineUpdates()
    {
        var state = new PistonState();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            new RecordingTestRunner(), TempAnalyzer(new([], [], false, false)), state);
        await StartInTempRepoAsync(orchestrator, state);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        using var release = new ManualResetEventSlim();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStateChanged()
        {
            if (state.CurrentRun?.Trigger == TestRunTrigger.Targeted)
            {
                _ = publishing.TrySetResult();
                release.Wait(_ct);
            }
        }

        state.StateChanged += OnStateChanged;
        // Keep the admission call separate from the task for the eventual run result.
        var admission = Task.Factory.StartNew(() => orchestrator.RunSelectedAsync(new TestSelection([LibTestsId])),
            _ct, TaskCreationOptions.None, TaskScheduler.Default);
        try
        {
            await publishing.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var run = await admission.WaitAsync(TimeSpan.FromSeconds(3), _ct);
            (run.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            release.Set();
            state.StateChanged -= OnStateChanged;
            _ = await admission.Unwrap().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        }
    }

    [Fact]
    public async Task RunSelected_WhileARunIsActive_IsRejectedWithoutCancellingIt()
    {
        var runner = new RecordingTestRunner { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), new RecordingBuildService(),
            runner, new FixedImpactAnalyzer(new([], [], false, false)), new PistonState());
        await orchestrator.StartAsync("/repo/All.slnx");
        await runner.WaitForCallsAsync(1);

        var ex = await (() => orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]))).ShouldThrowExactlyAsync<InvalidOperationException>();
        (ex.Message).Contains("already in progress", StringComparison.Ordinal).ShouldBeTrue();
        (runner.LastToken.IsCancellationRequested).ShouldBeFalse();

        runner.Gate.SetResult();
    }

    [Fact]
    public async Task ScheduledSelectedRunsWaitInTheQueueAndCanBeCancelled()
    {
        var state = new PistonState();
        var runner = new RecordingTestRunner { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\All.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new RecordingBuildService(), runner,
            new FixedImpactAnalyzer(new([], [], false, false)), state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync("/repo/All.slnx");
            await runner.WaitForCallsAsync(1);
            var startupToken = runner.LastToken;
            var cancelled = orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));
            var selected = orchestrator.RunSelectedAsync(new TestSelection([LibTestsId], ["Lib.T.A"]));
            await scheduler.SettledAsync().WaitAsync(_ct);
            var queued = scheduler.Snapshot.Items.Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Targeted").OrderBy(item => item.Id.Value).ToArray();
            (queued.Length).ShouldBe(2);
            foreach (var item in queued)
{
    (item.State).ShouldNotBe(WorkState.Running);
};
            (startupToken.IsCancellationRequested).ShouldBeFalse();
            (await scheduler.TryCancelAsync(queued[0].Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
            ((await cancelled.WaitAsync(_ct)).Status).ShouldBe(TestRunStatus.Cancelled);

            runner.Gate.SetResult();
            var run = await selected.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (run.Trigger).ShouldBe(TestRunTrigger.Targeted);
            (run.Context!.EffectiveFilter).ShouldBe("FullyQualifiedName=Lib.T.A");
            (runner.Calls.Count).ShouldBe(2);
        }
        finally
        {
            _ = runner.Gate.TrySetResult();
        }
    }

    [Fact]
    public async Task RunNextReordersQueuedSelectedRuns()
    {
        var runner = new RecordingTestRunner { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\All.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new RecordingBuildService(), runner,
            new FixedImpactAnalyzer(new([], [], false, false)), new PistonState(),
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync("/repo/All.slnx");
            await runner.WaitForCallsAsync(1);
            var first = orchestrator.RunSelectedAsync(new TestSelection([LibTestsId], ["Lib.T.A"]));
            var second = orchestrator.RunSelectedAsync(new TestSelection([LibTestsId], ["Lib.T.B"]));
            await scheduler.SettledAsync().WaitAsync(_ct);
            var queued = scheduler.Snapshot.Items.Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Targeted").OrderBy(item => item.Id.Value).ToArray();
            (queued.Length).ShouldBe(2);
            (await scheduler.TryRunNextAsync(queued[1].Id)).ShouldBeTrue();

            runner.Gate.SetResult();
            _ = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (runner.Filters.Skip(1)).ShouldBe(["FullyQualifiedName=Lib.T.B", "FullyQualifiedName=Lib.T.A"]);
        }
        finally
        {
            _ = runner.Gate.TrySetResult();
        }
    }

    [Fact]
    public async Task StopCancelsSelectedRunsWaitingForThePipeline()
    {
        var runner = new RecordingTestRunner { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\All.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new RecordingBuildService(), runner,
            new FixedImpactAnalyzer(new([], [], false, false)), new PistonState(),
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync("/repo/All.slnx");
            await runner.WaitForCallsAsync(1);
            var selected = orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));
            orchestrator.Stop();
            ((await selected.WaitAsync(TimeSpan.FromSeconds(10), _ct)).Status).ShouldBe(TestRunStatus.Cancelled);
            _ = (runner.Calls).ShouldHaveSingleItem();
        }
        finally
        {
            _ = runner.Gate.TrySetResult();
        }
    }

    [Fact]
    public async Task ResetCancelsSelectedRunsQueuedBeforeTheBarrier()
    {
        var runner = new RecordingTestRunner { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\All.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new RecordingBuildService(), runner,
            new FixedImpactAnalyzer(new([], [], false, false)), new PistonState(),
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync("/repo/All.slnx");
            await runner.WaitForCallsAsync(1);
            var selected = orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));
            await scheduler.SettledAsync().WaitAsync(_ct);
            await orchestrator.ResetAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
            ((await selected.WaitAsync(TimeSpan.FromSeconds(10), _ct)).Status).ShouldBe(TestRunStatus.Cancelled);
        }
        finally
        {
            _ = runner.Gate.TrySetResult();
        }
    }

    [Fact]
    public async Task CancellingRunningSelectedDemandCancelsItsPipeline()
    {
        var runner = new RecordingTestRunner();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\All.slnx", "test", 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new RecordingBuildService(), runner,
            new FixedImpactAnalyzer(new([], [], false, false)), new PistonState(),
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync("/repo/All.slnx");
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        runner.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var selected = orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));
            await runner.WaitForCallsAsync(2);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var demand = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Targeted" && item.State == WorkState.Running).ShouldHaveSingleItem();
            (await scheduler.TryCancelAsync(demand.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
            ((await selected.WaitAsync(TimeSpan.FromSeconds(10), _ct)).Status).ShouldBe(TestRunStatus.Cancelled);
            (runner.LastToken.IsCancellationRequested).ShouldBeTrue();
        }
        finally
        {
            _ = runner.Gate.TrySetResult();
        }
    }

    [Fact]
    public async Task RunSelected_SourcesUnchangedSinceASuccessfulBuild_ReusesTheBuild()
    {
        var state = new PistonState();
        var build = new RecordingBuildService();
        var runner = new RecordingTestRunner();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), build, runner,
            TempAnalyzer(new([], [], false, false)), state);
        await StartInTempRepoAsync(orchestrator, state);

        var first = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId], ["Lib.T.A"]));
        var second = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));

        _ = (build.Calls).ShouldHaveSingleItem();
        (first.Build!.Status).ShouldBe(BuildStatus.Skipped);
        (second.Build!.Status).ShouldBe(BuildStatus.Skipped);
        (runner.Calls[2]).ShouldBe([TempLibTests]);
    }

    [Fact]
    public async Task RunSelected_AfterASourceEdit_Builds()
    {
        var state = new PistonState();
        var build = new RecordingBuildService();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), build, new RecordingTestRunner(),
            TempAnalyzer(new([], [], false, false)), state);
        await StartInTempRepoAsync(orchestrator, state);

        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int X; }");
        var run = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));

        (build.Calls.Count).ShouldBe(2);
        (run.Build!.Status).ShouldBe(BuildStatus.Succeeded);
    }

    [Fact]
    public async Task RunSelected_AfterAFailedBuild_Builds()
    {
        var state = new PistonState();
        var build = new RecordingBuildService { Status = BuildStatus.Failed };
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), build, new RecordingTestRunner(),
            TempAnalyzer(new([], [], false, false)), state);
        await StartInTempRepoAsync(orchestrator, state);

        build.Status = BuildStatus.Succeeded;
        var run = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));

        (build.Calls.Count).ShouldBe(2);
        (run.Build!.Status).ShouldBe(BuildStatus.Succeeded);
    }

    [Fact]
    public async Task RunSelected_WhenTheLastBuildDidNotCoverTheProject_Builds()
    {
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var build = new RecordingBuildService();
        using var orchestrator = new PistonOrchestrator(watcher, build, SuccessfulRunner(TempLibTests),
            TempAnalyzer(new([Lib], [], false, false)), state);
        await StartInTempRepoAsync(orchestrator, state);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(Path.Combine(_root, "Code.cs"), WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow));
        await WaitForAsync(() => state.LastRun is { Trigger: TestRunTrigger.FileChange });

        var run = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));

        (build.Calls[1]).ShouldBe([Lib]);
        (build.Calls[2]).ShouldBe([TempLibTests]);
        (run.Build!.Status).ShouldBe(BuildStatus.Succeeded);
    }

    [Fact]
    public async Task RunSelected_WhenTheTestOutputIsMissing_Builds()
    {
        var state = new PistonState();
        var build = new RecordingBuildService();
        using var orchestrator = new PistonOrchestrator(new StubFileWatcherService(), build, new RecordingTestRunner(),
            TempAnalyzer(new([], [], false, false), Path.Combine(_root, "bin", "Lib.Tests.dll")),
            state);
        await StartInTempRepoAsync(orchestrator, state);

        var run = await orchestrator.RunSelectedAsync(new TestSelection([LibTestsId]));

        (build.Calls.Count).ShouldBe(2);
        (run.Build!.Status).ShouldBe(BuildStatus.Succeeded);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private async Task StartInTempRepoAsync(PistonOrchestrator orchestrator, PistonState state)
    {
        _ = Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "All.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { }");
        await orchestrator.StartAsync(Path.Combine(_root, "All.slnx"));
        await WaitForAsync(() => state.LastRun is { Trigger: TestRunTrigger.Startup });
    }

    private string TempLibTests => Path.Combine(_root, "Lib.Tests", "Lib.Tests.csproj");

    private FixedImpactAnalyzer TempAnalyzer(ImpactAnalysisResult selective) =>
        TempAnalyzer(selective, null);

    private FixedImpactAnalyzer TempAnalyzer(ImpactAnalysisResult selective, string? mtpOutputPath) =>
        new(selective)
        {
            TestProjects = [TempLibTests],
            MtpOutputPath = mtpOutputPath,
        };

    private static RecordingTestRunner SuccessfulRunner(string project) => new()
    {
        ResultsByProject = new()
        {
            [project] =
            [
                new TestSuite("Tests",
                    [new TestResult("Tests.Case", "Case", TestStatus.Passed, TimeSpan.Zero, null, null, null, null)],
                    DateTimeOffset.UtcNow, TimeSpan.Zero),
            ],
        },
    };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class FixedImpactAnalyzer(ImpactAnalysisResult selective) : IImpactAnalyzer
    {
        public string? MtpOutputPath { get; init; }
        public IReadOnlyList<string> TestProjects { get; init; } = [LibTests];
        public Task InitializeAsync(string solutionPath, CancellationToken ct) => Task.CompletedTask;
        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) => selective;
        public ImpactAnalysisResult AnalyzeFullRun() => new([], [], RequiresGraphRebuild: false, IsFullRun: true);
        public void InvalidateGraph() { }
        public IReadOnlyList<string> GetAllTestProjectPaths() => TestProjects;
        public bool IsMtpProject(string projectPath) => false;
        public string? GetMtpOutputPath(string projectPath) => MtpOutputPath;
    }

    private sealed class RecordingBuildService : IBuildService
    {
        private readonly CallCounter _counter = new();
        public BuildStatus Status { get; set; } = BuildStatus.Succeeded;
        public List<IReadOnlyList<string>?> Calls { get; } = [];

        public Task WaitForCallsAsync(int count) => _counter.WaitForAsync(count);

        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, ct);

        public Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add(projectPaths?.ToList());
            }

            _counter.Increment();
            return Task.FromResult(new BuildResult(Status, [], [], TimeSpan.Zero));
        }
    }

    private sealed class RecordingTestRunner : ITestRunnerService
    {
        private readonly CallCounter _counter = new();
        public List<IReadOnlyList<string>?> Calls { get; } = [];
        public List<string?> Filters { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public CancellationToken LastToken { get; private set; }
        public Dictionary<string, IReadOnlyList<TestSuite>> ResultsByProject { get; init; } = [];

        public Task WaitForCallsAsync(int count) => _counter.WaitForAsync(count);

        public Task<TestRunResult> RunTestsAsync(string solutionPath, string? filter,
            Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            RunTestsAsync(solutionPath, null, filter, false, onProgress, null, ct);

        public Task<TestRunResult> RunTestsAsync(string solutionPath, IReadOnlyList<string>? testProjectPaths,
            string? filter, bool collectCoverage, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            RunTestsAsync(solutionPath, testProjectPaths, filter, collectCoverage, onProgress, null, ct);

        public Task<TestRunResult> RunTestsAsync(string solutionPath, IReadOnlyList<string>? testProjectPaths,
            string? filter, bool collectCoverage, Action<IReadOnlyList<TestSuite>>? onProgress,
            Action<ProjectTestResult>? onProjectCompleted, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add(testProjectPaths?.ToList());
                Filters.Add(filter);
                LastToken = ct;
            }

            _counter.Increment();
            if (ResultsByProject.Count > 0)
            {
                var projects = (testProjectPaths ?? [solutionPath])
                    .Select(path => new ProjectTestResult(path, ResultsByProject[path], null, [], Crashed: false)).ToList();
                var suites = projects.SelectMany(p => p.Suites).ToList();
                onProgress?.Invoke(suites);
                foreach (var project in projects)
                {
                    onProjectCompleted?.Invoke(project);
                }
                return Task.FromResult(new TestRunResult(suites, null, []) { Projects = projects });
            }

            return Gate is { } gate ? WaitForGateAsync(gate, ct) : Task.FromResult(new TestRunResult([], null, []));
        }

        private static async Task<TestRunResult> WaitForGateAsync(TaskCompletionSource gate, CancellationToken ct)
        {
            await gate.Task.WaitAsync(ct);
            return new TestRunResult([], null, []);
        }
    }

    private sealed class CallCounter
    {
        private int _count;

        public void Increment() => Interlocked.Increment(ref _count);

        public async Task WaitForAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref _count) < count)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Expected {count} call(s), saw {_count}.");
                }

                await Task.Delay(10);
            }

            // Let the orchestrator finish the current pipeline before the next trigger.
            await Task.Delay(50);
        }
    }
}
