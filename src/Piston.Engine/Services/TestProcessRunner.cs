// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Piston.Engine.Coverage;
using Piston.Engine.Execution;
using Piston.Engine.Models;

namespace Piston.Engine.Services;

/// <summary>
/// Internal helper that spawns a single <c>dotnet test</c> process, streams live progress,
/// parses TRX results, and collects Cobertura coverage paths.
/// Runs a test process for the execution strategies.
/// </summary>
internal static partial class TestProcessRunner
{
    // Matches dotnet test --verbosity normal output lines such as:
    //   "  Passed Namespace.Class.Method [7 ms]"
    //   "  Failed Namespace.Class.Method [< 1 ms]"
    //   "  Skipped Namespace.Class.Method"
    private static readonly Regex ResultLineRegex = MyRegex();

    private const string ListTestsHeader = "The following Tests are available:";

    /// <summary>Minimum interval between live progress callbacks.</summary>
    internal static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Lists the tests in <paramref name="projectPath"/> via <c>dotnet test --no-build --list-tests</c>.
    /// Returns an empty list on failure, timeout, or cancellation — discovery is best-effort.
    /// </summary>
    internal static Task<IReadOnlyList<TestResult>> DiscoverAsync(
        string projectPath,
        string? filter,
        Action<IReadOnlyList<TestResult>>? onPartial,
        CancellationToken ct) =>
        TestListProcess.RunAsync(
            $"test \"{projectPath}\" --no-build --list-tests" + FilterArgument(filter),
            WorkingDirectoryFor(projectPath),
            projectPath,
            "VSTestRunner",
            new TestListParser(IsListHeader),
            onPartial,
            ct);

    /// <summary>
    /// Where <c>dotnet test</c> starts for <paramref name="projectPath"/>: its directory when process-startable,
    /// otherwise a process-startable ancestor that preserves the SDK and test runner chosen by its
    /// <c>global.json</c>.
    /// </summary>
    internal static string? WorkingDirectoryFor(string projectPath) =>
        Path.GetDirectoryName(PathNormalizer.GetFullPath(projectPath)) is { Length: > 0 } dir && Directory.Exists(dir)
            ? PathNormalizer.GetSdkWorkingDirectory(dir)
            : null;

    /// <summary>The <c>--filter</c> argument for <paramref name="filter"/>, or empty when there is none.</summary>
    internal static string FilterArgument(string? filter) =>
        string.IsNullOrWhiteSpace(filter) ? string.Empty : $" --filter \"{filter}\"";

    private static bool IsListHeader(string line) =>
        line.Trim().Equals(ListTestsHeader, StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses the test names printed after VSTest's "The following Tests are available:" header.</summary>
    internal static IReadOnlyList<TestResult> ParseListTestsOutput(IEnumerable<string> lines) =>
        TestListParser.ParseAll(new TestListParser(IsListHeader), lines);

    /// <summary>Last dotted segment of a test name, ignoring dots inside any argument list.</summary>
    internal static string DisplayNameOf(string fqn)
    {
        var paren = fqn.IndexOf('(');
        var head = paren >= 0 ? fqn[..paren] : fqn;
        var dot = head.LastIndexOf('.');
        return dot >= 0 ? fqn[(dot + 1)..] : fqn;
    }

    private const string TrxFilePrefix = "piston-results";

    /// <summary>
    /// The target framework in a TRX file name the logger derived from <see cref="TrxFilePrefix"/>
    /// (<c>piston-results_net8.0_20261017140501.trx</c>), or <see langword="null"/> for any other name.
    /// </summary>
    internal static string? TargetFrameworkOfTrx(string trxPath)
    {
        var name = Path.GetFileNameWithoutExtension(trxPath);
        if (!name.StartsWith(TrxFilePrefix + "_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = name[(TrxFilePrefix.Length + 1)..];
        var end = rest.IndexOf('_', StringComparison.Ordinal);
        return end > 0 ? rest[..end] : null;
    }

    private static IReadOnlyList<TestSuite> WithTargetFramework(IReadOnlyList<TestSuite> suites, string? targetFramework) =>
        targetFramework is null
            ? suites
            : [.. suites.Select(s => s with { Tests = [.. s.Tests.Select(t => t with { TargetFramework = targetFramework })] })];

    internal static async Task<ProjectTestResult> RunAsync(
        string projectPath,
        string? filter,
        bool collectCoverage,
        Action<IReadOnlyList<TestSuite>>? onProgress,
        ITestResultParser parser,
        CancellationToken ct,
        IReadOnlyList<(string Framework, string OutputPath)>? targetOutputs = null,
        Func<string, ShadowStageResult>? stageShadowTarget = null,
        string? vsTestRunSettingsPath = null)
    {
        if (collectCoverage && targetOutputs is { Count: > 0 } && stageShadowTarget is not null)
        {
            var shadowAttempt = await TryRunShadowVsTestAsync(
                projectPath, filter, onProgress, parser, ct, targetOutputs, stageShadowTarget, vsTestRunSettingsPath).ConfigureAwait(false);
            if (shadowAttempt is not null)
            {
                return shadowAttempt;
            }
        }

        var resultsDir = Path.Combine(Path.GetTempPath(), $"piston-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(resultsDir);
        var keepResultsDirectory = false;
        IReadOnlyList<string> coverageReportPaths = [];
        var delivered = false;

        try
        {
            // A prefix, not a fixed file name: the logger then writes one file per target framework
            // (<prefix>_<tfm>_<timestamp>.trx) instead of each framework overwriting the last.
            var args = $"test \"{projectPath}\" --no-build --verbosity normal " +
                       $"--logger \"trx;LogFilePrefix={TrxFilePrefix}\" " +
                       $"--results-directory \"{resultsDir}\"";

            if (collectCoverage)
            {
                args += " --collect \"XPlat Code Coverage\"";
            }

            args += FilterArgument(filter);

            var liveResults = new LiveResultTracker(TestProjectNames.SuiteName(projectPath));

            using var progress = onProgress is null
                ? null
                : new TrailingThrottle(() => onProgress(liveResults.Snapshot()), ProgressInterval);

            // Per-test start/end events from the PistonLive data collector, when it is deployed.
            var collectorDir = LiveTestEventListener.CollectorDirectory;
            await using var liveEvents = onProgress is null || collectorDir is null
                ? null
                : LiveTestEventListener.TryStart(evt =>
                {
                    if (liveResults.ApplyCollectorEvent(evt))
                    {
                        progress?.Signal();
                    }
                });

            if (liveEvents is not null)
            {
                args += $" --collect \"{LiveTestEventListener.CollectorFriendlyName}\" --test-adapter-path \"{collectorDir}\"";
            }

            var log = new ExecutionLog(projectPath) { Runner = "VSTest" };
            log.Write("VSTestRunner", $"Project: {projectPath}");
            log.Write("VSTestRunner", $"Args: dotnet {args}");

            var psi = new ProcessStartInfo("dotnet", args)
            {
                WorkingDirectory = WorkingDirectoryFor(projectPath) ?? string.Empty,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // Reused MSBuild nodes can retain the redirected pipes after dotnet exits.
            psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            if (ChildProcessEnvironment.Describe(ChildProcessEnvironment.Prepare(psi)) is { } environmentNote)
            {
                log.Write("VSTestRunner", environmentNote);
            }
            _ = psi.Environment.Remove(CoveragePayloadReader.OutputDirectoryVariable);
            if (liveEvents is not null)
            {
                psi.Environment[LiveTestEventListener.PortVariable] = liveEvents.Port.ToString(CultureInfo.InvariantCulture);
            }

            // Collect stderr lines for error surfacing
            var stderrLines = new System.Collections.Concurrent.ConcurrentBag<string>();

            using var ownedProcess = new OwnedProcess(psi);
            var process = ownedProcess.Process;

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    return;
                }

                if (e.Data.Length > 0)
                {
                    log.Append("stdout", e.Data);
                }

                var m = ResultLineRegex.Match(e.Data);
                if (!m.Success)
                {
                    return;
                }

                var outcomeStr = m.Groups[1].Value;
                var displayName = m.Groups[2].Value.Trim();

                var status = outcomeStr.ToLowerInvariant() switch
                {
                    "passed" => TestStatus.Passed,
                    "failed" => TestStatus.Failed,
                    "skipped" => TestStatus.Skipped,
                    _ => TestStatus.NotRun,
                };

                if (liveResults.ApplyConsoleResult(displayName, status))
                {
                    progress?.Signal();
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null && e.Data.Trim().Length > 0)
                {
                    log.Write("VSTestRunner:stderr", e.Data.Trim());
                    stderrLines.Add(e.Data.Trim());
                }
            };

            ownedProcess.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                _ = await RedirectedProcessDrain.WaitForExitAndDrainAsync(
                    ownedProcess,
                    RedirectedProcessDrain.DefaultTimeout,
                    ct,
                    message => log.Write("VSTestRunner", message)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await RedirectedProcessDrain.KillAndWaitAsync(
                    ownedProcess,
                    CancellationToken.None,
                    message => log.Write("VSTestRunner", message)).ConfigureAwait(false);
                log.Write("VSTestRunner", "Cancelled — returning empty result");
                log.Complete();
                return new ProjectTestResult(projectPath, [], null, [], Crashed: false);
            }

            log.ExitCode = process.ExitCode;
            log.Write("VSTestRunner", $"ExitCode: {process.ExitCode}");

            // Deliver any buffered collector events, then one final progress update.
            if (liveEvents is not null)
            {
                await liveEvents.DisposeAsync().ConfigureAwait(false);
            }

            progress?.Flush();

            // Parse TRX files for authoritative results (durations, error messages, stack traces)
            var trxFiles = Directory.GetFiles(resultsDir, "*.trx", SearchOption.AllDirectories);
            log.Write("VSTestRunner", $"TRX files found: {trxFiles.Length}");

            // A multi-targeted project writes one TRX file per framework; only then are results told
            // apart by framework.
            var targetFrameworkCount = trxFiles.Select(TargetFrameworkOfTrx).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var multiTargeted = targetFrameworkCount > 1;
            var suites = new List<TestSuite>();
            foreach (var trx in trxFiles)
            {
                try
                {
                    var parsed = parser.Parse(trx);
                    suites.AddRange(multiTargeted ? WithTargetFramework(parsed, TargetFrameworkOfTrx(trx)) : parsed);
                }
                catch { /* malformed TRX — skip */ }
            }

            // Name per-project suites after the project so live, discovered and final results line up.
            if (TestProjectNames.IsProjectFile(projectPath))
            {
                var projectSuiteName = TestProjectNames.SuiteName(projectPath);
                suites = [.. suites.Select(s => s with { Name = projectSuiteName })];
            }

            // Surface stderr when there are no results (likely a runner-level failure)
            string? runnerError = null;
            if (suites.Count == 0 && !stderrLines.IsEmpty)
            {
                runnerError = string.Join(Environment.NewLine, stderrLines.OrderBy(x => x));
                log.Write("VSTestRunner", $"RunnerError: {runnerError}");
            }

            var totalTests = suites.SelectMany(s => s.Tests).Count();
            var hasAttachments = suites.SelectMany(s => s.Tests).Any(t => t.Attachments.Count > 0);
            keepResultsDirectory = hasAttachments;
            log.Write("VSTestRunner",
                $"Result: {totalTests} test(s) in {suites.Count} suite(s)");

            // Glob for Cobertura XML files if coverage was collected
            string? coverageIssue = null;
            if (collectCoverage)
            {
                try
                {
                    coverageReportPaths = Directory.GetFiles(
                        resultsDir, "coverage.cobertura.xml", SearchOption.AllDirectories);
                    if (coverageReportPaths.Count == 0)
                    {
                        coverageIssue = "The test run produced no Cobertura coverage report.";
                        log.Write("VSTestRunner", coverageIssue);
                    }
                    else if (multiTargeted && coverageReportPaths.Count < targetFrameworkCount)
                    {
                        coverageIssue = $"The test run produced {coverageReportPaths.Count} coverage report(s) for {targetFrameworkCount} target frameworks.";
                        log.Write("VSTestRunner", coverageIssue);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    coverageIssue = $"Could not read the temporary coverage directory: {ex.Message}";
                    log.Write("VSTestRunner", coverageIssue);
                }
            }

            log.Complete();
            var completed = new ProjectTestResult(projectPath, log.AttachTo(suites), runnerError, coverageReportPaths, Crashed: false)
            {
                Log = log,
                TemporaryDirectories = hasAttachments || coverageReportPaths.Count > 0 ? [resultsDir] : [],
                CoverageIssue = coverageIssue,
            };
            delivered = true;
            return completed;
        }
        finally
        {
            // Only clean up immediately when we are not returning coverage paths to the caller.
            // When coverage is enabled and paths were found, the caller cleans up the results dir.
            if (!delivered || (coverageReportPaths.Count == 0 && !keepResultsDirectory))
            {
                try
                {
                    Directory.Delete(resultsDir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    DiagnosticLog.Instance?.Write("VSTestRunner", $"Could not remove temporary results directory {resultsDir}: {ex.Message}");
                }
            }
        }
    }

    private static async Task<ProjectTestResult?> TryRunShadowVsTestAsync(
        string projectPath,
        string? filter,
        Action<IReadOnlyList<TestSuite>>? onProgress,
        ITestResultParser parser,
        CancellationToken ct,
        IReadOnlyList<(string Framework, string OutputPath)> targetOutputs,
        Func<string, ShadowStageResult> stageShadowTarget,
        string? vsTestRunSettingsPath)
    {
        var stagedTargets = new List<(string Framework, ShadowStageResult Staged)>(targetOutputs.Count);
        foreach (var (framework, outputPath) in targetOutputs)
        {
            var staged = stageShadowTarget(outputPath);
            if (!staged.IsSupported)
            {
                foreach (var item in stagedTargets)
                {
                    item.Staged.SlotLease?.Dispose();
                }

                DiagnosticLog.Instance?.Write("VSTestRunner",
                    $"Shadow coverage unavailable for {projectPath} ({staged.UnsupportedReason}); falling back to dotnet test.");
                return null;
            }

            stagedTargets.Add((framework, staged));
        }

        var resultsDir = Path.Combine(Path.GetTempPath(), $"piston-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(resultsDir);
        var keepResultsDirectory = false;
        var coverageReportPaths = new List<string>();
        var delivered = false;

        try
        {
            var log = new ExecutionLog(projectPath) { Runner = "VSTest shadow" };
            log.Write("VSTestRunner", $"Project: {projectPath}");

            var liveResults = new LiveResultTracker(TestProjectNames.SuiteName(projectPath));
            using var progress = onProgress is null
                ? null
                : new TrailingThrottle(() => onProgress(liveResults.Snapshot()), ProgressInterval);

            var collectorDir = LiveTestEventListener.CollectorDirectory;
            await using var liveEvents = onProgress is null || collectorDir is null
                ? null
                : LiveTestEventListener.TryStart(evt =>
                {
                    if (liveResults.ApplyCollectorEvent(evt))
                    {
                        progress?.Signal();
                    }
                });

            var multiTargeted = stagedTargets.Count > 1;
            var runnerErrors = new List<string>();
            var coverageIssues = new List<string>();
            var suites = new List<TestSuite>();
            var anyTargetCrashed = false;
            int? firstFailingExitCode = null;
            int? lastExitCode = null;

            for (var index = 0; index < stagedTargets.Count; index++)
            {
                var (framework, staged) = stagedTargets[index];
                var targetResultsDir = multiTargeted
                    ? Directory.CreateDirectory(Path.Combine(resultsDir, $"framework-{index}")).FullName
                    : resultsDir;

                var trxPrefix = multiTargeted && !string.IsNullOrWhiteSpace(framework)
                    ? $"{TrxFilePrefix}_{framework}"
                    : TrxFilePrefix;

                var psi = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = WorkingDirectoryFor(projectPath) ?? string.Empty,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("vstest");
                psi.ArgumentList.Add(staged.ShadowTargetAssemblyPath!);
                if (!string.IsNullOrWhiteSpace(vsTestRunSettingsPath))
                {
                    psi.ArgumentList.Add($"--Settings:{vsTestRunSettingsPath}");
                }

                psi.ArgumentList.Add($"--ResultsDirectory:{targetResultsDir}");
                psi.ArgumentList.Add($"--logger:trx;LogFilePrefix={trxPrefix}");
                psi.ArgumentList.Add("--logger:console;verbosity=normal");
                if (!string.IsNullOrWhiteSpace(filter))
                {
                    psi.ArgumentList.Add($"--TestCaseFilter:{filter}");
                }

                if (liveEvents is not null && collectorDir is not null)
                {
                    psi.ArgumentList.Add($"--Collect:{LiveTestEventListener.CollectorFriendlyName}");
                    psi.ArgumentList.Add($"--TestAdapterPath:{collectorDir}");
                }

                psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
                if (ChildProcessEnvironment.Describe(ChildProcessEnvironment.Prepare(psi)) is { } environmentNote)
                {
                    log.Write("VSTestRunner", environmentNote);
                }

                psi.Environment[CoveragePayloadReader.OutputDirectoryVariable] = targetResultsDir;
                if (liveEvents is not null)
                {
                    psi.Environment[LiveTestEventListener.PortVariable] = liveEvents.Port.ToString(CultureInfo.InvariantCulture);
                }

                log.Write("VSTestRunner", $"Args: dotnet {string.Join(" ", psi.ArgumentList.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}");

                var targetStderr = new System.Collections.Concurrent.ConcurrentBag<string>();
                int targetExitCode;
                try
                {
                    using var ownedProcess = new OwnedProcess(psi);
                    var process = ownedProcess.Process;

                    process.OutputDataReceived += (_, e) =>
                    {
                        if (e.Data is null)
                        {
                            return;
                        }

                        if (e.Data.Length > 0)
                        {
                            log.Append("stdout", e.Data);
                        }

                        var m = ResultLineRegex.Match(e.Data);
                        if (!m.Success)
                        {
                            return;
                        }

                        var outcomeStr = m.Groups[1].Value;
                        var displayName = m.Groups[2].Value.Trim();
                        var status = outcomeStr.ToLowerInvariant() switch
                        {
                            "passed" => TestStatus.Passed,
                            "failed" => TestStatus.Failed,
                            "skipped" => TestStatus.Skipped,
                            _ => TestStatus.NotRun,
                        };

                        if (liveResults.ApplyConsoleResult(displayName, status))
                        {
                            progress?.Signal();
                        }
                    };

                    process.ErrorDataReceived += (_, e) =>
                    {
                        if (e.Data is not null && e.Data.Trim().Length > 0)
                        {
                            log.Write("VSTestRunner:stderr", e.Data.Trim());
                            targetStderr.Add(e.Data.Trim());
                        }
                    };

                    ownedProcess.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    try
                    {
                        _ = await RedirectedProcessDrain.WaitForExitAndDrainAsync(
                            ownedProcess,
                            RedirectedProcessDrain.DefaultTimeout,
                            ct,
                            message => log.Write("VSTestRunner", message)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        await RedirectedProcessDrain.KillAndWaitAsync(
                            ownedProcess,
                            CancellationToken.None,
                            message => log.Write("VSTestRunner", message)).ConfigureAwait(false);
                        log.Write("VSTestRunner", "Cancelled — returning empty result");
                        log.Complete();
                        return new ProjectTestResult(projectPath, [], null, [], Crashed: false);
                    }

                    targetExitCode = process.ExitCode;
                    lastExitCode = targetExitCode;
                    if (targetExitCode != 0)
                    {
                        firstFailingExitCode ??= targetExitCode;
                    }

                    log.Write("VSTestRunner", $"ExitCode: {targetExitCode}");
                }
                finally
                {
                    staged.SlotLease?.Dispose();
                }

                var targetTrxFiles = Directory.GetFiles(targetResultsDir, "*.trx", SearchOption.TopDirectoryOnly);
                var targetSuites = new List<TestSuite>();
                string? trxParseError = null;
                foreach (var trx in targetTrxFiles)
                {
                    try
                    {
                        var parsed = parser.Parse(trx);
                        targetSuites.AddRange(multiTargeted && !string.IsNullOrWhiteSpace(framework)
                            ? WithTargetFramework(parsed, framework)
                            : parsed);
                    }
                    catch (Exception ex)
                    {
                        trxParseError ??= $"Failed to parse TRX '{Path.GetFileName(trx)}': {ex.Message}";
                        log.Write("VSTestRunner", trxParseError);
                    }
                }

                suites.AddRange(targetSuites);

                var outcome = EvaluateShadowTargetOutcome(
                    framework,
                    multiTargeted,
                    targetExitCode,
                    targetSuites,
                    [.. targetStderr],
                    trxParseError);

                if (outcome.Crashed)
                {
                    anyTargetCrashed = true;
                    if (outcome.RunnerError is not null)
                    {
                        runnerErrors.Add(outcome.RunnerError);
                    }

                    if (outcome.CoverageIssue is not null)
                    {
                        coverageIssues.Add(outcome.CoverageIssue);
                    }

                    continue;
                }

                var ranAny = targetSuites.SelectMany(s => s.Tests).Any(t => t.Status is TestStatus.Passed or TestStatus.Failed);
                if (ShadowCoverageBundle.WriteInDirectory(targetResultsDir, staged.Manifests, ranAny) is { } bundlePath)
                {
                    coverageReportPaths.Add(bundlePath);
                }
                else
                {
                    coverageIssues.Add(multiTargeted
                        ? $"The shadow-instrumented test run produced no coverage payload for {framework}."
                        : "The shadow-instrumented test run produced no coverage payload.");
                }
            }

            log.ExitCode = firstFailingExitCode ?? lastExitCode;

            if (liveEvents is not null)
            {
                await liveEvents.DisposeAsync().ConfigureAwait(false);
            }

            progress?.Flush();

            if (TestProjectNames.IsProjectFile(projectPath))
            {
                var projectSuiteName = TestProjectNames.SuiteName(projectPath);
                suites = [.. suites.Select(s => s with { Name = projectSuiteName })];
            }

            var runnerError = runnerErrors.Count == 0
                ? null
                : string.Join(Environment.NewLine, runnerErrors);
            if (runnerError is not null)
            {
                log.Write("VSTestRunner", $"RunnerError: {runnerError}");
            }

            var hasAttachments = suites.SelectMany(s => s.Tests).Any(t => t.Attachments.Count > 0);
            keepResultsDirectory = hasAttachments;
            var coverageIssue = coverageIssues.Count == 0 ? null : string.Join(" ", coverageIssues);
            if (coverageIssue is not null)
            {
                log.Write("VSTestRunner", coverageIssue);
            }

            log.Complete();
            var completed = new ProjectTestResult(projectPath, log.AttachTo(suites), runnerError, coverageReportPaths, Crashed: anyTargetCrashed)
            {
                Log = log,
                TemporaryDirectories = hasAttachments || coverageReportPaths.Count > 0 ? [resultsDir] : [],
                CoverageIssue = coverageIssue,
            };
            delivered = true;
            return completed;
        }
        finally
        {
            foreach (var item in stagedTargets)
            {
                item.Staged.SlotLease?.Dispose();
            }

            if (!delivered || (coverageReportPaths.Count == 0 && !keepResultsDirectory))
            {
                try
                {
                    Directory.Delete(resultsDir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    DiagnosticLog.Instance?.Write("VSTestRunner", $"Could not remove temporary results directory {resultsDir}: {ex.Message}");
                }
            }
        }
    }

    internal static (bool Crashed, string? RunnerError, string? CoverageIssue) EvaluateShadowTargetOutcome(
        string framework,
        bool multiTargeted,
        int exitCode,
        IReadOnlyList<TestSuite> targetSuites,
        IReadOnlyList<string> targetStderr,
        string? trxParseError)
    {
        var label = multiTargeted && !string.IsNullOrWhiteSpace(framework) ? $" ({framework})" : string.Empty;

        if (trxParseError is not null)
        {
            return (
                Crashed: true,
                RunnerError: $"{trxParseError}{label}",
                CoverageIssue: $"The shadow-instrumented test run produced unreadable TRX results{label}.");
        }

        var hasAnySuite = targetSuites.Count > 0;
        var hasFailedTest = targetSuites.SelectMany(s => s.Tests).Any(t => t.Status == TestStatus.Failed);
        var hostFailedWithoutResults = !hasAnySuite && (exitCode != 0 || targetStderr.Count > 0);
        var hostCrashedMidRun = exitCode != 0 && !hasFailedTest;

        if (!hostFailedWithoutResults && !hostCrashedMidRun)
        {
            return (Crashed: false, RunnerError: null, CoverageIssue: null);
        }

        var detail = targetStderr.Count > 0
            ? string.Join(Environment.NewLine, targetStderr.OrderBy(x => x, StringComparer.Ordinal))
            : $"dotnet vstest exited with code {exitCode}{label} without completing test execution.";

        return (
            Crashed: true,
            RunnerError: detail,
            CoverageIssue: $"The shadow-instrumented test run failed{label} (exit code {exitCode}).");
    }

    [GeneratedRegex(@"^\s+(Passed|Failed|Skipped|not run)\s+(.+?)(?:\s+\[.*?\])?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled, "en-US")]
    private static partial Regex MyRegex();
}
