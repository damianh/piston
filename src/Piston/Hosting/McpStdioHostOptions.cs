// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine;

namespace Piston.Hosting;

/// <summary>Options for <see cref="McpStdioHost"/>.</summary>
public sealed class McpStdioHostOptions
{
    /// <summary>Resolves the solution and engine configuration after the transport has started.</summary>
    public required Func<CancellationToken, ValueTask<(string SolutionPath, PistonOptions EngineOptions)>> ResolveEngine { get; init; }

    /// <summary>JSON-RPC input; defaults to stdin.</summary>
    public Stream? Input { get; init; }

    /// <summary>JSON-RPC output; defaults to stdout.</summary>
    public Stream? Output { get; init; }

    public TimeSpan? PresenceCheckInterval { get; init; }

    /// <summary>How long tools keep reporting the deletion before the process exits.</summary>
    public TimeSpan DeletionGracePeriod { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>On Unix, exit when the parent process (the agent) dies even if stdin stays open.</summary>
    public bool MonitorParentProcess { get; init; } = true;

    /// <summary>Diagnostic log sink; must not write to stdout.</summary>
    public Action<string> Log { get; init; } = message => Console.Error.WriteLine(message);
}
