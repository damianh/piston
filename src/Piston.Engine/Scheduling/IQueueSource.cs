// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Engine.Scheduling;

/// <summary>Provides the scheduler's current queue and subsequent snapshots.</summary>
public interface IQueueSource
{
    /// <summary>The latest queue snapshot.</summary>
    QueueSnapshot Queue { get; }

    /// <summary>Raised after the queue changes.</summary>
    event Action<QueueSnapshot>? QueueChanged;
}
