// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Protocol.Messages;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class StatusBarModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 4, 1, 12, 0, 0, TimeSpan.Zero);

    private static StateSnapshotNotification Snapshot(
        PistonPhaseDto phase = PistonPhaseDto.Watching,
        TestRunDto? activeRun = null,
        TestRunDto? lastRun = null,
        RunningTestDto? longestRunningTest = null,
        IReadOnlyDictionary<string, TestResourceWaitDto>? waits = null,
        string? retryStatus = null,
        ImpactBackfillDto? backfill = null,
        BuildResultDto? lastBuild = null,
        int completedBuild = 0,
        int totalBuild = 0,
        int completedTests = 0,
        int totalExpectedTests = 0) =>
        new(
            Phase: phase,
            Suites: [],
            InProgressSuites: [],
            LastBuild: lastBuild,
            LastRunTime: null,
            LastBuildDurationMs: null,
            LastTestDurationMs: null,
            LastTestRunnerError: null,
            TotalExpectedTests: totalExpectedTests,
            CompletedTests: completedTests,
            VerifiedSinceChangeCount: 0,
            LastFileChangeTime: null,
            SolutionPath: "/repo/App.slnx",
            AffectedProjects: null,
            AffectedTestProjects: null,
            LastChangedFiles: null,
            CoverageEnabled: true,
            HasCoverageData: false,
            CoverageImpactDetail: null,
            TotalTestProjects: 0,
            CompletedTestProjects: 0,
            ProjectStatuses: null,
            LastRun: lastRun,
            ActiveRun: activeRun,
            TotalBuildProjects: totalBuild,
            CompletedBuildProjects: completedBuild,
            ImpactBackfill: backfill,
            LongestRunningTest: longestRunningTest,
            ProjectResourceWaits: waits,
            RetryStatus: retryStatus);

    private static TestRunDto Run(string trigger = "FileChange", BuildResultDto? build = null) =>
        new("r1", "e1", 1, trigger, "Completed", null, "Selective", false, false, "Current", null,
            false, Now.AddSeconds(-4), Now.AddSeconds(-4), Now, null, null, false, null,
            ["/repo/tests/A.Tests.csproj"], 3, 3, 0, 0, 0, Build: build, ChangedFiles: ["/repo/src/Foo.cs"]);

    private static QueueItemDto QueueItem(long id, string state) =>
        new(
            id, "TestProject", "/repo/tests/A.Tests.csproj", null, state, 0, null, "Interactive",
            new QueueOriginDto("FileChange", [], null),
            null, 1, null, Now, null, null, null, null, [], 0, null);

    [Fact]
    public void SummarizeQueue_HiddenWhenDisconnectedOrOnlyTerminalItems()
    {
        var workers = new QueueWorkersDto(4, 0, 1, 0);
        var queue = new QueueDto(1, 1, workers, false, [QueueItem(1, "Done"), QueueItem(2, "Failed")], 0);

        Assert.False(StatusBarModel.SummarizeQueue(queue, isConnected: true).IsVisible);
        Assert.False(StatusBarModel.SummarizeQueue(
            queue with { Items = [QueueItem(1, "Running")] },
            isConnected: false).IsVisible);
    }

    [Fact]
    public void SummarizeQueue_CountsRunningAndWaitingAndFlagsBlockedItems()
    {
        var workers = new QueueWorkersDto(4, 1, 1, 0);
        var queue = new QueueDto(1, 1, workers, false,
            [
                QueueItem(1, "Running"),
                QueueItem(2, "Ready"),
                QueueItem(3, "WaitingForResource"),
                QueueItem(4, "Done"),
            ],
            0);

        var badge = StatusBarModel.SummarizeQueue(queue, isConnected: true);

        Assert.True(badge.IsVisible);
        Assert.Equal(3, badge.ActiveCount);
        Assert.Equal(1, badge.RunningCount);
        Assert.Equal(2, badge.WaitingCount);
        Assert.True(badge.HasBlocked);
    }

    [Fact]
    public void SelectCenterSignal_PrioritizesHangingTestOverResourceWaitRetryAndLastRun()
    {
        var hanging = new RunningTestDto("App.Tests.SlowTests.NoDeadlock", "/repo/tests/App.Tests/App.Tests.csproj", Now.AddSeconds(-76), PossiblyHanging: true);
        var wait = new Dictionary<string, TestResourceWaitDto>
        {
            ["/repo/tests/Db.Tests/Db.Tests.csproj"] = new("Waiting", ["db"], false, [], 0, Now.AddSeconds(-10), null, null),
        };
        var snapshot = Snapshot(
            phase: PistonPhaseDto.Testing,
            activeRun: Run(),
            lastRun: Run(),
            longestRunningTest: hanging,
            waits: wait,
            retryStatus: "Retrying 2 failed tests");

        var signal = StatusBarModel.SelectCenterSignal(snapshot, Now);

        Assert.Equal(StatusBarModel.CenterKind.HangingTest, signal.Kind);
        Assert.True(signal.IsAlert);
        Assert.NotNull(signal.Hanging);
        Assert.Equal("NoDeadlock", signal.Hanging.ShortName);
        Assert.Equal("App.Tests.SlowTests.NoDeadlock", signal.Hanging.Target.Key);
        Assert.Equal("tests/App.Tests/App.Tests.csproj", signal.Hanging.Target.Project);
    }

    [Fact]
    public void SelectCenterSignal_IgnoresNonHangingLongestRunningTest()
    {
        var running = new RunningTestDto("App.Tests.FastTests.Runs", "/repo/tests/App.Tests/App.Tests.csproj", Now.AddSeconds(-4), PossiblyHanging: false);
        var snapshot = Snapshot(phase: PistonPhaseDto.Testing, activeRun: Run(), lastRun: Run(), longestRunningTest: running);

        var signal = StatusBarModel.SelectCenterSignal(snapshot, Now);

        Assert.Equal(StatusBarModel.CenterKind.None, signal.Kind);
    }

    [Fact]
    public void SelectCenterSignal_SelectsResourceWaitBeforeRetryAndHidesBackfillWhileActive()
    {
        var wait = new Dictionary<string, TestResourceWaitDto>
        {
            ["/repo/tests/Db.Tests/Db.Tests.csproj"] = new("Waiting", ["db"], false, [], 0, Now.AddSeconds(-10), null, null),
        };
        var snapshot = Snapshot(
            phase: PistonPhaseDto.Testing,
            activeRun: Run(),
            waits: wait,
            retryStatus: "Retrying 1 test",
            backfill: new ImpactBackfillDto("class", 10, 50, "FooTests", "/repo/tests/A.Tests.csproj"));

        var signal = StatusBarModel.SelectCenterSignal(snapshot, Now);

        Assert.Equal(StatusBarModel.CenterKind.ResourceWait, signal.Kind);
        Assert.Equal("1 waiting for resources", signal.ResourceWait!.Label);
    }

    [Fact]
    public void SelectCenterSignal_ShowsBackfillOnlyWhenNotActivelyBuildingOrTesting()
    {
        var backfill = new ImpactBackfillDto("class", 42, 200, "App.Tests.FooTests", "/repo/tests/App.Tests.csproj");

        var whileTesting = StatusBarModel.SelectCenterSignal(
            Snapshot(phase: PistonPhaseDto.Testing, backfill: backfill),
            Now);
        var whileWatching = StatusBarModel.SelectCenterSignal(
            Snapshot(phase: PistonPhaseDto.Watching, backfill: backfill, lastRun: Run()),
            Now);

        Assert.Equal(StatusBarModel.CenterKind.None, whileTesting.Kind);
        Assert.Equal(StatusBarModel.CenterKind.CoverageBackfill, whileWatching.Kind);
        Assert.Equal("Mapping coverage 42/200", whileWatching.Backfill!.Label);

        var parallel = StatusBarModel.SelectCenterSignal(
            Snapshot(phase: PistonPhaseDto.Watching, backfill: backfill with { ActiveCount = 4 }),
            Now);
        Assert.Equal(StatusBarModel.CenterKind.CoverageBackfill, parallel.Kind);
        Assert.Equal("Mapping coverage 42/200 (4 active)", parallel.Backfill!.Label);
    }

    [Fact]
    public void SelectCenterSignal_ShowsLastRunOnlyWhenIdleWithNoActiveRun()
    {
        var lastRun = Run();
        var active = StatusBarModel.SelectCenterSignal(Snapshot(phase: PistonPhaseDto.Testing, activeRun: lastRun, lastRun: lastRun), Now);
        var idle = StatusBarModel.SelectCenterSignal(Snapshot(phase: PistonPhaseDto.Watching, lastRun: lastRun), Now);

        Assert.Equal(StatusBarModel.CenterKind.None, active.Kind);
        Assert.Equal(StatusBarModel.CenterKind.LastRun, idle.Kind);
        Assert.Same(lastRun, idle.LastRun);
    }

    [Fact]
    public void DescribePhase_UsesBuildFailedLabelWhenLastBuildFailed()
    {
        var buildFailed = StatusBarModel.DescribePhase(Snapshot(
            phase: PistonPhaseDto.Error,
            lastBuild: new BuildResultDto(BuildStatusDto.Failed, ["CS1002"], [], 1200)));
        var genericError = StatusBarModel.DescribePhase(Snapshot(phase: PistonPhaseDto.Error));

        Assert.Equal("Build failed", buildFailed.Label);
        Assert.Equal("Error", genericError.Label);
    }

    [Fact]
    public void DescribePhase_ShowsHeldWhenPausedRunHasOnlyHeldWork()
    {
        var building = Snapshot(phase: PistonPhaseDto.Building) with { IsPaused = true };
        var testing = Snapshot(phase: PistonPhaseDto.Testing) with { IsPaused = true };
        var coordinator = QueueItem(1, "Running") with { Kind = "Plan" };
        var held = new QueueDto(1, 1, new QueueWorkersDto(4, 0, 1, 0), true, [coordinator, QueueItem(2, "Held")], 0);
        var running = held with { Items = [.. held.Items, QueueItem(3, "Running")] };

        var buildHeld = StatusBarModel.DescribePhase(building, held);
        Assert.Equal("Build held", buildHeld.Label);
        Assert.False(buildHeld.IsAnimated);
        Assert.Equal("Tests held", StatusBarModel.DescribePhase(testing, held).Label);
        Assert.Equal("Testing", StatusBarModel.DescribePhase(testing, running).Label);
        Assert.Equal("Testing", StatusBarModel.DescribePhase(testing with { IsPaused = false }, held).Label);
        Assert.Equal("Testing", StatusBarModel.DescribePhase(testing, held with { Items = [coordinator] }).Label);
    }

    [Fact]
    public void DescribeProgress_HidesHeldProgressButKeepsProgressForRunningWork()
    {
        var building = Snapshot(phase: PistonPhaseDto.Building) with { IsPaused = true };
        var testing = Snapshot(phase: PistonPhaseDto.Testing, completedTests: 2, totalExpectedTests: 10)
            with
        { IsPaused = true };
        var coordinator = QueueItem(1, "Running") with { Kind = "Plan" };
        var held = new QueueDto(1, 1, new QueueWorkersDto(4, 0, 1, 0), true, [coordinator, QueueItem(2, "Held")], 0);
        var running = held with { Items = [.. held.Items, QueueItem(3, "Running")] };

        Assert.Null(StatusBarModel.DescribeProgress(building, held));
        Assert.Null(StatusBarModel.DescribeProgress(testing, held));
        Assert.True(StatusBarModel.DescribeProgress(building, running)!.IsIndeterminate);
        Assert.Equal("2/10", StatusBarModel.DescribeProgress(testing, running)!.RatioText);
    }

    [Fact]
    public void DescribeProgress_HandlesIndeterminateBuildAndClampsCompletion()
    {
        var indeterminate = StatusBarModel.DescribeProgress(Snapshot(phase: PistonPhaseDto.Building, totalBuild: 0));
        var testing = StatusBarModel.DescribeProgress(Snapshot(phase: PistonPhaseDto.Testing, completedTests: 12, totalExpectedTests: 10));
        var idle = StatusBarModel.DescribeProgress(Snapshot(phase: PistonPhaseDto.Watching));

        Assert.NotNull(indeterminate);
        Assert.True(indeterminate.IsIndeterminate);
        Assert.NotNull(testing);
        Assert.Equal("10/10", testing.RatioText);
        Assert.Equal(100, testing.Percent);
        Assert.Null(idle);
    }

    [Fact]
    public void FormatRunTooltip_PreservesTriggerBuildScopeAndDuration()
    {
        var run = Run("FileChange", new BuildResultDto(BuildStatusDto.Succeeded, [], [], 1500));
        var tooltip = StatusBarModel.FormatRunTooltip(run, "/repo");

        Assert.Contains("Foo.cs saved → build 1.5s → 1 project · 4.0s", tooltip);
        Assert.Contains("src/Foo.cs", tooltip);
    }
}
