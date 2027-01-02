// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Piston.Engine;
using Piston.Engine.Coverage;
using Piston.Engine.Models;

namespace Piston.Mcp.Tools;

[McpServerToolType]
public sealed class CoverageTools(
    IEngine? engine = null, IMcpCallRecorder? recorder = null, EngineAvailability? availability = null,
    McpOperations? operations = null)
{
    private IEngine Engine => engine ?? availability!.Runtime.Engine;
    private IMcpCallRecorder Recorder => recorder ?? availability?.RuntimeRecorder ?? NullMcpCallRecorder.Instance;
    public const string GetCoverageTool = "get_coverage";
    public const string GetChangedLineCoverageTool = "get_changed_line_coverage";
    public const string ExportCoverageTool = "export_coverage";
    public const string PlanAffectedTestsTool = "plan_affected_tests";
    public const string RunAffectedTestsTool = "run_affected_tests";

    private const string BaseDescription =
        "What to compare: working (staged, unstaged and untracked changes against HEAD), branch (everything since the " +
        "branch left baseRef, uncommitted changes included; baseRef defaults to origin/HEAD, else origin/main, " +
        "origin/master, main or master) or range (baseRef is A..B, A...B or one commit). Defaults to working, or " +
        "branch when baseRef is set.";

    private const string BaseRefDescription =
        "For branch: the branch or commit to compare against, e.g. main or origin/main. For range: the range or commit.";

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private const string Granularity =
        "Coverage is aggregated over the tests that ran; it does not say which test covered a line.";
    private const string DisabledCoverage =
        "Coverage is disabled. Restart the engine with --coverage or set \"coverageEnabled\": true in .piston.json and restart it.";

    [McpServerTool(Name = GetCoverageTool), Description(
        "Get line and branch coverage as JSON (schema piston.coverage/v1). Without a file: solution totals, per-module " +
        "totals and the files with the most uncovered lines. With a file (absolute or solution-relative): its totals plus " +
        "uncovered and partially covered line ranges. Coverage is enabled by default; an empty report is an error. " +
        "stale means the file changed since it was measured; partial means only a selective run measured it. " +
        "unmeasuredProjects identifies incomplete collection, so totals do not represent every test project. " +
        "impactBackfill, when present, is the progress of measuring which tests execute which lines.")]
    public string GetCoverage(
        [Description("Source file to report on. Omit for the solution summary.")] string? file = null,
        [Description("Most files to list in the summary, worst first (default 50).")] int maxFiles = 50)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var succeeded = false;
        string? summary = null;
        try
        {
            ThrowIfCoverageFailed();
            var read = Engine.State.CaptureResultsRead();
            if (!read.Available)
            {
                throw new McpException("Coverage results are being updated. Try again when the run finishes.");
            }
            var report = Engine.GetCoverageReport()
                ?? throw new McpException(DisabledCoverage);
            var solutionDirectory = SolutionDirectory();
            if (report.Files.Count == 0 || report.LinesTotal == 0)
            {
                var issues = CoverageIssues().Select(project =>
                    $"{Relative(project.ProjectPath, solutionDirectory)}: {project.Message ?? project.Status.ToString()}");
                var detail = string.Join("; ", issues);
                throw new McpException("No coverage data was measured. Run the tests and ensure each test project has a " +
                    "compatible coverage collector." + (detail.Length == 0 ? "" : $" {detail}"));
            }

            JsonObject json;
            if (string.IsNullOrWhiteSpace(file))
            {
                json = Summary(report, solutionDirectory, Math.Clamp(maxFiles, 0, 1000));
                if (Engine.State.ImpactBackfill is { } backfill)
                {
                    // Until it finishes, tests not yet measured on their own are selected per project.
                    json["impactBackfill"] = new JsonObject
                    {
                        ["granularity"] = backfill.Granularity,
                        ["completed"] = backfill.Completed,
                        ["total"] = backfill.Total,
                        ["current"] = backfill.CurrentUnit,
                        ["active"] = backfill.ActiveCount,
                    };
                }

                summary = $"{report.Files.Count} file(s), {Percent(report.LinesCovered, report.LinesTotal)}% lines";
            }
            else
            {
                var coverage = Engine.GetFileCoverage(file)
                    ?? throw new McpException($"No coverage for '{file}'. It may not be compiled into a tested assembly, or no run has measured it yet.");
                if (coverage.File.LinesTotal == 0)
                {
                    throw new McpException($"No coverage data was measured for '{file}'.");
                }

                json = FileDetail(coverage, solutionDirectory);
                summary = $"{coverage.File.LinesCovered}/{coverage.File.LinesTotal} lines";
            }

            AddCoverageIssues(json, solutionDirectory);
            ThrowIfCoverageFailed();
            if (!read.IsCurrent)
            {
                throw new McpException("Coverage results changed while they were read. Try again when the run finishes.");
            }
            succeeded = true;
            return json.ToJsonString(WriteOptions);
        }
        finally
        {
            sw.Stop();
            Recorder.Record(GetCoverageTool, file, summary, sw.Elapsed.TotalMilliseconds, succeeded);
        }
    }

    [McpServerTool(Name = GetChangedLineCoverageTool), Description(
        "Get a verdict for each line you changed, as JSON (schema piston.changed-line-coverage/v2). Compares the " +
        "working tree (staged, unstaged and untracked files) with HEAD, or with the merge base of baseRef and HEAD, or " +
        "a commit range (files whose range version differs from the working tree are unknown: stale). Each changed " +
        "line of a source file is coveredByPassing (it ran and every current test credited with executing it passed), " +
        "coveredOnlyByFailing (every such test failed; failingTests lists them), uncovered, nonExecutable, or unknown " +
        "with a reason: stale (the line's code changed after it was measured: run the tests; lines in unchanged C# " +
        "members keep their remapped coverage), notMeasured, noTestEvidence, " +
        "mixedEvidence, testsNotRun, outdatedEvidence or resultsUpdating (a run was publishing results: ask again). " +
        "Only coveredByPassing shows a line is exercised by passing tests; it uses each credited test's latest " +
        "result, so hits kept from an earlier run of unchanged code are judged by later results. Requires the daemon " +
        "to run with coverage enabled. Branch lines also list current per-test/unit outcome counts; Cobertura " +
        "does not identify which outcome was taken.")]
    public async Task<string> GetChangedLineCoverageAsync(
        [Description(BaseRefDescription)] string? baseRef = null,
        [Description(BaseDescription)] string? @base = null,
        CancellationToken ct = default)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var succeeded = false;
        string? summary = null;
        try
        {
            // The flag, not the report: reading the report waits on the lock a run holds while storing coverage.
            if (!Engine.State.CoverageEnabled)
            {
                throw new McpException(DisabledCoverage);
            }
            ThrowIfCoverageFailed();

            var solutionDirectory = SolutionDirectory()
                ?? throw new McpException("No solution is loaded.");
            ChangedLineCoverageResult result;
            try
            {
                result = await ChangedLineVerdicts.GetAsync(Engine, solutionDirectory, @base, baseRef, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new McpException(ex.Message);
            }

            ThrowIfCoverageFailed();
            var totals = result.Totals;
            summary = $"{totals.CoveredByPassing} covered by passing, {totals.Uncovered} uncovered, " +
                $"{totals.Unknown} unknown of {totals.ChangedLines} changed line(s)";
            succeeded = true;
            return ChangedLineCoverage(result, solutionDirectory).ToJsonString(WriteOptions);
        }
        finally
        {
            sw.Stop();
            Recorder.Record(GetChangedLineCoverageTool, baseRef, summary, sw.Elapsed.TotalMilliseconds, succeeded);
        }
    }

    /// <summary>Most failing tests listed per file.</summary>
    internal const int MaxFailingTestsPerFile = 20;

    internal static JsonObject ChangedLineCoverage(ChangedLineCoverageResult result, string solutionDirectory)
    {
        var files = new JsonArray();
        foreach (var file in result.Files)
        {
            var failing = file.FailingTests();
            files.Add(new JsonObject
            {
                ["path"] = Relative(file.FilePath, solutionDirectory),
                ["measured"] = file.IsMeasured,
                ["isStale"] = file.IsStale,
                ["isPartial"] = file.IsPartial,
                ["totals"] = VerdictTotals(file.Totals),
                ["coveredByPassing"] = Ranges(file, ChangedLineVerdict.CoveredByPassing),
                ["coveredOnlyByFailing"] = Ranges(file, ChangedLineVerdict.CoveredOnlyByFailing),
                ["uncovered"] = Ranges(file, ChangedLineVerdict.Uncovered),
                ["nonExecutable"] = Ranges(file, ChangedLineVerdict.NonExecutable),
                ["unknown"] = new JsonArray([.. file.Lines
                    .Where(l => l.Verdict == ChangedLineVerdict.Unknown)
                    .GroupBy(l => l.Reason)
                    .OrderBy(g => g.Min(l => l.Line))
                    .Select(g => (JsonNode)new JsonObject
                    {
                        ["lines"] = ChangedLines.FormatRanges(g.Select(l => l.Line)),
                        ["reason"] = ChangedLineVerdicts.Name(g.Key),
                    })]),
                ["partialBranches"] = PartialLines(file.Lines.Where(l => l.HasPartialBranches).Select(l => l.Coverage!)),
                ["branchLines"] = new JsonArray([.. file.Lines
                    .Where(line => line.Coverage is { BranchesTotal: > 0 })
                    .GroupJoin(
                        file.BranchTests
                            .OrderBy(test => test.ProjectPath, StringComparer.Ordinal)
                            .ThenBy(test => test.TestFqn, StringComparer.Ordinal)
                            .SelectMany(test => test.Branches!, (test, branch) => (Test: test, Branch: branch)),
                        line => line.Line,
                        attribution => attribution.Branch.Line,
                        (line, attributions) => (JsonNode)new JsonObject
                    {
                        ["line"] = line.Line,
                        ["covered"] = line.Coverage!.BranchesCovered,
                        ["total"] = line.Coverage.BranchesTotal,
                        ["tests"] = new JsonArray([.. attributions.Select(attribution => (JsonNode)new JsonObject
                        {
                            ["name"] = attribution.Test.TestFqn,
                            ["project"] = Relative(attribution.Test.ProjectPath, solutionDirectory),
                            ["taken"] = attribution.Branch.Covered,
                            ["total"] = attribution.Branch.Total,
                            ["granularity"] = attribution.Test.Granularity,
                        })]),
                    })]),
                ["failingTests"] = Strings(failing.Take(MaxFailingTestsPerFile)),
                ["failingTestsOmitted"] = Math.Max(0, failing.Count - MaxFailingTestsPerFile),
            });
        }

        return new JsonObject
        {
            ["schema"] = "piston.changed-line-coverage/v2",
            ["base"] = result.Basis,
            ["evidence"] = ChangedLineEvidence,
            ["totals"] = VerdictTotals(result.Totals),
            ["unknownReasons"] = new JsonObject(result.UnknownReasons
                .Select(kv => KeyValuePair.Create(ChangedLineVerdicts.Name(kv.Key)!, (JsonNode?)kv.Value))),
            ["files"] = files,
            ["warnings"] = Strings(result.Warnings),
        };

        static string Ranges(ChangedFileVerdicts file, ChangedLineVerdict verdict) =>
            ChangedLines.FormatRanges(file.Lines.Where(l => l.Verdict == verdict).Select(l => l.Line));
    }

    private const string ChangedLineEvidence =
        "Hit counts come from the coverage report; which tests executed a line comes from the impact map, which " +
        "records executed methods per test, class or project run. Coarse or method-level evidence can credit tests " +
        "that did not execute the line itself, so mixed outcomes give unknown rather than a pass.";

    private static JsonObject VerdictTotals(ChangedLineTotals totals) => new()
    {
        ["changedLines"] = totals.ChangedLines,
        ["coveredByPassing"] = totals.CoveredByPassing,
        ["coveredOnlyByFailing"] = totals.CoveredOnlyByFailing,
        ["uncovered"] = totals.Uncovered,
        ["nonExecutable"] = totals.NonExecutable,
        ["unknown"] = totals.Unknown,
    };

    private static JsonArray Strings(IEnumerable<string> values) => [.. values.Select(v => (JsonNode)v!)];

    /// <summary>Reads git changes for the tools, turning bad input and git failures into tool errors.</summary>
    private static async Task<ChangedLinesResult> GitChangesAsync(
        string solutionDirectory, string? @base, string? baseRef, CancellationToken ct)
    {
        try
        {
            return await ChangedLines.GetCheckedAsync(solutionDirectory, @base, baseRef, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }

    /// <summary>The changed files and the plan for them; an empty change set plans nothing.</summary>
    private async Task<(JsonObject Json, ImpactAnalysisResult Plan)> PlanAsync(
        string solutionDirectory, string[]? files, string? @base, string? baseRef, CancellationToken ct)
    {
        var (basis, changed, warnings) = await ChangedFilesAsync(solutionDirectory, files, @base, baseRef, ct).ConfigureAwait(false);
        var plan = changed.Count == 0
            ? NothingChanged
            : Engine.PlanAffected(changed) ?? throw new McpException("This engine cannot plan affected tests.");
        var json = AffectedPlan(basis, changed, plan, solutionDirectory);
        json["warnings"] = Strings(warnings);
        return (json, plan);
    }

    private static ImpactAnalysisResult NothingChanged => new([], [], RequiresGraphRebuild: false, IsFullRun: false)
    {
        Explanation = "No file changed, so nothing would run.",
    };

    /// <summary>The files to plan for: <paramref name="files"/> when given, else the git changes.</summary>
    private static async Task<(string Basis, IReadOnlyList<string> Changed, IReadOnlyList<string> Warnings)> ChangedFilesAsync(
        string solutionDirectory, string[]? files, string? @base, string? baseRef, CancellationToken ct)
    {
        if (files is { Length: > 0 })
        {
            return ("files",
                [.. files.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => Path.GetFullPath(f, solutionDirectory))], []);
        }

        var changes = await GitChangesAsync(solutionDirectory, @base, baseRef, ct).ConfigureAwait(false);
        return (changes.Basis, [.. changes.Files.Keys.Order(StringComparer.Ordinal)], changes.Warnings);
    }

    [McpServerTool(Name = PlanAffectedTestsTool), Description(
        "Preview which projects and tests Piston would build and run for a set of changed files, as JSON (schema " +
        "piston.affected-plan/v1). Runs nothing and changes no state. Without files, uses git changes: the working " +
        "tree against HEAD by default, a branch since it left its base, or a commit range (see base). scope is full " +
        "(every test), projects (every test in the listed test projects), tests (only the listed tests) or none; " +
        "explanation says why. With coverage, each selected test lists the changed lines that selected it and the " +
        "granularity of the evidence: run- or class-level evidence over-selects and does not mean that test executed " +
        "those lines. Use run_affected_tests to run the plan.")]
    public async Task<string> PlanAffectedTestsAsync(
        [Description("Changed files, absolute or relative to the solution directory. Omit to use git changes.")] string[]? files = null,
        [Description("When files is omitted: " + BaseRefDescription)] string? baseRef = null,
        [Description("When files is omitted: " + BaseDescription)] string? @base = null,
        CancellationToken ct = default)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var succeeded = false;
        string? summary = null;
        try
        {
            var solutionDirectory = SolutionDirectory()
                ?? throw new McpException("No solution is loaded.");
            var (json, _) = await PlanAsync(solutionDirectory, files, @base, baseRef, ct).ConfigureAwait(false);
            summary = $"{json["scope"]}: {json["explanation"]}";
            succeeded = true;
            return json.ToJsonString(WriteOptions);
        }
        finally
        {
            sw.Stop();
            Recorder.Record(PlanAffectedTestsTool, Describe(files, @base, baseRef), summary,
                sw.Elapsed.TotalMilliseconds, succeeded);
        }
    }

    [McpServerTool(Name = RunAffectedTestsTool), Description(
        "After editing code, get the result of the tests your change affects, as JSON: the plan of plan_affected_tests " +
        "(schema piston.affected-plan/v1) plus reused and run (its ID, status, freshness, counts and failed tests, newly " +
        "failing first; null when nothing is affected and no run is reused). Piston starts a run of the affected tests itself after every edit, so " +
        "this waits for a run in progress and reuses it (reused: true) when it tested these files on the present " +
        "source; otherwise it runs the plan. Pass the files you edited, or omit files to use git changes (see base): " +
        "e.g. base=branch covers what changed since the branch left main. A full-scope plan runs every test. " +
        "Selection is a heuristic: use verify for full verification. Long requests return Status: Pending and an " +
        "operation ID; call get_mcp_operation to resume.")]
    public async Task<string> RunAffectedTestsAsync(
        [Description("Changed files, absolute or relative to the solution directory. Omit to use git changes.")] string[]? files = null,
        [Description("When files is omitted: " + BaseRefDescription)] string? baseRef = null,
        [Description("When files is omitted: " + BaseDescription)] string? @base = null,
        [Description("How long to wait for a result in seconds (default 600). On timeout the run continues.")] int timeoutSeconds = 600,
        CancellationToken ct = default)
    {
        availability?.ThrowIfUnavailable();
        var key = files is { Length: > 0 }
            ? JsonSerializer.Serialize(new { files, baseRef, @base, timeoutSeconds, Engine.State.TestFilter })
            : Guid.NewGuid().ToString("N");
        var decision = new McpOperations.Decision();
        var result = operations is null
            ? await RunAffectedTestsCoreAsync(files, baseRef, @base, timeoutSeconds, ct).ConfigureAwait(false)
            : await operations.StartAsync("affected:" + key, verification: false,
                token => RunAffectedTestsCoreAsync(files, baseRef, @base, timeoutSeconds, token, decision),
                ct, () => decision.IsDecided).ConfigureAwait(false);
        availability?.ThrowIfUnavailable();
        return result;
    }

    private async Task<string> RunAffectedTestsCoreAsync(
        string[]? files, string? baseRef, string? @base, int timeoutSeconds, CancellationToken ct,
        McpOperations.Decision? decision = null)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var succeeded = false;
        string? summary = null;
        try
        {
            var solutionDirectory = SolutionDirectory()
                ?? throw new McpException("No solution is loaded.");
            var (basis, changed, warnings) = await ChangedFilesAsync(solutionDirectory, files, @base, baseRef, ct).ConfigureAwait(false);
            AffectedRun affected;
            if (changed.Count == 0)
            {
                decision?.Start();
                decision?.Track(Task.CompletedTask);
                affected = new AffectedRun(NothingChanged, null, Reused: false);
            }
            else
            {
                affected = await RunAffectedAsync(changed, timeoutSeconds, ct, decision).ConfigureAwait(false);
            }

            var json = AffectedPlan(basis, changed, affected.Plan, solutionDirectory);
            json["warnings"] = Strings(warnings);
            json["reused"] = affected.Reused;
            json["run"] = affected.Run is null ? null : RunSummary(affected.Run);
            summary = affected.Run is { } run
                ? $"{json["scope"]}: {(affected.Reused ? "reused run" : "run")} {run.RunId} {run.Status}"
                : $"{json["scope"]}: nothing to run";
            succeeded = true;
            return json.ToJsonString(WriteOptions);
        }
        finally
        {
            sw.Stop();
            Recorder.Record(RunAffectedTestsTool, Describe(files, @base, baseRef), summary,
                sw.Elapsed.TotalMilliseconds, succeeded);
        }
    }

    private async Task<AffectedRun> RunAffectedAsync(
        IReadOnlyList<string> changed, int timeoutSeconds, CancellationToken ct, McpOperations.Decision? decision)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 3600)));
        try
        {
            decision?.Start();
            var task = Engine.RunAffectedAsync(changed, timeout.Token);
            decision?.Track(task);
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpException(
                $"No result within {timeoutSeconds}s; the request stopped waiting. Any test run already started " +
                "continues. Retry run_affected_tests, or use get_test_run(\"active\") if a run is in progress.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new McpException($"Could not start the run: {ex.Message}");
        }
    }

    private static JsonObject RunSummary(TestRunRecord run)
    {
        var newlyFailing = run.NewlyFailingTests.ToHashSet();
        var failed = run.Suites
            .SelectMany(s => s.Tests.Where(t => t.Status == TestStatus.Failed)
                .Select(t => (Project: s.Key, Test: t, New: newlyFailing.Contains(new TestOutcomeReference(s.Key, t.ResultKey)))))
            .OrderByDescending(t => t.New)
            .ToList();
        var json = new JsonObject
        {
            ["runId"] = run.RunId,
            ["status"] = run.Status.ToString(),
            ["statusReason"] = run.StatusReason,
            ["freshness"] = run.Freshness.ToString(),
            ["freshnessReason"] = run.FreshnessReason,
            ["trigger"] = run.Trigger.ToString(),
            ["passed"] = run.Tests.Count(t => t.Status == TestStatus.Passed),
            ["failed"] = failed.Count,
            ["skipped"] = run.Tests.Count(t => t.Status == TestStatus.Skipped),
            ["newlyFailing"] = run.NewlyFailingTests.Count,
            ["fixed"] = run.FixedTests.Count,
            ["failedTests"] = new JsonArray([.. failed.Take(VerificationReport.MaxListedItems).Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Test.ResultKey,
                ["project"] = t.Project,
                ["new"] = t.New,
                ["message"] = t.Test.ErrorMessage is { } message ? VerificationReport.Cap(message) : null,
            })]),
            ["failedTestsOmitted"] = Math.Max(0, failed.Count - VerificationReport.MaxListedItems),
        };
        if (run is { Status: TestRunStatus.BuildFailed, Build: { } build })
        {
            json["buildErrors"] = Strings(build.Errors.Take(VerificationReport.MaxListedItems).Select(VerificationReport.CapBuildError));
            json["buildErrorsOmitted"] = Math.Max(0, build.Errors.Count - VerificationReport.MaxListedItems) + build.OmittedErrors;
        }

        return json;
    }

    private static string? Describe(string[]? files, string? @base, string? baseRef) =>
        files is { Length: > 0 } ? string.Join(", ", files)
        : @base is null && baseRef is null ? null
        : $"{@base ?? "branch"} {baseRef}".Trim();

    internal static JsonObject AffectedPlan(
        string basis, IReadOnlyList<string> changedFiles, ImpactAnalysisResult plan, string solutionDirectory)
    {
        var explanation = plan.RunExplanation ?? string.Empty;
        var fqns = plan.AffectedTestFqns ?? [];
        var narrowed = plan.NarrowsToTests;
        var scope = plan.IsFullRun ? "full"
            : narrowed ? "tests"
            : plan.AffectedTestProjectPaths.Count > 0 ? "projects"
            : "none";
        var tests = new JsonArray();
        if (narrowed)
        {
            foreach (var fqn in fqns.Order(StringComparer.Ordinal))
            {
                var test = new JsonObject { ["name"] = fqn };
                if (plan.SelectionReasons?.GetValueOrDefault(fqn) is { } reasons)
                {
                    test["reasons"] = new JsonArray([.. reasons.Select(r => (JsonNode)new JsonObject
                    {
                        ["file"] = Relative(r.FilePath, solutionDirectory),
                        ["changedLines"] = r.ChangedLines,
                        ["executedLines"] = r.ExecutedLines,
                        ["granularity"] = r.Granularity,
                        ["project"] = Relative(r.ProjectPath, solutionDirectory),
                        ["branches"] = r.Branches is null
                            ? null
                            : new JsonArray([.. r.Branches.Select(branch => (JsonNode)new JsonObject
                            {
                                ["line"] = branch.Line,
                                ["taken"] = branch.Covered,
                                ["total"] = branch.Total,
                            })]),
                    })]);
                }

                tests.Add(test);
            }
        }

        return new JsonObject
        {
            ["schema"] = "piston.affected-plan/v1",
            ["base"] = basis,
            ["changedFiles"] = new JsonArray([.. changedFiles.Select(f => (JsonNode)Relative(f, solutionDirectory)!)]),
            ["scope"] = scope,
            ["explanation"] = explanation,
            ["buildProjects"] = new JsonArray([.. plan.AffectedProjectPaths
                .Select(p => Relative(p, solutionDirectory)).Order(StringComparer.Ordinal).Select(p => (JsonNode)p!)]),
            ["testProjects"] = new JsonArray([.. plan.AffectedTestProjectPaths
                .Select(p => Relative(p, solutionDirectory)).Order(StringComparer.Ordinal).Select(p => (JsonNode)p!)]),
            ["tests"] = tests,
        };
    }

    internal static JsonObject Summary(CoverageReportSnapshot report, string? solutionDirectory, int maxFiles)
    {
        var modules = new JsonArray();
        foreach (var module in report.Files.GroupBy(f => f.Module ?? "(unknown)").OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var totals = Totals(module.Sum(f => f.LinesTotal), module.Sum(f => f.LinesCovered),
                module.Sum(f => f.BranchesTotal), module.Sum(f => f.BranchesCovered));
            totals["module"] = module.Key;
            totals["files"] = module.Count();
            modules.Add(totals);
        }

        var worst = new JsonArray();
        foreach (var file in report.Files
            .Where(f => f.LinesCovered < f.LinesTotal)
            .OrderByDescending(f => f.LinesTotal - f.LinesCovered)
            .ThenBy(f => f.FilePath, StringComparer.Ordinal)
            .Take(maxFiles))
        {
            worst.Add(FileTotals(file, solutionDirectory));
        }

        return new JsonObject
        {
            ["schema"] = "piston.coverage/v1",
            ["generatedAt"] = report.GeneratedAt?.ToString("O", CultureInfo.InvariantCulture),
            ["granularity"] = Granularity,
            ["totals"] = Totals(report.LinesTotal, report.LinesCovered, report.BranchesTotal, report.BranchesCovered),
            ["fileCount"] = report.Files.Count,
            ["staleFiles"] = report.Files.Count(f => f.IsStale),
            ["partialFiles"] = report.Files.Count(f => f.IsPartial),
            ["modules"] = modules,
            ["filesWithMostUncoveredLines"] = worst,
        };
    }

    internal static JsonObject FileDetail(FileCoverageSnapshot coverage, string? solutionDirectory)
    {
        var json = FileTotals(coverage.File, solutionDirectory);
        json["schema"] = "piston.coverage/v1";
        json["granularity"] = Granularity;
        json["uncoveredLines"] = ChangedLines.FormatRanges(coverage.Lines.Where(l => l.HitCount == 0).Select(l => l.LineNumber));
        json["partialLines"] = PartialLines(coverage.Lines.Where(IsPartial));
        json["staleLines"] = ChangedLines.FormatRanges(coverage.StaleLines.SelectMany(range => Enumerable.Range(range.Start, range.End - range.Start + 1)));
        return json;
    }

    private static bool IsPartial(LineCoverage line) =>
        line.HitCount > 0 && line.BranchesTotal > 0 && line.BranchesCovered < line.BranchesTotal;

    private static JsonArray PartialLines(IEnumerable<LineCoverage> lines) =>
        [.. lines.Select(l => (JsonNode)new JsonObject
        {
            ["line"] = l.LineNumber,
            ["branches"] = $"{l.BranchesCovered}/{l.BranchesTotal}",
        })];

    private static JsonObject FileTotals(CoverageFileSummary file, string? solutionDirectory)
    {
        var json = Totals(file.LinesTotal, file.LinesCovered, file.BranchesTotal, file.BranchesCovered);
        json["path"] = Relative(file.FilePath, solutionDirectory);
        json["module"] = file.Module;
        json["isStale"] = file.IsStale;
        json["isPartial"] = file.IsPartial;
        return json;
    }

    private static JsonObject Totals(int lines, int linesCovered, int branches, int branchesCovered) => new()
    {
        ["lines"] = lines,
        ["linesCovered"] = linesCovered,
        ["linePercent"] = Percent(linesCovered, lines),
        ["branches"] = branches,
        ["branchesCovered"] = branchesCovered,
        ["branchPercent"] = Percent(branchesCovered, branches),
    };

    private static double Percent(int covered, int total) =>
        total == 0 ? 100 : Math.Round(100.0 * covered / total, 1);

    [McpServerTool(Name = ExportCoverageTool), Description(
        "Write the coverage report to a file as LCOV (lcov.info) or Cobertura XML, for editors, CI or ReportGenerator. " +
        "Files changed since they were measured are left out. Returns the path written and the file counts. " +
        "Requires the daemon to run with coverage enabled.")]
    public string ExportCoverage(
        [Description("lcov or cobertura (default lcov).")] string format = "lcov",
        [Description("Where to write, absolute or solution-relative, inside the solution directory. " +
            "Defaults to .piston/coverage/lcov.info or .piston/coverage/cobertura.xml.")] string? outputPath = null)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var succeeded = false;
        string? summary = null;
        try
        {
            if (!CoverageExporter.TryParseFormat(format, out var exportFormat))
            {
                throw new McpException("format must be 'lcov' or 'cobertura'.");
            }

            ThrowIfCoverageFailed();
            var read = Engine.State.CaptureResultsRead();
            if (!read.Available)
            {
                throw new McpException("Coverage results are being updated. Try again when the run finishes.");
            }

            var solutionDirectory = SolutionDirectory()
                ?? throw new McpException("The daemon has no solution loaded.");
            var target = ResolveOutputPath(outputPath, solutionDirectory, CoverageExporter.FileName(exportFormat));
            CoverageExport export;
            try
            {
                export = CoverageExporter.Export(Engine, exportFormat)
                    ?? throw new McpException(DisabledCoverage);
            }
            catch (InvalidOperationException ex)
            {
                throw new McpException(ex.Message);
            }

            var json = new JsonObject
            {
                ["schema"] = "piston.coverage-export/v1",
                ["format"] = exportFormat.ToString().ToLowerInvariant(),
                ["path"] = target,
                ["files"] = export.FileCount,
                ["staleFilesSkipped"] = export.StaleFilesSkipped,
            };
            AddCoverageIssues(json, solutionDirectory);
            ThrowIfCoverageFailed();
            if (!read.IsCurrent)
            {
                throw new McpException("Coverage results changed while they were read. Try again when the run finishes.");
            }

            _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, export.Content);
            summary = $"{export.FileCount} file(s) -> {Relative(target, solutionDirectory)}";
            succeeded = true;
            return json.ToJsonString(WriteOptions);
        }
        finally
        {
            sw.Stop();
            Recorder.Record(ExportCoverageTool, $"{format} {outputPath}".Trim(), summary, sw.Elapsed.TotalMilliseconds, succeeded);
        }
    }

    /// <summary>Resolves an export path, refusing paths outside <paramref name="solutionDirectory"/>.</summary>
    internal static string ResolveOutputPath(string? outputPath, string solutionDirectory, string defaultFileName)
    {
        var root = Path.GetFullPath(solutionDirectory);
        var target = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(root, ".piston", "coverage", defaultFileName)
            : Path.GetFullPath(outputPath, root);
        var relative = Path.GetRelativePath(root, target);
        if (relative is "." or ".." || Path.IsPathRooted(relative)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal))
        {
            throw new McpException($"outputPath must be a file inside the solution directory ({root}).");
        }

        return target;
    }

    private void ThrowIfCoverageFailed()
    {
        if (Engine.State.CoverageError is { } error)
        {
            throw new McpException($"Coverage is unavailable: {error}");
        }
    }

    private IReadOnlyList<ProjectCoverageStatus> CoverageIssues() =>
        [.. Engine.State.ProjectCoverage.Values
            .Where(project => project.Status != CoverageCollectionStatus.Measured)
            .OrderBy(project => project.ProjectPath, StringComparer.Ordinal)];

    private void AddCoverageIssues(JsonObject json, string? solutionDirectory)
    {
        var issues = CoverageIssues();
        var inventoryPending = Engine.State.HasCoverageData && Engine.State.ProjectCoverage.Count == 0;
        if (issues.Count == 0 && !inventoryPending)
        {
            return;
        }

        json["measurementStatus"] = "partial";
        if (inventoryPending)
        {
            json["measurementWarning"] = "Coverage availability for test projects has not been established in this engine session.";
        }

        json["unmeasuredProjects"] = new JsonArray([.. issues.Select(project => (JsonNode)new JsonObject
        {
            ["project"] = Relative(project.ProjectPath, solutionDirectory),
            ["status"] = project.Status.ToString().ToLowerInvariant(),
            ["message"] = project.Message,
            ["runId"] = project.RunId,
        })]);
    }

    private static string Relative(string path, string? solutionDirectory) =>
        solutionDirectory is null ? path : Path.GetRelativePath(solutionDirectory, path).Replace('\\', '/');

    private string? SolutionDirectory() =>
        Engine.State.SolutionPath is { } solutionPath ? Path.GetDirectoryName(Path.GetFullPath(solutionPath)) : null;
}
