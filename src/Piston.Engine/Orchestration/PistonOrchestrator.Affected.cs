// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Runtime.ExceptionServices;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

public sealed partial class PistonOrchestrator
{
    /// <summary>
    /// Most runs one <see cref="RunAffectedAsync"/> call starts when its runs keep being superseded or finish on a
    /// source that changed while they ran.
    /// </summary>
    internal int MaxAffectedRunAttempts { get; set; } = 3;

    /// <summary>
    /// Tests the changes to <paramref name="filePaths"/> (absolute). Waits for the file watcher and reuses a
    /// completed run when it already tested those changes on the present source. Otherwise the selected tests
    /// run without superseding another run, concurrently when the scheduler can safely reuse its build.
    /// </summary>
    /// <param name="filePaths">The changed files, absolute.</param>
    /// <param name="ct">Stops the wait; a run that was awaited or started continues.</param>
    /// <exception cref="InvalidOperationException">The engine is not ready.</exception>
    internal async Task<AffectedRun> RunAffectedAsync(IReadOnlyList<string> filePaths, CancellationToken ct)
    {
        var solutionPath = _solutionPath ?? throw new InvalidOperationException("The engine has not been started.");
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? Path.GetFullPath(solutionPath);
        var attempts = 0;
        while (true)
        {
            var admission = _scheduler is not null && _workspace is not null
                ? await QueueAffectedAdmissionAsync(filePaths, solutionPath, solutionDir, ct).ConfigureAwait(false)
                : await PrepareAffectedAdmissionAsync(filePaths, solutionPath, solutionDir, ct).ConfigureAwait(false);
            if (admission is null)
            {
                // Reset superseded the admission before it could plan work.
                continue;
            }
            if (admission.Result is { } result)
            {
                return result;
            }

            if (admission.Requested is not { } requested)
            {
                // A run started since the wait, normally the watcher's run of the same edit.
                continue;
            }

            var run = await requested.WaitAsync(ct).ConfigureAwait(false);
            var cancelledByUser = run.CancelledByUser || (admission.Ticket is { } ticket
                && (await ticket.Completion.WaitAsync(ct).ConfigureAwait(false)).CancellationOrigin == WorkCancellationOrigin.User);
            if ((run.Status == TestRunStatus.Cancelled || run.Freshness == ResultFreshness.Stale)
                && !cancelledByUser && !_stopping && ++attempts < MaxAffectedRunAttempts)
            {
                // Superseded by the run of a newer change, which may cover these files, or the source changed
                // while it ran, so its results describe older code.
                continue;
            }

            return new AffectedRun(admission.Plan, run,
                Reused: admission.Attached && run.Status is (TestRunStatus.Completed or TestRunStatus.BuildFailed)
                    && run.Freshness == ResultFreshness.Current && (!admission.Plan.IsFullRun || !run.IsFiltered));
        }
    }

    private async Task<AffectedAdmission?> QueueAffectedAdmissionAsync(
        IReadOnlyList<string> filePaths, string solutionPath, string solutionDir, CancellationToken ct)
    {
        var scheduler = _scheduler!;
        AffectedAdmission? admission = null;
        WorkTicket ticket;
        lock (_lifecycleLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || _stopping)
            {
                throw new InvalidOperationException("The engine stopped before the affected-run request started.");
            }

            ticket = scheduler.Submit(new WorkRequest(
                WorkKind.Plan, WorkLane.Interactive, _workspace!,
                new DelegateWorkExecutor(async (context, token) =>
                    admission = await PrepareAffectedAdmissionAsync(
                        filePaths, solutionPath, solutionDir, token, context.RunNext, ct).ConfigureAwait(false)))
            {
                Origin = new WorkOrigin("Affected", [.. filePaths], null),
                NeedsWorker = false,
                External = new PipelineAdmission(this, null, waitForFileChange: true, allowPlanningWhileActive: true),
                // Coordinated planning must be able to attach to an active forced run.
                Claims = SchedulerCoordinatesOutputs() ? []
                    : [new ResourceClaim(new ResourceKey(_workspace!.Id, PipelineAdmissionResource), ResourceMode.Exclusive)],
            });
            _ = _scheduledDemand.Add(ticket.Id);
        }

        try
        {
            using var cancellation = ct.Register(() => scheduler.CancelIfActive(ticket.Id, "The affected-run request was cancelled."));
            var completion = await ticket.Completion.WaitAsync(ct).ConfigureAwait(false);
            if (completion.State == WorkState.Failed)
            {
                if (completion.Error is { } error)
                {
                    ExceptionDispatchInfo.Capture(error).Throw();
                }
                throw new InvalidOperationException(completion.Reason ?? "Affected-run planning failed.");
            }
            if (completion.State == WorkState.Superseded && !_stopping)
            {
                return null;
            }
            if (completion.State != WorkState.Done)
            {
                throw new InvalidOperationException(completion.Reason ?? "Affected-run planning was cancelled.", completion.Error);
            }

            return admission ?? throw new InvalidOperationException("Affected-run planning produced no result.");
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _ = _scheduledDemand.Remove(ticket.Id);
            }
        }
    }

    private async Task<AffectedAdmission> PrepareAffectedAdmissionAsync(
        IReadOnlyList<string> filePaths, string solutionPath, string solutionDir, CancellationToken ct,
        bool runNext = false, CancellationToken requestCancellation = default)
    {
        do
        {
            await WaitForWatcherToSettleAsync(ct).ConfigureAwait(false);
            if (SchedulerCoordinatesOutputs())
            {
                if (_graphInitTask is { } graph)
                {
                    await graph.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            else
            {
                await AwaitExecutingPipelinesDrainedAsync(ct).ConfigureAwait(false);
            }
        }
        while (!_stopping && _fileWatcher.MonitoringError is null && _fileWatcher.HasPendingChanges);

        ct.ThrowIfCancellationRequested();
        EnsureAffectedMonitoring();

        // Checked before the plan's scope: once a run has measured the edited files, they select nothing.
        var plan = PlanAffected(filePaths);
        ct.ThrowIfCancellationRequested();
        if (FindRunOfChanges(filePaths, solutionDir) is { } tested)
        {
            return new AffectedAdmission(plan, new AffectedRun(plan, tested, Reused: true), null, null);
        }

        EnsureAffectedMonitoring();
        if (_fileWatcher.HasPendingChanges || HasUnprocessedChanges())
        {
            plan = await UseGraphAsync(Interlocked.Read(ref _resetGeneration), ct,
                _impactAnalyzer.AnalyzeFullRun).ConfigureAwait(false);
        }

        if (!plan.IsFullRun && plan.AffectedTestProjectPaths.Count == 0)
        {
            return new AffectedAdmission(plan, new AffectedRun(plan, null, Reused: false), null, null);
        }

        ct.ThrowIfCancellationRequested();
        Task<bool>? promotion = null;
        WorkTicket? runTicket = null;
        var attached = false;
        Action<WorkTicket>? onQueued = _scheduler is null ? null : ticket =>
        {
            runTicket = ticket;
            if (runNext)
            {
                promotion = _scheduler.TryRunNextAsync(ticket.Id);
            }
        };
        Action<WorkTicket, WorkTicket, bool>? onSelectedQueued = _scheduler is null ? null : (ticket, work, reused) =>
        {
            runTicket = ticket;
            attached = reused;
            if (runNext)
            {
                promotion = _scheduler.TryRunNextAsync(work.Id);
            }
        };
        var requested = plan.IsFullRun
            ? TryRunFullAffected(solutionPath, filePaths, onQueued, queuedOnly: runNext,
                requestCancellation, ct, out attached)
            : TryRunPlan(plan, solutionDir, filePaths, onSelectedQueued, queuedOnly: runNext, requestCancellation, ct);
        if (promotion is not null && !await promotion.ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The affected run could not be moved to the front of the queue.");
        }
        return new AffectedAdmission(plan, null, requested, runTicket, attached);
    }

    private void EnsureAffectedMonitoring()
    {
        if (_fileWatcher.MonitoringError is { } monitoringError)
        {
            throw new InvalidOperationException($"File monitoring is unreliable: {monitoringError} Restart the engine before running affected tests.");
        }
    }

    private sealed record AffectedAdmission(
        ImpactAnalysisResult Plan, AffectedRun? Result, Task<TestRunRecord>? Requested, WorkTicket? Ticket,
        bool Attached = false);

    private Task<TestRunRecord>? TryRunFullAffected(
        string solutionPath, IReadOnlyList<string> filePaths, Action<WorkTicket>? onQueued, bool queuedOnly,
        CancellationToken requestCancellation, CancellationToken planningCancellation, out bool attached)
    {
        attached = false;
        if (_scheduler is null || _workspace is null)
        {
            return TryTriggerRun(solutionPath, null, TestRunTrigger.Forced, selection: null, supersede: false,
                lane: WorkLane.Interactive);
        }

        var stamp = CaptureFullDemandInput(solutionPath);
        lock (_lifecycleLock)
        {
            if (_resetCompletion is not null)
            {
                return null;
            }

            Task<TestRunRecord> result;
            WorkTicket? ticket;
            if (!queuedOnly && FindAttachableStartupLocked(stamp, requireUnfiltered: true) is { } startup)
            {
                result = QueueAttachedFullRunLocked(
                    startup.Demand, stamp!, "Affected tests", startup.Run.RunId, WorkLane.Interactive,
                    filePaths, out var attachedTicket);
                ticket = attachedTicket;
                attached = true;
            }
            else if (!queuedOnly && FindAttachableForcedRunLocked(stamp) is { } forced)
            {
                result = QueueAttachedFullRunLocked(
                    forced.Demand, stamp!, forced.Run.RunId, filePaths, out var attachedTicket);
                ticket = attachedTicket;
                attached = true;
            }
            else
            {
                result = QueueSelectedRunLocked(solutionPath, () => null, null, null, null, null,
                    out ticket, TestRunTrigger.Forced, originTrigger: "Affected tests",
                    originFiles: filePaths, inputStamp: stamp, lane: WorkLane.Interactive);
            }
            if (ticket is not null)
            {
                if (attached)
                {
                    result = AwaitAttachedAffectedDemandAsync(result, ticket, requestCancellation, planningCancellation);
                }
                onQueued?.Invoke(ticket);
            }
            return result;
        }
    }

    private async Task<TestRunRecord> AwaitAttachedAffectedDemandAsync(
        Task<TestRunRecord> result, WorkTicket ticket, CancellationToken requestCancellation,
        CancellationToken planningCancellation)
    {
        using var request = requestCancellation.Register(() =>
            _scheduler!.CancelIfActive(ticket.Id, "The affected request stopped waiting."));
        using var planning = planningCancellation.Register(() =>
            _scheduler!.CancelIfActive(ticket.Id, "Affected-run planning was cancelled."));
        return await result.ConfigureAwait(false);
    }

    // Null when a run is already in progress: the plan's run never supersedes it.
    private Task<TestRunRecord>? TryRunPlan(
        ImpactAnalysisResult plan, string solutionDir, IReadOnlyList<string> filePaths,
        Action<WorkTicket, WorkTicket, bool>? onQueued, bool queuedOnly,
        CancellationToken requestCancellation, CancellationToken planningCancellation) =>
        TryRunSelected(new TestSelection(
            [.. plan.AffectedTestProjectPaths
                .Select(p => TestProjectNames.ProjectId(solutionDir, p))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            plan.NarrowsToTests ? [.. plan.AffectedTestFqns!.Order(StringComparer.Ordinal)] : null),
            onQueued: onQueued, queuedOnly: queuedOnly, affectedFiles: filePaths,
            requestCancellation: requestCancellation, planningCancellation: planningCancellation);

    /// <summary>
    /// The latest run of this engine when it tested the changes to <paramref name="filePaths"/> on the present
    /// source: it built (or failed to build) that source, no user filter narrowed it, and it ran every test or was
    /// a file-change run that analysed every one of the files.
    /// </summary>
    private TestRunRecord? FindRunOfChanges(IReadOnlyList<string> filePaths, string solutionDir)
    {
        var generation = Interlocked.Read(ref _fileChangeGeneration);
        IReadOnlyList<TestRunRecord> recent;
        TestRunRecord? latest;
        lock (_runRecordsLock)
        {
            recent = _state.RecentRuns;
            latest = recent
                .Where(r => r.ResetGeneration == _resetGeneration
                    && string.Equals(r.EngineInstanceId, _engineInstanceId, StringComparison.Ordinal))
                .MaxBy(r => r.Sequence);
        }

        if (latest is not
            {
                Restored: false,
                Status: TestRunStatus.Completed or TestRunStatus.BuildFailed,
                Freshness: ResultFreshness.Current,
                Context.UserFilter: null,
            })
        {
            return null;
        }

        if (!latest.IsFullScope)
        {
            if (latest.Trigger != TestRunTrigger.FileChange)
            {
                return null;
            }

            var analysed = latest.ChangedFiles.Select(Path.GetFullPath).ToHashSet(PathComparer);
            if (!filePaths.All(p => analysed.Contains(Path.GetFullPath(p))))
            {
                return null;
            }
        }

        if (ComputeSource(solutionDir) is not { } current || latest.SourceAfter != current)
        {
            return null;
        }

        lock (_lifecycleLock)
        {
            lock (_runRecordsLock)
            {
                if (_activePipelines != 0 || _state.CurrentRun is not null || !ReferenceEquals(recent, _state.RecentRuns))
                {
                    return null;
                }
            }

            return !_stopping && _fileWatcher.MonitoringError is null
                && !_fileWatcher.HasPendingChanges && !HasUnprocessedChanges()
                && Interlocked.Read(ref _fileChangeGeneration) == generation ? latest : null;
        }
    }
}
