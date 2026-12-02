// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Protocol.Messages;

/// <summary>Identifies a queue item for a user action.</summary>
public sealed record QueueItemCommand(long Id);

/// <summary>Whether the item was still eligible when the action was processed.</summary>
public sealed record QueueActionResponse(bool Accepted);
