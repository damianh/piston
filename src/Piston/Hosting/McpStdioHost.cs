// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Piston.Engine;
using Piston.Engine.Execution;
using Piston.Hosting.Configuration;
using Piston.Hosting.Protocol;
using Piston.Hosting.Services;
using Piston.Mcp;

namespace Piston.Hosting;

/// <summary>
/// <c>piston mcp</c>: one in-process engine per agent session, serving the Piston MCP tools over stdio.
/// Runs like the daemon (startup run, then watcher-triggered runs) and exits on stdin EOF, SIGTERM,
/// parent death or worktree deletion, cancelling runs, killing build/test processes and releasing the
/// worktree ownership lock. When the worktree is owned elsewhere it starts no engine and every tool fails
/// with an actionable message.
/// </summary>
public sealed class McpStdioHost(McpStdioHostOptions options)
{
    public const string OwnerHost = "mcp";
    private readonly Action<string> _log = options.Log;
    private DashboardHost? _dashboard;
    private ProtocolRouter? _router;
    private readonly CancellationTokenSource _dashboardLifetime = new();
    private Task _routerTask = Task.CompletedTask;

    public EngineAvailability Availability { get; } = new(starting: true);

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var startupTime = Stopwatch.StartNew();
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void RequestShutdown()
        {
            Availability.SetStopped();
            _ = shutdown.TrySetResult();
        }

        try
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = AppContext.BaseDirectory,
            });
            _ = builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);
            _ = builder.Logging
                .AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace)
                .SetMinimumLevel(LogLevel.Warning);
            _ = builder.Services.AddPistonMcpTools(availability: Availability)
                .WithStreamServerTransport(
                    options.Input ?? Console.OpenStandardInput(),
                    options.Output ?? Console.OpenStandardOutput());

            using var host = builder.Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            using var stoppingRegistration = lifetime.ApplicationStopping.Register(RequestShutdown);
            using var cancelRegistration = ct.Register(RequestShutdown);
            using var parentWatchCts = new CancellationTokenSource();
            var parentWatch = options.MonitorParentProcess
                ? WatchParentAsync(shutdown, parentWatchCts.Token)
                : Task.CompletedTask;

            await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
            _log($"[piston] MCP server listening on stdio. ({startupTime.ElapsedMilliseconds} ms)");
            // Start on a worker even when discovery or engine startup has synchronous work before its first await.
            var engineTask = Task.Run(() => RunEngineAsync(shutdown, transportStopped.Task, startupTime, startupCancellation.Token));
            try
            {
                await shutdown.Task.ConfigureAwait(false);
                _log("[piston] Shutting down.");
                Availability.SetStopped();
                await startupCancellation.CancelAsync().ConfigureAwait(false);
                await parentWatchCts.CancelAsync().ConfigureAwait(false);
                await parentWatch.ConfigureAwait(false);

                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await host.StopAsync(stopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
                {
                    _log("[piston] MCP transport did not stop within 5s.");
                }
            }
            finally
            {
                Availability.SetStopped();
                _ = transportStopped.TrySetResult();
                await startupCancellation.CancelAsync().ConfigureAwait(false);
                await engineTask.ConfigureAwait(false);
            }
        }
        finally
        {
            _dashboardLifetime.Dispose();
        }

        _log("[piston] Stopped.");
        return 0;
    }

    private async Task RunEngineAsync(
        TaskCompletionSource shutdown, Task transportStopped, Stopwatch startupTime, CancellationToken ct)
    {
        PistonEngine? engine = null;
        WorktreePresenceMonitor? monitor = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var (solutionPath, engineOptions) = await options.ResolveEngine(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _log($"[piston] Starting engine for: {solutionPath} (solution resolved at {startupTime.ElapsedMilliseconds} ms)");
            ct.ThrowIfCancellationRequested();
            var activity = new ActivityEventSinkProxy();
            var startingEngine = new PistonEngine(engineOptions, activity);
            engine = startingEngine;
            McpCallTracker? callTracker = null;
            await engine.StartAsync(solutionPath, async () =>
            {
                ct.ThrowIfCancellationRequested();
                _log($"[piston] Worktree ownership acquired. ({startupTime.ElapsedMilliseconds} ms)");
                callTracker = await StartDashboardAsync(startingEngine, solutionPath, activity, ct).ConfigureAwait(false);
                _log($"[piston] Dashboard ready. ({startupTime.ElapsedMilliseconds} ms)");
                ct.ThrowIfCancellationRequested();
            }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            monitor = StartPresenceMonitor(engine, solutionPath, shutdown);
            if (Availability.TrySetReady(engine, callTracker ?? throw new InvalidOperationException("The dashboard did not start.")))
            {
                _log($"[piston] Engine ready. ({startupTime.ElapsedMilliseconds} ms)");
            }
            await transportStopped.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (WorktreeOwnershipConflictException ex)
        {
            Availability.SetOwnedElsewhere(ex.Worktree, ex.Owner);
            _log($"[piston] {Availability.Reason} ({startupTime.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            Availability.SetFaulted(engine is null && ex is InvalidOperationException
                ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
            _log($"[piston] {Availability.Reason} ({startupTime.ElapsedMilliseconds} ms)");
        }
        finally
        {
            monitor?.Dispose();
            try
            {
                await StopDashboardAsync(engine).ConfigureAwait(false);
            }
            finally
            {
                if (engine is not null)
                {
                    engine.Stop();
                    await engine.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<McpCallTracker> StartDashboardAsync(
        PistonEngine engine, string solutionPath, ActivityEventSinkProxy activity, CancellationToken ct)
    {
        _router = new ProtocolRouter(engine);
        _router.SetMachineOverviewProvider(
            token => MachineExecutionOverviewReader.ReadAsync(engine.ExecutionCoordinationDirectory, token));
        activity.SetSink(_router);
        var callTracker = new McpCallTracker(_router.Emit, solutionPath);
        _router.SetMcpCallTracker(callTracker);
        try
        {
            if (UserSettingsStore.ResolveDefaultPath() is { } path)
            {
                _router.SetUserSettingsStore(new UserSettingsStore(path));
            }
            else
            {
                _log("[piston] No application-data folder; machine-wide settings are unavailable.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            _log($"[piston] Machine-wide settings are unavailable: {ex.Message}");
        }
        _routerTask = _router.RunAsync(_dashboardLifetime.Token);
        _dashboard = new DashboardHost();
        await _dashboard.StartAsync(_router, "http://127.0.0.1:0", () => engine.OwnerInfo, ct).ConfigureAwait(false);
        engine.PublishDashboardUrl(_dashboard.Url);
        _log($"[piston] Dashboard: {_dashboard.Url}");
        return callTracker;
    }

    private async Task StopDashboardAsync(PistonEngine? engine)
    {
        if (_dashboard is not null)
        {
            try
            {
                engine?.PublishDashboardUrl(null);
            }
            catch (ExecutionCoordinationException ex)
            {
                _log($"[piston] Could not withdraw dashboard endpoint: {ex.Message}");
            }
            await _dashboard.DisposeAsync().ConfigureAwait(false);
            _dashboard = null;
        }
        await _dashboardLifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _routerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_dashboardLifetime.IsCancellationRequested) { }
        if (_router is not null)
        {
            await _router.DisposeAsync().ConfigureAwait(false);
            _router = null;
        }
    }

    private WorktreePresenceMonitor StartPresenceMonitor(PistonEngine engine, string solutionPath, TaskCompletionSource shutdown)
    {
        var worktreeRoot = WorktreeIdentity.FromSolutionPath(solutionPath).RootPath;
        var monitor = new WorktreePresenceMonitor(solutionPath, worktreeRoot, root =>
        {
            Availability.SetWorktreeDeleted(root);
            _log($"[piston] Worktree '{root}' no longer exists; stopping engine and exiting.");
            engine.Stop();
            _ = Task.Delay(options.DeletionGracePeriod).ContinueWith(
                _ => shutdown.TrySetResult(), TaskScheduler.Default);
        }, options.PresenceCheckInterval);
        monitor.Start();
        return monitor;
    }

    private async Task WatchParentAsync(TaskCompletionSource shutdown, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows closes the stdin pipe when the parent dies, which ends the transport.
            return;
        }

        int initialParent;
        try
        {
            initialParent = GetParentProcessId();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (GetParentProcessId() != initialParent)
                {
                    _log($"[piston] Parent process {initialParent} exited; shutting down.");
                    _ = shutdown.TrySetResult();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    [DllImport("libc", EntryPoint = "getppid")]
    private static extern int GetParentProcessId();

}
