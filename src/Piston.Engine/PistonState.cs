// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;

namespace Piston.Engine;

public sealed class PistonState
{
    private readonly EngineStateStore _store = new();

    /// <summary>Gets a consistent point-in-time view of engine state.</summary>
    public EngineSnapshot Snapshot => _store.Current;

    /// <summary>Publishes related state changes together and raises one notification.</summary>
    public void Update(Func<EngineSnapshot, EngineSnapshot> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        _store.Update(update);
        NotifyChanged();
    }

    internal void UpdateSnapshot(Func<EngineSnapshot, EngineSnapshot> update) => _store.Update(update);

    public PistonPhase Phase
    {
        get => Snapshot.Phase;
        set => _store.Update(snapshot => snapshot with { Phase = value });
    }
    public string? SolutionPath
    {
        get => Snapshot.SolutionPath;
        set => _store.Update(snapshot => snapshot with { SolutionPath = value });
    }
    public string? SolutionDisplayPath
    {
        get => Snapshot.SolutionDisplayPath;
        set => _store.Update(snapshot => snapshot with { SolutionDisplayPath = value });
    }
    public string? RepositoryTrustPath
    {
        get => Snapshot.RepositoryTrustPath;
        set => _store.Update(snapshot => snapshot with { RepositoryTrustPath = value });
    }
    public BuildResult? LastBuild
    {
        get => Snapshot.LastBuild;
        set => _store.Update(snapshot => snapshot with { LastBuild = value });
    }
    public IReadOnlyList<TestSuite> TestSuites
    {
        get => Snapshot.TestSuites;
        set => _store.Update(snapshot => snapshot with { TestSuites = value });
    }

    private long _resultsVersion;
    private int _resultsUpdates;
    private readonly Lock _resultsGate = new();

    /// <summary>
    /// Changes whenever publishing coverage and test results starts or ends. A run stores its coverage before it
    /// replaces <see cref="TestSuites"/>, so a reader that combines the two can trust them only when
    /// <see cref="IsPublishingResults"/> was false and this version did not change while it read.
    /// </summary>
    public long ResultsVersion => Interlocked.Read(ref _resultsVersion);

    /// <summary>Coverage and test results are being replaced, so they may describe different runs.</summary>
    public bool IsPublishingResults => Volatile.Read(ref _resultsUpdates) > 0;

    /// <summary>Captures the publication state before reading coverage and test results together.</summary>
    public ResultsRead CaptureResultsRead()
    {
        lock (_resultsGate)
        {
            return new ResultsRead(this, _resultsVersion, _resultsUpdates == 0, expectedUpdates: 0);
        }
    }

    internal ResultsRead BeginResultsUpdateRead()
    {
        lock (_resultsGate)
        {
            var available = _resultsUpdates == 0;
            _ = Interlocked.Increment(ref _resultsUpdates);
            _ = Interlocked.Increment(ref _resultsVersion);
            return new ResultsRead(this, _resultsVersion, available, expectedUpdates: 1);
        }
    }

    /// <summary>A version guard for a read spanning in-memory results and the coverage store.</summary>
    public readonly struct ResultsRead
    {
        private readonly PistonState _state;
        private readonly long _version;
        private readonly int _expectedUpdates;

        internal ResultsRead(PistonState state, long version, bool available, int expectedUpdates)
        {
            _state = state;
            _version = version;
            _expectedUpdates = expectedUpdates;
            Available = available;
        }

        /// <summary>Whether results were not being published at the start of the read.</summary>
        public bool Available { get; }

        /// <summary>Whether publication remained unchanged throughout the read.</summary>
        public bool IsCurrent
        {
            get
            {
                if (!Available)
                {
                    return false;
                }

                lock (_state._resultsGate)
                {
                    return _state._resultsUpdates == _expectedUpdates && _state._resultsVersion == _version;
                }
            }
        }
    }

    /// <summary>Marks the start of publishing coverage and test results; pair with <see cref="EndResultsUpdate"/>.</summary>
    public void BeginResultsUpdate()
    {
        lock (_resultsGate)
        {
            _ = Interlocked.Increment(ref _resultsUpdates);
            _ = Interlocked.Increment(ref _resultsVersion);
        }
    }

    /// <summary>Marks the end of publishing coverage and test results.</summary>
    public void EndResultsUpdate()
    {
        lock (_resultsGate)
        {
            _ = Interlocked.Increment(ref _resultsVersion);
            _ = Interlocked.Decrement(ref _resultsUpdates);
        }
    }

    /// <summary>
    /// Live snapshot of test results during a running test phase.
    /// Tests start as <see cref="TestStatus.Running"/> and are updated as stdout lines arrive.
    /// Replaced atomically by <see cref="TestSuites"/> when the run completes.
    /// </summary>
    public IReadOnlyList<TestSuite> InProgressSuites
    {
        get => Snapshot.InProgressSuites;
        set => _store.Update(snapshot => snapshot with { InProgressSuites = value });
    }
    public DateTimeOffset? LastRunTime
    {
        get => Snapshot.LastRunTime;
        set => _store.Update(snapshot => snapshot with { LastRunTime = value });
    }

    /// <summary>Duration of the most recent build (successful or failed).</summary>
    public TimeSpan? LastBuildDuration
    {
        get => Snapshot.LastBuildDuration;
        set => _store.Update(snapshot => snapshot with { LastBuildDuration = value });
    }

    /// <summary>Wall-clock duration of the most recent test run.</summary>
    public TimeSpan? LastTestDuration
    {
        get => Snapshot.LastTestDuration;
        set => _store.Update(snapshot => snapshot with { LastTestDuration = value });
    }

    /// <summary>
    /// Stderr output from the most recent dotnet-test invocation, if any.
    /// Populated when the run produces no TRX results (e.g. project failed to load).
    /// </summary>
    public string? LastTestRunnerError
    {
        get => Snapshot.LastTestRunnerError;
        set => _store.Update(snapshot => snapshot with { LastTestRunnerError = value });
    }

    /// <summary>
    /// Optional substring or regex to filter which tests appear in the tree.
    /// Null means show all tests.
    /// </summary>
    public string? TestFilter
    {
        get => Snapshot.TestFilter;
        set => _store.Update(snapshot => snapshot with { TestFilter = value });
    }

    // ── Build progress (populated by orchestrator during Building phase) ──

    /// <summary>Projects the current build is expected to compile; 0 when unknown.</summary>
    public int TotalBuildProjects
    {
        get => Snapshot.TotalBuildProjects;
        set => _store.Update(snapshot => snapshot with { TotalBuildProjects = value });
    }

    /// <summary>Projects the current build has produced output for.</summary>
    public int CompletedBuildProjects
    {
        get => Snapshot.CompletedBuildProjects;
        set => _store.Update(snapshot => snapshot with { CompletedBuildProjects = value });
    }

    /// <summary>Name of the project the current build most recently finished.</summary>
    public string? LastBuiltProject
    {
        get => Snapshot.LastBuiltProject;
        set => _store.Update(snapshot => snapshot with { LastBuiltProject = value });
    }

    // ── Progress tracking (populated by orchestrator during Testing phase) ──

    /// <summary>Total number of tests expected in the current run. Set when entering Testing phase.</summary>
    public int TotalExpectedTests
    {
        get => Snapshot.TotalExpectedTests;
        set => _store.Update(snapshot => snapshot with { TotalExpectedTests = value });
    }

    /// <summary>Number of tests that have completed (non-Running) in the current run.</summary>
    public int CompletedTests
    {
        get => Snapshot.CompletedTests;
        set => _store.Update(snapshot => snapshot with { CompletedTests = value });
    }

    /// <summary>Total number of test projects in the current run.</summary>
    public int TotalTestProjects
    {
        get => Snapshot.TotalTestProjects;
        set => _store.Update(snapshot => snapshot with { TotalTestProjects = value });
    }

    /// <summary>Number of test projects that have completed in the current run.</summary>
    public int CompletedTestProjects
    {
        get => Snapshot.CompletedTestProjects;
        set => _store.Update(snapshot => snapshot with { CompletedTestProjects = value });
    }

    /// <summary>Per-project status: project path → completed/running/error.</summary>
    public IReadOnlyDictionary<string, ProjectRunStatus> ProjectStatuses
    {
        get => Snapshot.ProjectStatuses;
        set => _store.Update(snapshot => snapshot with { ProjectStatuses = value });
    }

    /// <summary>
    /// Queue status of the projects in the current run that are waiting for exclusive test resources,
    /// keyed by project path (or the solution path for a whole-solution run).
    /// </summary>
    public IReadOnlyDictionary<string, TestResourceWait> ProjectResourceWaits
    {
        get => Snapshot.ProjectResourceWaits;
        set => _store.Update(snapshot => snapshot with { ProjectResourceWaits = value });
    }

    // ── Verified/stale tracking ──

    /// <summary>Timestamp of the most recent file change that triggered a run. Null until first file change.</summary>
    public DateTimeOffset? LastFileChangeTime
    {
        get => Snapshot.LastFileChangeTime;
        set => _store.Update(snapshot => snapshot with { LastFileChangeTime = value });
    }

    /// <summary>The changed files that triggered the current/last run.</summary>
    public IReadOnlyList<string>? LastChangedFiles
    {
        get => Snapshot.LastChangedFiles;
        set => _store.Update(snapshot => snapshot with { LastChangedFiles = value });
    }

    /// <summary>Projects affected by the last file change (populated during Analyzing phase).</summary>
    public IReadOnlyList<string>? AffectedProjects
    {
        get => Snapshot.AffectedProjects;
        set => _store.Update(snapshot => snapshot with { AffectedProjects = value });
    }

    /// <summary>Test projects selected for execution (populated during Analyzing phase).</summary>
    public IReadOnlyList<string>? AffectedTestProjects
    {
        get => Snapshot.AffectedTestProjects;
        set => _store.Update(snapshot => snapshot with { AffectedTestProjects = value });
    }

    /// <summary>Number of tests whose suite Timestamp is >= LastFileChangeTime (i.e. re-verified since last change).</summary>
    public int VerifiedSinceChangeCount
    {
        get => Snapshot.VerifiedSinceChangeCount;
        set => _store.Update(snapshot => snapshot with { VerifiedSinceChangeCount = value });
    }

    // ── Coverage status ───────────────────────────────────────────────────────

    /// <summary>Whether coverage collection is active for this session.</summary>
    public bool CoverageEnabled
    {
        get => Snapshot.CoverageEnabled;
        set => _store.Update(snapshot => snapshot with { CoverageEnabled = value });
    }

    /// <summary>Whether any coverage data has been stored in the current session.</summary>
    public bool HasCoverageData
    {
        get => Snapshot.HasCoverageData;
        set => _store.Update(snapshot => snapshot with { HasCoverageData = value });
    }

    /// <summary>Latest collection outcome per test project, including the run it came from.</summary>
    public IReadOnlyDictionary<string, ProjectCoverageStatus> ProjectCoverage
    {
        get => Snapshot.ProjectCoverage;
        internal set => _store.Update(snapshot => snapshot with { ProjectCoverage = value });
    }

    /// <summary>A coverage storage or processing failure, when the stored report cannot be trusted.</summary>
    public string? CoverageError
    {
        get => Snapshot.CoverageError;
        internal set => _store.Update(snapshot => snapshot with { CoverageError = value });
    }

    internal void SetCoverageError(string error)
    {
        BeginResultsUpdate();
        try
        {
            CoverageError = error;
        }
        finally
        {
            EndResultsUpdate();
        }

        NotifyChanged();
    }

    /// <summary>Human-readable Tier 3 impact detail, e.g. "Tier 3: 5 test(s) (coverage)". Null when using Tier 2.</summary>
    public string? CoverageImpactDetail
    {
        get => Snapshot.CoverageImpactDetail;
        set => _store.Update(snapshot => snapshot with { CoverageImpactDetail = value });
    }

    /// <summary>Progress of the idle-time impact backfill; null when it is not running.</summary>
    public ImpactBackfillProgress? ImpactBackfill
    {
        get => Snapshot.ImpactBackfill;
        set => _store.Update(snapshot => snapshot with { ImpactBackfill = value });
    }

    /// <summary>The test that has been running longest in the current run, or null when none is running.</summary>
    public RunningTest? LongestRunningTest
    {
        get => Snapshot.LongestRunningTest;
        set => _store.Update(snapshot => snapshot with { LongestRunningTest = value });
    }

    /// <summary>What the current run's retries of its failed tests are doing; null when not retrying.</summary>
    public string? RetryStatus
    {
        get => Snapshot.RetryStatus;
        set => _store.Update(snapshot => snapshot with { RetryStatus = value });
    }

    /// <summary>Whether automatic processing (file-change runs and the impact backfill) is paused.</summary>
    public bool IsPaused
    {
        get => Snapshot.IsPaused;
        set => _store.Update(snapshot => snapshot with { IsPaused = value });
    }

    /// <summary>How many changed files are queued to run when processing resumes.</summary>
    public int PausedChangeCount
    {
        get => Snapshot.PausedChangeCount;
        set => _store.Update(snapshot => snapshot with { PausedChangeCount = value });
    }

    /// <summary>Whether pausing interrupted a run's tests, so resuming continues with the test projects it had not finished.</summary>
    public bool HasInterruptedRun
    {
        get => Snapshot.HasInterruptedRun;
        set => _store.Update(snapshot => snapshot with { HasInterruptedRun = value });
    }

    // ── Run provenance ───────────────────────────────────────────────────────

    /// <summary>Number of terminal runs retained in <see cref="RecentRuns"/> (in memory only).</summary>
    public const int MaxRecentRuns = 16;

    /// <summary>The most recently requested active run, or null.</summary>
    public TestRunRecord? CurrentRun
    {
        get => Snapshot.CurrentRun;
        set => _store.Update(snapshot => snapshot with { CurrentRun = value });
    }

    /// <summary>The most recently requested run that reached a terminal state, possibly restored on startup.</summary>
    public TestRunRecord? LastRun
    {
        get => Snapshot.LastRun;
        set => _store.Update(snapshot => snapshot with { LastRun = value });
    }

    /// <summary>Terminal runs, newest first, bounded by <see cref="MaxRecentRuns"/>.</summary>
    public IReadOnlyList<TestRunRecord> RecentRuns
    {
        get => Snapshot.RecentRuns;
        set => _store.Update(snapshot => snapshot with { RecentRuns = value });
    }

    // ── Session timeline ─────────────────────────────────────────────────────

    /// <summary>Number of entries retained in <see cref="SessionTimeline"/> (in memory only).</summary>
    public const int MaxSessionTimelineEntries = 500;

    /// <summary>When this engine's session began; the timeline covers runs since then.</summary>
    public DateTimeOffset SessionStartedAt => Snapshot.SessionStartedAt;

    /// <summary>
    /// Every terminal run of this session, oldest first, bounded by <see cref="MaxSessionTimelineEntries"/>.
    /// Kept across reset and clearing results, which do not end the session.
    /// </summary>
    public IReadOnlyList<SessionTimelineEntry> SessionTimeline
    {
        get => Snapshot.SessionTimeline;
        set => _store.Update(snapshot => snapshot with { SessionTimeline = value });
    }

    /// <summary>How many of the session's oldest runs have been dropped from <see cref="SessionTimeline"/>.</summary>
    public int SessionTimelineDroppedRuns
    {
        get => Snapshot.SessionTimelineDroppedRuns;
        set => _store.Update(snapshot => snapshot with { SessionTimelineDroppedRuns = value });
    }

    /// <summary>Changes whenever <see cref="SessionTimeline"/> does, so clients know when to reload it.</summary>
    public long SessionTimelineRevision
    {
        get => Snapshot.SessionTimelineRevision;
        set => _store.Update(snapshot => snapshot with { SessionTimelineRevision = value });
    }

    /// <summary>Finds a retained or active run by ID.</summary>
    public TestRunRecord? FindRun(string runId)
    {
        var snapshot = Snapshot;
        return snapshot.CurrentRun?.RunId == runId ? snapshot.CurrentRun
            : snapshot.ActiveRuns.FirstOrDefault(run => run.RunId == runId)
                ?? snapshot.RecentRuns.FirstOrDefault(run => run.RunId == runId);
    }

    public int TotalPassed => TestSuites.SelectMany(s => s.Tests).Count(t => t.Status == TestStatus.Passed);
    public int TotalFailed => TestSuites.SelectMany(s => s.Tests).Count(t => t.Status == TestStatus.Failed);
    public int TotalSkipped => TestSuites.SelectMany(s => s.Tests).Count(t => t.Status == TestStatus.Skipped);

    public event Action? StateChanged;

    public void NotifyChanged() => StateChanged?.Invoke();
}
