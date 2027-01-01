// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Runtime.ExceptionServices;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

public sealed partial class PistonOrchestrator
{
    private const string PipelineAdmissionResource = "selected-run-admission";
    private readonly Dictionary<WorkInputStamp, QueuedFullDemand> _queuedFullDemand = [];
    private readonly List<QueuedSelectedDemand> _queuedSelectedDemand = [];
    private QueuedFileChange? _queuedFileChange;
    private QueuedStartup? _queuedStartup;

    // Caller holds _lifecycleLock. A reset selection is resolved after the replacement graph is loaded.
    private Task<TestRunRecord> QueueSelectedRunLocked(
        string solutionPath, Func<SelectedRun?> resolveSelection, string? project, string? scope,
        Task? resetBarrier, long? expectedResetGeneration, out WorkTicket? ticket,
        TestRunTrigger trigger = TestRunTrigger.Targeted, string? originTrigger = null,
        WorkInputStamp? inputStamp = null, Action<CancellationTokenSource>? onStarting = null,
        Func<FileChangeBatch?>? resolveBatch = null, IReadOnlyList<string>? originFiles = null,
        WorkLane? lane = null, Func<TestRunRecord?>? coveredBy = null, Action? onInterrupted = null,
        bool concurrentVerification = false)
    {
        ticket = null;
        if (_disposed || _stopping)
        {
            return Task.FromResult(CompleteRun(CreateRunRecord(trigger), TestRunStatus.Cancelled,
                "Engine stopped before the selected run started."));
        }

        var scheduler = _scheduler!;
        var workspace = _workspace!;
        var requestGeneration = _resetGeneration;
        var admissionStamp = inputStamp;
        var isResetReplacement = string.Equals(originTrigger, "Reset", StringComparison.Ordinal);
        var waitForResetRun = !isResetReplacement && trigger != TestRunTrigger.FileChange;
        var automatic = trigger is TestRunTrigger.FileChange or TestRunTrigger.Startup;
        var coordinatePause = automatic && SchedulerCoordinatesOutputs();
        TestRunRecord? result = null;
        ticket = scheduler.Submit(new WorkRequest(
            WorkKind.Plan, lane ?? (trigger is TestRunTrigger.Targeted or TestRunTrigger.FileChange
                ? WorkLane.Interactive : WorkLane.Bulk), workspace,
            new DelegateWorkExecutor(async (context, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (result is { Status: TestRunStatus.Completed })
                {
                    return;
                }
                result = null;
                SelectedRun? selection;
                try
                {
                    selection = resolveSelection();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException
                    && (token.IsCancellationRequested || ResetSuperseded(expectedResetGeneration)))
                {
                    throw new OperationCanceledException("Engine stopped or reset before the selected run started.", ex, token);
                }
                while (true)
                {
                    RegisteredRun? registered = null;
                    FileChangeBatch? batch = null;
                    Task<TestRunRecord>? fileChange = null;
                    Task? pauseChanged = null;
                    Task? pipelineChanged = null;
                    lock (_lifecycleLock)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_disposed || _stopping || (expectedResetGeneration is { } generation && generation != _resetGeneration))
                        {
                            throw new OperationCanceledException("Engine stopped or reset before the selected run started.", token);
                        }
                        if (coveredBy?.Invoke() is { } covered)
                        {
                            result = covered;
                            return;
                        }

                        if (waitForResetRun && HasQueuedResetRunLocked())
                        {
                            registered = null;
                            pipelineChanged = _pipelineChanged.Task;
                        }
                        else
                        {
                            var concurrent = CanStartConcurrentPipelineLocked(selection, trigger, admissionStamp);
                            if (_activePipelines == 0 || concurrent)
                            {
                                if (trigger != TestRunTrigger.FileChange && !_paused && HasQueuedFileChangeLocked())
                                {
                                    fileChange = _queuedFileChange!.Result;
                                    pauseChanged = _pauseChanged.Task;
                                    registered = null;
                                }
                                else
                                {
                                    batch = resolveBatch?.Invoke();
                                    registered = RegisterRunLocked(batch, trigger, concurrent);
                                }
                            }
                            else
                            {
                                registered = null;
                                pipelineChanged = _pipelineChanged.Task;
                            }
                        }
                        if (registered is not null)
                        {
                            if (coordinatePause)
                            {
                                _ = _pauseCoordinatedRuns.Add(registered.Cts);
                            }
                            onStarting?.Invoke(registered.Cts);
                        }
                    }

                    if (registered is not null)
                    {
                        var cts = registered.Cts;
                        await using var registration = token.Register(() =>
                        {
                            lock (_lifecycleLock)
                            {
                                if (_pipelineTokens.Contains(cts))
                                {
                                    cts.Cancel();
                                }
                            }
                        });
                        result = await RunTrackedAsync(solutionPath, batch, registered, selection,
                            context.RunNext ? WorkLane.Interactive : lane,
                            finished =>
                            {
                                if ((token.IsCancellationRequested || cts.IsCancellationRequested)
                                    && finished?.Status != TestRunStatus.Completed)
                                {
                                    onInterrupted?.Invoke();
                                }
                            }, coordinatePause ? context.Id : null, context.Id)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (fileChange is not null)
                    {
                        await WaitForFileChangeOrPauseAsync(fileChange, pauseChanged!, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await pipelineChanged!.WaitAsync(token).ConfigureAwait(false);
                    }
                }
            }))
        {
            Project = project,
            Scope = scope,
            Origin = new WorkOrigin(originTrigger ?? trigger.ToString(), originFiles ?? [], null),
            InputStamp = inputStamp,
            NeedsWorker = false,
            Automatic = automatic,
            ContinueOnPause = coordinatePause,
            // Let the active file-change run retire the changes it covered before another one reads them.
            ConcurrencyGroup = trigger == TestRunTrigger.FileChange ? "file-change-pipeline" : null,
            RunNextBypassesConcurrencyLimitWhilePaused = trigger == TestRunTrigger.FileChange && coordinatePause,
            External = new PipelineAdmission(this, resetBarrier, waitForFileChange: trigger != TestRunTrigger.FileChange,
                trigger == TestRunTrigger.Targeted || concurrentVerification ? resolveSelection : null, () => admissionStamp,
                afterReset: resetBarrier is not null && SchedulerCoordinatesOutputs()
                    ? () => admissionStamp = CaptureFullDemandInput(solutionPath) : null,
                trigger: trigger, waitForResetRun: waitForResetRun),
            // File-change, startup, and reset replacement admissions must not compete for the claim
            // reserved by an explicit request that is waiting for that very change or reset to finish.
            Claims = trigger is TestRunTrigger.FileChange or TestRunTrigger.Startup
                || isResetReplacement
                || (trigger == TestRunTrigger.Targeted || concurrentVerification) && SchedulerCoordinatesOutputs()
                ? []
                : [new ResourceClaim(new ResourceKey(workspace.Id, PipelineAdmissionResource), ResourceMode.Exclusive)],
        });
        _ = _scheduledDemand.Add(ticket.Id);
        return AwaitSelectedDemandAsync(ticket, () => coveredBy?.Invoke() ?? result,
            expectedResetGeneration, trigger, requestGeneration);
    }

    // Caller holds _lifecycleLock.
    private bool HasQueuedResetRunLocked() =>
        _queuedResetRun is { Started: false } queued
        && !queued.Observation.IsCompleted && !queued.Ticket.CancellationAccepted;

    private sealed class QueuedResetRun(WorkTicket ticket, Task observation)
    {
        public bool Started { get; set; }
        public WorkTicket Ticket { get; } = ticket;
        public Task Observation { get; } = observation;
    }

    // Caller holds _lifecycleLock.
    private bool HasQueuedFileChangeLocked() =>
        _queuedFileChange is { Started: false } queued
        && !queued.Result.IsCompleted && !queued.Ticket.CancellationAccepted;

    // Caller holds _lifecycleLock.
    private bool HasQueuedStartupLocked() =>
        _queuedStartup is { } queued && !queued.Result.IsCompleted && !queued.Ticket.CancellationAccepted;

    // Caller holds _lifecycleLock.
    private void QueueStartupLocked(string solutionPath)
    {
        if (HasQueuedStartupLocked())
        {
            return;
        }

        QueuedStartup? queued = null;
        var result = QueueSelectedRunLocked(solutionPath, () => null, null, null, null, null, out var ticket,
            trigger: TestRunTrigger.Startup,
            onStarting: cts =>
            {
                if (queued is not null)
                {
                    queued.Started = cts;
                }
            },
            coveredBy: () =>
            {
                lock (_lifecycleLock)
                {
                    return queued?.CoveredBy;
                }
            });
        if (ticket is null)
        {
            return;
        }

        queued = new QueuedStartup(ticket, result);
        _queuedStartup = queued;
        queued.Observation = ObserveStartupAsync(queued);
    }

    private async Task ObserveStartupAsync(QueuedStartup queued)
    {
        try
        {
            _ = await queued.Result.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Instance?.Event("Orchestrator", new DiagnosticEvent("queued-run-failed", DiagnosticSeverity.Error, $"Queued startup run failed: {ex}"));
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_queuedStartup, queued))
                {
                    DropUserCancelledStartupLocked(queued);
                    _queuedStartup = null;
                }
            }
        }
    }

    // Caller holds _lifecycleLock.
    private void DropUserCancelledStartupLocked(QueuedStartup queued)
    {
        if (queued.Ticket.UserCancellationAccepted)
        {
            _startupRunPending = false;
        }
    }

    private sealed class QueuedStartup(WorkTicket ticket, Task<TestRunRecord> result)
    {
        public CancellationTokenSource? Started { get; set; }
        public string? ActiveRunId { get; set; }
        public int ExplicitRequests { get; set; }
        public int InteractiveRequests { get; set; }
        public TestRunRecord? CoveredBy { get; set; }
        public WorkTicket Ticket { get; } = ticket;
        public Task<TestRunRecord> Result { get; } = result;
        public Task Observation { get; set; } = Task.CompletedTask;
    }

    // Caller holds _lifecycleLock.
    private void QueueFileChangeLocked(string solutionPath, FileChangeBatch batch, long generation)
    {
        if (HasQueuedFileChangeLocked())
        {
            _queuedFileChange!.Batch = batch;
            _queuedFileChange.Generation = Math.Max(_queuedFileChange.Generation, generation);
            _scheduler!.Note(_queuedFileChange.Ticket.Id, "Merged a later file change.");
            _scheduler.MergeOriginFiles(_queuedFileChange.Ticket.Id, [.. batch.Changes.Select(change => change.FilePath)]);
            return;
        }

        IReadOnlyList<string> originFiles;
        lock (_pendingChangesLock)
        {
            originFiles = [.. _pendingChanges.Values.OrderBy(change => change.Generation)
                .Select(change => change.Change.FilePath)
                .Concat(batch.Changes.Select(change => change.FilePath))
                .Distinct(PathComparer)];
        }

        QueuedFileChange? queued = null;
        var result = QueueSelectedRunLocked(solutionPath, () => null, null, null, null, null, out var ticket,
            trigger: TestRunTrigger.FileChange, originTrigger: "File change",
            onStarting: _ =>
            {
                if (queued is not null)
                {
                    queued.Started = true;
                }
            },
            resolveBatch: () => queued?.Batch ?? batch,
            originFiles: originFiles,
            coveredBy: () =>
            {
                lock (_lifecycleLock)
                {
                    return queued?.CoveredBy;
                }
            },
            onInterrupted: () =>
            {
                if (queued is not null)
                {
                    RequeueInterruptedFileChangeLocked(queued);
                }
            });
        if (ticket is null)
        {
            return;
        }

        queued = new QueuedFileChange(batch, generation, _resetGeneration, ticket, result);
        _queuedFileChange = queued;
        queued.Observation = ObserveFileChangeAsync(queued);
    }

    // Caller holds _lifecycleLock, before the interrupted pipeline is marked as drained.
    private void RequeueInterruptedFileChangeLocked(QueuedFileChange interrupted)
    {
        if (_disposed || _stopping || interrupted.ResetGeneration != _resetGeneration
            || interrupted.Ticket.CancellationAccepted)
        {
            return;
        }

        if (_queuedFileChange is { } newer && !ReferenceEquals(newer, interrupted))
        {
            if (newer.Result.IsCompletedSuccessfully
                && newer.Result.Result.Status == TestRunStatus.Completed && !HasUnprocessedChanges())
            {
                interrupted.CoveredBy = newer.Result.Result;
                _scheduler!.CancelIfActive(interrupted.Ticket.Id, "The changes were covered by another run.");
                return;
            }

            if (!newer.Result.IsCompleted && !newer.Ticket.CancellationAccepted)
            {
                _scheduler!.MergeOriginFiles(newer.Ticket.Id, [.. interrupted.Batch.Changes.Select(change => change.FilePath)]);
                _scheduler.CancelIfActive(interrupted.Ticket.Id, "Requeued with later file changes.");
                return;
            }
        }

        interrupted.Started = false;
        _queuedFileChange = interrupted;
    }

    private async Task ObserveFileChangeAsync(QueuedFileChange queued)
    {
        try
        {
            _ = await queued.Result.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Instance?.Event("Orchestrator", new DiagnosticEvent("queued-run-failed", DiagnosticSeverity.Error, $"Queued file-change run failed: {ex}"));
        }
        finally
        {
            var changed = false;
            lock (_lifecycleLock)
            {
                changed = DropUserCancelledPausedChangesLocked(queued);
                if (ReferenceEquals(_queuedFileChange, queued))
                {
                    _queuedFileChange = null;
                }
            }
            if (changed)
            {
                _state.NotifyChanged();
            }
        }
    }

    private sealed class QueuedFileChange(
        FileChangeBatch batch, long generation, long resetGeneration, WorkTicket ticket, Task<TestRunRecord> result)
    {
        public FileChangeBatch Batch { get; set; } = batch;
        public long Generation { get; set; } = generation;
        public long ResetGeneration { get; } = resetGeneration;
        public bool Started { get; set; }
        public TestRunRecord? CoveredBy { get; set; }
        public WorkTicket Ticket { get; } = ticket;
        public Task<TestRunRecord> Result { get; } = result;
        public Task Observation { get; set; } = Task.CompletedTask;
    }

    private WorkInputStamp? CaptureFullDemandInput(string solutionPath)
    {
        var generation = Interlocked.Read(ref _fileChangeGeneration);
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? solutionPath;
        var scope = SourceScopeFor(solutionDir);
        var fingerprint = SourceFingerprinter.TryCompute(scope);
        return fingerprint is not null && generation == Interlocked.Read(ref _fileChangeGeneration)
            && SourceScopeFor(solutionDir).HasSameInputs(scope)
            ? new WorkInputStamp(scope, fingerprint, generation)
            : null;
    }

    // Caller holds _lifecycleLock.
    private void RemoveQueuedFullDemand(WorkInputStamp? stamp, WorkTicket? ticket)
    {
        if (stamp is not null && _queuedFullDemand.TryGetValue(stamp, out var existing)
            && ReferenceEquals(existing.Ticket, ticket))
        {
            _ = _queuedFullDemand.Remove(stamp);
        }
    }

    private sealed record QueuedFullDemand(Task<TestRunRecord> Result, WorkTicket Ticket)
    {
        public CancellationTokenSource? Started { get; set; }
        public string? MatchingRunId { get; set; }
        public int InteractiveRequests { get; set; }
    }

    // Caller holds _lifecycleLock. Cancelling this demand does not cancel the independently started run.
    private Task<TestRunRecord> QueueAttachedFullRunLocked(
        QueuedStartup automatic, WorkInputStamp stamp, string originTrigger, string runId, WorkLane lane,
        IReadOnlyList<string>? originFiles, out WorkTicket ticket)
    {
        TestRunRecord? result = null;
        ticket = _scheduler!.Submit(new WorkRequest(WorkKind.Plan, lane, _workspace!,
            new DelegateWorkExecutor(async (_, token) =>
            {
                result = await automatic.Result.WaitAsync(token).ConfigureAwait(false);
            }))
        {
            Origin = new WorkOrigin(originTrigger, originFiles ?? [], runId),
            InputStamp = stamp,
            NeedsWorker = false,
        });
        _ = _scheduledDemand.Add(ticket.Id);
        AddExplicitStartupDemandLocked(automatic, lane);
        _scheduler.Note(ticket.Id, "Attached equivalent full-run request.");
        return AwaitAttachedFullDemandAsync(
            AwaitSelectedDemandAsync(ticket, () => result, null, TestRunTrigger.Forced, _resetGeneration), automatic, lane);
    }

    // Caller holds _lifecycleLock.
    private (QueuedStartup Demand, TestRunRecord Run)? FindAttachableStartupLocked(
        WorkInputStamp? stamp, bool requireUnfiltered = false)
    {
        var snapshot = _state.Snapshot;
        if (stamp is null || stamp.Generation != Interlocked.Read(ref _fileChangeGeneration)
            || !SourceScopeFor(stamp.Scope.Root).HasSameInputs(stamp.Scope)
            || _activeStartupInput is not { } startup || startup.Stamp != stamp
            || _queuedStartup is not { } demand || !ReferenceEquals(demand.Started, startup.Cts)
            || !_pipelineTokens.Contains(startup.Cts) || startup.Cts.IsCancellationRequested
            || demand.Ticket.CancellationAccepted || _fileWatcher.HasPendingChanges || HasUnprocessedChanges()
            || GetActiveRun(startup.RunId) is not { Scope: TestRunScope.Full, Context: { BuildTargets: null } context } run
            || requireUnfiltered && context.UserFilter is not null
            || !string.Equals(context.UserFilter,
                string.IsNullOrWhiteSpace(snapshot.TestFilter) ? null : snapshot.TestFilter, StringComparison.Ordinal)
            || !string.Equals(context.EffectiveFilter, context.UserFilter, StringComparison.Ordinal))
        {
            return null;
        }

        return (demand, run);
    }

    // Caller holds _lifecycleLock. An affected request must not inherit a filtered full run.
    private (QueuedFullDemand Demand, TestRunRecord Run)? FindAttachableForcedRunLocked(WorkInputStamp? stamp)
    {
        var snapshot = _state.Snapshot;
        if (stamp is null || stamp.Generation != Interlocked.Read(ref _fileChangeGeneration)
            || !SourceScopeFor(stamp.Scope.Root).HasSameInputs(stamp.Scope)
            || !_queuedFullDemand.TryGetValue(stamp, out var demand)
            || demand.Result.IsCompleted || demand.Ticket.CancellationAccepted
            || demand.Started is not { } started || !_pipelineTokens.Contains(started)
            || started.IsCancellationRequested || demand.MatchingRunId is not { } runId
            || _fileWatcher.HasPendingChanges || HasUnprocessedChanges()
            || GetActiveRun(runId) is not
            { Trigger: TestRunTrigger.Forced, Scope: TestRunScope.Full, Context: { BuildTargets: null } context } run
            || context.UserFilter is not null || context.EffectiveFilter is not null
            || !string.IsNullOrWhiteSpace(snapshot.TestFilter))
        {
            return null;
        }

        return (demand, run);
    }

    // Caller holds _lifecycleLock. Cancelling this demand does not cancel the independently requested run.
    private Task<TestRunRecord> QueueAttachedFullRunLocked(
        QueuedFullDemand existing, WorkInputStamp stamp, string runId, IReadOnlyList<string> originFiles,
        out WorkTicket ticket)
    {
        TestRunRecord? result = null;
        ticket = _scheduler!.Submit(new WorkRequest(WorkKind.Plan, WorkLane.Interactive, _workspace!,
            new DelegateWorkExecutor(async (_, token) =>
            {
                result = await existing.Result.WaitAsync(token).ConfigureAwait(false);
            }))
        {
            Origin = new WorkOrigin("Affected tests", originFiles, runId),
            InputStamp = stamp,
            NeedsWorker = false,
        });
        _ = _scheduledDemand.Add(ticket.Id);
        existing.InteractiveRequests++;
        UpdateForcedRunDemandLocked(existing);
        _scheduler.Note(ticket.Id, "Attached equivalent full-run request.");
        return AwaitAttachedForcedRunAsync(
            AwaitSelectedDemandAsync(ticket, () => result, null, TestRunTrigger.Forced, _resetGeneration), existing);
    }

    // Caller holds _lifecycleLock.
    private void UpdateForcedRunDemandLocked(QueuedFullDemand demand) =>
        _scheduler!.UpdateSharedDemand(demand.Ticket.Id,
            demand.InteractiveRequests > 0 ? WorkLane.Interactive : WorkLane.Bulk, explicitDemand: true);

    private async Task<TestRunRecord> AwaitAttachedForcedRunAsync(Task<TestRunRecord> result, QueuedFullDemand demand)
    {
        try
        {
            return await result.ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                demand.InteractiveRequests--;
                UpdateForcedRunDemandLocked(demand);
            }
        }
    }

    private Task<TestRunRecord>? AttachVerificationToStartup(TestRunRecord run, CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            if (_scheduler is null || _queuedStartup is not { } startup
                || startup.ActiveRunId != run.RunId || startup.Started is not { } started
                || !_pipelineTokens.Contains(started) || started.IsCancellationRequested
                || startup.Ticket.CancellationAccepted)
            {
                return null;
            }

            AddExplicitStartupDemandLocked(startup, WorkLane.Bulk);
            _scheduler.Note(startup.Ticket.Id, "Attached verification request.");
            return AwaitAttachedFullDemandAsync(startup.Result, startup, WorkLane.Bulk, ct);
        }
    }

    // Caller holds _lifecycleLock.
    private void AddExplicitStartupDemandLocked(QueuedStartup startup, WorkLane lane)
    {
        startup.ExplicitRequests++;
        if (lane == WorkLane.Interactive)
        {
            startup.InteractiveRequests++;
        }
        UpdateStartupDemandLocked(startup);
    }

    // Caller holds _lifecycleLock.
    private void UpdateStartupDemandLocked(QueuedStartup startup) => _scheduler!.UpdateSharedDemand(startup.Ticket.Id,
            startup.InteractiveRequests > 0 ? WorkLane.Interactive : WorkLane.Bulk,
            explicitDemand: startup.ExplicitRequests > 0);

    private async Task<TestRunRecord> AwaitAttachedFullDemandAsync(
        Task<TestRunRecord> demand, QueuedStartup automatic, WorkLane lane, CancellationToken ct = default)
    {
        try
        {
            return await demand.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                automatic.ExplicitRequests--;
                if (lane == WorkLane.Interactive)
                {
                    automatic.InteractiveRequests--;
                }
                UpdateStartupDemandLocked(automatic);
            }
        }
    }

    private sealed record QueuedSelectedDemand(
        SelectedRun Selection, WorkInputStamp Stamp, Task<TestRunRecord> Result, WorkTicket Ticket)
    {
        public CancellationTokenSource? Started { get; set; }
        public string? MatchingRunId { get; set; }
    }

    // Caller holds _lifecycleLock.
    private Task<TestRunRecord> QueueEquivalentSelectionLocked(
        string solutionPath, SelectedRun selection, WorkInputStamp? inputStamp, bool queuedOnly,
        out WorkTicket? ticket, out QueuedSelectedDemand? attached)
    {
        attached = null;
        var stamp = inputStamp is not null
            && inputStamp.Generation == Interlocked.Read(ref _fileChangeGeneration)
            && SourceScopeFor(inputStamp.Scope.Root).HasSameInputs(inputStamp.Scope)
            && _fileWatcher.MonitoringError is null && !_fileWatcher.HasPendingChanges
            ? inputStamp : null;
        if (stamp is not null)
        {
            var existing = _queuedSelectedDemand.Find(demand =>
                demand.Stamp == stamp && !demand.Result.IsCompleted && !demand.Ticket.CancellationAccepted
                && demand.Selection.TestProjectPaths.SequenceEqual(selection.TestProjectPaths, PathComparer)
                && string.Equals(demand.Selection.Filter, selection.Filter, StringComparison.Ordinal)
                && (demand.Started is null
                    || (!queuedOnly && !HasUnprocessedChanges() && demand.MatchingRunId is { } runId
                        && _pipelineTokens.Contains(demand.Started) && !demand.Started.IsCancellationRequested
                        && GetActiveRun(runId) is { Scope: TestRunScope.Selective, Context: { } context } active
                        && active.RunId == runId && context.TestProjects is { } projects
                        && projects.SequenceEqual(selection.TestProjectPaths, PathComparer)
                        && string.Equals(context.EffectiveFilter, selection.Filter, StringComparison.Ordinal))));
            if (existing is not null)
            {
                ticket = existing.Ticket;
                attached = existing;
                _scheduler!.Note(ticket.Id, "Attached equivalent selected-run request.");
                return existing.Result;
            }
        }

        QueuedSelectedDemand? submitted = null;
        var result = QueueSelectedRunLocked(solutionPath, () => selection, selection.TestProjectPaths.Count == 1
            ? selection.TestProjectPaths[0] : null, selection.Filter, null, null, out ticket,
            inputStamp: stamp, onStarting: cts =>
            {
                if (submitted is not null)
                {
                    submitted.Started = cts;
                }
            });
        if (stamp is null || ticket is null)
        {
            return result;
        }

        var tracked = AwaitQueuedSelectionAsync(result, ticket);
        submitted = new QueuedSelectedDemand(selection, stamp, tracked, ticket);
        _queuedSelectedDemand.Add(submitted);
        return tracked;
    }

    // Caller holds _lifecycleLock. Withdrawing this affected request leaves the selected run intact.
    private Task<TestRunRecord> QueueAttachedSelectedRunLocked(
        QueuedSelectedDemand existing, IReadOnlyList<string> originFiles, out WorkTicket ticket)
    {
        TestRunRecord? result = null;
        ticket = _scheduler!.Submit(new WorkRequest(WorkKind.Plan, WorkLane.Interactive, _workspace!,
            new DelegateWorkExecutor(async (_, token) =>
            {
                result = await existing.Result.WaitAsync(token).ConfigureAwait(false);
            }))
        {
            Project = existing.Selection.TestProjectPaths.Count == 1 ? existing.Selection.TestProjectPaths[0] : null,
            Scope = existing.Selection.Filter,
            Origin = new WorkOrigin("Affected tests", originFiles, existing.MatchingRunId),
            InputStamp = existing.Stamp,
            NeedsWorker = false,
        });
        _ = _scheduledDemand.Add(ticket.Id);
        _scheduler.Note(ticket.Id, "Attached equivalent selected-run request.");
        return AwaitSelectedDemandAsync(ticket, () => result, null, TestRunTrigger.Targeted, _resetGeneration);
    }

    private async Task<TestRunRecord> AwaitQueuedSelectionAsync(Task<TestRunRecord> result, WorkTicket ticket)
    {
        try
        {
            return await result.ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                RemoveQueuedSelectedDemand(ticket);
            }
        }
    }

    // Caller holds _lifecycleLock.
    private void RemoveQueuedSelectedDemand(WorkTicket? ticket) =>
        _queuedSelectedDemand.RemoveAll(demand => ReferenceEquals(demand.Ticket, ticket));

    private bool ResetSuperseded(long? expectedResetGeneration)
    {
        lock (_lifecycleLock)
        {
            return expectedResetGeneration is { } generation && generation != _resetGeneration;
        }
    }

    private async Task<TestRunRecord> AwaitSelectedDemandAsync(
        WorkTicket ticket, Func<TestRunRecord?> result, long? expectedResetGeneration, TestRunTrigger trigger,
        long requestGeneration)
    {
        try
        {
            var completion = await ticket.Completion.ConfigureAwait(false);
            if (completion.CancellationOrigin != WorkCancellationOrigin.User && result() is { } run)
            {
                return run;
            }

            if (completion.Error is { } error && completion.State == WorkState.Failed)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            if (completion.State == WorkState.Superseded && ResetSuperseded(expectedResetGeneration))
            {
                return await CancelledResetSelection(requestGeneration).ConfigureAwait(false);
            }

            return CompleteRun(CreateRunRecord(trigger, requestGeneration), TestRunStatus.Cancelled,
                completion.Reason ?? "The selected run was cancelled before it started.");
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _ = _scheduledDemand.Remove(ticket.Id);
            }
        }
    }

    // Caller holds _lifecycleLock.
    private void CancelScheduledDemandLocked()
    {
        if (_scheduler is not null)
        {
            foreach (var id in _scheduledDemand)
            {
                _scheduler.CancelIfActive(id, "Engine stopped.");
            }
        }
    }

    private bool SchedulerCoordinatesOutputs() =>
        _scheduler is { } scheduler && _workspace is { } workspace
        && _testRunner is ScheduledTestRunnerService runner && runner.CoordinatesOutputs(scheduler, workspace)
        && _buildService is ScheduledBuildService build && build.CoordinatesOutputs(scheduler, workspace);

    // Caller holds _lifecycleLock.
    private bool HasCoordinatedStartupProjectsLocked() =>
        _activeStartupInput is { ProjectInputsComplete: true } startup
        && _pipelineTokens.Contains(startup.Cts) && !startup.Cts.IsCancellationRequested
        && _partialInvalidationRuns.Contains(startup.Cts);

    // Caller holds _lifecycleLock. File-change planning can overlap established pipelines, but its
    // build still waits for the workspace output claim.
    private bool CanStartConcurrentPipelineLocked(SelectedRun? selection, TestRunTrigger trigger, WorkInputStamp? input)
    {
        if ((!_paused || trigger is (TestRunTrigger.Forced or TestRunTrigger.Targeted))
            && SchedulerCoordinatesOutputs() && _resetCompletion is null
            && _pipelineTokens.Count > 0 && _pipelineTokens.Count == _activePipelines
            && _pipelineTokens.All(token => _pipelineEpochs.TryGetValue(token, out var epoch) && epoch < _resetGeneration))
        {
            return true;
        }

        // While paused, the scheduler only dispatches file-change demands promoted by Run next.
        if (_paused && trigger is (TestRunTrigger.Forced or TestRunTrigger.Targeted or TestRunTrigger.FileChange)
            && SchedulerCoordinatesOutputs() && _resetCompletion is null
            && _pipelineTokens.Count > 0 && _pipelineTokens.All(_pauseCoordinatedRuns.Contains))
        {
            return true;
        }

        if (trigger == TestRunTrigger.FileChange)
        {
            return (!_startupProjectsPending || HasCoordinatedStartupProjectsLocked())
                && SchedulerCoordinatesOutputs() && _resetCompletion is null
                && _pipelineTokens.Count > 0 && _pipelineTokens.All(token => _partialInvalidationRuns.Contains(token));
        }

        return (trigger == TestRunTrigger.Targeted && selection is { BuildFullSolution: false }
                || trigger == TestRunTrigger.Forced && selection is { BuildFullSolution: true })
            && input is not null && SchedulerCoordinatesOutputs() && _resetCompletion is null
            && _pipelineTokens.Count > 0 && _pipelineTokens.All(token => _partialInvalidationRuns.Contains(token))
            && _buildBaseline is { Targets: null } baseline
            && baseline.Fingerprint == input.Fingerprint && baseline.ChangeGeneration == input.Generation
            && baseline.ChangeGeneration == Interlocked.Read(ref _fileChangeGeneration)
            && !_fileWatcher.HasPendingChanges && !HasUnprocessedChanges() && !HasQueuedFileChangeLocked()
            && SourceScopeFor(input.Scope.Root).HasSameInputs(input.Scope);
    }

    private sealed class PipelineAdmission(
        PistonOrchestrator owner, Task? resetBarrier, bool waitForFileChange = false,
        Func<SelectedRun?>? selection = null, Func<WorkInputStamp?>? inputStamp = null,
        bool allowPlanningWhileActive = false, Action? afterReset = null,
        TestRunTrigger trigger = TestRunTrigger.Targeted, bool waitForResetRun = false) : IExternalResources
    {
        public string Description => resetBarrier is null
            ? "Waiting for the current pipeline to finish."
            : "Waiting for reset and the current pipeline to finish.";

        public async ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken)
        {
            if (resetBarrier is not null)
            {
                await resetBarrier.WaitAsync(cancellationToken).ConfigureAwait(false);
                afterReset?.Invoke();
            }
            while (true)
            {
                Task<TestRunRecord>? fileChange;
                Task pauseChanged;
                Task? pipelineChanged;
                lock (owner._lifecycleLock)
                {
                    if (waitForResetRun && owner.HasQueuedResetRunLocked())
                    {
                        pipelineChanged = owner._pipelineChanged.Task;
                        fileChange = null;
                        pauseChanged = Task.CompletedTask;
                    }
                    else if (owner._activePipelines != 0
                        && !(allowPlanningWhileActive && owner.SchedulerCoordinatesOutputs())
                        && !owner.CanStartConcurrentPipelineLocked(selection?.Invoke(), trigger, inputStamp?.Invoke()))
                    {
                        pipelineChanged = owner._pipelineChanged.Task;
                        fileChange = null;
                        pauseChanged = Task.CompletedTask;
                    }
                    else
                    {
                        pipelineChanged = null;
                        fileChange = waitForFileChange && !owner._paused && owner.HasQueuedFileChangeLocked()
                            ? owner._queuedFileChange!.Result : null;
                        pauseChanged = owner._pauseChanged.Task;
                    }
                }

                if (pipelineChanged is not null)
                {
                    await pipelineChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (fileChange is null)
                {
                    return EmptyLease.Instance;
                }

                await WaitForFileChangeOrPauseAsync(fileChange, pauseChanged, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task WaitForFileChangeOrPauseAsync(
        Task fileChange, Task pauseChanged, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(fileChange, pauseChanged).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (ReferenceEquals(completed, fileChange))
        {
            await fileChange.ConfigureAwait(false);
        }
    }

    private sealed class EmptyLease : IAsyncDisposable
    {
        public static EmptyLease Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
