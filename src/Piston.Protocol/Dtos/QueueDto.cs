// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Protocol.Dtos;

/// <summary>A versioned view of scheduler work and worker capacity.</summary>
public sealed record QueueDto(
    long Version,
    long Epoch,
    QueueWorkersDto Workers,
    bool Paused,
    IReadOnlyList<QueueItemDto> Items,
    int FinishedDropped);

public sealed record QueueWorkersDto(int Total, int Busy, int Express, int ExpressBusy);

/// <param name="Worker">Positive for a shared worker, negative for an express slot, zero for control work, or null when not running.</param>
public sealed record QueueItemDto(
    long Id,
    string Kind,
    string? Project,
    string? Framework,
    string State,
    int Position,
    int? Worker,
    string Lane,
    QueueOriginDto Origin,
    string? Scope,
    int Attempt,
    QueueProgressDto? Progress,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    QueueWaitingForDto? WaitingFor,
    long? SupersededBy,
    IReadOnlyList<QueueEventDto> Events,
    int EventsDropped,
    string? Reason)
{
    /// <summary>Inputs captured before this work was planned, not proof they are still current.</summary>
    public QueueInputStampDto? InputStamp { get; init; }

    /// <summary>A user cancellation was accepted and the item has not finished yet.</summary>
    public bool IsCancelling { get; init; }
}

public sealed record QueueInputStampDto(SourceFingerprintDto Fingerprint, long Generation);
public sealed record QueueOriginDto(string? Trigger, IReadOnlyList<string> ChangedFiles, string? RunId);
public sealed record QueueProgressDto(int Done, int Total);
public sealed record QueueWaitingForDto(string Text, long? Item)
{
    public TestResourceWaitDto? TestResources { get; init; }
}
public sealed record QueueEventDto(DateTimeOffset At, string Text);
