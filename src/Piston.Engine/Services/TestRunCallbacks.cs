// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Scheduling;

namespace Piston.Engine.Services;

/// <summary>Per-project callbacks raised while a test run is in flight. All members are optional.</summary>
public sealed record TestRunCallbacks
{
    internal bool ReuseDiscovery { get; init; }

    internal WorkLane Lane { get; init; } = WorkLane.Bulk;

    internal bool Automatic { get; init; }

    internal WorkId? AutomaticParent { get; init; }

    internal WorkKind Kind { get; init; } = WorkKind.TestProject;

    internal WorkOrigin Origin { get; init; } = WorkOrigin.None;

    internal int Attempt { get; init; }

    internal string? OutputGroup { get; init; }

    internal bool AllowConcurrentProjectExecution { get; init; }

    internal ResourceMode? UnknownOutputBarrier { get; init; }

    internal string? ConcurrencyGroup { get; init; }

    internal int ConcurrencyLimit { get; init; } = 1;

    internal Action<ProjectTestResult>? OnDiscardedProjectResult { get; init; }

    internal Action<string>? OnProjectInterrupted { get; init; }

    internal Action<string>? OnProjectExecutionEnded { get; init; }

    internal IReadOnlySet<string>? FailedProjects { get; init; }

    internal IReadOnlyDictionary<string, WorkInputStamp>? ProjectInputStamps { get; init; }

    internal long? InputGeneration { get; init; }

    /// <summary>
    /// Raised while a project waits for exclusive test resources held or queued for by other runs on the
    /// machine, each time its queue status changes.
    /// </summary>
    public Action<string, TestResourceWait>? OnProjectWaiting { get; init; }

    /// <summary>Raised when resources have been acquired, before waiting for a test-process slot.</summary>
    public Action<string>? OnProjectResourcesAcquired { get; init; }

    /// <summary>Raised when a project's test process starts (after any pool queueing).</summary>
    public Action<string>? OnProjectStarted { get; init; }

    /// <summary>Raised with a live snapshot of a single project's results so far.</summary>
    public Action<string, IReadOnlyList<TestSuite>>? OnProjectProgress { get; init; }

    /// <summary>Raised with a project's authoritative results when its test process exits.</summary>
    public Action<ProjectTestResult>? OnProjectCompleted { get; init; }
}
