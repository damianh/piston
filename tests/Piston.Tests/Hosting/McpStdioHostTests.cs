// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.IO.Pipelines;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Piston.Engine;
using Piston.Engine.Execution;
using Piston.Hosting;
using Piston.Mcp;
using Xunit;

namespace Piston.Tests.Hosting;

public sealed class McpStdioHostTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-mcp-host-{Guid.NewGuid():N}");
    private readonly Pipe _toServer = new();
    private readonly Pipe _toClient = new();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private (McpStdioHost Host, Task<int> Run) Start(McpStdioHostOptions options, CancellationToken ct = default)
    {
        var host = new McpStdioHost(new McpStdioHostOptions
        {
            ResolveEngine = options.ResolveEngine,
            PresenceCheckInterval = options.PresenceCheckInterval,
            DeletionGracePeriod = options.DeletionGracePeriod,
            Input = _toServer.Reader.AsStream(),
            Output = _toClient.Writer.AsStream(),
            MonitorParentProcess = false,
            Log = options.Log ?? (_ => { }),
        });
        return (host, host.RunAsync(ct));
    }

    private Task<McpClient> ConnectAsync(CancellationToken ct = default) => McpClient.CreateAsync(
        new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream()),
        cancellationToken: ct == default ? _ct : ct);

    private static Func<CancellationToken, ValueTask<(string, PistonOptions)>> Resolve(
        string solution, ExecutionCoordinationDirectory directory) =>
        _ => ValueTask.FromResult((solution, new PistonOptions
        {
            SolutionPath = solution,
            ExecutionCoordinationDirectory = directory.BaseDirectory,
            OwnerHost = McpStdioHost.OwnerHost,
        }));

    private async Task WaitForStartupAsync(McpStdioHost host)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (host.Availability.State == EngineAvailabilityState.Starting)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task InitializeAndListTools_DoNotWaitForEngineStartup()
    {
        var solution = CreateWorktree("slow-startup");
        var directory = new ExecutionCoordinationDirectory(Path.Combine(_root, "coordination"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = async ct =>
            {
                await gate.Task.WaitAsync(ct);
                return await Resolve(solution, directory)(ct);
            },
        }, shutdown.Token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var client = await ConnectAsync(timeout.Token);
            Assert.Contains(await client.ListToolsAsync(cancellationToken: timeout.Token), t => t.Name == "verify");
            foreach (var tool in new[] { "verify", "get_coverage" })
            {
                var (isError, text) = await CallAsync(client, tool, ct: timeout.Token);
                Assert.True(isError);
                Assert.Contains("Piston is starting. Retry this tool shortly.", text);
            }
            Assert.Empty(WorktreeOwnership.ListOwners(directory));

            gate.SetResult();
            await WaitForStartupAsync(host);
            var (readyError, readyText) = await CallAsync(client, "get_test_results", ct: _ct);
            Assert.False(readyError, readyText);
            Assert.Contains(solution, readyText);
        }
        finally
        {
            await shutdown.CancelAsync();
            Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30), _ct));
        }
        Assert.Empty(WorktreeOwnership.ListOwners(directory));
    }

    [Fact]
    public async Task InputEofDuringStartup_CancelsAndDrainsResolution()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = async ct =>
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new InvalidOperationException("Startup unexpectedly resumed.");
                }
                finally
                {
                    if (ct.IsCancellationRequested)
                    {
                        cancelled.SetResult();
                    }
                }
            },
        }, _ct);
        await using var client = await ConnectAsync(_ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await _toServer.Writer.CompleteAsync();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), _ct));
        Assert.True(cancelled.Task.IsCompletedSuccessfully);
        Assert.Equal(EngineAvailabilityState.Stopped, host.Availability.State);
    }

    [Fact]
    public async Task Dashboard_StartsAndStopsWithTheSession()
    {
        var solution = CreateWorktree("dashboard");
        var directory = new ExecutionCoordinationDirectory(Path.Combine(_root, "dashboard-coordination"));
        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = Resolve(solution, directory),
        }, _ct);
        var client = await ConnectAsync(_ct);
        await WaitForStartupAsync(host);
        var endpoint = DashboardDiscovery.Inspect(solution, directory);
        Assert.Equal("connected", endpoint.State);
        {
            Assert.StartsWith("http://127.0.0.1:", endpoint.Url);
            using var http = new HttpClient();
            var json = await http.GetStringAsync($"{endpoint.Url}/api/dashboard", _ct);
            Assert.Contains("\"worktreePath\"", json);
            using var ws = new System.Net.WebSockets.ClientWebSocket();
            await ws.ConnectAsync(new Uri(endpoint.Url!.Replace("http:", "ws:") + "/ws"), _ct);
            var buffer = new byte[64 * 1024];
            var response = await ws.ReceiveAsync(buffer.AsMemory(), _ct);
            Assert.Contains("engine/stateSnapshot", System.Text.Encoding.UTF8.GetString(buffer, 0, response.Count));
            await ws.SendAsync(
                """{"jsonrpc":"2.0","id":"machine-overview","method":"machine/getOverview"}"""u8.ToArray().AsMemory(),
                System.Net.WebSockets.WebSocketMessageType.Text, true, _ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                using var message = new MemoryStream();
                do
                {
                    response = await ws.ReceiveAsync(buffer.AsMemory(), timeout.Token);
                    Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Text, response.MessageType);
                    message.Write(buffer, 0, response.Count);
                } while (!response.EndOfMessage);
                using var document = System.Text.Json.JsonDocument.Parse(message.ToArray());
                if (!document.RootElement.TryGetProperty("id", out var id) || id.GetString() != "machine-overview")
                {
                    continue;
                }
                Assert.False(document.RootElement.TryGetProperty("error", out _), document.RootElement.ToString());
                Assert.Equal(System.Text.Json.JsonValueKind.Array,
                    document.RootElement.GetProperty("result").GetProperty("worktrees").ValueKind);
                break;
            }
        }
        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30), _ct));
        Assert.Empty(WorktreeOwnership.ListOwners(directory));
        using var httpAfterShutdown = new HttpClient();
        _ = await Assert.ThrowsAsync<HttpRequestException>(() => httpAfterShutdown.GetAsync($"{endpoint.Url}/api/dashboard", _ct));
    }

    private static async Task<(bool IsError, string Text)> CallAsync(
        McpClient client,
        string tool,
        Dictionary<string, object?>? arguments = null, CancellationToken ct = default)
    {
        var result = await client.CallToolAsync(tool, arguments ?? new Dictionary<string, object?>(), cancellationToken: ct);
        return (result.IsError == true, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }

    private string CreateWorktree(string name)
    {
        var worktree = Path.Combine(_root, name);
        _ = Directory.CreateDirectory(Path.Combine(worktree, ".git"));
        var solution = Path.Combine(worktree, "App.slnx");
        File.WriteAllText(solution, "<Solution />");
        return solution;
    }

    [Fact]
    public async Task CancellationDuringEngineStartup_ExitsAndReleasesOwnership()
    {
        var solution = CreateWorktree("startup-cancel");
        var coordination = Path.Combine(_root, "coordination");
        using var cts = new CancellationTokenSource();
        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = Resolve(solution, new ExecutionCoordinationDirectory(coordination)),
            Log = message =>
            {
                if (message.StartsWith("[piston] Worktree ownership acquired.", StringComparison.Ordinal))
                {
                    cts.Cancel();
                }
            },
        }, cts.Token);

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30), _ct));
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(EngineAvailabilityState.Stopped, host.Availability.State);
        Assert.Empty(WorktreeOwnership.ListOwners(new ExecutionCoordinationDirectory(coordination)));
    }

    [Fact]
    public async Task StartupError_EveryToolReportsIt_AndInputEofExits()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = async ct =>
            {
                await gate.Task.WaitAsync(ct);
                throw new InvalidOperationException("No solution found in '/nowhere'.");
            },
        }, _ct);
        var client = await ConnectAsync(_ct);

        var tools = await client.ListToolsAsync(cancellationToken: _ct);
        var verify = Assert.Single(tools, t => t.Name == "verify");
        Assert.Contains("explicit consent", verify.Description);

        gate.SetResult();
        await WaitForStartupAsync(host);
        var (isError, text) = await CallAsync(client, "verify", ct: _ct);
        Assert.True(isError);
        Assert.Contains("Piston could not start: No solution found in '/nowhere'.", text);
        Assert.DoesNotContain("dotnet test", text);

        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), _ct));
    }

    [Fact]
    public async Task OwnedElsewhere_ServesMcpButStartsNoEngine()
    {
        var solution = CreateWorktree("owned");
        var coordination = Path.Combine(_root, "coordination");
        var directory = new ExecutionCoordinationDirectory(coordination);
        directory.EnsureReady();
        using var owner = WorktreeOwnership.Acquire(directory, solution, "daemon");

        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = Resolve(solution, directory),
        }, _ct);
        var client = await ConnectAsync(_ct);
        await WaitForStartupAsync(host);

        foreach (var tool in new[] { "verify", "run_tests", "get_test_run", "get_test_result", "get_test_results", "get_test_history", "clear_results" })
        {
            var args = tool == "get_test_result"
                ? new Dictionary<string, object?> { ["test"] = "Missing.Test" }
                : null;
            var (isError, text) = await CallAsync(client, tool, args, _ct);
            Assert.True(isError, tool);
            Assert.Contains($"Piston owned by another process (PID {Environment.ProcessId}, daemon", text);
            Assert.DoesNotContain("dotnet test", text);
        }

        Assert.Equal(EngineAvailabilityState.OwnedElsewhere, host.Availability.State);

        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), _ct));

        // The rejected server never took (or released) ownership: the original owner still holds it.
        Assert.Equal(OwnershipLiveness.Live, Assert.Single(WorktreeOwnership.ListOwners(directory)).Liveness);
    }

    [Fact]
    public async Task OwnedElsewhere_LeavesWorktreeFilesUntouched()
    {
        var solution = CreateWorktree("owned-files");
        var worktree = Path.GetDirectoryName(solution)!;
        var coordination = Path.Combine(_root, "coordination");
        var directory = new ExecutionCoordinationDirectory(coordination);
        directory.EnsureReady();
        using var owner = WorktreeOwnership.Acquire(directory, solution, "daemon");

        // The live owner's diagnostics log must survive a refused `piston mcp`.
        var log = Path.Combine(worktree, ".piston", "diagnostics.log");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, "owner log\n");
        var before = Snapshot(worktree);

        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = Resolve(solution, directory),
        }, _ct);
        var client = await ConnectAsync(_ct);
        await WaitForStartupAsync(host);
        var (isError, _) = await CallAsync(client, "verify", ct: _ct);
        Assert.True(isError);
        Assert.Equal(EngineAvailabilityState.OwnedElsewhere, host.Availability.State);

        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), _ct));

        Assert.Equal("owner log\n", File.ReadAllText(log));
        Assert.Equal(before, Snapshot(worktree));

        static string Snapshot(string root) => string.Join("\n", Directory
            .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(p => File.Exists(p)
                ? $"{p}|{new FileInfo(p).Length}|{File.GetLastWriteTimeUtc(p):O}"
                : p));
    }

    [Fact]
    public async Task WorktreeDeleted_ToolsReportIt_ThenExitsAndReleasesOwnership()
    {
        var solution = CreateWorktree("deleted");
        var coordination = Path.Combine(_root, "coordination");
        var directory = new ExecutionCoordinationDirectory(coordination);

        var (host, run) = Start(new McpStdioHostOptions
        {
            ResolveEngine = Resolve(solution, directory),
            PresenceCheckInterval = TimeSpan.FromMilliseconds(50),
            DeletionGracePeriod = TimeSpan.FromSeconds(2),
        }, _ct);
        var client = await ConnectAsync(_ct);
        await WaitForStartupAsync(host);
        Assert.Equal("mcp", Assert.Single(WorktreeOwnership.ListOwners(directory)).Owner!.Host);

        await DeleteDirectoryWithRetryAsync(Path.GetDirectoryName(solution)!);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (host.Availability.State != EngineAvailabilityState.WorktreeDeleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, _ct);
        }

        var (isError, text) = await CallAsync(client, "get_test_run", ct: _ct);
        Assert.True(isError);
        Assert.Contains("no longer exists", text);

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30), _ct));
        Assert.Empty(WorktreeOwnership.ListOwners(directory));
        await client.DisposeAsync();
    }

    // Windows can briefly hold handles (e.g. antivirus, file watchers) after a file is closed.
    private static async Task DeleteDirectoryWithRetryAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                await Task.Delay(100);
            }
        }
    }
}
