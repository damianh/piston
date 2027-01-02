// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using ModelContextProtocol;

namespace Piston.Mcp;

/// <summary>Retains long-running MCP requests independently of an individual transport call.</summary>
public sealed class McpOperations : IDisposable
{
    private const int MaxOperations = 128;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Operation> _operations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Operation> _active = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeSpan _wait;

    public McpOperations() : this(TimeSpan.FromSeconds(20)) { }

    internal McpOperations(TimeSpan wait) => _wait = wait;

    internal async Task<string> StartAsync(
        string key, bool verification, Func<CancellationToken, Task<string>> action, CancellationToken ct,
        Func<bool>? resultDecided = null)
    {
        ct.ThrowIfCancellationRequested();
        Operation operation;
        lock (_lock)
        {
            Prune();
            if (_active.TryGetValue(key, out var completed)
                && (completed.Task.IsCompleted || completed.ResultDecided))
            {
                _ = _active.Remove(key);
            }
            if (!_active.TryGetValue(key, out operation!))
            {
                if (_operations.Count >= MaxOperations)
                {
                    var oldest = _operations.Values.Where(o => o.CompletedAt is not null)
                        .MinBy(o => o.CompletedAt);
                    if (oldest is null)
                    {
                        throw new McpException("Too many active MCP operations. Retry when one finishes.");
                    }
                    _ = _operations.Remove(oldest.Id);
                }

                var id = Guid.NewGuid().ToString("N");
                var shutdown = _shutdown.Token;
                var task = Task.Run(() => action(shutdown), CancellationToken.None);
                operation = new Operation(id, key, verification, task, resultDecided);
                _operations.Add(id, operation);
                _active.Add(key, operation);
                _ = task.ContinueWith(_ => Complete(operation), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        return await WaitAsync(operation, initial: true, ct).ConfigureAwait(false);
    }

    internal async Task<string> GetAsync(string id, CancellationToken ct)
    {
        Operation operation;
        lock (_lock)
        {
            Prune();
            if (!_operations.TryGetValue(id, out operation!))
            {
                throw new McpException($"MCP operation '{id}' was not found or has expired.");
            }
        }
        return await WaitAsync(operation, initial: false, ct).ConfigureAwait(false);
    }

    private async Task<string> WaitAsync(Operation operation, bool initial, CancellationToken ct)
    {
        var requiresRecheck = operation.Verification && !initial && operation.ResultDecided;
        var delay = Task.Delay(_wait, ct);
        if (await Task.WhenAny(operation.Task, delay).ConfigureAwait(false) != operation.Task)
        {
            ct.ThrowIfCancellationRequested();
            return $"Status: Pending\nOperation: {operation.Id}\n" +
                $"The request is still in progress. Call get_mcp_operation with operationId \"{operation.Id}\". " +
                "Pending is not a test result or verification.";
        }

        var result = await operation.Task.ConfigureAwait(false);
        if (requiresRecheck)
        {
            return "Status: Finished\nThe verification request finished. Call verify again to check the current " +
                "source and obtain its verdict; this operation's earlier verdict is not a current verification.";
        }
        return result;
    }

    private void Complete(Operation operation)
    {
        // Observe faults even when the caller never polls.
        _ = operation.Task.Exception;
        lock (_lock)
        {
            operation.CompletedAt = DateTimeOffset.UtcNow;
            if (_active.TryGetValue(operation.Key, out var current) && ReferenceEquals(current, operation))
            {
                _ = _active.Remove(operation.Key);
            }
        }
    }

    private void Prune()
    {
        var cutoff = DateTimeOffset.UtcNow - Retention;
        foreach (var id in _operations.Where(p => p.Value.CompletedAt < cutoff).Select(p => p.Key).ToArray())
        {
            _ = _operations.Remove(id);
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    internal sealed class Decision
    {
        private int _starting;
        private Task? _task;

        public void Start() => Volatile.Write(ref _starting, 1);
        public void Track(Task task)
        {
            Volatile.Write(ref _task, task);
            _ = task.ContinueWith(static (_, state) =>
                Volatile.Write(ref ((Decision)state!)._task, Task.CompletedTask), this,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        // The engine can decide synchronously before it returns its task.
        public bool IsDecided => Volatile.Read(ref _starting) != 0
            && Volatile.Read(ref _task)?.IsCompleted != false;
    }

    private sealed class Operation(
        string id, string key, bool verification, Task<string> task, Func<bool>? resultDecided)
    {
        public string Id { get; } = id;
        public string Key { get; } = key;
        public bool Verification { get; } = verification;
        public Task<string> Task { get; } = task;
        public bool ResultDecided => resultDecided?.Invoke() ?? Task.IsCompleted;
        public DateTimeOffset? CompletedAt { get; set; }
    }
}
