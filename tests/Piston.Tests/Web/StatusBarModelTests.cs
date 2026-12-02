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

        (StatusBarModel.SummarizeQueue(queue, isConnected: true).IsVisible).ShouldBeFalse();
        (StatusBarModel.SummarizeQueue(
            queue with { Items = [QueueItem(1, "Running")] },
            isConnected: false).IsVisible).ShouldBeFalse();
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

        (badge.IsVisible).ShouldBeTrue();
        (badge.ActiveCount).ShouldBe(3);
        (badge.RunningCount).ShouldBe(1);
        (badge.WaitingCount).ShouldBe(2);
        (badge.HasBlocked).ShouldBeTrue();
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

        (signal.Kind).ShouldBe(StatusBarModel.CenterKind.HangingTest);
        (signal.IsAlert).ShouldBeTrue();
        (signal.Hanging).ShouldNotBeNull();
        (signal.Hanging.ShortName).ShouldBe("NoDeadlock");
        (signal.Hanging.Target.Key).ShouldBe("App.Tests.SlowTests.NoDeadlock");
        (signal.Hanging.Target.Project).ShouldBe("tests/App.Tests/App.Tests.csproj");
    }

    [Fact]
    public void SelectCenterSignal_IgnoresNonHangingLongestRunningTest()
    {
        var running = new RunningTestDto("App.Tests.FastTests.Runs", "/repo/tests/App.Tests/App.Tests.csproj", Now.AddSeconds(-4), PossiblyHanging: false);
        var snapshot = Snapshot(phase: PistonPhaseDto.Testing, activeRun: Run(), lastRun: Run(), longestRunningTest: running);

        var signal = StatusBarModel.SelectCenterSignal(snapshot, Now);

        (signal.Kind).ShouldBe(StatusBarModel.CenterKind.None);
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

        (signal.Kind).ShouldBe(StatusBarModel.CenterKind.ResourceWait);
        (signal.ResourceWait!.Label).ShouldBe("1 waiting for resources");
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

        (whileTesting.Kind).ShouldBe(StatusBarModel.CenterKind.None);
        (whileWatching.Kind).ShouldBe(StatusBarModel.CenterKind.CoverageBackfill);
        (whileWatching.Backfill!.Label).ShouldBe("Mapping coverage 42/200");

        var parallel = StatusBarModel.SelectCenterSignal(
            Snapshot(phase: PistonPhaseDto.Watching, backfill: backfill with { ActiveCount = 4 }),
            Now);
        (parallel.Kind).ShouldBe(StatusBarModel.CenterKind.CoverageBackfill);
        (parallel.Backfill!.Label).ShouldBe("Mapping coverage 42/200 (4 active)");
    }

    [Fact]
    public void SelectCenterSignal_ShowsLastRunOnlyWhenIdleWithNoActiveRun()
    {
        var lastRun = Run();
        var active = StatusBarModel.SelectCenterSignal(Snapshot(phase: PistonPhaseDto.Testing, activeRun: lastRun, lastRun: lastRun), Now);
        var idle = StatusBarModel.SelectCenterSignal(Snapshot(phase: PistonPhaseDto.Watching, lastRun: lastRun), Now);

        (active.Kind).ShouldBe(StatusBarModel.CenterKind.None);
        (idle.Kind).ShouldBe(StatusBarModel.CenterKind.LastRun);
        (idle.LastRun).ShouldBeSameAs(lastRun);
    }

    [Fact]
    public void DescribePhase_UsesBuildFailedLabelWhenLastBuildFailed()
    {
        var buildFailed = StatusBarModel.DescribePhase(Snapshot(
            phase: PistonPhaseDto.Error,
            lastBuild: new BuildResultDto(BuildStatusDto.Failed, ["CS1002"], [], 1200)));
        var genericError = StatusBarModel.DescribePhase(Snapshot(phase: PistonPhaseDto.Error));

        (buildFailed.Label).ShouldBe("Build failed");
        (genericError.Label).ShouldBe("Error");
    }

    [Fact]
    public void DescribeProgress_HandlesIndeterminateBuildAndClampsCompletion()
    {
        var indeterminate = StatusBarModel.DescribeProgress(Snapshot(phase: PistonPhaseDto.Building, totalBuild: 0));
        var testing = StatusBarModel.DescribeProgress(Snapshot(phase: PistonPhaseDto.Testing, completedTests: 12, totalExpectedTests: 10));
        var idle = StatusBarModel.DescribeProgress(Snapshot(phase: PistonPhaseDto.Watching));

        (indeterminate).ShouldNotBeNull();
        (indeterminate.IsIndeterminate).ShouldBeTrue();
        (testing).ShouldNotBeNull();
        (testing.RatioText).ShouldBe("10/10");
        (testing.Percent).ShouldBe(100);
        (idle).ShouldBeNull();
    }

    [Fact]
    public void FormatRunTooltip_PreservesTriggerBuildScopeAndDuration()
    {
        var run = Run("FileChange", new BuildResultDto(BuildStatusDto.Succeeded, [], [], 1500));
        var tooltip = StatusBarModel.FormatRunTooltip(run, "/repo");

        (tooltip).ShouldContain("Foo.cs saved → build 1.5s → 1 project · 4.0s");
        (tooltip).ShouldContain("src/Foo.cs");
    }
}
