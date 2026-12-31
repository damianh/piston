// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Threading.Channels;
using Piston.Engine.Services;

namespace Piston.Engine.Scheduling;

/// <summary>Single-writer work scheduler with priority lanes and resource-aware dispatch.</summary>
public sealed class EngineScheduler : IAsyncDisposable
{
    private readonly SchedulerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<Command> _commands = Channel.CreateUnbounded<Command>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Dictionary<WorkId, Entry> _items = [];
    private readonly Dictionary<WorkId, WorkState> _terminalStates = [];
    private readonly Queue<WorkId> _terminalOrder = [];
    private readonly Dictionary<WorkId, WorkId> _aliases = [];
    private readonly Dictionary<AttachmentKey, Entry> _attachable = [];
    private readonly Dictionary<ResourceKey, ResourceUse> _resources = [];
    private readonly Dictionary<(WorkspaceId Workspace, string Group), int> _runningGroups = [];
    private readonly Dictionary<SourceWorkspace, SourceChangeHistory> _sourceChanges = [];
    private readonly List<Entry> _finished = [];
    private readonly List<(TaskCompletionSource<WorkResult> Completion, WorkResult Result)> _pendingCompletions = [];
    private readonly Task _loop;
    private readonly object _drainLock = new();
    private readonly bool[] _workerSlots;
    private readonly bool[] _expressSlots;
    private readonly bool[] _backgroundSlots;
    private TaskCompletionSource _drained = CompletedSignal();
    private QueueSnapshot _snapshot;
    private long _nextId;
    private long _order;
    private long _version;
    private long _epoch;
    private int _busyWorkers;
    private int _busyExpress;
    private int _busyBackground;
    private bool _paused;
    private bool _stopping;
    private int _disposed;

    /// <summary>Creates a scheduler.</summary>
    public EngineScheduler(SchedulerOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new SchedulerOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _workerSlots = new bool[_options.Workers];
        _expressSlots = new bool[_options.ExpressSlots];
        _backgroundSlots = new bool[_options.BackgroundWorkers];
        _snapshot = CreateSnapshot();
        _loop = RunLoopAsync();
    }

    /// <summary>Raised after a scheduler snapshot changes. Invoked on the scheduler loop.</summary>
    public event Action<QueueSnapshot>? Changed;

    /// <summary>Latest immutable queue snapshot.</summary>
    public QueueSnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Submits work and returns its completion handle.</summary>
    public WorkTicket Submit(WorkRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request.Workspace);
        ArgumentNullException.ThrowIfNull(request.Executor);
        ArgumentNullException.ThrowIfNull(request.Origin);
        ArgumentNullException.ThrowIfNull(request.DependsOn);
        ArgumentNullException.ThrowIfNull(request.Claims);
        if (request.ConcurrencyGroup is not null && request.ConcurrencyLimit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Concurrency limits must be positive.");
        }

        var id = new WorkId(Interlocked.Increment(ref _nextId));
        var completion = NewResultSignal();
        var ticket = new WorkTicket(id, completion.Task);
        var capturedRequest = request with
        {
            DependsOn = request.DependsOn.ToArray(),
            Claims = request.Claims.ToArray(),
            Origin = request.Origin with { ChangedFiles = request.Origin.ChangedFiles.ToArray() },
        };
        var entry = new Entry(id, Interlocked.Increment(ref _order), capturedRequest, completion, ticket);
        lock (_drainLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_drained.Task.IsCompleted)
            {
                _drained = NewSignal();
            }

            if (!_commands.Writer.TryWrite(new Submitted(entry)))
            {
                _ = _drained.TrySetResult();
                throw new ObjectDisposedException(nameof(EngineScheduler));
            }
        }

        return ticket;
    }

    /// <summary>Cancels an item and all of its dependents.</summary>
    public void Cancel(WorkId id, string? reason = null) => Post(new CancelItem(id, reason ?? "Cancelled."));

    /// <summary>Cancels a live item and reports whether it was still cancellable.</summary>
    public Task<bool> TryCancelAsync(
        WorkId id, string? reason = null, WorkCancellationOrigin origin = WorkCancellationOrigin.Internal)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(new CancelItem(id, reason ?? "Cancelled.", result, origin));
        return result.Task;
    }

    /// <summary>Marks an item as superseded and cancels its dependents.</summary>
    public void Supersede(WorkId id, WorkId? supersededBy = null) =>
        Post(new SupersedeItem(id, supersededBy));

    internal void InvalidateInputs(
        IWorkspace workspace, long generation, IReadOnlyList<string> paths, bool supersedeLive = true,
        bool invalidateAll = false) =>
        Post(new InputsChanged(SourceWorkspace.From(workspace), generation, paths.ToArray(), supersedeLive, invalidateAll));

    /// <summary>Moves a queued item to the front of the interactive lane.</summary>
    public void RunNext(WorkId id) => Post(new RunNextItem(id));

    internal void Note(WorkId id, string text) => Post(new NoteReported(id, text));

    internal void NoteIfActive(WorkId id, string text) => PostIfActive(new NoteReported(id, text));

    internal void MergeOriginFiles(WorkId id, IReadOnlyList<string> files) =>
        Post(new OriginFilesAdded(id, files.ToArray()));

    /// <summary>Promotes a queued item and reports whether it was still eligible.</summary>
    public Task<bool> TryRunNextAsync(WorkId id)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(new RunNextItem(id, result));
        return result.Task;
    }

    internal Task<bool> TryUpdateSharedDemandAsync(WorkId id, WorkLane lane, bool explicitDemand)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(new SharedDemandChanged(id, lane, explicitDemand, result));
        return result.Task;
    }

    internal void UpdateSharedDemand(WorkId id, WorkLane lane, bool explicitDemand) =>
        PostIfActive(new SharedDemandChanged(id, lane, explicitDemand, null));

    internal void AddAutomaticParent(WorkId id, WorkId parent) =>
        PostIfActive(new AutomaticParentChanged(id, parent, Add: true));

    internal void RemoveAutomaticParent(WorkId id, WorkId parent) =>
        PostIfActive(new AutomaticParentChanged(id, parent, Add: false));

    internal void CancelIfActive(WorkId id, string? reason = null) =>
        PostIfActive(new CancelItem(id, reason ?? "Cancelled."));

    /// <summary>Pauses or resumes automatic work.</summary>
    public void SetPaused(bool paused) => Post(new PauseChanged(paused));

    /// <summary>Starts a new epoch, cancelling old work and rejecting its late results.</summary>
    public void Reset() => Post(new ResetQueue());

    /// <summary>Completes when all work currently known to the scheduler is terminal.</summary>
    public Task WhenDrainedAsync()
    {
        lock (_drainLock)
        {
            return _drained.Task;
        }
    }

    /// <summary>Completes after all commands already posted have been applied.</summary>
    public async Task SettledAsync()
    {
        var signal = NewSignal();
        Post(new Barrier(signal));
        await signal.Task.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        TaskCompletionSource? signal = null;
        lock (_drainLock)
        {
            if (_disposed == 0)
            {
                _disposed = 1;
                signal = NewSignal();
                if (!_commands.Writer.TryWrite(new Shutdown(signal)))
                {
                    _ = signal.TrySetResult();
                }
            }
        }

        if (signal is not null)
        {
            await signal.Task.ConfigureAwait(false);
        }

        await _loop.ConfigureAwait(false);
    }

    private void Post(Command command)
    {
        lock (_drainLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (!_commands.Writer.TryWrite(command))
            {
                throw new ObjectDisposedException(nameof(EngineScheduler));
            }
        }
    }

    private void PostIfActive(Command command)
    {
        lock (_drainLock)
        {
            if (_disposed != 0)
            {
                return;
            }
            if (!_commands.Writer.TryWrite(command))
            {
                throw new ObjectDisposedException(nameof(EngineScheduler));
            }
        }
    }

    private async Task RunLoopAsync()
    {
        await foreach (var command in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            bool? actionResult = null;
            switch (command)
            {
                case Submitted submitted:
                    Add(submitted.Entry);
                    break;
                case CancelItem cancel:
                    actionResult = CancelCore(cancel.Id, cancel.Reason, cancel.Origin);
                    break;
                case SupersedeItem supersede:
                    SupersedeCore(supersede.Id, supersede.SupersededBy);
                    break;
                case InputsChanged changed:
                    ApplyInputsChanged(changed);
                    break;
                case RunNextItem runNext:
                    actionResult = RunNextCore(runNext.Id);
                    break;
                case SharedDemandChanged demand:
                    if (_items.TryGetValue(Resolve(demand.Id), out var entry)
                        && entry.Request.Kind is WorkKind.Plan or WorkKind.Discover or WorkKind.TestProject
                        && entry.Epoch == _epoch && CanCancel(entry))
                    {
                        entry.DirectLane = entry.RunNextOrder != 0 ? WorkLane.Interactive : demand.Lane;
                        entry.Request = entry.Request with
                        {
                            Automatic = entry.RunNextOrder == 0 && !demand.ExplicitDemand,
                        };
                        RefreshCoordinatedWork(entry);
                        actionResult = true;
                    }
                    else
                    {
                        actionResult = false;
                    }
                    break;
                case AutomaticParentChanged parent:
                    ChangeAutomaticParent(parent);
                    break;
                case PauseChanged pause:
                    SetPause(pause.Paused);
                    break;
                case ResetQueue:
                    ResetCore();
                    break;
                case ExternalWaiting waiting:
                    if (_items.TryGetValue(waiting.Id, out var waiter) && waiter.ExternalStarted && CanCancel(waiter))
                    {
                        if (waiter.ExternalWait is null)
                        {
                            AddEvent(waiter, waiting.Wait.Text);
                        }

                        waiter.ExternalWait = waiting.Wait;
                    }
                    break;
                case ExternalAcquired acquired:
                    ApplyExternalAcquired(acquired);
                    break;
                case ExternalReleased released:
                    ApplyExternalReleased(released);
                    break;
                case WorkCompleted completed:
                    Complete(completed);
                    break;
                case ProgressReported progress:
                    ApplyProgress(progress);
                    break;
                case NoteReported note:
                    ApplyNote(note);
                    break;
                case OriginFilesAdded origin:
                    ApplyOriginFiles(origin);
                    break;
                case Barrier:
                    break;
                case Shutdown:
                    ShutdownCore();
                    break;
            }

            var (started, externalAcquires) = Dispatch();
            PublishSnapshot();
            FlushCompletions();
            UpdateDrained();
            if (externalAcquires is not null)
            {
                foreach (var entry in externalAcquires)
                {
                    _ = Task.Run(() => AcquireExternalAsync(entry));
                }
            }
            if (started is not null)
            {
                foreach (var (entry, lease) in started)
                {
                    _ = Task.Run(() => ExecuteAsync(entry, lease));
                }
            }
            if (command is Barrier barrier)
            {
                _ = barrier.Signal.TrySetResult();
            }
            else if (command is CancelItem { Result: { } cancelResult })
            {
                _ = cancelResult.TrySetResult(actionResult == true);
            }
            else if (command is RunNextItem { Result: { } runNextResult })
            {
                _ = runNextResult.TrySetResult(actionResult == true);
            }
            else if (command is SharedDemandChanged { Result: { } demandResult })
            {
                _ = demandResult.TrySetResult(actionResult == true);
            }
            else if (command is Shutdown shutdown)
            {
                _ = shutdown.Signal.TrySetResult();
            }

            if (_stopping && IsDrained())
            {
                _ = _commands.Writer.TryComplete();
                return;
            }
        }
    }

    private void Add(Entry entry)
    {
        if (_stopping)
        {
            Finish(entry, WorkState.Cancelled, "Scheduler is shutting down.");
            return;
        }

        entry.Epoch = _epoch;
        entry.EnqueuedAt = _timeProvider.GetUtcNow();
        AddEvent(entry, "Enqueued");

        if (InputsAreStale(entry))
        {
            _items.Add(entry.Id, entry);
            Finish(entry, WorkState.Superseded, "Source inputs changed before work was admitted.");
            return;
        }

        if (entry.Attachment is { } key
            && _attachable.TryGetValue(key, out var existing)
            && CanCancel(existing)
            && existing.Epoch == _epoch)
        {
            entry.Ticket.Attached = true;
            _aliases.Add(entry.Id, existing.Id);
            existing.Aliases.Add(entry.Id);
            _ = existing.Completion.Task.ContinueWith(
                task => entry.Completion.TrySetResult(task.GetAwaiter().GetResult()),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            Promote(existing, entry.Request.Lane, explicitDemand: !entry.Request.Automatic);

            entry.Cancellation.Dispose();
            return;
        }

        entry.Request = entry.Request with
        {
            DependsOn = entry.Request.DependsOn.Select(Resolve).ToArray(),
        };
        _items.Add(entry.Id, entry);
        RefreshCoordinatedWork(entry);
        var pendingDependencies = new List<WorkId>();
        foreach (var dependency in entry.Request.DependsOn)
        {
            if (dependency == entry.Id)
            {
                Finish(entry, WorkState.Failed, "An item cannot depend on itself.");
                return;
            }

            if (!_items.TryGetValue(dependency, out var prerequisite))
            {
                if (!_terminalStates.TryGetValue(dependency, out var terminalState))
                {
                    Finish(entry, WorkState.Failed, $"Unknown dependency {dependency}.");
                    return;
                }

                if (terminalState != WorkState.Done)
                {
                    Finish(entry, WorkState.Cancelled, $"Dependency {dependency} did not complete successfully.");
                    return;
                }

                continue;
            }

            if (prerequisite.State == WorkState.Done)
            {
                continue;
            }

            if (IsTerminal(prerequisite.State))
            {
                Finish(entry, WorkState.Cancelled, $"Dependency {dependency} did not complete successfully.");
                return;
            }

            pendingDependencies.Add(dependency);
            _ = prerequisite.Dependents.Add(entry.Id);
            Promote(prerequisite, entry.Request.Lane, explicitDemand: !entry.Request.Automatic);
        }

        entry.Request = entry.Request with { DependsOn = pendingDependencies.ToArray() };
        if (entry.Attachment is { } attachKey)
        {
            _attachable[attachKey] = entry;
        }
    }

    private (List<(Entry Entry, IAsyncDisposable? Lease)>? Started, List<Entry>? ExternalAcquires) Dispatch()
    {
        List<(Entry Entry, IAsyncDisposable? Lease)>? started = null;
        List<Entry>? externalAcquires = null;
        bool? hasActiveForeground = null;
        RebalanceSlots(ref hasActiveForeground);
        var ordered = _items.Values
            .Where(item => !IsTerminal(item.State) && item.State is not WorkState.Running)
            .OrderBy(item => item.RunNextOrder == 0 ? 1 : 0)
            .ThenBy(item => item.RunNextOrder == 0 ? item.Request.Lane : WorkLane.Interactive)
            .ThenByDescending(item => item.RunNextOrder)
            .ThenByDescending(item => item.Request.FailedLastTime)
            .ThenBy(item => item.Order)
            .ToArray();

        var reservations = new Dictionary<ResourceKey, ResourceMode>();
        foreach (var entry in ordered)
        {
            if (IsTerminal(entry.State) || entry.CancellationRequested)
            {
                continue;
            }

            if (_paused && IsAutomatic(entry))
            {
                if (entry.ExternalStarted)
                {
                    entry.RequeueOnCompletion = true;
                    entry.CancelReason = "Paused.";
                    CancelWork(entry);
                }
                else
                {
                    BeginReleaseExternal(entry);
                    SetState(entry, WorkState.Held, "Paused.");
                }

                continue;
            }

            if (InputsAreStale(entry))
            {
                CancelTree(entry, WorkState.Superseded, "Source inputs changed before work could run.");
                if (hasActiveForeground == true
                    && (entry.Request.Lane != WorkLane.Background || entry.Dependents.Count > 0))
                {
                    hasActiveForeground = null;
                }

                continue;
            }

            if (entry.State == WorkState.Held)
            {
                SetState(entry, WorkState.Ready, null);
            }

            var dependencyState = DependenciesState(entry);
            if (dependencyState is { } waiting)
            {
                if (waiting.Failed is { } failed)
                {
                    CancelTree(entry, WorkState.Cancelled, $"Dependency {failed.Id} did not complete successfully.");
                    if (hasActiveForeground == true
                        && (entry.Request.Lane != WorkLane.Background || entry.Dependents.Count > 0))
                    {
                        hasActiveForeground = null;
                    }
                }
                else
                {
                    entry.WaitingOn = waiting.Pending!.Id;
                    SetState(entry, WorkState.WaitingForDependency, $"Waiting for {waiting.Pending!.Id}.");
                }

                continue;
            }

            if (HasReservedConflict(entry, reservations) || !CanAcquire(entry.Request.Claims))
            {
                SetState(entry, WorkState.WaitingForResource, ResourceDescription(entry, reservations));
                ReserveClaims(entry, reservations);
                continue;
            }

            if (IsConcurrencyGroupFull(entry))
            {
                if (entry.ExternalLease is not null)
                {
                    BeginReleaseExternal(entry);
                }
                SetState(entry, WorkState.WaitingForResource, "Waiting for concurrent work to finish.");
                ReserveClaims(entry, reservations);
                continue;
            }

            if (entry.Request.External is not null && !entry.ExternalAcquired)
            {
                if (!entry.ExternalStarted)
                {
                    if (entry.Request.NeedsWorker && !HasAvailableSlot(entry, ref hasActiveForeground))
                    {
                        SetState(entry, WorkState.Ready, "Waiting for a worker.");
                        ReserveClaims(entry, reservations);
                        continue;
                    }

                    entry.ExternalStarted = true;
                    externalAcquires ??= [];
                    externalAcquires.Add(entry);
                }

                var reason = entry.ExternalWait?.Text ?? entry.Request.External.Description;
                SetState(entry, reason is null ? WorkState.Ready : WorkState.WaitingForResource,
                    reason ?? "Checking external resources.", recordWait: entry.ExternalWait is null);

                ReserveClaims(entry, reservations);
                continue;
            }

            if (entry.Request.NeedsWorker && !TryAcquireSlot(entry, ref hasActiveForeground))
            {
                if (entry.ExternalLease is not null && FindPreemptibleBackground(entry, ref hasActiveForeground) is null)
                {
                    BeginReleaseExternal(entry);
                }

                SetState(entry, WorkState.Ready, "Waiting for a worker.");
                ReserveClaims(entry, reservations);
                continue;
            }

            Acquire(entry.Request.Claims);
            entry.ClaimsHeld = true;
            if (GroupKey(entry) is { } group)
            {
                _runningGroups[group] = _runningGroups.GetValueOrDefault(group) + 1;
                entry.GroupHeld = true;
            }
            started ??= [];
            started.Add(Start(entry));
        }

        PreemptBackgroundIfNeeded(ordered, ref hasActiveForeground);
        return (started, externalAcquires);
    }

    private async Task AcquireExternalAsync(Entry entry)
    {
        try
        {
            var lease = await entry.Request.External!.AcquireAsync(
                wait => _commands.Writer.TryWrite(new ExternalWaiting(entry.Id, wait)),
                entry.Cancellation.Token).ConfigureAwait(false);
            _ = _commands.Writer.TryWrite(new ExternalAcquired(entry.Id, entry.Epoch, lease, null));
        }
        catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested)
        {
            _ = _commands.Writer.TryWrite(new ExternalAcquired(entry.Id, entry.Epoch, null, null));
        }
        catch (Exception ex)
        {
            _ = _commands.Writer.TryWrite(new ExternalAcquired(entry.Id, entry.Epoch, null, ex));
        }
    }

    private void ApplyExternalAcquired(ExternalAcquired acquired)
    {
        if (!_items.TryGetValue(acquired.Id, out var entry))
        {
            _ = acquired.Lease?.DisposeAsync();
            return;
        }

        if (DeferWhileCancelling(entry, acquired))
        {
            return;
        }

        entry.ExternalStarted = false;
        entry.ExternalWait = null;
        if ((acquired.Epoch != _epoch || entry.Epoch != _epoch) && !entry.CancellationAccepted)
        {
            entry.ExternalLease = acquired.Lease;
            Finish(entry, WorkState.Superseded, "Result belongs to an earlier scheduler epoch.");
            return;
        }

        if (acquired.Error is not null)
        {
            Finish(entry, WorkState.Failed, $"{acquired.Error.GetType().Name}: {acquired.Error.Message}", acquired.Error);
            return;
        }

        if (entry.CancellationRequested)
        {
            entry.ExternalLease = acquired.Lease;
            if (entry.ExternalLease is not null)
            {
                BeginReleaseExternal(entry);
                return;
            }

            if (entry.RequeueOnCompletion)
            {
                Requeue(entry);
            }
            else
            {
                Finish(entry, entry.CancelState, entry.CancelReason ?? "Cancelled.");
            }

            return;
        }

        if (acquired.Lease is null)
        {
            var error = new InvalidOperationException("The external resource gate returned no lease.");
            Finish(entry, WorkState.Failed, error.Message, error);
            return;
        }

        entry.ExternalLease = acquired.Lease;
        entry.ExternalAcquired = true;
        SetState(entry, WorkState.Ready, null);
    }

    private (Entry Entry, IAsyncDisposable? Lease) Start(Entry entry)
    {
        entry.State = WorkState.Running;
        entry.WaitingText = null;
        entry.StartedAt ??= _timeProvider.GetUtcNow();
        AddEvent(entry, "Started");
        var lease = entry.ExternalLease;
        entry.ExternalLease = null;
        return (entry, lease);
    }

    private async Task ExecuteAsync(Entry entry, IAsyncDisposable? lease)
    {
        Exception? error = null;
        string? failureReason = null;
        try
        {
            var context = new WorkContext(
                entry.Id,
                entry.Request.Kind,
                entry.Request.Workspace,
                entry.Request.Attempt,
                (done, total) => _commands.Writer.TryWrite(new ProgressReported(entry.Id, done, total)),
                text => _commands.Writer.TryWrite(new NoteReported(entry.Id, text)),
                runNext: entry.RunNextOrder > 0,
                inputStamp: entry.Request.InputStamp);
            await entry.Request.Executor.ExecuteAsync(context, entry.Cancellation.Token).ConfigureAwait(false);
            failureReason = context.FailureReason;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        _ = _commands.Writer.TryWrite(new WorkCompleted(entry.Id, entry.Epoch, error, failureReason, lease));
    }

    private void Complete(WorkCompleted completed)
    {
        if (!_items.TryGetValue(completed.Id, out var entry) || DeferWhileCancelling(entry, completed))
        {
            return;
        }

        if (completed.Lease is { } lease)
        {
            entry.ReleasingExternalLease = true;
            _ = Task.Run(async () =>
            {
                var error = await DisposeLeaseAsync(lease).ConfigureAwait(false);
                _ = _commands.Writer.TryWrite(completed with { Lease = null, ReleaseError = error });
            });
            return;
        }

        entry.ReleasingExternalLease = false;
        Release(entry);
        if (completed.ReleaseError is { } releaseError)
        {
            Finish(entry, WorkState.Failed, $"Could not release external resources: {releaseError.Message}", releaseError);
        }
        else if ((entry.Epoch != _epoch || completed.Epoch != _epoch) && !entry.CancellationAccepted)
        {
            Finish(entry, WorkState.Superseded, "Result belongs to an earlier scheduler epoch.");
        }
        else if (entry.RequeueOnCompletion)
        {
            Requeue(entry);
        }
        else if (entry.CancellationRequested)
        {
            Finish(entry, entry.CancelState, entry.CancelReason ?? "Cancelled.");
        }
        else if (completed.Error is not null)
        {
            Finish(entry, WorkState.Failed, $"{completed.Error.GetType().Name}: {completed.Error.Message}", completed.Error);
        }
        else if (completed.FailureReason is { } failureReason)
        {
            Finish(entry, WorkState.Failed, failureReason);
        }
        else if (InputsAreStale(entry))
        {
            Finish(entry, WorkState.Superseded, "Source inputs changed before work completed.");
        }
        else
        {
            Finish(entry, WorkState.Done, null);
        }
    }

    private void Requeue(Entry entry)
    {
        entry.RequeueOnCompletion = false;
        entry.Cancellation.Dispose();
        entry.Cancellation = new CancellationTokenSource();
        entry.CancellationCallbacks = null;
        entry.ExternalAcquired = false;
        entry.ExternalStarted = false;
        entry.ExternalLease = null;
        entry.StartedAt = null;
        entry.Slot = -1;
        entry.CancelReason = null;
        if (_paused && IsAutomatic(entry))
        {
            SetState(entry, WorkState.Held, "Paused.");
        }
        else
        {
            SetState(entry, WorkState.Ready, "Preempted; returned to the queue.");
        }
    }

    private void ApplyProgress(ProgressReported progress)
    {
        if (!_items.TryGetValue(progress.Id, out var entry) || entry.State != WorkState.Running)
        {
            return;
        }

        entry.Progress = new WorkProgress(Math.Max(0, progress.Done), Math.Max(0, progress.Total));
    }

    private void ApplyNote(NoteReported note)
    {
        if (!_items.TryGetValue(note.Id, out var entry) || IsTerminal(entry.State))
        {
            return;
        }

        AddEvent(entry, note.Text);
    }

    private void ApplyOriginFiles(OriginFilesAdded origin)
    {
        if (_items.TryGetValue(origin.Id, out var entry) && !IsTerminal(entry.State))
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            entry.Request = entry.Request with
            {
                Origin = entry.Request.Origin with
                {
                    ChangedFiles = [.. entry.Request.Origin.ChangedFiles.Concat(origin.Files).Distinct(comparer)],
                },
            };
        }
    }

    private bool CancelCore(WorkId id, string reason, WorkCancellationOrigin origin)
    {
        if (_items.TryGetValue(Resolve(id), out var entry) && CanCancel(entry))
        {
            CancelTree(entry, WorkState.Cancelled, reason, origin);
            return true;
        }

        return false;
    }

    private void SupersedeCore(WorkId id, WorkId? supersededBy)
    {
        if (_items.TryGetValue(Resolve(id), out var entry) && CanCancel(entry))
        {
            entry.SupersededBy = supersededBy;
            CancelTree(entry, WorkState.Superseded, "Superseded by newer work.");
        }
    }

    private void ApplyInputsChanged(InputsChanged changed)
    {
        if (!_sourceChanges.TryGetValue(changed.Workspace, out var history))
        {
            history = new SourceChangeHistory();
            _sourceChanges.Add(changed.Workspace, history);
        }

        history.Record(changed.Generation, changed.Paths, changed.InvalidateAll);
        if (!changed.SupersedeLive)
        {
            return;
        }

        foreach (var entry in _items.Values.Where(entry =>
            SourceWorkspace.From(entry.Request.Workspace) == changed.Workspace
            && IsSourceWork(entry.Request.Kind)
            && CanCancel(entry)
            && SourceInputsChanged(entry, history, unknownIsStale: true)).ToArray())
        {
            CancelTree(entry, WorkState.Superseded, "Source inputs changed.");
        }
    }

    private bool InputsAreStale(Entry entry) =>
        IsSourceWork(entry.Request.Kind)
        && _sourceChanges.TryGetValue(SourceWorkspace.From(entry.Request.Workspace), out var history)
        && SourceInputsChanged(entry, history, unknownIsStale: false);

    private static bool SourceInputsChanged(Entry entry, SourceChangeHistory history, bool unknownIsStale) =>
        entry.Request.InputStamp is { } stamp ? history.ChangedSince(stamp)
        : entry.Request.InputGeneration is { } generation ? history.AnyChangeSince(generation)
        : unknownIsStale;

    private static bool IsSourceWork(WorkKind kind) =>
        kind is WorkKind.Discover or WorkKind.TestProject or WorkKind.MapCoverage;

    private void CancelTree(
        Entry entry, WorkState state, string reason, WorkCancellationOrigin origin = WorkCancellationOrigin.Internal)
    {
        if (!CanCancel(entry))
        {
            return;
        }

        entry.CancellationOrigin = origin;
        entry.CancellationAccepted = true;
        entry.Ticket.MarkCancellationAccepted(origin);
        if (origin == WorkCancellationOrigin.User)
        {
            AddEvent(entry, "Cancellation requested.");
        }

        RefreshCoordinatedChildren(entry.Id);
        foreach (var dependentId in entry.Dependents.ToArray())
        {
            if (_items.TryGetValue(dependentId, out var dependent))
            {
                CancelTree(dependent, WorkState.Cancelled, $"Dependency {entry.Id} was cancelled.", origin);
            }
        }

        if (entry.State == WorkState.Running || entry.ExternalStarted)
        {
            entry.RequeueOnCompletion = false;
            entry.CancelReason = reason;
            entry.CancelState = state;
            CancelWork(entry);
            return;
        }

        Finish(entry, state, reason);
    }

    private static bool CanCancel(Entry entry) =>
        !IsTerminal(entry.State) && entry.PendingResult is null
        && (!entry.CancellationRequested || entry.RequeueOnCompletion);

    // A late cancellation still changes the outcome, but callbacks must not race lease disposal.
    private static void CancelWork(Entry entry) =>
        entry.CancellationCallbacks ??= entry.ReleasingExternalLease
            ? Task.CompletedTask
            : ObserveCancellationAsync(entry.Id, entry.Cancellation.CancelAsync());

    private static async Task ObserveCancellationAsync(WorkId id, Task callbacks)
    {
        try
        {
            await callbacks.ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            var message = $"Cancellation callback failed for work {id}: {ex}";
            DiagnosticLog.Instance?.Write("Scheduler", message);
            System.Diagnostics.Trace.TraceError(message);
        }
    }

    private bool DeferWhileCancelling(Entry entry, Command completion)
    {
        if (entry.CancellationCallbacks is not { IsCompleted: false } callbacks)
        {
            return false;
        }

        _ = ResumeAfterCancellationAsync(callbacks, completion);
        return true;
    }

    private async Task ResumeAfterCancellationAsync(Task callbacks, Command completion)
    {
        await callbacks.ConfigureAwait(false);
        _ = _commands.Writer.TryWrite(completion);
    }

    private bool RunNextCore(WorkId id)
    {
        if (_items.TryGetValue(Resolve(id), out var entry) && CanCancel(entry) && entry.State != WorkState.Running)
        {
            entry.RunNextOrder = Interlocked.Increment(ref _order);
            Promote(entry, WorkLane.Interactive, explicitDemand: true);
            return true;
        }

        return false;
    }

    private void SetPause(bool paused)
    {
        if (_paused == paused)
        {
            return;
        }

        _paused = paused;
        foreach (var entry in _items.Values.Where(item => !IsTerminal(item.State)).ToArray())
        {
            if (entry.CancellationAccepted)
            {
                continue;
            }

            if (paused && IsAutomatic(entry))
            {
                PauseEntry(entry);
            }
            else if (!paused && entry.State == WorkState.Held)
            {
                SetState(entry, WorkState.Ready, null);
            }
        }
    }

    private bool IsAutomatic(Entry entry) =>
        entry.Request.Automatic && !entry.AutomaticParents.Keys.Any(id =>
            _items.TryGetValue(Resolve(id), out var parent)
            && IsActiveCoordinator(parent) && !parent.Request.Automatic);

    private bool IsActiveCoordinator(Entry entry) =>
        entry.Epoch == _epoch && !IsTerminal(entry.State) && !entry.CancellationAccepted;

    private void ChangeAutomaticParent(AutomaticParentChanged change)
    {
        if (!_items.TryGetValue(Resolve(change.Id), out var entry) || IsTerminal(entry.State))
        {
            return;
        }

        var parent = Resolve(change.Parent);
        if (change.Add)
        {
            entry.AutomaticParents[parent] = entry.AutomaticParents.GetValueOrDefault(parent) + 1;
        }
        else if (entry.AutomaticParents.TryGetValue(parent, out var count))
        {
            if (count == 1)
            {
                _ = entry.AutomaticParents.Remove(parent);
            }
            else
            {
                entry.AutomaticParents[parent] = count - 1;
            }
        }

        RefreshCoordinatedWork(entry);
    }

    private void RefreshCoordinatedWork(Entry entry, HashSet<WorkId>? visited = null)
    {
        visited ??= [];
        if (!visited.Add(entry.Id))
        {
            return;
        }

        var lane = entry.DirectLane;
        foreach (var parentId in entry.AutomaticParents.Keys)
        {
            if (_items.TryGetValue(Resolve(parentId), out var parent)
                && IsActiveCoordinator(parent) && (int)parent.Request.Lane < (int)lane)
            {
                lane = parent.Request.Lane;
            }
        }
        entry.Request = entry.Request with { Lane = lane };
        if (_paused && IsAutomatic(entry))
        {
            PauseEntry(entry);
        }

        RefreshCoordinatedChildren(entry.Id, visited);
    }

    private void RefreshCoordinatedChildren(WorkId parent, HashSet<WorkId>? visited = null)
    {
        foreach (var child in _items.Values.Where(item =>
            !IsTerminal(item.State) && item.AutomaticParents.ContainsKey(parent)).ToArray())
        {
            RefreshCoordinatedWork(child, visited);
        }
    }

    private void PauseEntry(Entry entry)
    {
        if (entry.CancellationAccepted)
        {
            return;
        }

        if (entry.State == WorkState.Running && entry.Request.ContinueOnPause)
        {
            return;
        }

        if (entry.State == WorkState.Running)
        {
            entry.RequeueOnCompletion = true;
            CancelWork(entry);
        }
        else if (entry.State != WorkState.Running && entry.ExternalStarted)
        {
            entry.RequeueOnCompletion = true;
            CancelWork(entry);
        }
        else if (entry.State != WorkState.Running)
        {
            BeginReleaseExternal(entry);
            SetState(entry, WorkState.Held, "Paused.");
        }
    }

    private void ResetCore()
    {
        _epoch++;
        foreach (var entry in _items.Values.Where(item => !IsTerminal(item.State)).ToArray())
        {
            if (entry.CancellationAccepted)
            {
                continue;
            }

            entry.CancelReason = "Scheduler reset.";
            entry.CancelState = WorkState.Superseded;
            entry.RequeueOnCompletion = false;
            if (entry.State == WorkState.Running || entry.ExternalStarted)
            {
                CancelWork(entry);
            }
            else
            {
                Finish(entry, WorkState.Superseded, "Scheduler reset.");
            }
        }
    }

    private void ShutdownCore()
    {
        _stopping = true;
        foreach (var entry in _items.Values.Where(item => !IsTerminal(item.State)).ToArray())
        {
            if (entry.CancellationAccepted)
            {
                continue;
            }

            entry.CancelReason = "Scheduler is shutting down.";
            entry.CancelState = WorkState.Cancelled;
            entry.RequeueOnCompletion = false;
            if (entry.State == WorkState.Running || entry.ExternalStarted)
            {
                CancelWork(entry);
            }
            else
            {
                Finish(entry, WorkState.Cancelled, entry.CancelReason);
            }
        }
    }

    private void Promote(Entry entry, WorkLane lane, bool explicitDemand)
    {
        var laneChanged = (int)lane < (int)entry.DirectLane;
        var demandChanged = explicitDemand && entry.Request.Automatic;
        if (!laneChanged && !demandChanged)
        {
            return;
        }

        entry.DirectLane = laneChanged ? lane : entry.DirectLane;
        entry.Request = entry.Request with { Automatic = entry.Request.Automatic && !explicitDemand };
        RefreshCoordinatedWork(entry);
        foreach (var dependencyId in entry.Request.DependsOn)
        {
            if (_items.TryGetValue(dependencyId, out var dependency))
            {
                Promote(dependency, lane, explicitDemand);
            }
        }
    }

    private bool TryAcquireSlot(Entry entry, ref bool? hasActiveForeground)
    {
        if (entry.Request.Lane == WorkLane.Interactive)
        {
            for (var index = 0; index < _expressSlots.Length; index++)
            {
                if (_expressSlots[index])
                {
                    continue;
                }

                _expressSlots[index] = true;
                _busyExpress++;
                entry.Slot = -index - 2;
                return true;
            }
        }

        for (var index = 0; index < _workerSlots.Length; index++)
        {
            if (_workerSlots[index])
            {
                continue;
            }

            _workerSlots[index] = true;
            _busyWorkers++;
            entry.Slot = index + 1;
            return true;
        }

        if (entry.Request.Lane == WorkLane.Background
            && _busyBackground < _backgroundSlots.Length
            && !GetHasActiveForegroundWork(ref hasActiveForeground))
        {
            for (var index = 0; index < _backgroundSlots.Length; index++)
            {
                if (_backgroundSlots[index])
                {
                    continue;
                }

                _backgroundSlots[index] = true;
                _busyBackground++;
                entry.Slot = _workerSlots.Length + index + 1;
                return true;
            }
        }

        return false;
    }

    private bool GetHasActiveForegroundWork(ref bool? cached) =>
        cached ??= HasActiveForegroundWork();

    private bool HasActiveForegroundWork() =>
        _items.Values.Any(item =>
            !IsTerminal(item.State)
            && item.Request.Lane != WorkLane.Background
            && item.Request.NeedsWorker
            && !item.CancellationRequested
            && !(_paused && IsAutomatic(item)));

    private void RebalanceSlots(ref bool? hasActiveForeground)
    {
        if (_expressSlots.Length > 0)
        {
            // A shared item can lose its interactive requester after it has started. Move its slot
            // without interrupting the executor; only background work may be preempted.
            foreach (var entry in _items.Values.Where(item =>
                item.State == WorkState.Running && item.Slot <= -2 && item.Request.Lane != WorkLane.Interactive))
            {
                var worker = Array.FindIndex(_workerSlots, occupied => !occupied);
                if (worker >= 0)
                {
                    _expressSlots[-entry.Slot - 2] = false;
                    _busyExpress--;
                    _workerSlots[worker] = true;
                    _busyWorkers++;
                    entry.Slot = worker + 1;
                }
                else if (_items.Values
                    .Where(item => item.State == WorkState.Running
                        && item.Slot > 0
                        && item.Request.Lane == WorkLane.Interactive
                        && (item.Slot <= _workerSlots.Length || !item.CancellationRequested))
                    .OrderBy(item => item.Slot > _workerSlots.Length ? 1 : 0)
                    .ThenBy(item => item.Order)
                    .FirstOrDefault() is { } interactive)
                {
                    (entry.Slot, interactive.Slot) = (interactive.Slot, entry.Slot);
                }
            }

            foreach (var entry in _items.Values.Where(item =>
                item.State == WorkState.Running && item.Slot > 0 && item.Slot <= _workerSlots.Length
                && item.Request.Lane == WorkLane.Interactive))
            {
                var express = Array.FindIndex(_expressSlots, occupied => !occupied);
                if (express < 0)
                {
                    break;
                }

                _workerSlots[entry.Slot - 1] = false;
                _busyWorkers--;
                _expressSlots[express] = true;
                _busyExpress++;
                entry.Slot = -express - 2;
            }
        }

        if (_busyBackground > 0)
        {
            foreach (var entry in _items.Values
                .Where(item => item.State == WorkState.Running
                    && item.Slot > _workerSlots.Length
                    && item.Request.Lane != WorkLane.Background
                    && !item.CancellationRequested)
                .OrderBy(item => item.Request.Lane)
                .ThenBy(item => item.Order))
            {
                if (entry.Request.Lane == WorkLane.Interactive
                    && Array.FindIndex(_expressSlots, occupied => !occupied) is var express and >= 0)
                {
                    _backgroundSlots[entry.Slot - _workerSlots.Length - 1] = false;
                    _busyBackground--;
                    _expressSlots[express] = true;
                    _busyExpress++;
                    entry.Slot = -express - 2;
                    continue;
                }

                var worker = Array.FindIndex(_workerSlots, occupied => !occupied);
                if (worker >= 0)
                {
                    _backgroundSlots[entry.Slot - _workerSlots.Length - 1] = false;
                    _busyBackground--;
                    _workerSlots[worker] = true;
                    _busyWorkers++;
                    entry.Slot = worker + 1;
                    continue;
                }

                if (_items.Values
                    .Where(item => item.State == WorkState.Running
                        && item.Slot > 0 && item.Slot <= _workerSlots.Length
                        && item.Request.Lane == WorkLane.Background)
                    .OrderByDescending(item => item.CancellationRequested)
                    .ThenByDescending(item => item.Order)
                    .FirstOrDefault() is { } background)
                {
                    (entry.Slot, background.Slot) = (background.Slot, entry.Slot);
                }
            }
        }

        if (_busyBackground > 0 && !GetHasActiveForegroundWork(ref hasActiveForeground))
        {
            foreach (var entry in _items.Values.Where(item =>
                item.State == WorkState.Running && item.Slot > _workerSlots.Length))
            {
                var worker = Array.FindIndex(_workerSlots, occupied => !occupied);
                if (worker < 0)
                {
                    break;
                }

                _backgroundSlots[entry.Slot - _workerSlots.Length - 1] = false;
                _busyBackground--;
                _workerSlots[worker] = true;
                _busyWorkers++;
                entry.Slot = worker + 1;
            }
        }
    }

    private bool HasAvailableSlot(Entry entry, ref bool? hasActiveForeground) =>
        _busyWorkers < _workerSlots.Length
        || entry.Request.Lane == WorkLane.Interactive && _busyExpress < _expressSlots.Length
        || entry.Request.Lane == WorkLane.Background
            && _busyBackground < _backgroundSlots.Length
            && !GetHasActiveForegroundWork(ref hasActiveForeground);

    private void PreemptBackgroundIfNeeded(IReadOnlyList<Entry> ordered, ref bool? hasActiveForeground)
    {
        if (_busyBackground > 0 && GetHasActiveForegroundWork(ref hasActiveForeground))
        {
            foreach (var extra in _items.Values
                .Where(entry => entry.State == WorkState.Running
                    && entry.Request.Lane == WorkLane.Background
                    && entry.Slot > _workerSlots.Length
                    && !entry.CancellationAccepted
                    && !entry.RequeueOnCompletion)
                .OrderByDescending(entry => entry.Order))
            {
                extra.RequeueOnCompletion = true;
                CancelWork(extra);
            }
        }

        foreach (var foreground in ordered)
        {
            if (IsTerminal(foreground.State)
                || foreground.State == WorkState.Running
                || foreground.Request.Lane == WorkLane.Background
                || foreground.CancellationRequested
                || _paused && IsAutomatic(foreground)
                || DependenciesState(foreground) is not null
                || foreground.Request.External is not null && !foreground.ExternalAcquired && foreground.ExternalStarted)
            {
                continue;
            }

            var background = FindPreemptibleBackground(foreground, ref hasActiveForeground);
            if (background is not null)
            {
                if (!background.RequeueOnCompletion)
                {
                    background.RequeueOnCompletion = true;
                    CancelWork(background);
                }

                return;
            }
        }
    }

    private Entry? FindPreemptibleBackground(Entry foreground, ref bool? hasActiveForeground)
    {
        var needsSlot = foreground.Request.NeedsWorker && !HasAvailableSlot(foreground, ref hasActiveForeground);
        var blockedGroup = IsConcurrencyGroupFull(foreground) ? GroupKey(foreground) : null;
        return _items.Values
            .Where(entry => entry.State == WorkState.Running
                && entry.Request.Lane == WorkLane.Background
                && !entry.CancellationAccepted
                && (needsSlot && entry.Slot > 0 && entry.Slot <= _workerSlots.Length
                    || ClaimsConflict(entry.Request.Claims, foreground.Request.Claims)
                    || blockedGroup is not null && GroupKey(entry) == blockedGroup))
            .OrderByDescending(entry => entry.Order)
            .FirstOrDefault();
    }

    private static bool ClaimsConflict(IReadOnlyList<ResourceClaim> left, IReadOnlyList<ResourceClaim> right) =>
        NormalizeClaims(left).Any(a => NormalizeClaims(right).Any(b =>
            a.Key == b.Key && ModesConflict(a.Mode, b.Mode)));

    private static bool ModesConflict(ResourceMode left, ResourceMode right) =>
        left == ResourceMode.Exclusive || right == ResourceMode.Exclusive || left != right;

    private bool CanAcquire(IReadOnlyList<ResourceClaim> claims)
    {
        foreach (var group in NormalizeClaims(claims))
        {
            if (!_resources.TryGetValue(group.Key, out var use))
            {
                continue;
            }

            if (ConflictsWithUse(group.Mode, use))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ConflictsWithUse(ResourceMode mode, ResourceUse use) =>
        use.Exclusive
        || mode == ResourceMode.Exclusive && (use.Shared > 0 || use.AlternateShared > 0)
        || mode == ResourceMode.Shared && use.AlternateShared > 0
        || mode == ResourceMode.AlternateShared && use.Shared > 0;

    private void Acquire(IReadOnlyList<ResourceClaim> claims)
    {
        foreach (var claim in NormalizeClaims(claims))
        {
            if (!_resources.TryGetValue(claim.Key, out var use))
            {
                use = new ResourceUse();
                _resources.Add(claim.Key, use);
            }

            if (claim.Mode == ResourceMode.Exclusive)
            {
                use.Exclusive = true;
            }
            else if (claim.Mode == ResourceMode.AlternateShared)
            {
                use.AlternateShared++;
            }
            else
            {
                use.Shared++;
            }
        }
    }

    private void Release(Entry entry)
    {
        if (entry.GroupHeld && GroupKey(entry) is { } group)
        {
            var remaining = _runningGroups[group] - 1;
            if (remaining == 0)
            {
                _ = _runningGroups.Remove(group);
            }
            else
            {
                _runningGroups[group] = remaining;
            }
            entry.GroupHeld = false;
        }

        if (entry.ClaimsHeld)
        {
            foreach (var claim in NormalizeClaims(entry.Request.Claims))
            {
                if (!_resources.TryGetValue(claim.Key, out var use))
                {
                    continue;
                }

                if (claim.Mode == ResourceMode.Exclusive)
                {
                    use.Exclusive = false;
                }
                else if (claim.Mode == ResourceMode.AlternateShared)
                {
                    use.AlternateShared--;
                }
                else
                {
                    use.Shared--;
                }

                if (!use.Exclusive && use.Shared == 0 && use.AlternateShared == 0)
                {
                    _ = _resources.Remove(claim.Key);
                }
            }

            entry.ClaimsHeld = false;
        }

        if (entry.Slot > _workerSlots.Length)
        {
            _backgroundSlots[entry.Slot - _workerSlots.Length - 1] = false;
            _busyBackground--;
        }
        else if (entry.Slot > 0)
        {
            _workerSlots[entry.Slot - 1] = false;
            _busyWorkers--;
        }
        else if (entry.Slot <= -2)
        {
            _expressSlots[-entry.Slot - 2] = false;
            _busyExpress--;
        }

        entry.Slot = -1;
    }

    private static (WorkspaceId Workspace, string Group)? GroupKey(Entry entry) =>
        entry.Request.ConcurrencyGroup is { } group ? (entry.Request.Workspace.Id, group) : null;

    private bool IsConcurrencyGroupFull(Entry entry) =>
        GroupKey(entry) is { } group && _runningGroups.GetValueOrDefault(group) >= entry.Request.ConcurrencyLimit
        && !(_paused && entry.RunNextOrder > 0 && entry.Request.RunNextBypassesConcurrencyLimitWhilePaused);

    private void BeginReleaseExternal(Entry entry)
    {
        if (entry.ExternalLease is not { } lease)
        {
            entry.ExternalAcquired = false;
            return;
        }

        entry.ExternalLease = null;
        entry.ExternalAcquired = false;
        entry.ExternalStarted = true;
        entry.ReleasingExternalLease = true;
        _ = Task.Run(() => ReleaseExternalAsync(entry.Id, lease));
    }

    private async Task ReleaseExternalAsync(WorkId id, IAsyncDisposable lease)
    {
        var error = await DisposeLeaseAsync(lease).ConfigureAwait(false);
        _ = _commands.Writer.TryWrite(new ExternalReleased(id, error));
    }

    private static async Task<Exception?> DisposeLeaseAsync(IAsyncDisposable lease)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private void ApplyExternalReleased(ExternalReleased released)
    {
        if (!_items.TryGetValue(released.Id, out var entry) || DeferWhileCancelling(entry, released))
        {
            return;
        }

        entry.ExternalStarted = false;
        entry.ReleasingExternalLease = false;
        if (released.Error is { } error)
        {
            Finish(entry, WorkState.Failed, $"Could not release external resources: {error.Message}", error);
        }
        else if (entry.Epoch != _epoch && !entry.CancellationAccepted)
        {
            Finish(entry, WorkState.Superseded, "Scheduler reset.");
        }
        else if (entry.PendingResult is { } pending)
        {
            entry.PendingResult = null;
            Finish(entry, pending.State, pending.Reason, pending.Error);
        }
        else if (entry.CancellationRequested)
        {
            if (entry.RequeueOnCompletion)
            {
                Requeue(entry);
            }
            else
            {
                Finish(entry, entry.CancelState, entry.CancelReason ?? "Cancelled.");
            }
        }
    }

    private string ResourceDescription(Entry entry, IReadOnlyDictionary<ResourceKey, ResourceMode> reservations)
    {
        var conflict = NormalizeClaims(entry.Request.Claims).FirstOrDefault(claim =>
            ReservationConflicts(claim, reservations)
            || _resources.TryGetValue(claim.Key, out var use) && ConflictsWithUse(claim.Mode, use));
        return conflict == default ? "Waiting for a worker or dependency." : $"Waiting for {conflict.Key.Name}.";
    }

    private static IEnumerable<ResourceClaim> NormalizeClaims(IEnumerable<ResourceClaim> claims) =>
        claims.GroupBy(claim => claim.Key)
            .Select(group => new ResourceClaim(
                group.Key,
                group.Select(claim => claim.Mode).Distinct().Take(2).ToArray() is [var mode]
                    ? mode : ResourceMode.Exclusive));

    private static bool HasReservedConflict(Entry entry, IReadOnlyDictionary<ResourceKey, ResourceMode> reservations) =>
        NormalizeClaims(entry.Request.Claims).Any(claim => ReservationConflicts(claim, reservations));

    private static bool ReservationConflicts(ResourceClaim claim, IReadOnlyDictionary<ResourceKey, ResourceMode> reservations) =>
        reservations.TryGetValue(claim.Key, out var mode)
        && ModesConflict(mode, claim.Mode);

    private static void ReserveClaims(Entry entry, IDictionary<ResourceKey, ResourceMode> reservations)
    {
        foreach (var claim in NormalizeClaims(entry.Request.Claims))
        {
            reservations[claim.Key] = reservations.TryGetValue(claim.Key, out var mode)
                && ModesConflict(mode, claim.Mode) ? ResourceMode.Exclusive : claim.Mode;
        }
    }

    private (Entry? Pending, Entry? Failed)? DependenciesState(Entry entry)
    {
        foreach (var dependencyId in entry.Request.DependsOn)
        {
            if (!_items.TryGetValue(dependencyId, out var dependency))
            {
                if (_terminalStates.TryGetValue(dependencyId, out var terminalState) && terminalState == WorkState.Done)
                {
                    continue;
                }

                return (null, entry);
            }

            if (dependency.State == WorkState.Done)
            {
                continue;
            }

            if (IsTerminal(dependency.State))
            {
                return (null, dependency);
            }

            return (dependency, null);
        }

        return null;
    }

    private void SetState(Entry entry, WorkState state, string? waitingText, bool recordWait = true)
    {
        if (entry.State == state && entry.WaitingText == waitingText)
        {
            return;
        }

        entry.State = state;
        entry.WaitingText = waitingText;
        if (state != WorkState.WaitingForDependency)
        {
            entry.WaitingOn = null;
        }

        if (recordWait && state is (WorkState.WaitingForDependency or WorkState.WaitingForResource or WorkState.Held))
        {
            AddEvent(entry, waitingText ?? state.ToString());
        }
    }

    private void Finish(Entry entry, WorkState state, string? reason, Exception? error = null)
    {
        if (IsTerminal(entry.State))
        {
            return;
        }

        if (entry.ExternalLease is not null || entry.ExternalStarted)
        {
            entry.PendingResult = new WorkResult(state, error, reason);
            BeginReleaseExternal(entry);
            return;
        }

        entry.State = state;
        entry.Reason = reason;
        entry.FinishedAt = _timeProvider.GetUtcNow();
        entry.WaitingText = null;
        RefreshCoordinatedChildren(entry.Id);
        AddEvent(entry, state.ToString());
        RememberTerminal(entry.Id, state);
        foreach (var alias in entry.Aliases)
        {
            _ = _aliases.Remove(alias);
            RememberTerminal(alias, state);
        }

        _pendingCompletions.Add((entry.Completion, new WorkResult(state, error, reason)
        {
            CancellationOrigin = entry.CancellationOrigin,
        }));
        entry.Cancellation.Dispose();
        if (entry.Attachment is { } key
            && _attachable.TryGetValue(key, out var attached)
            && ReferenceEquals(attached, entry))
        {
            _ = _attachable.Remove(key);
        }

        _finished.Add(entry);
        while (_finished.Count > _options.FinishedRetained)
        {
            var oldest = _finished[0];
            _finished.RemoveAt(0);
            _ = _items.Remove(oldest.Id);
            _finishedDropped++;
        }

        foreach (var dependentId in entry.Dependents)
        {
            if (_items.TryGetValue(dependentId, out var dependent) && !IsTerminal(dependent.State))
            {
                if (state == WorkState.Done)
                {
                    dependent.Request = dependent.Request with
                    {
                        DependsOn = dependent.Request.DependsOn.Where(id => id != entry.Id).ToArray(),
                    };
                }

                dependent.WaitingText = null;
            }
        }
    }

    private WorkId Resolve(WorkId id) => _aliases.TryGetValue(id, out var original) ? original : id;

    private void RememberTerminal(WorkId id, WorkState state)
    {
        _terminalStates.Add(id, state);
        _terminalOrder.Enqueue(id);
        while (_terminalOrder.Count > 4096)
        {
            _ = _terminalStates.Remove(_terminalOrder.Dequeue());
        }
    }

    private int _finishedDropped;

    private void AddEvent(Entry entry, string text)
    {
        entry.Events.Add(new QueueEvent(_timeProvider.GetUtcNow(), text));
        if (entry.Events.Count <= _options.TimelineCapacity)
        {
            return;
        }

        if (entry.Events.Count > 1)
        {
            entry.Events.RemoveAt(1);
        }

        entry.EventsDropped++;
    }

    private QueueSnapshot CreateSnapshot()
    {
        var active = _items.Values
            .Where(entry => !IsTerminal(entry.State))
            .OrderBy(entry => entry.State == WorkState.Running ? 0 : 1)
            .ThenBy(entry => entry.RunNextOrder == 0 ? 1 : 0)
            .ThenBy(entry => entry.RunNextOrder == 0 ? entry.Request.Lane : WorkLane.Interactive)
            .ThenByDescending(entry => entry.RunNextOrder)
            .ThenByDescending(entry => entry.Request.FailedLastTime)
            .ThenBy(entry => entry.Order);
        var finished = _finished.OrderByDescending(entry => entry.FinishedAt);
        var position = 0;
        var items = active.Concat(finished)
            .Select(entry => ToQueueItem(
                entry,
                entry.State is WorkState.Running or WorkState.Done or WorkState.Failed or WorkState.Cancelled or WorkState.Superseded
                    ? 0
                    : ++position))
            .ToArray();
        return new QueueSnapshot(
            _version,
            _epoch,
            new WorkerStats(
                _busyBackground > 0 ? _options.Workers + _options.BackgroundWorkers : _options.Workers,
                _busyWorkers + _busyBackground,
                _options.ExpressSlots,
                _busyExpress),
            _paused,
            Array.AsReadOnly(items),
            _finishedDropped);
    }

    private QueueItem ToQueueItem(Entry entry, int position)
    {
        var waitingFor = entry.State switch
        {
            WorkState.WaitingForDependency => new WaitingFor(entry.WaitingText ?? "Waiting for dependency.", entry.WaitingOn),
            WorkState.WaitingForResource or WorkState.Held => new WaitingFor(entry.WaitingText ?? "Waiting for resource."),
            _ => null,
        };
        if (waitingFor is not null && entry.ExternalWait is { } external)
        {
            waitingFor = waitingFor with { TestResources = external.TestResources };
        }

        return new QueueItem(
            entry.Id,
            entry.Request.Kind,
            entry.Request.Project,
            entry.Request.Framework,
            entry.State,
            IsTerminal(entry.State) ? 0 : position,
            entry.State == WorkState.Running ? entry.Slot > 0 ? entry.Slot : entry.Slot < -1 ? entry.Slot + 1 : 0 : null,
            entry.Request.Lane,
            entry.Request.Origin,
            entry.Request.Scope,
            entry.Request.Attempt,
            entry.Progress,
            entry.EnqueuedAt,
            entry.StartedAt,
            entry.FinishedAt,
            waitingFor,
            entry.SupersededBy,
            Array.AsReadOnly(entry.Events.ToArray()),
            entry.EventsDropped,
            entry.Reason)
        {
            InputStamp = entry.Request.InputStamp,
            IsCancelling = !IsTerminal(entry.State) && entry.Ticket.UserCancellationAccepted,
        };
    }

    private void PublishSnapshot()
    {
        _version++;
        var snapshot = CreateSnapshot() with { Version = _version };
        Volatile.Write(ref _snapshot, snapshot);
        if (Changed is { } changed)
        {
            foreach (Action<QueueSnapshot> handler in changed.GetInvocationList())
            {
                try
                {
                    handler(snapshot);
                }
                catch (Exception ex)
                {
                    var message = $"Queue snapshot subscriber failed: {ex}";
                    DiagnosticLog.Instance?.Write("Scheduler", message);
                    System.Diagnostics.Trace.TraceError(message);
                }
            }
        }
    }

    private void FlushCompletions()
    {
        if (_pendingCompletions.Count == 0)
        {
            return;
        }

        foreach (var (completion, result) in _pendingCompletions)
        {
            _ = completion.TrySetResult(result);
        }

        _pendingCompletions.Clear();
    }

    private bool IsDrained() => _items.Values.All(entry => IsTerminal(entry.State));

    private void UpdateDrained()
    {
        lock (_drainLock)
        {
            if (IsDrained() && !_commands.Reader.TryPeek(out _))
            {
                _ = _drained.TrySetResult();
            }
        }
    }

    private static bool IsTerminal(WorkState state) =>
        state is WorkState.Done or WorkState.Failed or WorkState.Cancelled or WorkState.Superseded;

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = NewSignal();
        _ = signal.TrySetResult();
        return signal;
    }

    private static TaskCompletionSource<WorkResult> NewResultSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private abstract record Command;
    private sealed record Submitted(Entry Entry) : Command;
    private sealed record CancelItem(
        WorkId Id, string Reason, TaskCompletionSource<bool>? Result = null,
        WorkCancellationOrigin Origin = WorkCancellationOrigin.Internal) : Command;
    private sealed record SupersedeItem(WorkId Id, WorkId? SupersededBy) : Command;
    private sealed record SharedDemandChanged(
        WorkId Id, WorkLane Lane, bool ExplicitDemand, TaskCompletionSource<bool>? Result) : Command;
    private sealed record AutomaticParentChanged(WorkId Id, WorkId Parent, bool Add) : Command;
    private sealed record InputsChanged(
        SourceWorkspace Workspace, long Generation, string[] Paths, bool SupersedeLive, bool InvalidateAll) : Command;
    private sealed record RunNextItem(WorkId Id, TaskCompletionSource<bool>? Result = null) : Command;
    private sealed record PauseChanged(bool Paused) : Command;
    private sealed record ResetQueue : Command;
    private sealed record ExternalWaiting(WorkId Id, WaitingFor Wait) : Command;
    private sealed record ExternalAcquired(WorkId Id, long Epoch, IAsyncDisposable? Lease, Exception? Error) : Command;
    private sealed record ExternalReleased(WorkId Id, Exception? Error) : Command;
    private sealed record WorkCompleted(
        WorkId Id, long Epoch, Exception? Error, string? FailureReason, IAsyncDisposable? Lease, Exception? ReleaseError = null) : Command;
    private sealed record ProgressReported(WorkId Id, int Done, int Total) : Command;
    private sealed record NoteReported(WorkId Id, string Text) : Command;
    private sealed record OriginFilesAdded(WorkId Id, string[] Files) : Command;
    private sealed record Barrier(TaskCompletionSource Signal) : Command;
    private sealed record Shutdown(TaskCompletionSource Signal) : Command;

    private sealed class ResourceUse
    {
        public int Shared { get; set; }
        public int AlternateShared { get; set; }
        public bool Exclusive { get; set; }
    }

    private readonly record struct AttachmentKey(
        WorkspaceId Workspace, string OutputIdentity, long Generation, WorkKind Kind, string Key, WorkInputStamp? Inputs);

    private readonly record struct SourceWorkspace(WorkspaceId Id, string OutputIdentity, long Generation)
    {
        public static SourceWorkspace From(IWorkspace workspace) =>
            new(workspace.Id, workspace.OutputIdentity, workspace.Generation);
    }

    private sealed class Entry(
        WorkId id,
        long order,
        WorkRequest request,
        TaskCompletionSource<WorkResult> completion,
        WorkTicket ticket)
    {
        public WorkId Id { get; } = id;
        public long Order { get; } = order;
        public WorkRequest Request { get; set; } = request;
        public WorkLane DirectLane { get; set; } = request.Lane;
        public AttachmentKey? Attachment { get; } = request.AttachKey is { Length: > 0 } key
            ? new AttachmentKey(request.Workspace.Id, request.Workspace.OutputIdentity,
                request.Workspace.Generation, request.Kind, key, request.InputStamp)
            : null;
        public TaskCompletionSource<WorkResult> Completion { get; } = completion;
        public WorkTicket Ticket { get; } = ticket;
        public HashSet<WorkId> Dependents { get; } = [];
        public Dictionary<WorkId, int> AutomaticParents { get; } = request.AutomaticParent is { } parent
            ? new Dictionary<WorkId, int> { [parent] = 1 }
            : [];
        public List<WorkId> Aliases { get; } = [];
        public List<QueueEvent> Events { get; } = [];
        public CancellationTokenSource Cancellation { get; set; } = new();
        public Task? CancellationCallbacks { get; set; }
        public bool CancellationRequested => CancellationCallbacks is not null;
        public WorkState State { get; set; } = WorkState.Ready;
        public DateTimeOffset EnqueuedAt { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public WorkProgress? Progress { get; set; }
        public string? WaitingText { get; set; }
        public WaitingFor? ExternalWait { get; set; }
        public WorkId? WaitingOn { get; set; }
        public string? Reason { get; set; }
        public WorkId? SupersededBy { get; set; }
        public IAsyncDisposable? ExternalLease { get; set; }
        public WorkResult? PendingResult { get; set; }
        public bool ExternalAcquired { get; set; }
        public bool ExternalStarted { get; set; }
        public bool ReleasingExternalLease { get; set; }
        public bool ClaimsHeld { get; set; }
        public bool GroupHeld { get; set; }
        public bool RequeueOnCompletion { get; set; }
        public bool CancellationAccepted { get; set; }
        public WorkState CancelState { get; set; } = WorkState.Cancelled;
        public string? CancelReason { get; set; }
        public WorkCancellationOrigin CancellationOrigin { get; set; }
        public long Epoch { get; set; }
        public long RunNextOrder { get; set; }
        public int Slot { get; set; } = -1;
        public int EventsDropped { get; set; }
    }
}
