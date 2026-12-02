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
            SolutionPath = options.SolutionPath,
            EngineOptions = options.EngineOptions,
            StartupError = options.StartupError,
            PresenceCheckInterval = options.PresenceCheckInterval,
            DeletionGracePeriod = options.DeletionGracePeriod,
            Input = _toServer.Reader.AsStream(),
            Output = _toClient.Writer.AsStream(),
            MonitorParentProcess = false,
            Log = options.Log ?? (_ => { }),
        });
        return (host, host.RunAsync(ct));
    }

    private Task<McpClient> ConnectAsync() => McpClient.CreateAsync(
        new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream()));

    [Fact]
    public async Task Dashboard_StartsAndStopsWithTheSession()
    {
        var solution = CreateWorktree("dashboard");
        var directory = new ExecutionCoordinationDirectory(Path.Combine(_root, "dashboard-coordination"));
        var (_, run) = Start(new McpStdioHostOptions
        {
            SolutionPath = solution,
            EngineOptions = new PistonOptions
            {
                SolutionPath = solution,
                ExecutionCoordinationDirectory = directory.BaseDirectory,
                OwnerHost = McpStdioHost.OwnerHost,
            },
        }, _ct);
        var client = await ConnectAsync();
        var endpoint = DashboardDiscovery.Inspect(solution, directory);
        (endpoint.State).ShouldBe("connected");
        {
            (endpoint.Url).ShouldStartsWith("http://127.0.0.1:");
            using var http = new HttpClient();
            var json = await http.GetStringAsync($"{endpoint.Url}/api/dashboard", _ct);
            (json).ShouldContain("\"worktreePath\"");
            using var ws = new System.Net.WebSockets.ClientWebSocket();
            await ws.ConnectAsync(new Uri(endpoint.Url!.Replace("http:", "ws:") + "/ws"), _ct);
            var buffer = new byte[64 * 1024];
            var response = await ws.ReceiveAsync(buffer.AsMemory(), _ct);
            (System.Text.Encoding.UTF8.GetString(buffer, 0, response.Count)).ShouldContain("engine/stateSnapshot");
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
                    (response.MessageType).ShouldBe(System.Net.WebSockets.WebSocketMessageType.Text);
                    message.Write(buffer, 0, response.Count);
                } while (!response.EndOfMessage);
                using var document = System.Text.Json.JsonDocument.Parse(message.ToArray());
                if (!document.RootElement.TryGetProperty("id", out var id) || id.GetString() != "machine-overview")
                {
                    continue;
                }
                (document.RootElement.TryGetProperty("error", out _)).ShouldBeFalse(document.RootElement.ToString());
                (document.RootElement.GetProperty("result").GetProperty("worktrees").ValueKind).ShouldBe(System.Text.Json.JsonValueKind.Array);
                break;
            }
        }
        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        (await run.WaitAsync(TimeSpan.FromSeconds(30), _ct)).ShouldBe(0);
        (WorktreeOwnership.ListOwners(directory)).ShouldBeEmpty();
        using var httpAfterShutdown = new HttpClient();
        _ = await (() => httpAfterShutdown.GetAsync($"{endpoint.Url}/api/dashboard", _ct)).ShouldThrowExactlyAsync<HttpRequestException>();
    }

    [Fact]
    public async Task UntrustedRepository_RefusesToolsUntilUserTrustsIt()
    {
        var solution = CreateWorktree("untrusted");
        var trustPath = Path.Combine(_root, "trust", "repositories.json");
        var directory = new ExecutionCoordinationDirectory(Path.Combine(_root, "untrusted-coordination"));
        var (host, run) = Start(new McpStdioHostOptions
        {
            SolutionPath = solution,
            EngineOptions = new PistonOptions
            {
                SolutionPath = solution,
                RequireTrust = true,
                RepositoryTrustStorePath = trustPath,
                ExecutionCoordinationDirectory = directory.BaseDirectory,
                CoverageEnabled = false,
                HistoryEnabled = false,
                PersistResults = false,
            },
        }, _ct);
        var client = await ConnectAsync();
        try
        {
            var (isError, text) = await CallAsync(client, "verify");
            (isError).ShouldBeTrue();
            (text).ShouldContain("not trusted for builds and tests");
            (host.Availability.State).ShouldBe(EngineAvailabilityState.AwaitingTrust);

            var trustStore = new RepositoryTrustStore(trustPath);
            trustStore.Trust(CloneIdentity.FromWorktreePath(Path.GetDirectoryName(solution)!));
            await WaitForAvailabilityAsync(host, EngineAvailabilityState.Available);

            var (readError, _) = await CallAsync(client, "get_test_results");
            (readError).ShouldBeFalse();
        }
        finally
        {
            await client.DisposeAsync();
            await _toServer.Writer.CompleteAsync();
            (await run.WaitAsync(TimeSpan.FromSeconds(30), _ct)).ShouldBe(0);
        }
    }

    private static async Task<(bool IsError, string Text)> CallAsync(
        McpClient client,
        string tool,
        Dictionary<string, object?>? arguments = null)
    {
        var result = await client.CallToolAsync(tool, arguments ?? new Dictionary<string, object?>());
        return (result.IsError == true, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }

    private static async Task WaitForAvailabilityAsync(McpStdioHost host, EngineAvailabilityState expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (host.Availability.State != expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        (host.Availability.State).ShouldBe(expected);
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
            SolutionPath = solution,
            EngineOptions = new PistonOptions { SolutionPath = solution, ExecutionCoordinationDirectory = coordination },
            Log = message =>
            {
                if (message.StartsWith("[piston] Starting engine", StringComparison.Ordinal))
                {
                    cts.Cancel();
                }
            },
        }, cts.Token);

        (cts.IsCancellationRequested).ShouldBeTrue();
        (await run.WaitAsync(TimeSpan.FromSeconds(30), _ct)).ShouldBe(0);
        (host.Availability.State).ShouldBe(EngineAvailabilityState.Stopped);
        (WorktreeOwnership.ListOwners(new ExecutionCoordinationDirectory(coordination))).ShouldBeEmpty();
    }

    [Fact]
    public async Task StartupError_EveryToolReportsIt_AndInputEofExits()
    {
        var (_, run) = Start(new McpStdioHostOptions { StartupError = "No solution found in '/nowhere'." }, _ct);
        var client = await ConnectAsync();

        var tools = await client.ListToolsAsync(cancellationToken: _ct);
        var verify = (tools).Where(t => t.Name == "verify").ShouldHaveSingleItem();
        (verify.Description).ShouldContain("explicit consent");

        var (isError, text) = await CallAsync(client, "verify");
        (isError).ShouldBeTrue();
        (text).ShouldContain("Piston could not start: No solution found in '/nowhere'.");
        (text).ShouldNotContain("dotnet test");

        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        (await run.WaitAsync(TimeSpan.FromSeconds(15), _ct)).ShouldBe(0);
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
            SolutionPath = solution,
            EngineOptions = new PistonOptions { SolutionPath = solution, ExecutionCoordinationDirectory = coordination },
        }, _ct);
        var client = await ConnectAsync();

        foreach (var tool in new[] { "verify", "run_tests", "get_test_run", "get_test_result", "get_test_results", "get_test_history", "clear_results" })
        {
            var args = tool == "get_test_result"
                ? new Dictionary<string, object?> { ["test"] = "Missing.Test" }
                : null;
            var (isError, text) = await CallAsync(client, tool, args);
            (isError).ShouldBeTrue(tool);
            (text).ShouldContain($"Piston owned by another process (PID {Environment.ProcessId}, daemon");
            (text).ShouldNotContain("dotnet test");
        }

        (host.Availability.State).ShouldBe(EngineAvailabilityState.OwnedElsewhere);

        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        (await run.WaitAsync(TimeSpan.FromSeconds(15), _ct)).ShouldBe(0);

        // The rejected server never took (or released) ownership: the original owner still holds it.
        ((WorktreeOwnership.ListOwners(directory)).ShouldHaveSingleItem().Liveness).ShouldBe(OwnershipLiveness.Live);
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
            SolutionPath = solution,
            EngineOptions = new PistonOptions { SolutionPath = solution, ExecutionCoordinationDirectory = coordination },
        }, _ct);
        var client = await ConnectAsync();
        var (isError, _) = await CallAsync(client, "verify");
        (isError).ShouldBeTrue();
        (host.Availability.State).ShouldBe(EngineAvailabilityState.OwnedElsewhere);

        await client.DisposeAsync();
        await _toServer.Writer.CompleteAsync();
        (await run.WaitAsync(TimeSpan.FromSeconds(15), _ct)).ShouldBe(0);

        (File.ReadAllText(log)).ShouldBe("owner log\n");
        (Snapshot(worktree)).ShouldBe(before);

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
            SolutionPath = solution,
            EngineOptions = new PistonOptions
            {
                SolutionPath = solution,
                ExecutionCoordinationDirectory = coordination,
                OwnerHost = McpStdioHost.OwnerHost,
            },
            PresenceCheckInterval = TimeSpan.FromMilliseconds(50),
            DeletionGracePeriod = TimeSpan.FromSeconds(2),
        }, _ct);
        var client = await ConnectAsync();
        ((WorktreeOwnership.ListOwners(directory)).ShouldHaveSingleItem().Owner!.Host).ShouldBe("mcp");

        await DeleteDirectoryWithRetryAsync(Path.GetDirectoryName(solution)!);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (host.Availability.State != EngineAvailabilityState.WorktreeDeleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, _ct);
        }

        var (isError, text) = await CallAsync(client, "get_test_run");
        (isError).ShouldBeTrue();
        (text).ShouldContain("no longer exists");

        (await run.WaitAsync(TimeSpan.FromSeconds(30), _ct)).ShouldBe(0);
        (WorktreeOwnership.ListOwners(directory)).ShouldBeEmpty();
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
