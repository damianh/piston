// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

public sealed partial class PistonOrchestrator
{
    // Guarded by _lifecycleLock.
    private bool _paused;
    private TaskCompletionSource _pauseChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Changes seen while paused, latest per path with the file-change generation that saw it; guarded by _lifecycleLock.
    private readonly Dictionary<string, (FileChangeEvent Change, long Generation)> _pausedChanges = new(PathComparer);

    // A startup run was requested and no full-scope Startup or Forced run has completed since; guarded by _lifecycleLock.
    private bool _startupRunPending;

    // A startup run has not yet completed its project scope; guarded by _lifecycleLock.
    private bool _startupProjectsPending;
    private IReadOnlySet<string>? _unfinishedStartupProjects;

    /// <summary>Whether automatic processing is paused.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _paused;
            }
        }
    }

    /// <summary>Pauses automatic scheduler work and lets explicitly requested work continue.</summary>
    public void Pause()
    {
        lock (_lifecycleLock)
        {
            if (_paused || _disposed || _stopping)
            {
                return;
            }

            _paused = true;
            SignalPauseChangedLocked();
            SignalPipelineChangedLocked();
            _scheduler?.SetPaused(true);
            if (_scheduler is null)
            {
                CancelBackfill();
            }
            PublishPauseState();
        }

        DiagnosticLog.Instance?.Write("Orchestrator", "Processing paused.");
        _state.NotifyChanged();
    }

    /// <summary>Resumes automatic processing and schedules queued file changes after active work drains.</summary>
    public void Resume()
    {
        FileChangeBatch? batch = null;
        var rerunStartup = false;
        RegisteredRun? registration = null;
        Task? deferred = null;
        var solutionPath = _solutionPath;
        lock (_lifecycleLock)
        {
            if (!_paused || _disposed || _stopping)
            {
                return;
            }

            _paused = false;
            SignalPauseChangedLocked();
            SignalPipelineChangedLocked();
            _scheduler?.SetPaused(false);
            if (_queuedFileChange is { } queued)
            {
                _ = DropUserCancelledPausedChangesLocked(queued);
            }
            if (_queuedStartup is { } startup)
            {
                DropUserCancelledStartupLocked(startup);
            }
            if (_activePipelines > 0 && (_startupRunPending || _pausedChanges.Count > 0)
                && !HasQueuedFileChangeLocked() && !HasQueuedStartupLocked())
            {
                deferred = _pipelinesDrained!.Task;
            }
            else
            {
                (batch, rerunStartup, registration) = PrepareResumeLocked(solutionPath);
            }

            PublishPauseState();
        }

        if (deferred is not null)
        {
            _ = ResumeAfterActivePipelineAsync(deferred, solutionPath);
        }

        StartResumedPipeline(solutionPath, batch, rerunStartup, registration);
    }

    // Caller holds _lifecycleLock.
    private void SignalPauseChangedLocked()
    {
        var previous = _pauseChanged;
        _pauseChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = previous.TrySetResult();
    }

    // Caller holds _lifecycleLock.
    private (FileChangeBatch? Batch, bool RerunStartup, RegisteredRun? Registration) PrepareResumeLocked(string? solutionPath)
    {
        FileChangeBatch? batch = null;
        var rerunStartup = false;
        RegisteredRun? registration = null;
        var generation = 0L;
        var resetting = _resetCompletion is not null;
        if (!resetting && HasQueuedFileChangeLocked())
        {
            // The queued run includes all pending changes when it starts.
            _pausedChanges.Clear();
        }
        else if (!resetting && _pausedChanges.Count > 0)
        {
            generation = _pausedChanges.Values.Max(c => c.Generation);
            var changes = _pausedChanges.Values.Select(c => c.Change).OrderBy(c => c.Timestamp).ToList();
            _pausedChanges.Clear();
            batch = new FileChangeBatch(changes, changes[^1].Timestamp);
        }
        else if (!resetting && _startupRunPending && !HasQueuedStartupLocked())
        {
            rerunStartup = true;
        }
        else if (!resetting && !HasQueuedStartupLocked() && _activePipelines == 0 && _backfillTicket is null)
        {
            ScheduleBackfill();
        }

        if ((rerunStartup || batch is not null) && solutionPath is not null && !_disposed)
        {
            if (_scheduler is not null && _workspace is not null)
            {
                if (rerunStartup)
                {
                    QueueStartupLocked(solutionPath);
                }
                else if (batch is not null)
                {
                    QueueFileChangeLocked(solutionPath, batch, generation);
                }
            }
            else
            {
                registration = RegisterRunLocked(batch, rerunStartup ? TestRunTrigger.Startup : TestRunTrigger.FileChange);
            }
        }

        return (batch, rerunStartup, registration);
    }

    private async Task ResumeAfterActivePipelineAsync(Task drained, string? solutionPath)
    {
        while (true)
        {
            await drained.ConfigureAwait(false);
            (FileChangeBatch? batch, bool rerunStartup, RegisteredRun? registration) resume;
            lock (_lifecycleLock)
            {
                if (_paused || _disposed || _stopping || _resetCompletion is not null)
                {
                    return;
                }

                if (_activePipelines > 0)
                {
                    drained = _pipelinesDrained!.Task;
                    continue;
                }

                resume = PrepareResumeLocked(solutionPath);
                PublishPauseState();
            }

            StartResumedPipeline(solutionPath, resume.batch, resume.rerunStartup, resume.registration);
            return;
        }
    }

    private void StartResumedPipeline(
        string? solutionPath, FileChangeBatch? batch, bool rerunStartup, RegisteredRun? registration)
    {
        DiagnosticLog.Instance?.Write("Orchestrator",
            rerunStartup ? "Processing resumed; retrying the startup run."
            : batch is null ? "Processing resumed."
            : $"Processing resumed with {batch.Changes.Count} queued change(s).");
        _state.NotifyChanged();
        if (registration is not null)
        {
            _ = RunTrackedAsync(solutionPath!, batch, registration, null);
        }
    }

    // Queues a file change while paused; returns false when not paused. Caller holds _lifecycleLock.
    private bool TryQueuePausedChangeLocked(FileChangeBatch batch)
    {
        if (!_paused)
        {
            return false;
        }

        lock (_pendingChangesLock)
        {
            foreach (var change in batch.Changes)
            {
                if (_pendingChanges.TryGetValue(change.FilePath, out var pending)
                    && (!_pausedChanges.TryGetValue(change.FilePath, out var existing) || existing.Generation < pending.Generation))
                {
                    _pausedChanges[change.FilePath] = pending;
                }
            }
        }

        PublishPauseState();
        return true;
    }

    // Caller holds _lifecycleLock.
    private bool DropUserCancelledPausedChangesLocked(QueuedFileChange queued)
    {
        if (!queued.Ticket.UserCancellationAccepted)
        {
            return false;
        }

        var changed = false;
        foreach (var path in _pausedChanges.Where(c => c.Value.Generation <= queued.Generation)
            .Select(c => c.Key).ToList())
        {
            changed |= _pausedChanges.Remove(path);
        }
        if (changed)
        {
            PublishPauseState();
        }
        return changed;
    }

    // A completed full run or file-change run covered paused changes it analysed.
    private void DropPausedChangesCoveredBy(TestRunRecord run, long changeGenerationAtStart, long? testedThroughGeneration)
    {
        if (run.Status != TestRunStatus.Completed
            || (!run.IsFullScope && (run.Trigger != TestRunTrigger.FileChange || testedThroughGeneration is null)))
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (run.ResetGeneration != _resetGeneration)
            {
                return;
            }

            if (run.IsFullScope)
            {
                _startupRunPending = false;
            }
            var covered = run.IsFullScope ? changeGenerationAtStart : testedThroughGeneration!.Value;
            foreach (var path in _pausedChanges.Where(c => c.Value.Generation <= covered).Select(c => c.Key).ToList())
            {
                _ = _pausedChanges.Remove(path);
            }

            if (!HasUnprocessedChanges() && HasQueuedFileChangeLocked())
            {
                _queuedFileChange!.CoveredBy = run;
                _scheduler!.CancelIfActive(_queuedFileChange.Ticket.Id, "The changes were covered by another run.");
            }
            PublishPauseState();
        }

        _state.NotifyChanged();
    }

    // Caller holds _lifecycleLock.
    private void PublishPauseState() => _state.UpdateSnapshot(snapshot => snapshot with
    {
        IsPaused = _paused,
        PausedChangeCount = _pausedChanges.Count,
        HasInterruptedRun = false,
    });
}
