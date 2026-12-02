// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Coverage;
using Piston.Engine.History;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

// Idle-time impact backfill re-runs each test class (or test) alone with coverage
// so the impact map knows which class executed which lines.
public sealed partial class PistonOrchestrator
{
    // Guarded by _lifecycleLock.
    private CancellationTokenSource? _backfillCts;
    private WorkTicket? _backfillTicket;
    private Task _backfillTask = Task.CompletedTask;
    private bool _backfillRescheduleAfterCompletion;

    // Units whose measurement failed this session, so they are not retried after every run.
    private readonly ConcurrentDictionary<(string Project, string Key), byte> _backfillFailed = new();

    /// <summary>The granularity measured when idle; null disables the backfill.</summary>
    internal ImpactGranularity? BackfillGranularity { get; set; }

    /// <summary>The in-process attribution granularity recorded directly from shadow-instrumented test runs.</summary>
    internal ImpactGranularity? AttributionGranularity { get; set; }

    /// <summary>The maximum number of backfill measurements running at once.</summary>
    internal int BackfillConcurrency { get; set; } = 1;

    /// <summary>The output directory instrumented by a project's collector, or null when it is unknown.</summary>
    internal Func<string, string?> BackfillOutputDirectory { get; set; } = _ => null;

    /// <summary>
    /// Classifies how a project's coverage collector instruments binaries and which output directories it uses.
    /// When null, falls back to <see cref="BackfillOutputDirectory"/> with static instrumentation.
    /// </summary>
    internal Func<string, BackfillProjectIsolation>? BackfillIsolation { get; set; }

    /// <summary>Clears discoveries from earlier passes before measuring the current test results.</summary>
    internal Action StartBackfillDiscovery { get; set; } = () => { };

    /// <summary>Optional hook awaited after enqueueing a backfill commit and before draining, for tests.</summary>
    internal Func<int, CancellationToken, Task>? BeforeBackfillCommitDrain { get; set; }

    /// <summary>How long a test runs before it is reported as possibly hanging; null turns the warning off.</summary>
    /// <remarks>Used only when <see cref="TimeoutPolicy"/> is not set.</remarks>
    internal TimeSpan? HangThreshold { get; set; }

    /// <summary>The test timeout and hang threshold, refreshed from the settings when each run's tests start.</summary>
    internal TestTimeoutPolicy? TimeoutPolicy { get; set; }

    private TimeSpan? EffectiveHangThreshold => TimeoutPolicy is { } policy ? policy.HangThreshold : HangThreshold;

    /// <summary>Persistent run history that classifies failures; null when history is off.</summary>
    internal RunHistoryStore? RunHistory { get; set; }

    /// <summary>The clock that times running tests.</summary>
    internal TimeProvider RunningTestTime { get; set; } = TimeProvider.System;

    /// <summary>How often running tests are checked against the hang threshold.</summary>
    internal TimeSpan RunningTestCheckInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the engine must be idle before the backfill starts.</summary>
    internal TimeSpan BackfillDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The running (or last) backfill pass, for tests.</summary>
    internal Task BackfillTask
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _backfillTask;
            }
        }
    }

    // Caller holds _lifecycleLock.
    private void ScheduleBackfill()
    {
        if (_backfillTicket is { } active && !active.Completion.IsCompleted
            && SchedulerCoordinatesOutputs() && BackfillGranularity is not null
            && !_stopping && !_disposed && !HasQueuedFileChangeLocked()
            && _coverageEnabled && _coverageStoreReady && _state.CoverageError is null
            && _coverageStore is IImpactMapStore && _coverageProcessor is not null && _solutionPath is not null)
        {
            _backfillRescheduleAfterCompletion = true;
            return;
        }

        CancelBackfill();
        if (BackfillGranularity is not { } granularity || _stopping || _disposed || _paused
            || HasQueuedFileChangeLocked() || !_coverageEnabled
            || !_coverageStoreReady || _state.CoverageError is not null
            || _coverageStore is not IImpactMapStore || _coverageProcessor is null || _solutionPath is null)
        {
            return;
        }

        var previous = _backfillTask;
        var resetGeneration = _resetGeneration;
        if (_scheduler is { } scheduler && _workspace is { } workspace)
        {
            var ticket = scheduler.Submit(new WorkRequest(
                WorkKind.Plan, WorkLane.Background, workspace,
                new DelegateWorkExecutor(async (context, token) =>
                {
                    await previous.WaitAsync(token).ConfigureAwait(false);
                    await BackfillAsync(granularity, resetGeneration, token, context.ReportProgress, context.RunNext, reportFailureToScheduler: true)
                        .ConfigureAwait(false);
                }))
            {
                Origin = new WorkOrigin("Backfill", [], _state.LastRun?.RunId),
                Automatic = true,
                NeedsWorker = false,
            });
            _backfillTicket = ticket;
            _backfillTask = AwaitScheduledBackfillAsync(ticket);
            return;
        }

        var cts = new CancellationTokenSource();
        _backfillCts = cts;
        _backfillTask = Task.Run(async () =>
        {
            try
            {
                // A cancelled pass may still hold the run lock briefly; it is released before the next one needs it.
                await previous.ConfigureAwait(false);
                await BackfillAsync(granularity, resetGeneration, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_backfillCts, cts))
                    {
                        _backfillCts = null;
                    }
                }

                cts.Dispose();
            }
        });
    }

    // Caller holds _lifecycleLock.
    private void CancelBackfill()
    {
        _backfillRescheduleAfterCompletion = false;
        _backfillCts?.Cancel();
        _backfillCts = null;
        if (_backfillTicket is { } ticket)
        {
            _scheduler!.CancelIfActive(ticket.Id);
            _backfillTicket = null;
        }
    }

    private async Task AwaitScheduledBackfillAsync(WorkTicket ticket)
    {
        WorkResult? completion = null;
        try
        {
            completion = await ticket.Completion.ConfigureAwait(false);
            if (completion.State == WorkState.Failed)
            {
                DiagnosticLog.Instance?.Write("Backfill", $"Scheduled pass failed: {completion.Reason}");
            }
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_backfillTicket, ticket))
                {
                    _backfillTicket = null;
                    if (completion?.CancellationOrigin == WorkCancellationOrigin.User)
                    {
                        _backfillRescheduleAfterCompletion = false;
                    }
                    else if (_backfillRescheduleAfterCompletion && _activePipelines == 0 && !_paused)
                    {
                        _backfillRescheduleAfterCompletion = false;
                        ScheduleBackfill();
                    }
                }
            }
        }
    }

    private async Task BackfillAsync(
        ImpactGranularity granularity, long resetGeneration, CancellationToken ct, Action<int, int>? reportProgress = null,
        bool runNext = false, bool reportFailureToScheduler = false)
    {
        var store = (IImpactMapStore)_coverageStore!;
        var processor = _coverageProcessor!;
        var solutionPath = _solutionPath!;
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath));
        var granularityName = granularity == ImpactGranularity.Test ? "test" : "class";
        var log = DiagnosticLog.Instance;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var completed = 0;
        try
        {
            await Task.Delay(BackfillDelay, ct).ConfigureAwait(false);

            // Only results from a run of the current sources describe what the built tests are.
            if (_state.LastRun is not { Status: TestRunStatus.Completed, Freshness: ResultFreshness.Current, StartedAt: { } builtAt })
            {
                return;
            }

            var plan = await CreateBackfillPlanAsync(store, granularity, solutionDir, ct).ConfigureAwait(false);

            foreach (var (project, keys) in plan.Obsolete)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _coverageLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        _state.BeginResultsUpdate();
                        try
                        {
                            await store.RemoveUnitsAsync(project, granularity, keys).ConfigureAwait(false);
                        }
                        finally
                        {
                            _state.EndResultsUpdate();
                        }
                    }
                    finally
                    {
                        _ = _coverageLock.Release();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    ReportCoverageStorageFailure("backfill cleanup", ex);
                    throw;
                }
            }

            if (plan.Units.Count == 0)
            {
                return;
            }

            StartBackfillDiscovery();
            log?.Write("Backfill", $"Measuring {plan.Units.Count} {granularityName} unit(s)");
            var distinctProjects = plan.Units.Select(unit => unit.ProjectPath)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var requestedConcurrency = Math.Max(1, BackfillConcurrency);
            var isolationPlan = BackfillInstrumentation.Plan(
                distinctProjects, ResolveBackfillIsolation, requestedConcurrency, ct);
            foreach (var diagnostic in isolationPlan.Diagnostics)
            {
                log?.Write("Backfill", diagnostic);
            }

            var anyDynamic = isolationPlan.Projects.Values.Any(project => project.AllowConcurrentProjectExecution);
            var staticGroupCount = isolationPlan.Projects.Values
                .Where(project => project.OutputGroup is not null)
                .Select(project => project.OutputGroup!)
                .Distinct(StringComparer.Ordinal)
                .Count();
            var concurrency = anyDynamic
                ? requestedConcurrency
                : Math.Min(requestedConcurrency, Math.Max(1, staticGroupCount));
            var scheduledBackfill = _scheduler is not null && _testRunner is ScheduledTestRunnerService;
            var schedulerCoordinatesOutputs = _scheduler is { } scheduler && _workspace is { } workspace
                && _testRunner is ScheduledTestRunnerService scheduledRunner
                && _buildService is ScheduledBuildService scheduledBuild
                && scheduledRunner.CoordinatesOutputs(scheduler, workspace)
                && scheduledBuild.CoordinatesOutputs(scheduler, workspace);
            var orderedUnits = isolationPlan.HasUnknownProjects
                ? plan.Units.OrderBy(unit => isolationPlan.Projects[unit.ProjectPath].UnknownOutputBarrier == ResourceMode.Exclusive ? 1 : 0).ToArray()
                : plan.Units;
            var concurrencyGroup = scheduledBackfill ? $"backfill:{Guid.NewGuid():N}" : null;
            var chunkSize = scheduledBackfill ? orderedUnits.Count : concurrency == 1
                ? 1
                : (int)Math.Min(orderedUnits.Count, (long)concurrency * 2);
            var progressGate = new Lock();
            var activeUnits = new List<ImpactBackfill.Unit>();

            void PublishProgress(
                ImpactBackfill.Unit? started = null, ImpactBackfill.Unit? stopped = null,
                ImpactBackfill.Unit? completedUnit = null, ImpactBackfill.Unit? waiting = null)
            {
                lock (progressGate)
                {
                    var changed = waiting is not null;
                    if (started is not null && !activeUnits.Contains(started))
                    {
                        activeUnits.Add(started);
                        changed = true;
                    }

                    if (stopped is not null && activeUnits.Remove(stopped))
                    {
                        changed = true;
                    }

                    if (completedUnit is not null)
                    {
                        _ = activeUnits.Remove(completedUnit);
                        completed++;
                        changed = true;
                    }

                    if (!changed)
                    {
                        return;
                    }

                    var currentUnit = activeUnits.Count > 0 ? activeUnits[^1] : waiting ?? completedUnit;
                    PublishBackfill(new ImpactBackfillProgress(
                        granularityName, completed, orderedUnits.Count, currentUnit?.Key, currentUnit?.ProjectPath,
                        activeUnits.Count),
                        resetGeneration);
                    reportProgress?.Invoke(completed, orderedUnits.Count);
                }
            }

            foreach (var chunk in orderedUnits.Chunk(chunkSize))
            {
                PublishProgress(waiting: chunk[0]);
                if (!schedulerCoordinatesOutputs)
                {
                    await _runLock.WaitAsync(ct).ConfigureAwait(false);
                }
                try
                {
                    // The outputs must still be what the last run built and tested.
                    if (_buildBaseline is not { } baseline || Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                    {
                        return;
                    }

                    var projectInputStamps = scheduledBackfill
                        ? CaptureProjectInputs(chunk.Select(unit => unit.ProjectPath).Distinct(PathComparer).ToArray(), ct)
                            .ToDictionary(item => item.Key,
                                item => new Scheduling.WorkInputStamp(item.Value.Scope, item.Value.Fingerprint, baseline.ChangeGeneration),
                                PathComparer)
                        : null;
                    if (Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                    {
                        return;
                    }

                    using var stopChunk = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    using var slots = scheduledBackfill ? null : new SemaphoreSlim(concurrency, concurrency);
                    using var unknownGate = scheduledBackfill || !isolationPlan.HasUnknownProjects ? null : new SemaphoreSlim(1, 1);
                    using var resourceState = new SecondaryResourceState(_state);
                    var maxCommitBatch = Math.Clamp(concurrency * 2, 4, 32);
                    using var prepareSlots = processor.SupportsPreparedImpact
                        ? new SemaphoreSlim(maxCommitBatch, maxCommitBatch)
                        : null;
                    var commitBatcher = processor.SupportsPreparedImpact
                        ? new BackfillCommitBatcher(
                            maxCommitBatch,
                            (batch, batchCt) => CommitBackfillBatchAsync(
                                batch, baseline, store, solutionDir, projectInputStamps, batchCt),
                            BeforeBackfillCommitDrain)
                        : null;
                    var outputGates = scheduledBackfill ? null : chunk
                        .Select(unit => isolationPlan.Projects[unit.ProjectPath].OutputGroup)
                        .OfType<string>()
                        .Distinct(StringComparer.Ordinal)
                        .ToDictionary(output => output, _ => new SemaphoreSlim(1, 1), StringComparer.Ordinal);

                    async Task MeasureWhenReadyAsync(ImpactBackfill.Unit unit)
                    {
                        var schedule = isolationPlan.Projects[unit.ProjectPath];
                        var outputGate = schedule.OutputGroup is { } group && outputGates is not null
                            ? outputGates[group]
                            : null;
                        var outputHeld = false;
                        var unknownHeld = false;
                        var slotsHeld = 0;
                        try
                        {
                            if (!scheduledBackfill)
                            {
                                if (schedule.UnknownOutputBarrier == ResourceMode.Exclusive)
                                {
                                    await unknownGate!.WaitAsync(stopChunk.Token).ConfigureAwait(false);
                                    unknownHeld = true;
                                    for (var i = 0; i < concurrency; i++)
                                    {
                                        await slots!.WaitAsync(stopChunk.Token).ConfigureAwait(false);
                                        slotsHeld++;
                                    }
                                }
                                else
                                {
                                    if (outputGate is not null)
                                    {
                                        await outputGate.WaitAsync(stopChunk.Token).ConfigureAwait(false);
                                        outputHeld = true;
                                    }

                                    await slots!.WaitAsync(stopChunk.Token).ConfigureAwait(false);
                                    slotsHeld = 1;
                                }
                            }
                            stopChunk.Token.ThrowIfCancellationRequested();
                            if (Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                            {
                                stopChunk.Cancel();
                                return;
                            }

                            if (!scheduledBackfill)
                            {
                                PublishProgress(started: unit);
                            }
                            var settled = await MeasureUnitAsync(
                                unit, granularity, builtAt.UtcDateTime, baseline, store, processor,
                                commitBatcher, prepareSlots,
                                solutionPath, solutionDir, resourceState, stopChunk.Token,
                                scheduledBackfill ? schedule : null, concurrencyGroup, concurrency,
                                scheduledBackfill ? () => PublishProgress(started: unit) : null,
                                () => PublishProgress(stopped: unit),
                                projectInputStamps, runNext, resetGeneration).ConfigureAwait(false);
                            if (Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                            {
                                stopChunk.Cancel();
                                return;
                            }

                            if (settled)
                            {
                                PublishProgress(completedUnit: unit);
                            }
                            else
                            {
                                PublishProgress(stopped: unit);
                            }
                        }
                        catch (ScheduledMapCoverageCancelledException) when (!stopChunk.IsCancellationRequested)
                        {
                            PublishProgress(stopped: unit);
                        }
                        catch
                        {
                            stopChunk.Cancel();
                            throw;
                        }
                        finally
                        {
                            if (slotsHeld > 0)
                            {
                                _ = slots!.Release(slotsHeld);
                            }

                            if (unknownHeld)
                            {
                                _ = unknownGate!.Release();
                            }

                            if (outputHeld)
                            {
                                _ = outputGate!.Release();
                            }
                        }
                    }

                    try
                    {
                        await Task.WhenAll(chunk.Select(MeasureWhenReadyAsync)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (
                        !ct.IsCancellationRequested && Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                    {
                        return;
                    }
                    finally
                    {
                        if (outputGates is not null)
                        {
                            foreach (var gate in outputGates.Values)
                            {
                                gate.Dispose();
                            }
                        }
                    }
                }
                finally
                {
                    if (!schedulerCoordinatesOutputs)
                    {
                        _ = _runLock.Release();
                    }
                }
            }

            ImpactStoreStats stats;
            try
            {
                stats = store.GetStats();
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                ReportCoverageStorageFailure("backfill statistics", ex);
                throw;
            }
            stopwatch.Stop();
            log?.Write(
                "Backfill",
                $"Measured {completed} {granularityName} unit(s) in {stopwatch.Elapsed.TotalSeconds:F1}s; impact map: " +
                $"{stats.Units} units, {stats.FileRows} file rows, {stats.SpanBytes} span bytes, " +
                $"{stats.BranchBytes} branch bytes, {stats.SnapshotBytes} snapshot bytes ({stats.TotalBytes} total)");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log?.Write("Backfill", $"Cancelled after {completed} unit(s)");
        }
        catch (ObjectDisposedException) when (!reportFailureToScheduler || _disposed || _stopping)
        {
            // The engine was disposed mid-pass.
        }
        catch (Exception ex)
        {
            log?.Write("Backfill", $"Failed: {ex.GetType().Name}: {ex.Message}");
            if (reportFailureToScheduler)
            {
                throw;
            }
        }
        finally
        {
            PublishBackfill(null, resetGeneration);
        }
    }

    private async Task<ImpactBackfill.Plan> CreateBackfillPlanAsync(
        IImpactMapStore store, ImpactGranularity granularity, string? solutionDir, CancellationToken ct)
    {
        await _runLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return ImpactBackfill.Create(
                    [.. _impactAnalyzer.GetAllTestProjectPaths().Where(project =>
                        _state.ProjectCoverage.TryGetValue(project, out var coverage)
                        && coverage.Status == CoverageCollectionStatus.Measured)],
                    _state.TestSuites,
                    project => store.GetUnits(project, granularity),
                    granularity,
                    _backfillFailed.Keys.ToHashSet(),
                    solutionDir);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                ReportCoverageStorageFailure("backfill planning", ex);
                throw;
            }
        }
        finally
        {
            _ = _runLock.Release();
        }
    }

    private BackfillProjectIsolation ResolveBackfillIsolation(string project)
    {
        if (BackfillIsolation is { } resolve)
        {
            return resolve(project);
        }

        var directory = BackfillOutputDirectory(project);
        return string.IsNullOrEmpty(directory)
            ? new BackfillProjectIsolation(BackfillIsolationMode.Unknown, [])
            : new BackfillProjectIsolation(BackfillIsolationMode.Static, [directory]);
    }

    // The fallback holds _runLock; scheduled measurements use the workspace output claim.
    private async Task<bool> MeasureUnitAsync(
        ImpactBackfill.Unit unit,
        ImpactGranularity granularity,
        DateTime builtAtUtc,
        BuildBaseline baseline,
        IImpactMapStore store,
        ICoverageProcessor processor,
        BackfillCommitBatcher? commitBatcher,
        SemaphoreSlim? prepareSlots,
        string solutionPath,
        string? solutionDir,
        SecondaryResourceState resourceState,
        CancellationToken ct,
        BackfillProjectSchedule? schedule,
        string? concurrencyGroup,
        int concurrencyLimit,
        Action? onStarted,
        Action? onExecutionEnded,
        IReadOnlyDictionary<string, Scheduling.WorkInputStamp>? projectInputStamps,
        bool runNext,
        long resetGeneration)
    {
        TestRunResult result;
        try
        {
            result = await RunSecondaryTestsAsync(
                solutionPath, [unit.ProjectPath], unit.Filter, collectCoverage: true, onProjectCompleted: null, ct, resourceState,
                reuseDiscovery: true, background: true,
                outputGroup: schedule?.OutputGroup,
                allowConcurrentProjectExecution: schedule?.AllowConcurrentProjectExecution ?? false,
                unknownOutputBarrier: schedule?.UnknownOutputBarrier,
                concurrencyGroup: concurrencyGroup, concurrencyLimit: concurrencyLimit,
                onProjectStarted: onStarted is null ? null : _ => onStarted(),
                onProjectExecutionEnded: onExecutionEnded is null ? null : _ => onExecutionEnded(),
                projectInputStamps: projectInputStamps, inputGeneration: baseline.ChangeGeneration,
                explicitBackfill: runNext)
                .ConfigureAwait(false);
        }
        finally
        {
            onExecutionEnded?.Invoke();
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
            {
                return false;
            }

            if (result.Projects.Any(project => project.Superseded || project.Cancelled))
            {
                return false;
            }

            var actualResults = result.Suites.SelectMany(suite => suite.Tests).ToList();
            var successfulKeys = actualResults
                .Where(test => test.Status is TestStatus.Passed or TestStatus.Failed)
                .Select(test => test.ResultKey).ToHashSet(StringComparer.Ordinal);
            var ran = actualResults.GroupBy(test => test.FullyQualifiedName, StringComparer.Ordinal)
                .Where(group => group.All(test => test.Status is TestStatus.Passed or TestStatus.Failed)
                    && unit.ExpectedResults.Where(test => test.FullyQualifiedName == group.Key)
                        .All(test => successfulKeys.Contains(test.ResultKey)))
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var tests = unit.Tests.Where(ran.Contains).ToList();
            var crashed = result.RunnerError is not null || result.Projects.Any(p => p.Crashed || p.TimedOut is not null);
            var frameworkCount = _impactAnalyzer.GetTargetFrameworkCount(unit.ProjectPath);
            var incompleteCoverage = result.Projects.Any(project => project.CoverageIssue is not null)
                || frameworkCount == 0 || result.CoverageReportPaths.Count < frameworkCount;

            // A test that did not run would keep the unit outdated, so it is not measured again until restart.
            if (crashed || incompleteCoverage || tests.Count != unit.Tests.Count)
            {
                RecordBackfillFailure(unit, resetGeneration);
                DiagnosticLog.Instance?.Write("Backfill",
                    $"Skipped {unit.Key}: {(crashed ? "the run failed" : incompleteCoverage ? "coverage was incomplete" : "not every test ran")}");
                if (crashed || incompleteCoverage || tests.Count == 0)
                {
                    return true;
                }
            }

            var testNames = tests.ToHashSet(StringComparer.Ordinal);
            var resultKeys = unit.ExpectedResults.Where(test => testNames.Contains(test.FullyQualifiedName))
                .Select(test => test.ResultKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var impact = new CoverageImpactOptions(
                [new CoverageRunUnit(unit.ProjectPath, unit.Key, result.CoverageReportPaths, tests, Merge: false)
                {
                    TestResultKeys = resultKeys,
                }],
                granularity,
                builtAtUtc);

            CoverageProcessingResult processed;
            if (commitBatcher is not null)
            {
                await prepareSlots!.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Parse Cobertura XML, hash source files, and warm Roslyn member caches in parallel
                    // outside _coverageLock, then coalesce SQLite commits across concurrent workers.
                    var prepared = processor.PrepareImpact(_coverageStore!.CreateRunId(), impact, solutionDir);
                    ct.ThrowIfCancellationRequested();
                    if (Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                    {
                        return false;
                    }

                    var published = await commitBatcher.EnqueueAsync(unit.ProjectPath, prepared.Recordings, ct).ConfigureAwait(false);
                    if (!published)
                    {
                        return false;
                    }

                    processed = prepared.Result;
                }
                finally
                {
                    _ = prepareSlots.Release();
                }
            }
            else
            {
                await _coverageLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                    {
                        return false;
                    }

                    try
                    {
                        _state.BeginResultsUpdate();
                        try
                        {
                            bool CommitCurrentImpact(Action commit)
                            {
                                lock (_pendingChangesLock)
                                {
                                    if (ct.IsCancellationRequested || !ReferenceEquals(_buildBaseline, baseline)
                                        || Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration
                                        || solutionDir is null || ComputeSource(solutionDir) != baseline.Fingerprint)
                                    {
                                        return false;
                                    }
                                    if (projectInputStamps is not null
                                        && projectInputStamps.TryGetValue(unit.ProjectPath, out var stamp))
                                    {
                                        var (scope, issue) = _impactAnalyzer.GetProjectClosureScope(unit.ProjectPath);
                                        if (scope is null || !stamp.Scope.HasSameInputs(scope)
                                            || stamp.Fingerprint != SourceFingerprinter.TryCompute(scope))
                                        {
                                            DiagnosticLog.Instance?.Write("Backfill",
                                                $"Cannot publish '{unit.ProjectPath}': {issue ?? "project inputs changed."}");
                                            return false;
                                        }
                                    }
                                    commit();
                                    return true;
                                }
                            }

                            processed = await processor.RecordImpactAsync(
                                _coverageStore!.CreateRunId(), impact, store, solutionDir, CommitCurrentImpact)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            _state.EndResultsUpdate();
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        ReportCoverageStorageFailure("backfill recording", ex);
                        throw;
                    }
                    if (processed.PublicationRejected)
                    {
                        return false;
                    }
                }
                finally
                {
                    _ = _coverageLock.Release();
                }
            }

            if (result.CoverageReportPaths.Any(path => !processed.Reports.TryGetValue(path, out var report)
                || report.Error is not null || report.FileCount == 0 || report.SourceChanged))
            {
                RecordBackfillFailure(unit, resetGeneration);
                DiagnosticLog.Instance?.Write("Backfill", $"Skipped {unit.Key}: coverage was invalid, empty, or based on unverified sources.");
            }
        }
        finally
        {
            CleanUpRunnerTemporaryDirectories(result.Projects);
        }

        return true;
    }

    private async Task<bool[]> CommitBackfillBatchAsync(
        IReadOnlyList<PendingBackfillCommit> batch,
        BuildBaseline baseline,
        IImpactMapStore store,
        string? solutionDir,
        IReadOnlyDictionary<string, Scheduling.WorkInputStamp>? projectInputStamps,
        CancellationToken ct)
    {
        var outcomes = new bool[batch.Count];
        await _coverageLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_buildBaseline, baseline)
                || Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
            {
                return outcomes;
            }

            try
            {
                _state.BeginResultsUpdate();
                try
                {
                    var activeIndices = Enumerable.Range(0, batch.Count).ToList();
                    while (activeIndices.Count > 0)
                    {
                        var failedProjects = new HashSet<string>(PathComparer);
                        var activeProjects = activeIndices
                            .Select(index => batch[index].ProjectPath)
                            .Distinct(PathComparer)
                            .ToArray();
                        var recordings = activeIndices
                            .SelectMany(index => batch[index].Recordings)
                            .ToList();

                        bool CommitCurrentBatch(Action commit)
                        {
                            if (ct.IsCancellationRequested || !ReferenceEquals(_buildBaseline, baseline)
                                || Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration
                                || solutionDir is null || ComputeSource(solutionDir) != baseline.Fingerprint)
                            {
                                return false;
                            }

                            if (projectInputStamps is not null)
                            {
                                foreach (var projectPath in activeProjects)
                                {
                                    if (!projectInputStamps.TryGetValue(projectPath, out var stamp))
                                    {
                                        continue;
                                    }

                                    var (scope, issue) = _impactAnalyzer.GetProjectClosureScope(projectPath);
                                    if (scope is null || !stamp.Scope.HasSameInputs(scope)
                                        || stamp.Fingerprint != SourceFingerprinter.TryCompute(scope))
                                    {
                                        DiagnosticLog.Instance?.Write("Backfill",
                                            $"Cannot publish '{projectPath}': {issue ?? "project inputs changed."}");
                                        _ = failedProjects.Add(projectPath);
                                    }
                                }

                                if (failedProjects.Count > 0)
                                {
                                    return false;
                                }
                            }

                            lock (_pendingChangesLock)
                            {
                                if (ct.IsCancellationRequested || !ReferenceEquals(_buildBaseline, baseline)
                                    || Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration)
                                {
                                    return false;
                                }

                                commit();
                                return true;
                            }
                        }

                        var published = await store.StoreImpactAsync(
                            recordings, CommitCurrentBatch).ConfigureAwait(false);
                        if (published)
                        {
                            foreach (var index in activeIndices)
                            {
                                outcomes[index] = true;
                            }

                            return outcomes;
                        }

                        if (failedProjects.Count == 0)
                        {
                            return outcomes;
                        }

                        activeIndices = activeIndices
                            .Where(index => !failedProjects.Contains(batch[index].ProjectPath))
                            .ToList();
                    }

                    return outcomes;
                }
                finally
                {
                    _state.EndResultsUpdate();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                ReportCoverageStorageFailure("backfill recording", ex);
                throw;
            }
        }
        finally
        {
            _ = _coverageLock.Release();
        }
    }

    private sealed record PendingBackfillCommit(
        string ProjectPath,
        IReadOnlyList<ImpactRecording> Recordings,
        TaskCompletionSource<bool> Completion);

    private sealed class BackfillCommitBatcher(
        int maxBatchSize,
        Func<IReadOnlyList<PendingBackfillCommit>, CancellationToken, Task<bool[]>> commitBatch,
        Func<int, CancellationToken, Task>? beforeDrain = null)
    {
        private readonly ConcurrentQueue<PendingBackfillCommit> _pending = new();
        private int _draining;

        public async Task<bool> EnqueueAsync(
            string projectPath,
            IReadOnlyList<ImpactRecording> recordings,
            CancellationToken ct)
        {
            var item = new PendingBackfillCommit(
                projectPath,
                recordings,
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            _pending.Enqueue(item);
            if (beforeDrain is not null)
            {
                await beforeDrain(_pending.Count, ct).ConfigureAwait(false);
            }

            if (Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
            {
                await DrainAsync(ct).ConfigureAwait(false);
            }

            return await item.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        private async Task DrainAsync(CancellationToken ct)
        {
            while (true)
            {
                var batch = new List<PendingBackfillCommit>(maxBatchSize);
                while (batch.Count < maxBatchSize && _pending.TryDequeue(out var next))
                {
                    batch.Add(next);
                }

                if (batch.Count == 0)
                {
                    Volatile.Write(ref _draining, 0);
                    if (_pending.IsEmpty || Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
                    {
                        return;
                    }

                    continue;
                }

                try
                {
                    var outcomes = await commitBatch(batch, ct).ConfigureAwait(false);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        _ = batch[i].Completion.TrySetResult(outcomes[i]);
                    }
                }
                catch (Exception ex)
                {
                    foreach (var entry in batch)
                    {
                        _ = entry.Completion.TrySetException(ex);
                    }

                    Volatile.Write(ref _draining, 0);
                    if (!ct.IsCancellationRequested
                        && !_pending.IsEmpty
                        && Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
                    {
                        continue;
                    }

                    return;
                }
            }
        }
    }

    private void RecordBackfillFailure(ImpactBackfill.Unit unit, long resetGeneration)
    {
        lock (_runRecordsLock)
        {
            if (resetGeneration == _resetGeneration)
            {
                _ = _backfillFailed.TryAdd((unit.ProjectPath, unit.Key), 0);
            }
        }
    }

    private void PublishBackfill(ImpactBackfillProgress? progress, long resetGeneration)
    {
        lock (_runRecordsLock)
        {
            if (resetGeneration != _resetGeneration || _state.ImpactBackfill == progress)
            {
                return;
            }

            _state.UpdateSnapshot(snapshot => snapshot with { ImpactBackfill = progress });
        }
        _state.NotifyChanged();
    }
}
