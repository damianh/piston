// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Piston.Engine;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Mcp.Tools;

[McpServerToolType]
public sealed class TestTools(
    IEngine? engine = null, IMcpCallRecorder? recorder = null, EngineAvailability? availability = null,
    McpOperations? operations = null)
{
    private IEngine Engine => engine ?? availability!.Runtime.Engine;
    private IMcpCallRecorder Recorder => recorder ?? availability?.RuntimeRecorder ?? NullMcpCallRecorder.Instance;
    public const string RunTestsTool = "run_tests";
    public const string VerifyTool = "verify";
    public const string GetTestResultsTool = "get_test_results";
    public const string GetTestRunTool = "get_test_run";
    public const string GetTestResultTool = "get_test_result";
    public const string GetTestHistoryTool = "get_test_history";
    public const string SetTestFilterTool = "set_test_filter";
    public const string ClearResultsTool = "clear_results";
    public const string StopTestTool = "stop_test";

    private const string ExpectedSolutionDescription =
        "Optional solution file or worktree directory you expect this Piston to serve. " +
        "When set and it does not match, the tool fails instead of reporting another worktree's results.";

    [McpServerTool(Name = RunTestsTool), Description("Force a full test run of the loaded solution. Returns the solution path and a results summary plus the run ID, status, scope, freshness and source fingerprint; use get_test_run with the run ID for per-test provenance.")]
    public async Task<string> RunTestsAsync(
        [Description(ExpectedSolutionDescription)] string? expectedSolution = null,
        CancellationToken ct = default)
    {
        var solution = GuardSolution(expectedSolution);
        var sw = Stopwatch.StartNew();
        var result = string.Empty;
        var succeeded = true;
        try
        {
            var timeout = TimeSpan.FromMinutes(10);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var run = await Engine.RequestRunAsync().WaitAsync(cts.Token).ConfigureAwait(false);

            var state = Engine.State;
            result = $"Solution: {solution}" + Environment.NewLine +
                     $"Phase: {state.Phase}, " +
                     $"Passed: {state.TotalPassed}, Failed: {state.TotalFailed}, Skipped: {state.TotalSkipped}, " +
                     $"Tests: {state.CompletedTests}/{state.TotalExpectedTests}, " +
                     $"Suites: {state.TestSuites.Count}" +
                     Environment.NewLine + DescribeRun(run, includeCounts: true);
            if (run is not null)
            {
                result += Environment.NewLine + $"Use GetTestRun(\"{run.RunId}\") for per-test results bound to this run.";
            }
        }
        catch
        {
            succeeded = false;
            throw;
        }
        finally
        {
            sw.Stop();
            Recorder.Record(RunTestsTool, null, succeeded ? result! : null, sw.Elapsed.TotalMilliseconds, succeeded);
        }

        return result;
    }

    [McpServerTool(Name = VerifyTool), Description(
        "Get current full verification of the solution as it is on disk now. Reuses a current full-scope run or " +
        "composes complete unfiltered project results with matching current input closures and a current full build. " +
        "Otherwise it awaits an active full run or builds the solution and runs missing projects, falling back " +
        "to a full run when evidence cannot be reused. It retries at most twice if the source changes (then Stale). " +
        "Only 'Verdict: Passed' counts as full verification. Other verdicts: TestsFailed, BuildFailed, Incomplete, " +
        "Stale, Cancelled, NotFullScope (a test filter is set), Faulted, TimedOut. " +
        "Prefer this over run_tests and over get_test_results, which may combine several runs. " +
        "The Solution line names the solution verified. If Piston is unavailable, report the error; " +
        "ask for explicit consent before running a different test command as a fallback. " +
        "Long requests return Status: Pending and an operation ID; call get_mcp_operation for the verdict, " +
        "or verify again if it reports Status: Finished.")]
    public async Task<string> VerifyAsync(
        [Description("Overall timeout in seconds (default 600). On timeout the run continues; call verify again.")] int timeoutSeconds = 600,
        [Description(ExpectedSolutionDescription)] string? expectedSolution = null,
        CancellationToken ct = default)
    {
        var solution = GuardSolution(expectedSolution);
        var decision = new McpOperations.Decision();
        var result = operations is null
            ? await VerifyCoreAsync(solution, timeoutSeconds, ct).ConfigureAwait(false)
            : await operations.StartAsync("verify:" + JsonSerializer.Serialize(new { solution, timeoutSeconds, Engine.State.TestFilter }),
                verification: true, token => VerifyCoreAsync(solution, timeoutSeconds, token, decision),
                ct, () => decision.IsDecided).ConfigureAwait(false);
        availability?.ThrowIfUnavailable();
        return result;
    }

    private async Task<string> VerifyCoreAsync(
        string solution, int timeoutSeconds, CancellationToken ct, McpOperations.Decision? decision = null)
    {
        var sw = Stopwatch.StartNew();
        string? logSummary = null;
        var succeeded = false;
        try
        {
            var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 3600));
            decision?.Start();
            var task = Engine.VerifyAsync(timeout, ct);
            decision?.Track(task);
            var verification = await task.ConfigureAwait(false);
            var result = VerificationReport.Format(verification, solution);
            logSummary = $"Verdict: {verification.Verdict}; source: {verification.Source}; attempts: {verification.Attempts}";
            succeeded = true;
            return result;
        }
        finally
        {
            sw.Stop();
            Recorder.Record(VerifyTool, timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                logSummary, sw.Elapsed.TotalMilliseconds, succeeded);
        }
    }

    [McpServerTool(Name = GetTestResultsTool), Description(
        "Get accumulated test results. After a daemon restart, restored results are explicitly marked as not re-verified.")]
    public string GetTestResults()
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var state = Engine.State;
        var sb = new StringBuilder();
        _ = sb.AppendLine($"Solution: {state.SolutionPath ?? "(unknown)"}");
        _ = sb.AppendLine($"Phase: {state.Phase}");
        _ = sb.AppendLine($"Passed: {state.TotalPassed}, Failed: {state.TotalFailed}, Skipped: {state.TotalSkipped}");
        _ = sb.AppendLine($"Tests: {state.CompletedTests}/{state.TotalExpectedTests}");
        _ = sb.AppendLine($"Latest {DescribeRun(state.LastRun, includeCounts: false)}");
        if (state.LastRun is { Restored: true, FreshnessReason: { } restoredReason })
        {
            _ = sb.AppendLine($"Restored: {restoredReason}");
        }

        if (state.CurrentRun is { } active)
        {
            _ = sb.AppendLine($"Active {DescribeRun(active, includeCounts: false)}");
        }

        if (state.LongestRunningTest is { } running)
        {
            var elapsed = Durations.Format(DateTimeOffset.UtcNow - running.StartedAt);
            _ = sb.AppendLine($"Longest running: {running.Name} ({elapsed}{(running.PossiblyHanging ? ", possibly hanging" : "")})");
        }

        foreach (var (project, wait) in state.ProjectResourceWaits)
        {
            _ = sb.AppendLine(DescribeResourceWait(project, wait, DateTimeOffset.UtcNow));
        }

        if (state.LastRun is { } lastRun)
        {
            foreach (var note in DescribeResourceNotes(lastRun, ResourceWaitWorthReporting))
            {
                _ = sb.AppendLine($"Test resources: {note}");
            }
        }

        if (state.RetryStatus is { } retrying)
        {
            _ = sb.AppendLine(retrying);
        }

        _ = sb.AppendLine("Note: these aggregate results may combine several runs; use GetTestRun for run-bound provenance.");

        foreach (var suite in state.TestSuites)
        {
            _ = sb.AppendLine($"\nSuite: {suite.Name}" +
                (suite.ProjectId is null ? "" : $" [{suite.ProjectId}]") +
                (suite.RunId is null ? "" : $" (run {suite.RunId})") +
                (suite.Restored ? " (restored; not re-verified)" : ""));
            foreach (var test in suite.Tests)
            {
                _ = sb.Append($"  [{test.Status}] {test.DisplayName}");
                if (test.Duration.TotalMilliseconds > 0)
                {
                    _ = sb.Append($" ({test.Duration.TotalMilliseconds:F0}ms)");
                }

                if (test.ErrorMessage is not null)
                {
                    _ = sb.Append($" - {test.ErrorMessage}");
                }

                _ = sb.AppendLine();
            }
        }

        var result = sb.ToString();
        sw.Stop();
        Recorder.Record(GetTestResultsTool, null, $"{state.TotalPassed} passed, {state.TotalFailed} failed", sw.Elapsed.TotalMilliseconds, true);
        return result;
    }

    [McpServerTool(Name = GetTestRunTool), Description(
        "Get provenance and per-test results for exactly one test run as JSON (schema piston.test-run/v1): " +
        "run ID, status, full/selective scope, filters, freshness, source fingerprints captured before and after the run, " +
        "build/runner context, " +
        "per-project exclusive test resources (keys, wait, warnings, suspected port/container conflicts), " +
        "and every test's project ID, fully-qualified name and status. " +
        "Pass a run ID, \"latest\" or empty for the most recent finished run, or \"active\" for the run in progress. " +
        "A result is trustworthy for a full-scope oracle only when isCurrentFullResult is true and sourceAfter matches the expected source.")]
    public string GetTestRun(string runId = "")
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var state = Engine.State;
        var key = runId?.Trim() ?? "";
        var run = key switch
        {
            "" or "latest" => state.LastRun,
            "active" => state.CurrentRun,
            _ => state.FindRun(key),
        };

        if (run is null)
        {
            var message = key switch
            {
                "" or "latest" => "No test run has finished yet.",
                "active" => "No test run is in progress.",
                _ => $"Test run '{key}' was not found; only the {PistonState.MaxRecentRuns} most recent runs are retained in memory.",
            };
            sw.Stop();
            Recorder.Record(GetTestRunTool, runId, message, sw.Elapsed.TotalMilliseconds, false);
            throw new McpException(message);
        }

        var result = TestRunJson.Serialize(run);
        sw.Stop();
        Recorder.Record(GetTestRunTool, runId, $"{run.RunId} {run.Status}", sw.Elapsed.TotalMilliseconds, true);
        return result;
    }

    [McpServerTool(Name = GetTestResultTool), Description(
        "Get stdout, stderr, error details and attachments for one test without reading the whole run. " +
        "Pass a fully-qualified test name (the target framework suffix is optional); parameterized cases " +
        "match their method and may return multiple results. Empty runId selects the newest retained run " +
        "containing the test; use \"active\" or a specific run ID to select another run.")]
    public string GetTestResult(
        [Description("Fully-qualified test name, or method name to return its parameterized cases.")] string test,
        [Description("Run ID, \"active\", or empty for the newest retained run containing the test.")] string runId = "",
        [Description("Optional test project name or solution-relative project ID.")] string? project = null)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var query = test?.Trim() ?? "";
        var projectFilter = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
        if (query.Length == 0)
        {
            throw new McpException("A test name is required.");
        }

        var key = runId?.Trim() ?? "";
        var state = Engine.State;
        IReadOnlyList<TestRunRecord> candidates = key switch
        {
            "active" => state.CurrentRun is { } active ? [active] : [],
            "" or "latest" => state.RecentRuns
                .Concat(state.LastRun is { } last && state.RecentRuns.All(run => run.RunId != last.RunId) ? [last] : [])
                .ToList(),
            _ => state.FindRun(key) is { } selected ? [selected] : [],
        };

        var selectedRun = candidates.FirstOrDefault(run =>
            run.Suites.Any(suite => ProjectMatches(suite, projectFilter)
                && suite.Tests.Any(result => MatchesTest(result, query))));
        if (selectedRun is null)
        {
            sw.Stop();
            var message = key.Length == 0 || key == "latest"
                ? $"No retained result was found for '{query}'."
                : $"Test '{query}' was not found in run '{key}'.";
            Recorder.Record(GetTestResultTool, query, message, sw.Elapsed.TotalMilliseconds, false);
            throw new McpException(message);
        }

        const int MaxMatches = 20;
        var allMatches = selectedRun.Suites
            .Where(suite => ProjectMatches(suite, projectFilter))
            .SelectMany(suite => suite.Tests
                .Where(result => MatchesTest(result, query))
                .Select(result => (Suite: suite, Test: result)));
        var totalMatches = allMatches.Count();
        var matches = allMatches.Take(MaxMatches).ToList();
        var omitted = Math.Max(0, totalMatches - MaxMatches);
        var matchArray = new JsonArray(matches.Select(item =>
        {
            var suite = item.Suite;
            var result = item.Test;
            var classification = selectedRun.FailureClassifications.FirstOrDefault(entry =>
                entry.ProjectId == suite.Key
                && entry.Test == result.ResultKey)?.Kind.ToString();
            var attachments = new JsonArray(result.Attachments.Select(attachment => (JsonNode)new JsonObject
            {
                ["index"] = attachment.Index,
                ["displayName"] = attachment.DisplayName,
                ["description"] = attachment.Description,
                ["fileName"] = Path.GetFileName(attachment.OriginalPath ?? attachment.Path ?? attachment.DisplayName ?? "attachment"),
                ["sizeBytes"] = attachment.SizeBytes,
                ["retained"] = attachment.Retained,
                ["path"] = attachment.Retained ? attachment.Path : null,
                ["notRetainedReason"] = attachment.NotRetainedReason,
            }).ToArray());
            return (JsonNode)new JsonObject
            {
                ["project"] = suite.Name,
                ["projectId"] = suite.ProjectId,
                ["fullyQualifiedName"] = result.FullyQualifiedName,
                ["targetFramework"] = result.TargetFramework,
                ["displayName"] = result.DisplayName,
                ["status"] = result.Status.ToString(),
                ["durationMs"] = Math.Round(result.Duration.TotalMilliseconds, 3),
                ["errorMessage"] = result.ErrorMessage,
                ["stackTrace"] = result.StackTrace,
                ["standardOutput"] = result.Output,
                ["standardError"] = result.ErrorOutput,
                ["failureClassification"] = classification,
                ["attachments"] = attachments,
            };
        }).ToArray());

        var response = new JsonObject
        {
            ["schema"] = "piston.test-result/v1",
            ["run"] = new JsonObject
            {
                ["runId"] = selectedRun.RunId,
                ["status"] = selectedRun.Status.ToString(),
                ["freshness"] = selectedRun.Freshness.ToString(),
                ["isCurrentFullResult"] = selectedRun.IsCurrentFullResult,
            },
            ["matches"] = matchArray,
            ["omittedMatches"] = omitted,
        };
        var resultText = response.ToJsonString();
        sw.Stop();
        Recorder.Record(GetTestResultTool, query, $"{selectedRun.RunId}: {matches.Count} match(es)", sw.Elapsed.TotalMilliseconds, true);
        return resultText;
    }

    [McpServerTool(Name = GetTestHistoryTool), Description(
        "Get the recorded results of a test across runs in this worktree (kept outside the checkout, up to the 20 most recent " +
        "per test, retries included), newest first, with run ID, time, status, duration and source fingerprint. Use it to decide " +
        "whether a failure is new, pre-existing or flaky. A flaky test (passed and failed on the same source, in this or another " +
        "worktree of the repository, or across retries in one run) has an Evidence line: the counts, the source, retries and " +
        "the other worktrees' outcomes. Pass a fully-qualified test name (a target framework suffix such as ' [net10.0]' is " +
        "optional); pass empty to list flaky tests with their evidence.")]
    public string GetTestHistory(
        [Description("Fully-qualified test name; empty lists flaky tests.")] string test = "",
        [Description("Optional solution-relative test project ID to disambiguate.")] string? projectId = null)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var key = test?.Trim() ?? "";
        var histories = key.Length == 0 ? Engine.GetFlakyTests() : Engine.GetTestHistory(key, string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim());
        string result;
        if (histories is null)
        {
            result = "Run history is off for this Piston (the history setting is false, or the history file could not be opened).";
        }
        else if (histories.Count == 0)
        {
            result = key.Length == 0 ? "No flaky tests are recorded." : $"No history is recorded for '{key}'.";
        }
        else
        {
            var sb = new StringBuilder();
            foreach (var history in histories)
            {
                _ = sb.AppendLine($"{history.Project} [{history.ProjectId}] :: {history.Test}{(history.Flaky ? " (flaky)" : "")}");
                if (history.Flakiness is { } evidence)
                {
                    _ = sb.AppendLine($"  Evidence: {evidence.Describe()}");
                    foreach (var outcome in evidence.Outcomes.Where(o => o.Worktree is not null))
                    {
                        _ = sb.AppendLine(System.FormattableString.Invariant(
                            $"  {outcome.At.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z {outcome.Status,-7} run {outcome.RunId}{Retry(outcome.Attempt)} in worktree {outcome.Worktree}"));
                    }
                }

                foreach (var entry in history.Runs.Reverse())
                {
                    var source = entry.Source is { } s ? s[..Math.Min(12, s.Length)] : "unknown source";
                    _ = sb.AppendLine(System.FormattableString.Invariant(
                        $"  {entry.At.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z {entry.Status,-7} {entry.DurationMs,8:F0}ms run {entry.RunId}{Retry(entry.Attempt)} ({source})"));
                }
            }

            result = sb.ToString().TrimEnd();
        }

        sw.Stop();
        Recorder.Record(GetTestHistoryTool, key, histories is null ? "history off" : $"{histories.Count} test(s)", sw.Elapsed.TotalMilliseconds, histories is not null);
        return result;
    }

    private static string Retry(int attempt) => attempt > 0 ? $" retry {attempt}" : "";

    private string GuardSolution(string? expectedSolution)
    {
        availability?.ThrowIfUnavailable();
        var actual = Engine.State.SolutionPath;
        if (!string.IsNullOrWhiteSpace(expectedSolution) && !SolutionMatches(actual, TryGetWorktreeRoot(actual), expectedSolution))
        {
            throw new McpException(
                $"Solution mismatch: this Piston serves '{actual ?? "(none)"}', not '{expectedSolution}'. " +
                "Use the Piston MCP server started in the intended worktree.");
        }

        return actual ?? "(unknown)";
    }

    private static string? TryGetWorktreeRoot(string? solutionPath)
    {
        if (solutionPath is null)
        {
            return null;
        }

        try
        {
            return WorktreeIdentity.FromSolutionPath(solutionPath).RootPath;
        }
        catch (Exception ex) when (ex is ExecutionCoordinationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="expected"/> is the solution itself, its directory, or the root of its worktree.
    /// Ancestors of the worktree root do not match, so a parent repository never matches a nested worktree.
    /// </summary>
    internal static bool SolutionMatches(string? actual, string? worktreeRoot, string expected)
    {
        if (actual is null)
        {
            return false;
        }

        var comparison = StringComparison.Ordinal;
        var e = Normalize(expected.Trim());
        var a = Normalize(actual);
        return string.Equals(a, e, comparison) ||
               (Path.GetDirectoryName(a) is { } dir && string.Equals(Normalize(dir), e, comparison)) ||
               (worktreeRoot is not null && string.Equals(Normalize(worktreeRoot), e, comparison));

        static string Normalize(string path) => WorktreeIdentity.CanonicalizePath(path);
    }

    private static string DescribeRun(TestRunRecord? run, bool includeCounts)
    {
        if (run is null)
        {
            return "Run: (none)";
        }

        var fp = run.SourceAfter ?? run.SourceBefore;
        var source = fp is null ? "unknown" : $"{fp.Algorithm}:{fp.Value}";
        var text = $"Run: {run.RunId} | Status: {run.Status} | Scope: {run.Scope?.ToString() ?? "Unknown"} | " +
                   $"Filtered: {(run.IsFiltered ? "yes" : "no")} | Freshness: {run.Freshness} | " +
                   $"Source: {source}";
        if (includeCounts)
        {
            var tests = run.Tests.ToList();
            text += $" | Run tests: {tests.Count} (Passed: {tests.Count(t => t.Status == TestStatus.Passed)}, " +
                    $"Failed: {tests.Count(t => t.Status == TestStatus.Failed)}, " +
                    $"Skipped: {tests.Count(t => t.Status == TestStatus.Skipped)})";
        }
        return text;
    }

    private static bool ProjectMatches(TestSuite suite, string? project) =>
        project is null
        || string.Equals(suite.Name, project, StringComparison.OrdinalIgnoreCase)
        || string.Equals(suite.ProjectId, project, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesTest(TestResult result, string query) =>
        string.Equals(result.ResultKey, query, StringComparison.Ordinal)
        || MatchesName(result, query)
        || (result.TargetFramework is { } framework
            && query.EndsWith($" [{framework}]", StringComparison.Ordinal)
            && MatchesName(result, query[..^(framework.Length + 3)]));

    private static bool MatchesName(TestResult result, string query)
    {
        if (string.Equals(result.FullyQualifiedName, query, StringComparison.Ordinal)
            || string.Equals(result.Method, query, StringComparison.Ordinal)
            || result.FullyQualifiedName.StartsWith(query + " #", StringComparison.Ordinal))
        {
            return true;
        }

        var openParen = result.FullyQualifiedName.IndexOf('(', StringComparison.Ordinal);
        return openParen > 0
            && string.Equals(result.FullyQualifiedName[..openParen], query, StringComparison.Ordinal);
    }

    /// <summary>Shorter resource waits are not worth mentioning.</summary>
    internal static readonly TimeSpan ResourceWaitWorthReporting = TimeSpan.FromSeconds(1);

    /// <summary>"Tests.Integration waiting 12s for test resources: port:5432 held by Tests.Integration in /wt/other (pid 42)".</summary>
    internal static string DescribeResourceWait(string project, TestResourceWait wait, DateTimeOffset now)
    {
        var blockers = wait.BlockedBy.Count == 0
            ? "checking"
            : string.Join("; ", wait.BlockedBy.Select(b =>
            {
                var how = b.Kind == TestResourceBlockerKind.Held ? "held by" : "queued ahead for";
                var who = b.Project is { } other ? Path.GetFileNameWithoutExtension(other) : "a test project";
                var where = b.Worktree is { } worktree ? $" in {worktree}" : "";
                return $"{b.Resource} {how} {who}{where} (pid {b.ProcessId})";
            }));
        return $"{Path.GetFileNameWithoutExtension(project)} waiting {Durations.Format(now - wait.WaitingSince)} for test resources: {blockers}";
    }

    /// <summary>
    /// One line per notable test resource fact of a run: waits of at least <paramref name="minimumWait"/>,
    /// warnings such as a declared port bound outside Piston, and failures that look like resource conflicts.
    /// </summary>
    internal static IReadOnlyList<string> DescribeResourceNotes(TestRunRecord run, TimeSpan minimumWait)
    {
        var notes = new List<string>();
        foreach (var project in run.Projects)
        {
            var name = Path.GetFileNameWithoutExtension(project.ProjectPath);
            if (project.Resources is { } resources)
            {
                if (resources.Wait?.Waited is { } waited && waited >= minimumWait)
                {
                    var needed = resources.Needs.Keys.ToList();
                    notes.Add($"{name} waited {Durations.Format(waited)} for {(needed.Count > 0 ? string.Join(", ", needed) : "test resources")}");
                }

                notes.AddRange(resources.Warnings.Select(w => $"{name}: {w}"));
            }

            if (project.SuspectedResourceConflict is { } conflict)
            {
                notes.Add($"{name}: {conflict}");
            }
        }
        return notes;
    }

    [McpServerTool(Name = SetTestFilterTool), Description("Set a test filter to narrow which tests are run. Pass empty string to clear.")]
    public string SetTestFilter(string filter)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var effectiveFilter = string.IsNullOrEmpty(filter) ? null : filter;
        Engine.SetFilter(effectiveFilter);
        var result = $"Filter set to: {effectiveFilter ?? "(none)"}";
        sw.Stop();
        Recorder.Record(SetTestFilterTool, filter, result, sw.Elapsed.TotalMilliseconds, true);
        return result;
    }

    [McpServerTool(Name = ClearResultsTool), Description("Clear current test results and persisted coverage in the current solution directory. A running test run may publish new results afterwards.")]
    public string ClearResults()
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        Engine.ClearResults();
        const string Result = "Results cleared.";
        sw.Stop();
        Recorder.Record(ClearResultsTool, null, Result, sw.Elapsed.TotalMilliseconds, true);
        return Result;
    }

    [McpServerTool(Name = StopTestTool), Description(
        "Stop a hanging or slow test: cancels its project's test run, the running test fails as stopped (with its " +
        "managed stacks when they can be captured), and the rest of the run, including coverage, completes. " +
        "Without a project, stops the project of the longest-running test.")]
    public string StopTest(
        [Description("Optional test project path (absolute, or relative to the solution directory) to stop.")]
        string? project = null)
    {
        availability?.ThrowIfUnavailable();
        var sw = Stopwatch.StartNew();
        var succeeded = false;
        string? result = null;
        try
        {
            var projectPath = string.IsNullOrWhiteSpace(project)
                ? null
                : Engine.State.SolutionPath is { } solution
                    ? Path.GetFullPath(project, Path.GetDirectoryName(Path.GetFullPath(solution))!)
                    : Path.GetFullPath(project);
            var stopped = Engine.StopTest(projectPath);
            result = stopped.Stopped
                ? $"Stopped {stopped.ProjectPath}{(stopped.TestName is { } test ? $" (running {test})" : "")}. " +
                  "Its result is published when the run completes."
                : projectPath is null
                    ? "No test project is running."
                    : $"No test run of '{projectPath}' is in progress.";
            succeeded = true;
            return result;
        }
        finally
        {
            sw.Stop();
            Recorder.Record(StopTestTool, project, result, sw.Elapsed.TotalMilliseconds, succeeded);
        }
    }
}
