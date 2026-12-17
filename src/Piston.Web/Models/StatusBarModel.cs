// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Globalization;
using Piston.Protocol.Dtos;
using Piston.Protocol.Messages;

namespace Piston.Web.Models;

/// <summary>Pure presentation decisions for the dashboard status bar and header Queue tab badge.</summary>
public static class StatusBarModel
{
    public enum PhaseIcon
    {
        Idle,
        Watching,
        Spin,
        Build,
        Error,
    }

    public enum CenterKind
    {
        None,
        HangingTest,
        ResourceWait,
        Retrying,
        CoverageBackfill,
        LastRun,
    }

    public sealed record QueueBadge(int ActiveCount, int RunningCount, int WaitingCount, bool HasBlocked)
    {
        public static readonly QueueBadge Empty = new(0, 0, 0, false);

        public bool IsVisible => ActiveCount > 0;

        public string Tooltip => ActiveCount == 0
            ? "Work queue"
            : $"Work queue: {RunningCount.ToString("N0", CultureInfo.InvariantCulture)} running, {WaitingCount.ToString("N0", CultureInfo.InvariantCulture)} waiting";
    }

    public sealed record PhaseInfo(string Label, string ToneClass, PhaseIcon Icon, bool IsAnimated);

    public sealed record ProgressInfo(int Done, int Total, bool IsIndeterminate, double Percent, string FillClass)
    {
        public string RatioText => Total > 0
            ? $"{Done.ToString("N0", CultureInfo.InvariantCulture)}/{Total.ToString("N0", CultureInfo.InvariantCulture)}"
            : "";
    }

    public sealed record HangingTestSignal(
        TestReference Target,
        string ShortName,
        string ProjectName,
        string Elapsed,
        string Tooltip);

    public sealed record ResourceWaitSignal(int WaitingCount, string Label, string Tooltip);

    public sealed record BackfillSignal(int Completed, int Total, string Label, string Tooltip);

    public sealed record CenterSignal(
        CenterKind Kind,
        HangingTestSignal? Hanging = null,
        ResourceWaitSignal? ResourceWait = null,
        string? RetryText = null,
        BackfillSignal? Backfill = null,
        TestRunDto? LastRun = null)
    {
        public static readonly CenterSignal Empty = new(CenterKind.None);

        /// <summary>Alerts stay visible even in the narrowest canvas breakpoint; ambient signals fold away.</summary>
        public bool IsAlert => Kind is CenterKind.HangingTest or CenterKind.ResourceWait or CenterKind.Retrying;
    }

    public sealed record TestCounts(int Running, int Failed, int Passed, int Skipped, int NotRun);

    public static QueueBadge SummarizeQueue(QueueDto? queue, bool isConnected)
    {
        if (!isConnected || queue is null)
        {
            return QueueBadge.Empty;
        }

        var running = 0;
        var waiting = 0;
        var hasBlocked = false;

        foreach (var item in queue.Items)
        {
            if (QueueView.IsTerminal(item))
            {
                continue;
            }

            if (item.State == "Running")
            {
                running++;
            }
            else
            {
                waiting++;
                if (item.State is "WaitingForResource" or "Held")
                {
                    hasBlocked = true;
                }
            }
        }

        return new QueueBadge(running + waiting, running, waiting, hasBlocked);
    }

    public static PhaseInfo DescribePhase(StateSnapshotNotification snapshot, QueueDto? queue = null)
    {
        if (IsHeldByPause(snapshot, queue))
        {
            return snapshot.Phase == PistonPhaseDto.Building
                ? new("Build held", "sb-tone-muted", PhaseIcon.Build, false)
                : new("Tests held", "sb-tone-muted", PhaseIcon.Idle, false);
        }

        return snapshot.Phase switch
        {
            PistonPhaseDto.Idle => new("Idle", "sb-tone-muted", PhaseIcon.Idle, false),
            PistonPhaseDto.Watching => new("Watching", "sb-tone-muted", PhaseIcon.Watching, false),
            PistonPhaseDto.Analyzing => new("Analyzing", "sb-tone-info", PhaseIcon.Spin, true),
            PistonPhaseDto.Building => new("Building", "sb-tone-warn", PhaseIcon.Build, true),
            PistonPhaseDto.Testing => new("Testing", "sb-tone-info", PhaseIcon.Spin, true),
            PistonPhaseDto.Error => new(
                snapshot.LastBuild?.Status == BuildStatusDto.Failed ? "Build failed" : "Error",
                "sb-tone-error",
                PhaseIcon.Error,
                false),
            _ => new(snapshot.Phase.ToString(), "sb-tone-muted", PhaseIcon.Idle, false),
        };
    }

    /// <summary>
    /// Whether a building or testing run is only waiting on work held by pause: something is held and no build or
    /// test work is running (a running Plan item is the run's coordinator waiting on its held stages).
    /// </summary>
    private static bool IsHeldByPause(StateSnapshotNotification snapshot, QueueDto? queue)
    {
        if (!snapshot.IsPaused || queue is null
            || snapshot.Phase is not (PistonPhaseDto.Building or PistonPhaseDto.Testing))
        {
            return false;
        }

        var held = false;
        foreach (var item in queue.Items)
        {
            if (item.State == "Running" && item.Kind != "Plan")
            {
                return false;
            }

            held |= item.State == "Held";
        }

        return held;
    }

    public static ProgressInfo? DescribeProgress(StateSnapshotNotification snapshot, QueueDto? queue = null)
    {
        if (IsHeldByPause(snapshot, queue))
        {
            return null;
        }

        if (snapshot.Phase == PistonPhaseDto.Building)
        {
            var total = snapshot.TotalBuildProjects;
            var done = total > 0 ? Math.Min(snapshot.CompletedBuildProjects, total) : 0;
            var pct = total > 0 ? Math.Clamp((double)done / total * 100.0, 0, 100) : 0;
            return new ProgressInfo(done, total, total <= 0, pct, "sb-fill-warn");
        }

        if (snapshot.Phase == PistonPhaseDto.Testing && snapshot.TotalExpectedTests > 0)
        {
            var total = snapshot.TotalExpectedTests;
            var done = Math.Min(snapshot.CompletedTests, total);
            var pct = Math.Clamp((double)done / total * 100.0, 0, 100);
            return new ProgressInfo(done, total, false, pct, "sb-fill-info");
        }

        return null;
    }

    /// <summary>
    /// Selects at most one signal for the status bar's center slot, in strict priority order:
    /// 1. Possibly hanging test (while testing)
    /// 2. Projects waiting for exclusive resources (while testing)
    /// 3. Flaky retry status
    /// 4. Background coverage backfill (when not actively building/testing/analyzing)
    /// 5. Concise last-run outcome (when idle with no active run)
    /// </summary>
    public static CenterSignal SelectCenterSignal(StateSnapshotNotification snapshot, DateTimeOffset now)
    {
        if (snapshot.Phase == PistonPhaseDto.Testing && snapshot.LongestRunningTest is { PossiblyHanging: true } longest)
        {
            var elapsed = TestNode.FormatDuration(Math.Max(0, (now - longest.StartedAt).TotalMilliseconds));
            var shortName = WatchStrip.ShortTestName(longest.Name);
            var projectName = ProjectLabels.For(
                longest.ProjectPath,
                snapshot.ProjectStatuses?.Keys ?? [],
                snapshot.SolutionPath);
            var target = TestReference.FromProjectPath(longest.ProjectPath, longest.Name, snapshot.SolutionPath);
            var tooltip = string.Join(
                Environment.NewLine,
                longest.Name,
                $"{projectName} · running {elapsed} (possibly hanging)",
                "Click to open in Tests tab");
            return new CenterSignal(
                CenterKind.HangingTest,
                Hanging: new HangingTestSignal(target, shortName, projectName, elapsed, tooltip));
        }

        if (snapshot.Phase == PistonPhaseDto.Testing)
        {
            var waiting = snapshot.ProjectResourceWaits?
                .Where(p => p.Value.State == "Waiting")
                .OrderBy(p => p.Value.WaitingSince)
                .ToList();
            if (waiting is { Count: > 0 })
            {
                var label = $"{waiting.Count.ToString("N0", CultureInfo.InvariantCulture)} waiting for resources";
                var details = string.Join(
                    Environment.NewLine + Environment.NewLine,
                    waiting.Select(w => ResourceWaitText.Describe(w.Key, w.Value, now)));
                var tooltip = $"{details}{Environment.NewLine}{Environment.NewLine}Click to inspect in Queue tab";
                return new CenterSignal(
                    CenterKind.ResourceWait,
                    ResourceWait: new ResourceWaitSignal(waiting.Count, label, tooltip));
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.RetryStatus))
        {
            return new CenterSignal(CenterKind.Retrying, RetryText: snapshot.RetryStatus);
        }

        var isActivelyRunning = snapshot.ActiveRun is not null
            || snapshot.Phase is PistonPhaseDto.Building or PistonPhaseDto.Testing or PistonPhaseDto.Analyzing;

        if (!isActivelyRunning && snapshot.ImpactBackfill is { } backfill)
        {
            var activeSuffix = backfill.ActiveCount > 1
                ? $" ({backfill.ActiveCount.ToString("N0", CultureInfo.InvariantCulture)} active)"
                : "";
            var label = $"Mapping coverage {backfill.Completed.ToString("N0", CultureInfo.InvariantCulture)}/{backfill.Total.ToString("N0", CultureInfo.InvariantCulture)}{activeSuffix}";
            var lines = new List<string>
            {
                $"Measuring which lines each test {backfill.Granularity} executes, so a change runs only the tests that executed it",
            };
            if (!string.IsNullOrEmpty(backfill.CurrentUnit))
            {
                lines.Add(backfill.CurrentUnit);
            }

            lines.Add("Click to inspect in Queue tab");
            return new CenterSignal(
                CenterKind.CoverageBackfill,
                Backfill: new BackfillSignal(backfill.Completed, backfill.Total, label, string.Join(Environment.NewLine, lines)));
        }

        if (snapshot.ActiveRun is null && snapshot.LastRun is { } lastRun)
        {
            return new CenterSignal(CenterKind.LastRun, LastRun: lastRun);
        }

        return CenterSignal.Empty;
    }

    public static TestCounts CountTests(StateSnapshotNotification snapshot)
    {
        var suites = snapshot.Phase == PistonPhaseDto.Testing
            ? TestTreeBuilder.WithLiveOverlay(snapshot.Suites, snapshot.InProgressSuites)
            : snapshot.Suites;

        var running = 0;
        var failed = 0;
        var passed = 0;
        var skipped = 0;
        var notRun = 0;

        foreach (var suite in suites)
        {
            foreach (var test in suite.Tests)
            {
                switch (test.Status)
                {
                    case TestStatusDto.Running: running++; break;
                    case TestStatusDto.Failed: failed++; break;
                    case TestStatusDto.Passed: passed++; break;
                    case TestStatusDto.Skipped: skipped++; break;
                    case TestStatusDto.NotRun: notRun++; break;
                }
            }
        }

        return new TestCounts(running, failed, passed, skipped, notRun);
    }

    public static string FormatRunTooltip(TestRunDto run, string? solutionDirectory)
    {
        var summary = WatchStrip.Summarize(run, solutionDirectory);
        var chain = new List<string> { summary.Trigger };
        if (summary.Build is { } build)
        {
            chain.Add(build);
        }

        if (summary.Scope is { } scope)
        {
            chain.Add(scope);
        }

        var headline = string.Join(" → ", chain);
        if (summary.Duration is { } duration)
        {
            headline = $"{headline} · {duration}";
        }

        var lines = new List<string> { headline };
        if (!string.IsNullOrEmpty(summary.TriggerDetail))
        {
            lines.Add(summary.TriggerDetail);
        }

        if (!string.IsNullOrEmpty(run.SelectionExplanation))
        {
            lines.Add(run.SelectionExplanation);
        }

        if (run.Restored && !string.IsNullOrEmpty(run.FreshnessReason))
        {
            lines.Add(run.FreshnessReason);
        }

        lines.Add("Click to inspect in Runs tab");
        return string.Join(Environment.NewLine, lines);
    }
}
