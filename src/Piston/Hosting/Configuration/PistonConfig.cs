// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Hosting.Configuration;

/// <summary>
/// Shape of the optional <c>.piston.json</c> config file.
/// All fields are optional; missing values fall back to CLI args or built-in defaults.
/// </summary>
public sealed class PistonConfig
{
    /// <summary>Path to the solution file. Relative paths are resolved from the config file location.</summary>
    public string? Solution { get; set; }

    /// <summary>Debounce interval in milliseconds (default 300).</summary>
    public int? DebounceMs { get; set; }

    /// <summary>Default test filter substring/regex applied on startup.</summary>
    public string? TestFilter { get; set; }

    /// <summary>
    /// Requests code coverage collection during test runs. Default is true.
    /// Overridden by the <c>--coverage</c> and <c>--no-coverage</c> CLI flags.
    /// </summary>
    public bool? CoverageEnabled { get; set; }

    /// <summary>
    /// With coverage enabled, how finely to measure which tests execute which lines while idle:
    /// "class" (default), "test" or "off". Per-test backfill is more precise than per-class but takes longer.
    /// </summary>
    public string? ImpactBackfill { get; set; }

    /// <summary>
    /// How long a test runs before it is reported as possibly hanging: seconds (<c>90</c>) or a number with a
    /// unit (<c>500ms</c>, <c>30s</c>, <c>5m</c>, <c>1.5h</c>); <c>0</c> or <c>off</c> turns it off. Default: half
    /// the test timeout, or 60 s when the test timeout is off.
    /// </summary>
    public string? HangThreshold { get; set; }

    /// <summary>
    /// No longer used: the test timeout is set in the dashboard's Settings. Read only to warn that it is ignored.
    /// </summary>
    public string? TestTimeout { get; set; }

    /// <summary>
    /// Keep per-test run history outside the checkout and classify failures as new, pre-existing or flaky.
    /// Default true.
    /// </summary>
    public bool? History { get; set; }

    /// <summary>Save the latest test results between daemon restarts. Default true.</summary>
    public bool? PersistResults { get; set; }

    /// <summary>
    /// How many times a run re-runs its failed tests, without rebuilding, to gather flakiness evidence: 0 to 3.
    /// A test that passes on a retry counts as passed and is reported as passed on retry. Default 0 (off).
    /// </summary>
    public int? RetryFailures { get; set; }

    /// <summary>
    /// Keep Microsoft.Testing.Platform test apps running in server mode between runs, so later runs skip
    /// host start-up. Default false.
    /// </summary>
    public bool? WarmTestHosts { get; set; }

    /// <summary>
    /// Number of normal workers for concurrent builds and test processes.
    /// 0 means auto-detect. Corresponds to the <c>--parallelism</c> CLI flag.
    /// </summary>
    public int? Parallelism { get; set; }

    /// <summary>
    /// Maximum concurrent background impact backfill workers when the engine is idle.
    /// 0 or omitted means auto-detect (scales up to <c>ProcessorCount - 1</c> when <c>parallelism</c> is unset).
    /// </summary>
    public int? BackfillParallelism { get; set; }

    /// <summary>Additional worker slots reserved for interactive work; 0 disables them.</summary>
    public int? ExpressSlots { get; set; }

    /// <summary>
    /// Legacy setting retained for compatibility; no longer used.
    /// </summary>
    public int? ProcessRecycleAfter { get; set; }

    /// <summary>
    /// Override the named pipe name used in headless mode.
    /// When omitted, the pipe name is auto-generated from the solution path.
    /// Corresponds to the <c>--pipe-name</c> CLI flag.
    /// </summary>
    public string? PipeName { get; set; }

    /// <summary>
    /// When true, use stdin/stdout for JSON-RPC transport instead of a named pipe.
    /// Corresponds to the <c>--stdio</c> CLI flag on the <c>daemon</c> subcommand.
    /// </summary>
    public bool? Stdio { get; set; }

    /// <summary>
    /// Port for the daemon's MCP server (default 5200). Corresponds to the <c>--mcp-port</c> CLI flag.
    /// </summary>
    public int? McpPort { get; set; }

    /// <summary>Legacy setting; the MCP dashboard is always enabled.</summary>
    public bool? Dashboard { get; set; }

    /// <summary>
    /// Test execution mode. Accepted values: "Auto", "Process", "InProcess".
    /// Stored as a string to avoid a type dependency on <c>Piston.Engine</c>.
    /// </summary>
    public string? TestExecutionMode { get; set; }

    internal string? LegacyExecutionMemoryPath { get; set; }

    /// <summary>
    /// Overrides of the shared resources Piston infers for test projects, applied in order to the projects
    /// each entry's glob matches.
    /// </summary>
    public List<PistonTestResourceConfig>? TestResources { get; set; }
}
