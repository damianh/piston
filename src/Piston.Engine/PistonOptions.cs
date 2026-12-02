// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Services;

namespace Piston.Engine;

/// <summary>
/// Resolved runtime options — merged from CLI args, .piston.json, and defaults.
/// Passed into services at startup.
/// </summary>
public sealed class PistonOptions
{
    /// <summary>Absolute path to the .sln / .slnx / .slnf file to watch.</summary>
    public required string SolutionPath { get; init; }

    /// <summary>File-change debounce window before triggering a rebuild.</summary>
    public TimeSpan DebounceInterval { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Optional substring or regex pattern to filter which tests are shown.
    /// Null means show all tests.
    /// </summary>
    public string? TestFilter { get; init; }

    /// <summary>
    /// When true, requests code coverage collection during test runs. A compatible collector
    /// must be present in each test project. Default is true.
    /// </summary>
    public bool CoverageEnabled { get; init; } = true;

    /// <summary>
    /// When coverage is enabled, controls how finely Piston attributes executed lines to tests
    /// (<see cref="ImpactBackfillMode.Test"/> by default, <see cref="ImpactBackfillMode.Class"/>, or <see cref="ImpactBackfillMode.Off"/>).
    /// </summary>
    public ImpactBackfillMode ImpactBackfill { get; init; } = ImpactBackfillMode.Test;

    /// <summary>
    /// How long a test runs before it is reported as possibly hanging (a warning only).
    /// <see cref="TimeSpan.Zero"/> turns the warning off. Null (the default) uses half the test timeout, or
    /// 60 seconds when the test timeout is off.
    /// </summary>
    public TimeSpan? HangThreshold { get; init; }

    /// <summary>
    /// Reads the per-test limit when each run starts: a test that runs longer fails as timed out and its project's
    /// run is cancelled (other projects go on). The provider returns null to turn the limit off. Null (the default)
    /// uses <see cref="TestTimeoutPolicy.DefaultTimeout"/>.
    /// </summary>
    public Func<TimeSpan?>? TestTimeoutProvider { get; init; }

    /// <summary>
    /// Whether a test that times out or is stopped gets its processes' managed stacks and a full-heap dump.
    /// Default is true.
    /// </summary>
    public bool HangDiagnostics { get; init; } = true;

    /// <summary>
    /// Number of normal workers for concurrent builds and test processes.
    /// 0 means auto-detect: <c>Math.Max(1, Environment.ProcessorCount / 2)</c>.
    /// </summary>
    public int ProcessPoolSize { get; init; } = 0;

    /// <summary>
    /// Maximum concurrent background impact backfill workers when the engine is idle.
    /// 0 means auto-detect: uses <see cref="ProcessPoolSize"/> when explicitly set, or
    /// <c>Math.Max(effectivePoolSize, Math.Max(1, Environment.ProcessorCount - 1))</c>.
    /// </summary>
    public int BackfillConcurrency { get; init; } = 0;

    /// <summary>Additional worker slots reserved for interactive work; 0 disables them.</summary>
    public int ExpressSlots { get; init; } = 1;

    /// <summary>
    /// Legacy setting retained for compatibility; no longer used.
    /// </summary>
    public int ProcessRecycleAfter { get; init; } = 50;

    /// <summary>
    /// Selects the test execution backend. Default is <see cref="TestExecutionMode.Auto"/>.
    /// </summary>
    public TestExecutionMode TestExecutionMode { get; init; } = TestExecutionMode.Auto;

    /// <summary>
    /// Absolute path of the machine-wide execution coordination directory shared by daemons.
    /// Null uses <c>PISTON_EXECUTION_DIRECTORY</c> or the per-user default.
    /// </summary>
    public string? ExecutionCoordinationDirectory { get; init; }

    /// <summary>
    /// Overrides of the exclusive resources inferred for test projects (<c>testResources</c> in <c>.piston.json</c>).
    /// </summary>
    public IReadOnlyList<Execution.TestResourceRule> TestResourceRules { get; init; } = [];

    /// <summary>
    /// Keeps per-test run history outside the checkout and classifies failures as new, pre-existing or flaky.
    /// Default is true.
    /// </summary>
    public bool HistoryEnabled { get; init; } = true;

    /// <summary>Most retries a run makes of each failed test, from 0 to this.</summary>
    public const int MaxRetryFailedTests = 3;

    /// <summary>
    /// How many times a run re-runs its failed tests, without rebuilding, to gather flakiness evidence: 0 (default)
    /// turns retries off; at most <see cref="MaxRetryFailedTests"/>. A test that passes on a retry counts as passed
    /// and is reported as passed on retry; its earlier attempts are kept. A run with more than
    /// <see cref="Orchestration.PistonOrchestrator.MaxRetriedFailures"/> failed tests is not retried.
    /// </summary>
    public int RetryFailedTests { get; init; }

    /// <summary>
    /// Saves the aggregate test results between daemon restarts. Default is true.
    /// </summary>
    public bool PersistResults { get; init; } = true;

    /// <summary>
    /// Keeps each Microsoft.Testing.Platform test app running in server mode between runs, so later
    /// discoveries and runs skip host start-up. A host is replaced when its build output changes.
    /// Coverage runs always use a fresh process. Default is false.
    /// </summary>
    public bool WarmTestHosts { get; init; }

    /// <summary>
    /// Absolute base directory of the run history. Null uses <c>PISTON_HISTORY_DIRECTORY</c> or the per-user default.
    /// </summary>
    public string? HistoryDirectory { get; init; }

    /// <summary>
    /// Recorded in the worktree ownership details so tools can tell a <c>piston mcp</c> session from a daemon.
    /// </summary>
    public string? OwnerHost { get; init; }

    /// <summary>The local dashboard URL recorded in the worktree ownership details, when hosted.</summary>
    public string? OwnerDashboardUrl { get; init; }

    /// <summary>
    /// Requires explicit per-clone trust before loading the solution graph or running builds and tests.
    /// Used by the stdio MCP host; the daemon remains an explicit user-started opt-in.
    /// </summary>
    public bool RequireTrust { get; init; }

    /// <summary>Records per-clone trust when an explicitly started daemon takes ownership.</summary>
    public bool TrustOnStart { get; init; }

    /// <summary>
    /// Absolute repository trust store path. Null uses the per-user default; primarily useful for
    /// embedding and isolated tests.
    /// </summary>
    public string? RepositoryTrustStorePath { get; init; }
}
