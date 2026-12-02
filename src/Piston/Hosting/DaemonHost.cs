// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Piston.Engine;
using Piston.Engine.Execution;
using Piston.Hosting.Configuration;
using Piston.Hosting.Protocol;
using Piston.Hosting.Services;
using Piston.Mcp;
using Piston.Protocol.Messages;
using Piston.Protocol.Transports;

namespace Piston.Hosting;

/// <summary>
/// Hosts the full Piston daemon composition in-process: engine,
/// protocol router (named pipe + WebSocket), web dashboard server, and optional MCP server.
/// Used by the CLI (<c>piston daemon</c>).
/// </summary>
public sealed class DaemonHost(DaemonHostOptions options) : IAsyncDisposable
{
    private readonly Action<string> _log = options.Log;

    private PistonEngine? _engine;
    private ProtocolRouter? _router;
    private DashboardHost? _dashboard;
    private WebApplication? _mcpApp;
    private WorktreePresenceMonitor? _presenceMonitor;
    private readonly TaskCompletionSource _shutdownRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _startedAt;
    private bool _disposed;

    /// <summary>The running engine. Available after <see cref="StartAsync"/>.</summary>
    public IEngine Engine => _engine ?? throw new InvalidOperationException("DaemonHost not started.");

    /// <summary>The web dashboard URL. Available after <see cref="StartAsync"/>.</summary>
    public string WebUrl { get; private set; } = options.WebPort == 0
        ? "http://127.0.0.1:0" : $"http://localhost:{options.WebPort}";

    /// <summary>The HTTP MCP endpoint URL, or null when MCP is disabled.</summary>
    public string? McpUrl { get; private set; } = options.McpPort switch
    {
        null => null,
        0 => "http://127.0.0.1:0",
        var port => $"http://localhost:{port}",
    };

    /// <summary>Asks <see cref="WaitForShutdownAsync"/> to return so the host can stop. Does not block.</summary>
    public void RequestShutdown()
    {
        _log("[piston] Shutdown requested.");
        _ = _shutdownRequested.TrySetResult();
    }

    /// <summary>Describes this daemon for <c>daemon/info</c>.</summary>
    public DaemonInfoResponse GetInfo() => new(
        Environment.ProcessId,
        options.SolutionPath,
        options.PipeName,
        _startedAt,
        typeof(DaemonHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        WebUrl,
        McpUrl);

    /// <summary>
    /// Starts the engine, protocol router, web server, and MCP server,
    /// then runs until <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await StartAsync(ct).ConfigureAwait(false);
        await WaitForShutdownAsync(ct).ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>Starts all daemon components without blocking.</summary>
    /// <remarks>
    /// On failure, components already started are stopped so the engine releases its worktree
    /// ownership even when the hosting process keeps running.
    /// </remarks>
    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            await StartCoreAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await StopAsync().ConfigureAwait(false);
            }
            catch (Exception stopEx)
            {
                _log($"[piston] Cleanup after failed start also failed: {stopEx.Message}");
            }
            throw;
        }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        _startedAt = DateTimeOffset.UtcNow;

        // Use a proxy sink so the router (created after engine) can receive activity events.
        var activityProxy = new ActivityEventSinkProxy();
        _engine = new PistonEngine(options.EngineOptions, activityProxy);

        _log($"[piston] Starting engine for: {options.SolutionPath}");
        var engine = _engine;

        // Endpoints start after worktree ownership is held but before watching or the startup run,
        // so an endpoint conflict fails the daemon without starting a run.
        await engine.StartAsync(options.SolutionPath, () => StartEndpointsAsync(engine, activityProxy, ct))
            .ConfigureAwait(false);

        // A daemon must not outlive its worktree: shut down so ports, pipe and ownership are released.
        var worktreeRoot = WorktreeIdentity.FromSolutionPath(options.SolutionPath).RootPath;
        _presenceMonitor = new WorktreePresenceMonitor(options.SolutionPath, worktreeRoot, root =>
        {
            _log($"[piston] Worktree '{root}' no longer exists; shutting down.");
            RequestShutdown();
        }, options.PresenceCheckInterval);
        _presenceMonitor.Start();
    }

    private void ConfigureUserSettings(ProtocolRouter router)
    {
        try
        {
            if (UserSettingsStore.ResolveDefaultPath() is { } path)
            {
                router.SetUserSettingsStore(new UserSettingsStore(path));
                return;
            }

            _log("[piston] No application-data folder; machine-wide settings are unavailable.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            _log($"[piston] Machine-wide settings are unavailable: {ex.Message}");
        }
    }

    private async Task StartEndpointsAsync(PistonEngine engine, ActivityEventSinkProxy activityProxy, CancellationToken ct)
    {
        _log($"[piston] Listening on pipe: {options.PipeName}");

        var listener = new NamedPipeListener(options.PipeName);
        _router = new ProtocolRouter(engine, listener);
        _router.SetMachineOverviewProvider(
            ct => MachineExecutionOverviewReader.ReadAsync(_engine!.ExecutionCoordinationDirectory, ct));

        // Connect the activity proxy to the router so engine events are broadcast to clients
        activityProxy.SetSink(_router);

        // Wire MCP call tracking into the activity timeline and call log.
        var mcpCallTracker = new McpCallTracker(_router.Emit, options.SolutionPath);
        _router.SetMcpCallTracker(mcpCallTracker);
        _router.SetDaemonControl(new DaemonControl(GetInfo, RequestShutdown));
        ConfigureUserSettings(_router);

        RouterTask = _router.RunAsync(ct);

        _dashboard = new DashboardHost();
        try
        {
            await _dashboard.StartAsync(_router, WebUrl, () => engine.OwnerInfo, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new DaemonStartupException(
                $"Could not start the web dashboard on {WebUrl}: {ex.Message} Choose a different --web-port.", ex);
        }
        WebUrl = _dashboard.Url;
        _log($"[piston] Web server (WebSocket) listening on: {WebUrl}");

        if (options.McpPort is not null)
        {
            // MCP always runs on its own dedicated app to avoid middleware conflicts
            var mcpBuilder = WebApplication.CreateBuilder();
            _ = mcpBuilder.Services.AddSingleton<IEngine>(engine);
            _ = mcpBuilder.Services.AddPistonMcp(mcpCallTracker);
            _mcpApp = mcpBuilder.Build();
            _ = _mcpApp.UseRequestGuard(false);
            _ = _mcpApp.MapMcp();
            _mcpApp.Urls.Add(McpUrl!);

            await StartEndpointAsync(_mcpApp, "MCP server", McpUrl!, "--mcp-port (or mcpPort in .piston.json)", ct)
                .ConfigureAwait(false);
            McpUrl = _mcpApp.Urls.Single();
            _log($"[piston] MCP server listening on: {McpUrl}");
        }

        engine.PublishDashboardUrl(_dashboard.Url);
    }

    private static async Task StartEndpointAsync(
        WebApplication app, string name, string url, string option, CancellationToken ct)
    {
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new DaemonStartupException(
                $"Could not start the {name} on {url}: {ex.Message} " +
                $"Another process (possibly another Piston daemon) may be using the port; stop it or choose a different {option}.",
                ex);
        }
    }

    /// <summary>Task representing the protocol router loop. Available after <see cref="StartAsync"/>.</summary>
    public Task RouterTask { get; private set; } = Task.CompletedTask;

    /// <summary>Waits until cancellation or shutdown is requested, or the router loop ends.</summary>
    public async Task WaitForShutdownAsync(CancellationToken ct)
    {
        try
        {
            var cancelled = Task.Delay(Timeout.Infinite, ct);
            _ = await Task.WhenAny(RouterTask, cancelled, _shutdownRequested.Task).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Stops all daemon components in reverse start order.</summary>
    public async Task StopAsync()
    {
        _presenceMonitor?.Dispose();
        _presenceMonitor = null;

        if (_mcpApp is not null)
        {
            await _mcpApp.StopAsync().ConfigureAwait(false);
            await _mcpApp.DisposeAsync().ConfigureAwait(false);
            _mcpApp = null;
        }

        if (_dashboard is not null)
        {
            try
            {
                _engine?.PublishDashboardUrl(null);
            }
            catch (ExecutionCoordinationException ex)
            {
                _log($"[piston] Could not withdraw dashboard endpoint: {ex.Message}");
            }
            await _dashboard.DisposeAsync().ConfigureAwait(false);
            _dashboard = null;
        }

        _log("[piston] Shutting down.");

        if (_router is not null)
        {
            await _router.DisposeAsync().ConfigureAwait(false);
            _router = null;
        }

        if (_engine is not null)
        {
            _engine.Stop();
            await _engine.DisposeAsync().ConfigureAwait(false);
            _engine = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _disposed = true;
    }
}
