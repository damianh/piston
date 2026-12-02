// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Engine.Scheduling;

/// <summary>Accepts user actions on the engine's queue.</summary>
public interface IQueueController
{
    /// <summary>Cancels a live item and its dependents, if still eligible.</summary>
    Task<bool> CancelQueueItemAsync(WorkId id);

    /// <summary>Requests a waiting item explicitly at the front of the interactive lane, if still eligible.</summary>
    Task<bool> RunQueueItemNextAsync(WorkId id);
}
