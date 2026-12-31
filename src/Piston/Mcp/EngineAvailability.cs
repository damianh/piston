// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using ModelContextProtocol;
using Piston.Engine;
using Piston.Engine.Execution;

namespace Piston.Mcp;

/// <summary>
/// Gate checked by every MCP tool. When the engine is unavailable, tools report the reason
/// instead of hanging or reporting stale results.
/// </summary>
public sealed class EngineAvailability
{
    internal const string StartingMessage = "Piston is starting. Retry this tool shortly.";
    private readonly Lock _lock = new();
    private EngineAvailabilityState _state = EngineAvailabilityState.Available;
    private string? _reason;
    private (IEngine Engine, IMcpCallRecorder Recorder)? _runtime;

    public EngineAvailability() { }

    internal EngineAvailability(bool starting)
    {
        if (starting)
        {
            _state = EngineAvailabilityState.Starting;
            _reason = StartingMessage;
        }
    }

    internal (IEngine Engine, IMcpCallRecorder Recorder) Runtime
    {
        get
        {
            lock (_lock)
            {
                return _runtime ?? throw new McpException(_reason ?? "No Piston engine is running.");
            }
        }
    }

    /// <summary>The ready engine's recorder, or null when no engine runtime has been set.</summary>
    internal IMcpCallRecorder? RuntimeRecorder
    {
        get
        {
            lock (_lock)
            {
                return _runtime?.Recorder;
            }
        }
    }

    internal bool TrySetReady(IEngine engine, IMcpCallRecorder recorder)
    {
        lock (_lock)
        {
            if (_state != EngineAvailabilityState.Starting)
            {
                return false;
            }
            _runtime = (engine, recorder);
            _state = EngineAvailabilityState.Available;
            _reason = null;
            return true;
        }
    }

    public EngineAvailabilityState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>Message returned by tools while unavailable; null when available.</summary>
    public string? Reason
    {
        get
        {
            lock (_lock)
            {
                return _reason;
            }
        }
    }

    public void SetOwnedElsewhere(WorktreeIdentity worktree, ExecutionOwnerInfo? owner)
    {
        var who = owner is null
            ? "another process (details unavailable)"
            : $"another process (PID {owner.ProcessId}, {owner.Host ?? "daemon"}, solution '{owner.SolutionPath}', since {owner.AcquiredAt:O})";
        Set(EngineAvailabilityState.OwnedElsewhere,
            $"Piston owned by {who} for worktree '{worktree.RootPath}'. " +
            "This MCP server started no engine and will not run tests here.");
    }

    public void SetWorktreeDeleted(string path) =>
        Set(EngineAvailabilityState.WorktreeDeleted,
            $"Piston stopped: the worktree/solution '{path}' no longer exists.");

    public void SetFaulted(string message) =>
        Set(EngineAvailabilityState.Faulted, $"Piston could not start: {message}");

    /// <summary>Marks the server as shutting down unless a more specific reason is already set.</summary>
    public void SetStopped()
    {
        lock (_lock)
        {
            if (_state is EngineAvailabilityState.Available or EngineAvailabilityState.Starting)
            {
                _state = EngineAvailabilityState.Stopped;
                _reason = "Piston is shutting down.";
            }
        }
    }

    /// <exception cref="McpException">The engine is unavailable; the message explains why.</exception>
    public void ThrowIfUnavailable()
    {
        lock (_lock)
        {
            if (_state != EngineAvailabilityState.Available)
            {
                throw new McpException(_reason!);
            }
        }
    }

    private void Set(EngineAvailabilityState state, string reason)
    {
        lock (_lock)
        {
            if (_state == EngineAvailabilityState.Stopped)
            {
                return;
            }
            _state = state;
            _reason = reason;
        }
    }
}
