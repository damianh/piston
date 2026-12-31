// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using Piston;
using Piston.Engine;
using Piston.Engine.Coverage;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Piston.Engine.Verification;
using Piston.Hosting;
using Piston.Hosting.Configuration;
using Piston.Hosting.Mapping;
using Piston.Hosting.Protocol;
using Piston.Integration;
using Piston.Mcp.Tools;
using Piston.Protocol.Dtos;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Piston.Protocol.Transports;

// Internal step of the Windows launcher (piston.cmd), not a user command.
if (args is [RuntimeStaging.Command, .. var stageArgs])
{
    return RuntimeStaging.Run(stageArgs, Console.Error);
}

if (RuntimeStaging.RunFromInstalledPackage(args, Console.Error) is int runtimeExitCode)
{
    return runtimeExitCode;
}

if (args is ["__verify-worker", var workerSolution, var workerTimeout]
    && int.TryParse(workerTimeout, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedWorkerTimeout))
{
    return await RunVerifyWorkerAsync(
        workerSolution.Length == 0 ? null : new FileInfo(workerSolution), parsedWorkerTimeout);
}

// ── Shared arguments & options ─────────────────────────────────────────────────

var rootSolutionArg = CreateSolutionArgument();
var daemonSolutionArg = CreateSolutionArgument();
var mcpSolutionArg = CreateSolutionArgument();
var verifySolutionArg = CreateSolutionArgument();
var dashboardSolutionArg = CreateSolutionArgument();
var stopSolutionArg = CreateSolutionArgument();
var statusSolutionArg = CreateSolutionArgument();
var coverageExportSolutionArg = CreateSolutionArgument();

var pipeNameOpt = new Option<string?>("--pipe-name")
{
    Description = "Override the named pipe name (default: auto-generated from solution path).",
};

// ── Daemon subcommand options ──────────────────────────────────────────────────

var debounceOpt = new Option<int>("--debounce")
{
    Description = "File-change debounce interval in milliseconds.",
    DefaultValueFactory = _ => 0,
};

var filterOpt = new Option<string?>("--filter")
{
    Description = "Substring or regex to filter test names on startup.",
};

var coverageOpt = new Option<bool>("--coverage")
{
    Description = "Enable code coverage collection (default: on), overriding .piston.json.",
};

var noCoverageOpt = new Option<bool>("--no-coverage")
{
    Description = "Disable code coverage collection, overriding .piston.json.",
};

var parallelismOpt = new Option<int>("--parallelism")
{
    Description = "Maximum number of concurrent dotnet test processes. 0 = auto.",
    DefaultValueFactory = _ => 0,
};

var stdioOpt = new Option<bool>("--stdio")
{
    Description = "Use stdin/stdout for Piston JSON-RPC transport (not MCP).",
};

var noStdioOpt = new Option<bool>("--no-stdio")
{
    Description = "Use named-pipe transport, overriding the .piston.json stdio setting.",
};

var configDirectoryOpt = new Option<string?>("--config-directory")
{
    Hidden = true,
};

var mcpPortOpt = new Option<int?>("--mcp-port")
{
    Description = $"Port for the MCP server (default: {DaemonHostOptions.DefaultMcpPort}, or mcpPort in .piston.json).",
};

var webPortOpt = new Option<int>("--web-port")
{
    Description = "Port for the web UI and WebSocket server.",
    DefaultValueFactory = _ => 5199,
};

var dashboardOpt = new Option<bool>("--dashboard")
{
    Hidden = true,
};

var forceOpt = new Option<bool>("--force")
{
    Description = "Terminate a live owner that cannot be stopped over its pipe (SIGTERM, then kill after 10s).",
};

var allOpt = new Option<bool>("--all")
{
    Description = "List live worktree owners and prune stale ownership records.",
};

// ── Root command (default: web UI with auto-start) ─────────────────────────────

var rootCommand = new RootCommand("Piston — continuous test runner for .NET");
rootCommand.Arguments.Add(rootSolutionArg);
rootCommand.Options.Add(pipeNameOpt);
rootCommand.Options.Add(webPortOpt);

rootCommand.SetAction(async parseResult =>
{
    var solutionFile = parseResult.GetValue(rootSolutionArg);
    var pipeName = parseResult.GetValue(pipeNameOpt);
    var webPort = parseResult.GetValue(webPortOpt);
    await RunWebAsync(solutionFile, pipeName, webPort);
});

// ── daemon subcommand ──────────────────────────────────────────────────────────

var daemonCmd = new Command("daemon", "Start the Piston daemon in the foreground.");
daemonCmd.Arguments.Add(daemonSolutionArg);
daemonCmd.Options.Add(debounceOpt);
daemonCmd.Options.Add(filterOpt);
daemonCmd.Options.Add(coverageOpt);
daemonCmd.Options.Add(noCoverageOpt);
daemonCmd.Options.Add(parallelismOpt);
daemonCmd.Options.Add(stdioOpt);
daemonCmd.Options.Add(noStdioOpt);
daemonCmd.Options.Add(pipeNameOpt);
daemonCmd.Options.Add(mcpPortOpt);
daemonCmd.Options.Add(webPortOpt);
daemonCmd.Options.Add(configDirectoryOpt);

daemonCmd.SetAction(async parseResult =>
{
    var solutionFile = parseResult.GetValue(daemonSolutionArg);
    var debounceMs = parseResult.GetValue(debounceOpt);
    var filter = parseResult.GetValue(filterOpt);
    var enableCoverage = parseResult.GetValue(coverageOpt);
    var noCoverage = parseResult.GetValue(noCoverageOpt);
    var parallelism = parseResult.GetValue(parallelismOpt);
    var stdio = parseResult.GetValue(stdioOpt);
    var noStdio = parseResult.GetValue(noStdioOpt);
    var pipeName = parseResult.GetValue(pipeNameOpt);
    var mcpPort = parseResult.GetValue(mcpPortOpt);
    var webPort = parseResult.GetValue(webPortOpt);
    var configDirectory = parseResult.GetValue(configDirectoryOpt);

    var coverageSpecified = parseResult.GetResult(coverageOpt) is { Implicit: false };
    var noCoverageSpecified = parseResult.GetResult(noCoverageOpt) is { Implicit: false };
    if (coverageSpecified && noCoverageSpecified)
    {
        Console.Error.WriteLine("error: --coverage and --no-coverage cannot be used together.");
        return 1;
    }

    if (stdio && noStdio)
    {
        Console.Error.WriteLine("error: --stdio and --no-stdio cannot be used together.");
        return 1;
    }

    // Resolve config before choosing the daemon transport.
    if (!stdio && !noStdio)
    {
        try
        {
            var (_, config) = HostHelpers.ResolveSolution(solutionFile, configurationDirectory: configDirectory);
            stdio = config.Stdio ?? false;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }
    else if (noStdio)
    {
        stdio = false;
    }

    bool? coverage = coverageSpecified ? enableCoverage : noCoverageSpecified ? !noCoverage : null;
    if (stdio)
    {
        await RunDaemonStdioAsync(solutionFile, debounceMs, filter, coverage, parallelism, configDirectory);
    }
    else
    {
        await RunDaemonAsync(solutionFile, debounceMs, filter, coverage, parallelism, pipeName, mcpPort, webPort,
            configDirectory);
    }
    return 0;
});

rootCommand.Subcommands.Add(daemonCmd);

// ── mcp subcommand ─────────────────────────────────────────────────────────────

var mcpCmd = new Command("mcp",
    "Serve the Piston MCP tools over stdio for one agent session (cwd = worktree). " +
    "Runs an in-process engine (startup run, then runs on file changes) and exits with the session.");
mcpCmd.Arguments.Add(mcpSolutionArg);
mcpCmd.Options.Add(debounceOpt);
mcpCmd.Options.Add(filterOpt);
mcpCmd.Options.Add(coverageOpt);
mcpCmd.Options.Add(noCoverageOpt);
mcpCmd.Options.Add(parallelismOpt);
mcpCmd.Options.Add(configDirectoryOpt);
mcpCmd.Options.Add(dashboardOpt);

mcpCmd.SetAction(async parseResult =>
{
    var solutionFile = parseResult.GetValue(mcpSolutionArg);
    var debounceMs = parseResult.GetValue(debounceOpt);
    var filter = parseResult.GetValue(filterOpt);
    var enableCoverage = parseResult.GetValue(coverageOpt);
    var noCoverage = parseResult.GetValue(noCoverageOpt);
    var parallelism = parseResult.GetValue(parallelismOpt);
    var configDirectory = parseResult.GetValue(configDirectoryOpt);
    var coverageSpecified = parseResult.GetResult(coverageOpt) is { Implicit: false };
    var noCoverageSpecified = parseResult.GetResult(noCoverageOpt) is { Implicit: false };
    if (coverageSpecified && noCoverageSpecified)
    {
        Console.Error.WriteLine("error: --coverage and --no-coverage cannot be used together.");
        return 1;
    }

    bool? coverage = coverageSpecified ? enableCoverage : noCoverageSpecified ? !noCoverage : null;
    return await RunMcpAsync(solutionFile, debounceMs, filter, coverage, parallelism, configDirectory);
});

rootCommand.Subcommands.Add(mcpCmd);

var verifyTimeoutOpt = new Option<int>("--timeout")
{
    Description = "Overall verification timeout in seconds (default: 600).",
    DefaultValueFactory = _ => 600,
};
var verifyCmd = new Command("verify", "Build and verify a solution once without an MCP connection.");
verifyCmd.Arguments.Add(verifySolutionArg);
verifyCmd.Options.Add(verifyTimeoutOpt);
verifyCmd.SetAction(async parseResult =>
    await RunVerifyAsync(parseResult.GetValue(verifySolutionArg), parseResult.GetValue(verifyTimeoutOpt)));
rootCommand.Subcommands.Add(verifyCmd);

var jsonOpt = new Option<bool>("--json")
{
    Description = "Write machine-readable dashboard discovery state.",
};
var dashboardCmd = new Command("dashboard", "Inspect the current worktree's dashboard without starting Piston.");
dashboardCmd.Arguments.Add(dashboardSolutionArg);
dashboardCmd.Options.Add(jsonOpt);
dashboardCmd.SetAction(parseResult =>
{
    var result = DashboardDiscovery.Inspect(
        parseResult.GetValue(dashboardSolutionArg)?.FullName ?? Directory.GetCurrentDirectory());
    if (parseResult.GetValue(jsonOpt))
    {
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result, DashboardJsonContext.Default.DashboardEndpoint));
    }
    else
    {
        Console.WriteLine(result.Url ?? result.Message);
    }
    return result.State == "error" ? 1 : 0;
});
rootCommand.Subcommands.Add(dashboardCmd);

// ── stop subcommand ────────────────────────────────────────────────────────────

var stopCmd = new Command("stop", "Stop the running Piston daemon.");
stopCmd.Arguments.Add(stopSolutionArg);
stopCmd.Options.Add(pipeNameOpt);
stopCmd.Options.Add(forceOpt);

stopCmd.SetAction(async parseResult =>
{
    var solutionFile = parseResult.GetValue(stopSolutionArg);
    var pipeName = parseResult.GetValue(pipeNameOpt);
    var force = parseResult.GetValue(forceOpt);
    return await RunStopAsync(solutionFile, pipeName, force);
});

rootCommand.Subcommands.Add(stopCmd);

// ── status subcommand ──────────────────────────────────────────────────────────

var statusCmd = new Command("status", "Show the status of the running Piston daemon.");
statusCmd.Arguments.Add(statusSolutionArg);
statusCmd.Options.Add(pipeNameOpt);
statusCmd.Options.Add(allOpt);

statusCmd.SetAction(async parseResult =>
{
    var solutionFile = parseResult.GetValue(statusSolutionArg);
    var pipeName = parseResult.GetValue(pipeNameOpt);
    var all = parseResult.GetValue(allOpt);
    return all ? await RunStatusAllAsync() : await RunStatusAsync(solutionFile, pipeName);
});

rootCommand.Subcommands.Add(statusCmd);

// ── coverage-export subcommand ────────────────────────────────────────────────

var formatOpt = new Option<string>("--format")
{
    DefaultValueFactory = _ => "lcov",
    Description = "Report format: lcov or cobertura.",
};

var outputOpt = new Option<FileInfo?>("--output", "-o")
{
    Description = "File to write. Defaults to standard output.",
};

var coverageExportCmd = new Command(
    "coverage-export",
    "Export the running daemon's coverage report as LCOV or Cobertura XML.");
coverageExportCmd.Arguments.Add(coverageExportSolutionArg);
coverageExportCmd.Options.Add(pipeNameOpt);
coverageExportCmd.Options.Add(formatOpt);
coverageExportCmd.Options.Add(outputOpt);

coverageExportCmd.SetAction(async parseResult =>
{
    var solutionFile = parseResult.GetValue(coverageExportSolutionArg);
    var pipeName = parseResult.GetValue(pipeNameOpt);
    var format = parseResult.GetValue(formatOpt);
    var output = parseResult.GetValue(outputOpt);
    return await RunCoverageExportAsync(solutionFile, pipeName, format, output);
});

rootCommand.Subcommands.Add(coverageExportCmd);

// ── init subcommand ───────────────────────────────────────────────────────────

var initWriteOpt = new Option<bool>("--write")
{
    Description = "Write the assets. Without it, only report what would change; nothing is written.",
};
var initScopeOpt = new Option<string>("--scope")
{
    DefaultValueFactory = _ => "user",
    Description = "user: the harness's user configuration directory. repo: the current directory (the repository root).",
};
initScopeOpt.AcceptOnlyFromAmong("user", "repo");
var initForceOpt = new Option<bool>("--force")
{
    Description = "With --write, overwrite Piston's MCP entry and asset files when their content differs.",
};
var initDashboardOpt = new Option<bool>("--dashboard")
{
    Hidden = true,
};

var initCmd = new Command("init",
    "Print or (with --write) install Piston's agent integration assets. Never changes configuration without --write.");
foreach (var (name, harness, description) in new[]
{
    ("copilot", Harness.Copilot, "GitHub Copilot: the MCP server entry, the `piston` skill and the Piston dashboard canvas."),
    ("claude", Harness.Claude, "Claude Code: the `piston` skill and, at repo scope, the .mcp.json server entry."),
})
{
    var harnessCmd = new Command(name, description);
    harnessCmd.Options.Add(initWriteOpt);
    harnessCmd.Options.Add(initScopeOpt);
    harnessCmd.Options.Add(initForceOpt);
    harnessCmd.Options.Add(initDashboardOpt);
    harnessCmd.SetAction(parseResult =>
    {
        var options = new InitOptions(
            harness,
            parseResult.GetValue(initScopeOpt) == "repo" ? InitScope.Repo : InitScope.User,
            parseResult.GetValue(initWriteOpt),
            parseResult.GetValue(initForceOpt));
        try
        {
            return HarnessInit.Run(options, InitLocations.FromEnvironment(Directory.GetCurrentDirectory()), Console.Out);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    });
    initCmd.Subcommands.Add(harnessCmd);
}

rootCommand.Subcommands.Add(initCmd);

return await rootCommand.Parse(args).InvokeAsync();

// ── Web mode (default) — auto-starts daemon if needed, opens browser ──────────

static Argument<FileInfo?> CreateSolutionArgument() => new("solution")
{
    Description = "Path to the .sln, .slnx, or .slnf file. " +
                 "Defaults to .piston.json's solution, then a unique solution in the current directory.",
    DefaultValueFactory = _ => null,
};

static async Task RunWebAsync(FileInfo? solutionArg, string? cliPipeName, int webPort)
{
    string solutionPath;
    PistonConfig config;
    try
    {
        (solutionPath, config) = HostHelpers.ResolveSolution(solutionArg);
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        Environment.Exit(1);
        return;
    }

    var pipeName = cliPipeName ?? config.PipeName ?? NamedPipeListener.GeneratePipeName(solutionPath);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    // Ensure daemon is running (auto-start if not)
    var configurationDirectory = solutionArg is null
        ? Directory.GetCurrentDirectory()
        : Path.GetDirectoryName(solutionPath)!;
    try
    {
        await DaemonLauncher.EnsureRunningAsync(solutionPath, pipeName, webPort, configurationDirectory, cts.Token);
    }
    catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        Environment.Exit(1);
        return;
    }

    var webUrl = $"http://localhost:{webPort}";
    Console.Error.WriteLine($"[piston] Opening browser: {webUrl}");

    // Brief delay to let the daemon's web server start up
    await Task.Delay(500, cts.Token).ConfigureAwait(false);

    BrowserLauncher.Open(webUrl);

    // Keep the process alive until Ctrl+C
    Console.Error.WriteLine("[piston] Press Ctrl+C to exit.");
    try
    {
        await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) { }
}

// ── Daemon mode (foreground) ───────────────────────────────────────────────────

static async Task RunDaemonAsync(
    FileInfo? solutionArg,
    int cliDebounceMs,
    string? cliFilter,
    bool? cliCoverage,
    int cliParallelism,
    string? cliPipeName,
    int? cliMcpPort,
    int webPort,
    string? configDirectory)
{
    string solutionPath;
    PistonConfig config;
    PistonOptions options;
    try
    {
        (solutionPath, config) = HostHelpers.ResolveSolution(solutionArg, configurationDirectory: configDirectory);
        options = HostHelpers.BuildOptions(
            solutionPath, cliDebounceMs, cliFilter, cliCoverage, cliParallelism, config, "daemon");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        Environment.Exit(1);
        return;
    }

    if (!HostHelpers.DotnetSdkAvailable())
    {
        Console.Error.WriteLine("error: 'dotnet' SDK not found on PATH. Install .NET 11 SDK from https://dot.net");
        Environment.Exit(1);
        return;
    }

    var pipeName = cliPipeName ?? config.PipeName ?? NamedPipeListener.GeneratePipeName(solutionPath);
    var mcpPort = cliMcpPort ?? config.McpPort ?? DaemonHostOptions.DefaultMcpPort;

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    // `piston stop --force` sends SIGTERM: shut down cleanly instead of letting the web host swallow it.
    using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, e =>
        {
            e.Cancel = true;
            cts.Cancel();
        });

    await using var host = new DaemonHost(new DaemonHostOptions
    {
        SolutionPath = solutionPath,
        EngineOptions = options,
        PipeName = pipeName,
        WebPort = webPort,
        McpPort = mcpPort,
    });

    try
    {
        await host.StartAsync(cts.Token);
    }
    catch (ExecutionCoordinationException ex)
    {
        // Worktree already owned, or machine-wide execution coordination unusable: never run unowned.
        Console.Error.WriteLine($"error: {ex.Message}");
        Environment.Exit(1);
        return;
    }
    catch (DaemonStartupException ex)
    {
        // A web or MCP port is in use; components already started were stopped by the host.
        Console.Error.WriteLine($"error: {ex.Message}");
        Environment.Exit(1);
        return;
    }

    // Clients (e.g. DaemonLauncher) read this line from stdout to discover the pipe.
    Console.WriteLine($"PIPE:{pipeName}");

    await host.WaitForShutdownAsync(cts.Token);
}

// ── Daemon stdio mode ──────────────────────────────────────────────────────────

static async Task RunDaemonStdioAsync(
    FileInfo? solutionArg,
    int cliDebounceMs,
    string? cliFilter,
    bool? cliCoverage,
    int cliParallelism,
    string? configDirectory)
{
    string solutionPath;
    PistonConfig config;
    PistonOptions options;
    try
    {
        (solutionPath, config) = HostHelpers.ResolveSolution(solutionArg, configurationDirectory: configDirectory);
        options = HostHelpers.BuildOptions(solutionPath, cliDebounceMs, cliFilter, cliCoverage, cliParallelism, config, "daemon");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        Environment.Exit(1);
        return;
    }

    if (!HostHelpers.DotnetSdkAvailable())
    {
        Console.Error.WriteLine("error: 'dotnet' SDK not found on PATH. Install .NET 11 SDK from https://dot.net");
        Environment.Exit(1);
        return;
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    PistonEngine engine;
    try
    {
        engine = new PistonEngine(options);
        Console.Error.WriteLine($"[piston] Starting engine for: {solutionPath}");
        await engine.StartAsync(solutionPath);
    }
    catch (ExecutionCoordinationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        Environment.Exit(1);
        return;
    }
    using var engineScope = engine;
    Console.Error.WriteLine("[piston] Listening on stdio.");

    // NOTE: Do NOT write PIPE: line — stdout is reserved for JSON-RPC in stdio mode.
    var stdinStream = Console.OpenStandardInput();
    var stdoutStream = Console.OpenStandardOutput();
    var duplexStream = new StdioDuplexStream(stdinStream, stdoutStream);

    var dispatcher = new EngineCommandDispatcher(engine);
    var session = new ClientSession(duplexStream, "stdio-session", dispatcher);

    engine.State.StateChanged += OnEngineStateChanged;

    try
    {
        var snapshotNotification = HostHelpers.BuildStateSnapshot(engine);
        await session.SendNotificationAsync(snapshotNotification, cts.Token).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[piston] Failed to send initial snapshot: {ex.Message}");
        engine.State.StateChanged -= OnEngineStateChanged;
        engine.Stop();
        return;
    }

    try
    {
        await session.RunAsync(cts.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) { }
    finally
    {
        engine.State.StateChanged -= OnEngineStateChanged;
    }

    Console.Error.WriteLine("[piston] Shutting down.");
    engine.Stop();

    void OnEngineStateChanged()
    {
        var stateSnapshot = engine.State.ToSnapshot();

        SendFireAndForget(HostHelpers.ToNotification(ProtocolMethods.EngineStateSnapshot, stateSnapshot));
        SendFireAndForget(HostHelpers.ToNotification(
            ProtocolMethods.EnginePhaseChanged,
            new PhaseChangedNotification(stateSnapshot.Phase, null)));

        if (engine.State.Phase == PistonPhase.Testing)
        {
            SendFireAndForget(HostHelpers.ToNotification(
                ProtocolMethods.TestsProgress,
                new TestProgressNotification(
                    stateSnapshot.InProgressSuites,
                    stateSnapshot.CompletedTests,
                    stateSnapshot.TotalExpectedTests)));
        }

        if (engine.State.Phase == PistonPhase.Error && stateSnapshot.LastBuild is not null)
        {
            SendFireAndForget(HostHelpers.ToNotification(
                ProtocolMethods.BuildError,
                new BuildErrorNotification(stateSnapshot.LastBuild)));
        }
    }

    void SendFireAndForget(JsonRpcNotification notification)
    {
        _ = session.SendNotificationAsync(notification, CancellationToken.None)
            .ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    Console.Error.WriteLine($"[piston] Failed to send notification: {t.Exception?.GetBaseException().Message}");
                }
            }, TaskScheduler.Default);
    }
}

// ── One-shot verification ────────────────────────────────────────────────────

static async Task<int> RunVerifyAsync(FileInfo? solutionArg, int timeoutSeconds)
{
    if (timeoutSeconds is < 1 or > 3600)
    {
        Console.Error.WriteLine("error: --timeout must be between 1 and 3600 seconds.");
        return 1;
    }

    using var cts = new CancellationTokenSource();
    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
    var cancelledByUser = 0;
    ConsoleCancelEventHandler cancel = (_, e) =>
    {
        e.Cancel = true;
        _ = Interlocked.Exchange(ref cancelledByUser, 1);
        cts.Cancel();
    };
    Console.CancelKeyPress += cancel;
    using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, e =>
        {
            e.Cancel = true;
            _ = Interlocked.Exchange(ref cancelledByUser, 1);
            cts.Cancel();
        });
    try
    {
        var (solutionPath, _) = HostHelpers.ResolveSolution(solutionArg);
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine the Piston executable path.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(DaemonLauncher).Assembly.Location);
        }
        start.ArgumentList.Add("__verify-worker");
        start.ArgumentList.Add(solutionArg?.FullName ?? "");
        start.ArgumentList.Add(timeoutSeconds.ToString(CultureInfo.InvariantCulture));

        using var worker = new OwnedProcess(start);
        worker.Start();
        var process = worker.Process;
        var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await RedirectedProcessDrain.WaitForProcessExitAsync(process, cts.Token);
            string? cleanupError = null;
            await RedirectedProcessDrain.KillAndWaitAsync(worker, CancellationToken.None, message => cleanupError = message);
            if (cleanupError is not null)
            {
                throw new InvalidOperationException(cleanupError);
            }
            var output = await stdout;
            var error = await stderr;
            Console.Out.Write(output);
            Console.Error.Write(error);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await RedirectedProcessDrain.KillAndWaitAsync(worker, CancellationToken.None,
                message => Console.Error.WriteLine($"error: {message}"));
            if (Volatile.Read(ref cancelledByUser) != 0)
            {
                Console.Error.WriteLine("error: verification cancelled.");
            }
            else
            {
                var result = new VerificationResult(VerificationVerdict.TimedOut,
                    $"No current full result within {timeoutSeconds}s.",
                    VerificationSource.None, 0, null, null);
                Console.WriteLine(VerificationReport.Format(result, solutionPath, mcpToolsAvailable: false));
            }
            return 1;
        }
    }
    catch (Exception ex) when (ex is InvalidOperationException or ExecutionCoordinationException
                               or IOException or UnauthorizedAccessException or OperationCanceledException
                               or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 1;
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }
}

static async Task<int> RunVerifyWorkerAsync(FileInfo? solutionArg, int timeoutSeconds)
{
    try
    {
        var (solutionPath, config) = HostHelpers.ResolveSolution(solutionArg);
        var options = HostHelpers.BuildOptions(solutionPath, 0, null, null, 0, config, ownerHost: "verify");
        await using var engine = new PistonEngine(options);
        await engine.StartAsync(solutionPath);
        var result = await engine.VerifyAsync(TimeSpan.FromSeconds(timeoutSeconds), CancellationToken.None);
        Console.WriteLine(VerificationReport.Format(result, solutionPath, mcpToolsAvailable: false));
        return result.Verdict == VerificationVerdict.Passed ? 0 : 1;
    }
    catch (Exception ex) when (ex is InvalidOperationException or ExecutionCoordinationException
                               or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 1;
    }
}

// ── MCP stdio mode ─────────────────────────────────────────────────────────────

static async Task<int> RunMcpAsync(
    FileInfo? solutionArg,
    int cliDebounceMs,
    string? cliFilter,
    bool? cliCoverage,
    int cliParallelism,
    string? configDirectory)
{
    // stdout carries MCP JSON-RPC only: anything written through Console.Out goes to stderr instead.
    var stdout = Console.OpenStandardOutput();
    var stdin = Console.OpenStandardInput();
    Console.SetOut(Console.Error);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, e =>
        {
            e.Cancel = true;
            cts.Cancel();
        });

    var host = new McpStdioHost(new McpStdioHostOptions
    {
        // Discovery is synchronous file I/O; run it apart so shutdown need not wait for it.
        ResolveEngine = ct => new ValueTask<(string, PistonOptions)>(Task.Run(() =>
        {
            var (solutionPath, config) = HostHelpers.ResolveSolution(solutionArg, configurationDirectory: configDirectory);
            if (config.Dashboard is false)
            {
                Console.Error.WriteLine("[piston] The legacy 'dashboard: false' setting is ignored; the dashboard is always enabled.");
            }
            var options = HostHelpers.BuildOptions(solutionPath, cliDebounceMs, cliFilter, cliCoverage, cliParallelism,
                config, McpStdioHost.OwnerHost);
            return (solutionPath, options);
        }, ct).WaitAsync(ct)),
        Input = stdin,
        Output = stdout,
    });
    return await host.RunAsync(cts.Token);
}

// ── stop command ───────────────────────────────────────────────────────────────

static async Task<int> RunStopAsync(FileInfo? solutionArg, string? cliPipeName, bool force)
{
    string? solutionPath = null;
    string? resolveError = null;
    try
    {
        (solutionPath, var config) = HostHelpers.ResolveSolution(solutionArg);
        var pipeName = cliPipeName ?? config.PipeName ?? NamedPipeListener.GeneratePipeName(solutionPath);
        if (await TryStopViaPipeAsync(pipeName) is { } exitCode)
        {
            return exitCode;
        }
    }
    catch (InvalidOperationException ex)
    {
        // The worktree may have been deleted; fall back to the ownership records.
        resolveError = ex.Message;
    }

    var target = solutionPath ?? solutionArg?.FullName ?? Directory.GetCurrentDirectory();
    var owners = OwnerLookup.FindLive(OwnerLookup.ListAll(), target);
    if (owners.Count == 0)
    {
        if (resolveError is not null)
        {
            Console.Error.WriteLine($"error: {resolveError}");
            Console.Error.WriteLine("No live Piston owner found for this path either. `piston status --all` lists all owners.");
            return 1;
        }

        Console.Error.WriteLine("No daemon running.");
        return 0;
    }

    var exit = 0;
    foreach (var owner in owners)
    {
        var info = owner.Owner;
        Console.Error.WriteLine($"[piston] Live owner not reachable over its pipe: {OwnerLookup.Describe(owner)}");
        if (info?.Host == McpStdioHost.OwnerHost)
        {
            Console.Error.WriteLine("[piston] It serves an agent session (`piston mcp`) and exits when that session ends.");
        }

        if (info is null)
        {
            Console.Error.WriteLine("error: owner details are unavailable, so its process cannot be identified.");
            exit = 1;
            continue;
        }

        if (!force)
        {
            Console.Error.WriteLine($"Re-run with --force to terminate PID {info.ProcessId}.");
            exit = 1;
            continue;
        }

        if (OwnerLookup.VerifyOwnerProcess(owner, OwnerLookup.ListAll(), out var skipReason) is not { } process)
        {
            Console.Error.WriteLine($"[piston] Skipped PID {info.ProcessId}: {skipReason}");
            exit = 1;
            continue;
        }

        if (await OwnerLookup.TerminateAsync(process, TimeSpan.FromSeconds(10)))
        {
            Console.Error.WriteLine($"[piston] Terminated PID {info.ProcessId}.");
        }
        else
        {
            Console.Error.WriteLine($"error: PID {info.ProcessId} did not exit.");
            exit = 1;
        }
    }

    return exit;
}

/// <summary>Stops the daemon behind <paramref name="pipeName"/>; null when no daemon answers on it.</summary>
static async Task<int?> TryStopViaPipeAsync(string pipeName)
{
    await using var client = new RemoteEngineClient(pipeName);

    using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    try
    {
        await client.ConnectAsync(connectCts.Token);
    }
    catch (Exception)
    {
        return null;
    }

    DaemonInfoResponse? info;
    try
    {
        info = await client.GetDaemonInfoAsync();
    }
    catch (InvalidOperationException)
    {
        // Daemons without daemon/info cannot exit on request; stopping the engine is all we can do.
        await client.StopAsync(CancellationToken.None);
        Console.Error.WriteLine("[piston] Engine stopped, but this daemon does not support shutdown; its process is still running.");
        return 1;
    }

    try
    {
        await client.ShutdownDaemonAsync();
    }
    catch (IOException)
    {
        // The daemon may close the pipe before the reply arrives; the exit wait below decides.
    }

    await client.DisposeAsync();

    var pid = info!.ProcessId;
    if (!await WaitForProcessExitAsync(pid, TimeSpan.FromSeconds(30)))
    {
        Console.Error.WriteLine($"error: daemon (PID {pid}) did not exit within 30s.");
        return 1;
    }

    Console.Error.WriteLine($"[piston] Daemon stopped (PID {pid}).");
    return 0;
}

static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout)
{
    // Process.WaitForExitAsync on Unix only notices a non-child process exiting when this process
    // receives SIGCHLD, so it would wait out the timeout; poll instead.
    var deadline = DateTime.UtcNow + timeout;
    while (true)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return true;
            }
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }

        if (DateTime.UtcNow >= deadline)
        {
            return false;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(200));
    }
}

static string DescribeRunDto(TestRunDto run) =>
    $"{run.RunId} | {run.Trigger} | {run.Status} | scope {run.Scope ?? "unknown"} | {run.Freshness} | " +
    $"current full result: {(run.IsCurrentFullResult ? "yes" : "no")} | " +
    $"{run.TotalTests} tests ({run.Passed} passed, {run.Failed} failed, {run.Skipped} skipped)";

// ── status command ─────────────────────────────────────────────────────────────

static async Task<int> RunCoverageExportAsync(FileInfo? solutionArg, string? cliPipeName, string? format, FileInfo? output)
{
    if (!CoverageExporter.TryParseFormat(format, out _))
    {
        Console.Error.WriteLine("error: --format must be lcov or cobertura.");
        return 1;
    }

    string solutionPath;
    PistonConfig config;
    try
    {
        (solutionPath, config) = HostHelpers.ResolveSolution(solutionArg);
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 1;
    }

    var pipeName = cliPipeName ?? config.PipeName ?? NamedPipeListener.GeneratePipeName(solutionPath);
    await using var client = new RemoteEngineClient(pipeName);
    using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    try
    {
        await client.ConnectAsync(connectCts.Token);
    }
    catch
    {
        Console.Error.WriteLine($"error: no daemon running for {solutionPath}. Start one with 'piston daemon'.");
        return 1;
    }

    CoverageExportDto? export;
    try
    {
        export = await client.ExportCoverageAsync(format!);
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 1;
    }

    if (export is null)
    {
        Console.Error.WriteLine("error: the daemon returned no report.");
        return 1;
    }

    if (output is null)
    {
        Console.Out.Write(export.Content);
    }
    else
    {
        output.Directory?.Create();
        await File.WriteAllTextAsync(output.FullName, export.Content);
        Console.Error.WriteLine($"[piston] Wrote {export.FileCount} file(s) to {output.FullName}");
    }

    if (export.StaleFilesSkipped > 0)
    {
        Console.Error.WriteLine($"[piston] Skipped {export.StaleFilesSkipped} file(s) changed since they were measured.");
    }

    return 0;
}

static async Task<int> RunStatusAsync(FileInfo? solutionArg, string? cliPipeName)
{
    string solutionPath;
    PistonConfig config;
    try
    {
        (solutionPath, config) = HostHelpers.ResolveSolution(solutionArg);
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return PrintOwners(solutionArg?.FullName ?? Directory.GetCurrentDirectory()) ? 0 : 1;
    }

    var pipeName = cliPipeName ?? config.PipeName ?? NamedPipeListener.GeneratePipeName(solutionPath);

    await using var client = new RemoteEngineClient(pipeName);

    using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    try
    {
        await client.ConnectAsync(connectCts.Token);
    }
    catch
    {
        if (PrintOwners(solutionPath))
        {
            return 0;
        }

        Console.WriteLine("No daemon running for this solution.");
        Console.WriteLine($"  Solution : {solutionPath}");
        Console.WriteLine($"  Pipe     : {pipeName}");
        return 1;
    }

    var statusTimeout = TimeSpan.FromSeconds(3);
    using var statusCts = new CancellationTokenSource(statusTimeout);
    var snapshotTask = StateSnapshotWaiter.WaitForSnapshotAsync(client, statusTimeout);
    DaemonInfoResponse? info = null;
    try
    {
        info = await client.GetDaemonInfoAsync(statusCts.Token);
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"[piston] Could not retrieve daemon metadata: {ex.Message}");
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("[piston] Could not retrieve daemon metadata: request timed out.");
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"[piston] Could not retrieve daemon metadata: {ex.Message}");
    }

    var snapshot = await snapshotTask;
    snapshot ??= client.CurrentSnapshot;
    Console.WriteLine(snapshot is null
        ? "Daemon is running but no state available yet."
        : "Daemon running.");
    Console.WriteLine($"  Solution : {info?.SolutionPath ?? solutionPath}");
    if (info is not null)
    {
        Console.WriteLine($"  PID      : {info.ProcessId}");
        Console.WriteLine($"  Started  : {info.StartedAt:u}");
        Console.WriteLine($"  Version  : {info.Version ?? "unknown"}");
        Console.WriteLine($"  Web      : {info.WebUrl}");
        Console.WriteLine($"  MCP      : {info.McpUrl ?? "unknown"}");
    }

    Console.WriteLine($"  Pipe     : {pipeName}");
    if (snapshot is null)
    {
        return 0;
    }

    Console.WriteLine($"  Phase    : {snapshot.Phase}");
    Console.WriteLine($"  Tests    : {snapshot.CompletedTests}/{snapshot.TotalExpectedTests}");
    Console.WriteLine($"  Suites   : {snapshot.Suites.Count}");
    Console.WriteLine($"  Latest   : {(snapshot.LastRun is { } last ? DescribeRunDto(last) : "(none)")}");
    if (snapshot.ActiveRun is { } active)
    {
        Console.WriteLine($"  Active   : {DescribeRunDto(active)}");
    }

    return 0;
}

/// <summary>Prints live owners of <paramref name="path"/> found in the ownership records; false when none.</summary>
static bool PrintOwners(string path)
{
    var owners = OwnerLookup.FindLive(OwnerLookup.ListAll(), path);
    foreach (var owner in owners)
    {
        Console.WriteLine($"Owned by a Piston process not reachable over the pipe: {OwnerLookup.Describe(owner)}");
        if (owner.Owner?.Host == McpStdioHost.OwnerHost)
        {
            Console.WriteLine("  (a `piston mcp` agent session; it exits with that session)");
        }
    }

    return owners.Count > 0;
}

static async Task<int> RunStatusAllAsync()
{
    MachineExecutionOverview overview;
    try
    {
        overview = await MachineExecutionOverviewReader.ReadAsync(ExecutionCoordinationDirectory.ResolveDefault());
    }
    catch (ExecutionCoordinationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 1;
    }

    Console.Write(StatusAllFormatter.Format(overview));
    return 0;
}
