// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Scheduling;

/// <summary>Kinds of work the engine can schedule.</summary>
public enum WorkKind
{
    LoadGraph,
    Plan,
    Build,
    Discover,
    TestProject,
    MapCoverage,
    Publish,
}

/// <summary>Priority lanes, ordered from highest to lowest priority.</summary>
public enum WorkLane
{
    Interactive,
    Bulk,
    Background,
}

/// <summary>Lifecycle state of a queued work item.</summary>
public enum WorkState
{
    Ready,
    Running,
    WaitingForDependency,
    WaitingForResource,
    Held,
    Done,
    Failed,
    Cancelled,
    Superseded,
}

/// <summary>Who requested cancellation of a work item.</summary>
public enum WorkCancellationOrigin
{
    Internal,
    User,
}

/// <summary>How an item uses a named resource.</summary>
public enum ResourceMode
{
    Shared,
    Exclusive,
    /// <summary>Shares with this mode, but conflicts with ordinary shared and exclusive claims.</summary>
    AlternateShared,
}

/// <summary>Stable identity for a work item.</summary>
public readonly record struct WorkId(long Value)
{
    /// <inheritdoc />
    public override string ToString() => $"Q-{Value}";
}

/// <summary>Identifies a workspace and its output namespace.</summary>
public readonly record struct WorkspaceId(string Value);

/// <summary>A workspace whose outputs can be isolated from other workspaces.</summary>
public interface IWorkspace
{
    /// <summary>Stable workspace identifier.</summary>
    WorkspaceId Id { get; }

    /// <summary>Workspace root directory.</summary>
    string Root { get; }

    /// <summary>Solution file path.</summary>
    string SolutionPath { get; }

    /// <summary>Identity used to coordinate access to build outputs.</summary>
    string OutputIdentity { get; }

    /// <summary>Input generation represented by this workspace.</summary>
    long Generation { get; }
}

/// <summary>The current in-place workspace.</summary>
public sealed record InPlaceWorkspace(
    WorkspaceId Id,
    string Root,
    string SolutionPath,
    string OutputIdentity,
    long Generation) : IWorkspace;

/// <summary>A named resource within a workspace.</summary>
public readonly record struct ResourceKey(WorkspaceId Workspace, string Name)
{
    /// <summary>Gets the workspace-wide build output barrier.</summary>
    public static ResourceKey WorkspaceOutputs(IWorkspace workspace) =>
        new(workspace.Id, $"workspace-outputs:{workspace.OutputIdentity}");

    /// <summary>Gets the barrier between ordinary tests and in-place coverage instrumentation.</summary>
    public static ResourceKey InstrumentedOutputs(IWorkspace workspace) =>
        new(workspace.Id, $"instrumented-outputs:{workspace.OutputIdentity}");

    /// <summary>Gets the shared output resource for a project.</summary>
    public static ResourceKey Outputs(IWorkspace workspace, string project) =>
        new(workspace.Id, $"outputs:{workspace.OutputIdentity}:{project}");

    internal static ResourceKey TestExecution(IWorkspace workspace, string project)
    {
        var path = PathNormalizer.GetFullPath(project, workspace.Root);
        return new(workspace.Id, $"test-execution:{workspace.OutputIdentity}:{WorktreeIdentity.CanonicalizePath(path)}");
    }

    internal static ResourceKey UnknownBackfillOutputs(IWorkspace workspace) =>
        new(workspace.Id, $"backfill-unknown-outputs:{workspace.OutputIdentity}");

    /// <summary>Gets the exclusive coverage-store resource.</summary>
    public static ResourceKey CoverageStore(IWorkspace workspace) =>
        new(workspace.Id, $"coverage:{workspace.OutputIdentity}");
}

/// <summary>A resource requested by a work item.</summary>
public readonly record struct ResourceClaim(ResourceKey Key, ResourceMode Mode);

/// <summary>Origin metadata shown with queued work.</summary>
public sealed record WorkOrigin(string? Trigger, IReadOnlyList<string> ChangedFiles, string? RunId)
{
    /// <summary>No specific origin.</summary>
    public static WorkOrigin None { get; } = new(null, [], null);
}

/// <summary>Source inputs captured before work was planned; they must be rechecked before accepting a result.</summary>
public sealed record WorkInputStamp(SourceInputScope Scope, SourceFingerprint Fingerprint, long Generation)
{
    /// <inheritdoc />
    public bool Equals(WorkInputStamp? other) =>
        ReferenceEquals(this, other)
        || other is not null && Generation == other.Generation && Fingerprint == other.Fingerprint
            && Scope.HasSameInputs(other.Scope);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Fingerprint, Generation);
}

/// <summary>Execution contract for scheduled work.</summary>
public interface IWorkExecutor
{
    /// <summary>Executes one work item.</summary>
    Task ExecuteAsync(WorkContext context, CancellationToken cancellationToken);
}

/// <summary>External machine resources that must be acquired before taking a worker slot.</summary>
public interface IExternalResources
{
    /// <summary>Initial waiting reason, or null when acquisition must confirm that the item is blocked.</summary>
    string? Description { get; }

    /// <summary>Acquires the external resources and returns a lease. Reports concrete blockers, when known.</summary>
    ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken);
}

/// <summary>Describes a unit of work submitted to the scheduler.</summary>
public sealed record WorkRequest(WorkKind Kind, WorkLane Lane, IWorkspace Workspace, IWorkExecutor Executor)
{
    /// <summary>Optional test project path.</summary>
    public string? Project { get; init; }

    /// <summary>Optional target framework.</summary>
    public string? Framework { get; init; }

    /// <summary>Optional selection or filter.</summary>
    public string? Scope { get; init; }

    /// <summary>Origin of this request.</summary>
    public WorkOrigin Origin { get; init; } = WorkOrigin.None;

    /// <summary>The captured inputs of this work, or null when they could not be established.</summary>
    public WorkInputStamp? InputStamp { get; init; }

    internal long? InputGeneration { get; init; }

    /// <summary>Attempt number, starting at zero.</summary>
    public int Attempt { get; init; }

    /// <summary>Whether this item consumes a scheduler worker slot.</summary>
    public bool NeedsWorker { get; init; } = true;

    /// <summary>Whether pause should hold this item.</summary>
    public bool Automatic { get; init; }

    // A running coordinator can remain alive while its independently scheduled work is held.
    internal bool ContinueOnPause { get; init; }

    // Coordinator demand keeps automatic child work runnable and supplies its priority.
    internal WorkId? AutomaticParent { get; init; }

    /// <summary>Whether this item failed in the previous run.</summary>
    public bool FailedLastTime { get; init; }

    internal string? ConcurrencyGroup { get; init; }

    internal int ConcurrencyLimit { get; init; } = 1;

    internal bool RunNextBypassesConcurrencyLimitWhilePaused { get; init; }

    /// <summary>Prerequisite item identifiers.</summary>
    public IReadOnlyList<WorkId> DependsOn { get; init; } = [];

    /// <summary>Resources acquired atomically before execution.</summary>
    public IReadOnlyList<ResourceClaim> Claims { get; init; } = [];

    /// <summary>
    /// Key identifying equivalent inputs and execution options. Attachments are also scoped to the work kind
    /// and workspace identity, output identity, generation and input stamp. The key must still identify all
    /// execution options; when no <see cref="InputStamp"/> is supplied it must include a trustworthy input stamp.
    /// </summary>
    public string? AttachKey { get; init; }

    /// <summary>External resource gate acquired before a worker slot.</summary>
    public IExternalResources? External { get; init; }
}

/// <summary>Execution context supplied to a work executor.</summary>
public sealed class WorkContext(
    WorkId id,
    WorkKind kind,
    IWorkspace workspace,
    int attempt,
    Action<int, int> reportProgress,
    Action<string> note,
    bool runNext = false,
    WorkInputStamp? inputStamp = null)
{
    /// <summary>Work item identity.</summary>
    public WorkId Id { get; } = id;

    /// <summary>Kind of work.</summary>
    public WorkKind Kind { get; } = kind;

    /// <summary>Workspace used by this work.</summary>
    public IWorkspace Workspace { get; } = workspace;

    /// <summary>Attempt number, starting at zero.</summary>
    public int Attempt { get; } = attempt;

    /// <summary>Whether this item was explicitly moved to the front of the queue.</summary>
    public bool RunNext { get; } = runNext;

    /// <summary>Inputs captured for this item, or null when their identity is unknown.</summary>
    public WorkInputStamp? InputStamp { get; } = inputStamp;

    private string? _failureReason;

    internal string? FailureReason => Volatile.Read(ref _failureReason);

    internal void ReportFailure(string reason) => Volatile.Write(ref _failureReason, reason);

    /// <summary>Reports bounded progress.</summary>
    public void ReportProgress(int done, int total) => reportProgress(done, total);

    /// <summary>Adds an item timeline note.</summary>
    public void Note(string text) => note(text);
}

/// <summary>Completion result for a work item.</summary>
public sealed record WorkResult(WorkState State, Exception? Error = null, string? Reason = null)
{
    /// <summary>The origin of a cancellation accepted for this work item.</summary>
    public WorkCancellationOrigin CancellationOrigin { get; init; }
}

/// <summary>A handle returned when work is submitted.</summary>
public sealed class WorkTicket(WorkId id, Task<WorkResult> completion)
{
    private int _cancellationAccepted;

    /// <summary>Stable identity of this submission, including submissions attached to existing work.</summary>
    public WorkId Id { get; } = id;

    /// <summary>True when this request attached to equivalent existing work, after the scheduler processes the submission.</summary>
    public bool Attached { get; internal set; }

    /// <summary>Completes when the work reaches a terminal state.</summary>
    public Task<WorkResult> Completion { get; } = completion;

    internal bool CancellationAccepted => Volatile.Read(ref _cancellationAccepted) != 0;

    internal bool UserCancellationAccepted => Volatile.Read(ref _cancellationAccepted) == 2;

    internal void MarkCancellationAccepted(WorkCancellationOrigin origin) =>
        Volatile.Write(ref _cancellationAccepted, origin == WorkCancellationOrigin.User ? 2 : 1);
}

/// <summary>Worker pool and retention configuration.</summary>
public sealed record SchedulerOptions
{
    /// <summary>Creates scheduler options.</summary>
    public SchedulerOptions(
        int workers = 1,
        int expressSlots = 1,
        int finishedRetained = 30,
        int timelineCapacity = 20,
        int backgroundWorkers = 0)
    {
        if (workers < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(workers), "At least one worker is required.");
        }

        if (expressSlots < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expressSlots), "Express slots cannot be negative.");
        }

        if (finishedRetained < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(finishedRetained), "Finished retention cannot be negative.");
        }

        if (timelineCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineCapacity), "Timeline capacity must be positive.");
        }

        if (backgroundWorkers < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(backgroundWorkers), "Background workers cannot be negative.");
        }

        Workers = workers;
        ExpressSlots = expressSlots;
        FinishedRetained = finishedRetained;
        TimelineCapacity = timelineCapacity;
        BackgroundWorkers = backgroundWorkers;
    }

    /// <summary>Normal worker count.</summary>
    public int Workers { get; }

    /// <summary>Additional slots available only to interactive work.</summary>
    public int ExpressSlots { get; }

    /// <summary>Additional slots available only to background work while no foreground work is active.</summary>
    public int BackgroundWorkers { get; }

    /// <summary>Maximum retained terminal items.</summary>
    public int FinishedRetained { get; }

    /// <summary>Maximum retained timeline events per item.</summary>
    public int TimelineCapacity { get; }
}

/// <summary>Progress for a work item.</summary>
public sealed record WorkProgress(int Done, int Total);

/// <summary>Reason an item is waiting.</summary>
public sealed record WaitingFor(string Text, WorkId? Item = null)
{
    public TestResourceWait? TestResources { get; init; }
}

/// <summary>One timestamped item timeline entry.</summary>
public sealed record QueueEvent(DateTimeOffset At, string Text);

/// <summary>Immutable view of a queued item.</summary>
public sealed record QueueItem(
    WorkId Id,
    WorkKind Kind,
    string? Project,
    string? Framework,
    WorkState State,
    int Position,
    int? Worker,
    WorkLane Lane,
    WorkOrigin Origin,
    string? Scope,
    int Attempt,
    WorkProgress? Progress,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    WaitingFor? WaitingFor,
    WorkId? SupersededBy,
    IReadOnlyList<QueueEvent> Events,
    int EventsDropped,
    string? Reason)
{
    /// <summary>The inputs captured for this item, not a guarantee that they are still current.</summary>
    public WorkInputStamp? InputStamp { get; init; }

    /// <summary>A user cancellation was accepted and the item has not finished yet.</summary>
    public bool IsCancelling { get; init; }
}

/// <summary>Counts currently available and occupied worker capacity.</summary>
public sealed record WorkerStats(int Total, int Busy, int Express, int ExpressBusy);

/// <summary>Immutable scheduler queue snapshot.</summary>
public sealed record QueueSnapshot(
    long Version,
    long Epoch,
    WorkerStats Workers,
    bool Paused,
    IReadOnlyList<QueueItem> Items,
    int FinishedDropped);

/// <summary>A delegate-backed work executor.</summary>
public sealed class DelegateWorkExecutor(Func<WorkContext, CancellationToken, Task> execute) : IWorkExecutor
{
    /// <inheritdoc />
    public Task ExecuteAsync(WorkContext context, CancellationToken cancellationToken) =>
        execute(context, cancellationToken);
}
