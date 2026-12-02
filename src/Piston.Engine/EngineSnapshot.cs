// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;

namespace Piston.Engine;

/// <summary>A point-in-time view of engine state.</summary>
public sealed record EngineSnapshot
{
    internal long ResourceOverlayGeneration { get; init; }

    internal IReadOnlyDictionary<string, TestProjectProgressCount> ProjectProgressCounts { get; init; }
        = new Dictionary<string, TestProjectProgressCount>();

    public long Version { get; init; }
    public PistonPhase Phase { get; init; }
    public string? SolutionPath { get; init; }
    public string? SolutionDisplayPath { get; init; }
    public string? RepositoryTrustPath { get; init; }
    public BuildResult? LastBuild { get; init; }
    public IReadOnlyList<TestSuite> TestSuites { get; init; } = [];
    public IReadOnlyList<TestSuite> InProgressSuites { get; init; } = [];
    public DateTimeOffset? LastRunTime { get; init; }
    public TimeSpan? LastBuildDuration { get; init; }
    public TimeSpan? LastTestDuration { get; init; }
    public string? LastTestRunnerError { get; init; }
    public string? TestFilter { get; init; }
    public int TotalBuildProjects { get; init; }
    public int CompletedBuildProjects { get; init; }
    public string? LastBuiltProject { get; init; }
    public int TotalExpectedTests { get; init; }
    public int CompletedTests { get; init; }
    public int TotalTestProjects { get; init; }
    public int CompletedTestProjects { get; init; }
    public IReadOnlyDictionary<string, ProjectRunStatus> ProjectStatuses { get; init; }
        = new Dictionary<string, ProjectRunStatus>();
    public IReadOnlyDictionary<string, TestResourceWait> ProjectResourceWaits { get; init; }
        = new Dictionary<string, TestResourceWait>();
    public DateTimeOffset? LastFileChangeTime { get; init; }
    public IReadOnlyList<string>? LastChangedFiles { get; init; }
    public IReadOnlyList<string>? AffectedProjects { get; init; }
    public IReadOnlyList<string>? AffectedTestProjects { get; init; }
    public int VerifiedSinceChangeCount { get; init; }
    public bool CoverageEnabled { get; init; }
    public bool HasCoverageData { get; init; }
    public IReadOnlyDictionary<string, ProjectCoverageStatus> ProjectCoverage { get; init; }
        = new Dictionary<string, ProjectCoverageStatus>(StringComparer.Ordinal);
    public string? CoverageError { get; init; }
    public string? CoverageImpactDetail { get; init; }
    public ImpactBackfillProgress? ImpactBackfill { get; init; }
    public RunningTest? LongestRunningTest { get; init; }
    public string? RetryStatus { get; init; }
    public bool IsPaused { get; init; }
    public int PausedChangeCount { get; init; }
    public bool HasInterruptedRun { get; init; }
    public TestRunRecord? CurrentRun { get; init; }
    public IReadOnlyList<TestRunRecord> ActiveRuns { get; init; } = [];
    public TestRunRecord? LastRun { get; init; }
    public IReadOnlyList<TestRunRecord> RecentRuns { get; init; } = [];
    public DateTimeOffset SessionStartedAt { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<SessionTimelineEntry> SessionTimeline { get; init; } = [];
    public int SessionTimelineDroppedRuns { get; init; }
    public long SessionTimelineRevision { get; init; }
}

internal readonly record struct TestProjectProgressCount(int Expected, int Completed);

internal sealed class EngineStateStore
{
    private readonly Lock _gate = new();
    private EngineSnapshot _current = new();

    public EngineSnapshot Current => Volatile.Read(ref _current);

    public void Update(Func<EngineSnapshot, EngineSnapshot> update)
    {
        lock (_gate)
        {
            var current = _current;
            var next = update(current) with { Version = current.Version + 1 };
            Volatile.Write(ref _current, next);
        }
    }
}
