// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

/// <summary>
/// Drives <see cref="MtpServerSession.ExchangeAsync"/> against an in-process fake test host over a
/// loopback socket.
/// </summary>
public sealed class MtpServerSessionTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly MtpServerSession.StageTimeouts Short = new(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));

    // For exchanges expected to complete: a loaded CI runner can take longer than Short to answer.
    private static readonly MtpServerSession.StageTimeouts Generous = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

    [Fact]
    public async Task CompletedRequest_CancellationDuringControllerExit_KillsAndDrainsHost()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(typeof(TestProcessHost.Program).Assembly.Location);
        start.ArgumentList.Add("--hold-output");
        using var process = new OwnedProcess(start);
        process.Start();
        process.Process.BeginOutputReadLine();
        process.Process.BeginErrorReadLine();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var ending = MtpServerSession.EndAsync(process, MtpServerSession.Outcome.Completed, null,
            new MtpServerSession.HostOutput(null), null, MtpServerSession.ControllerExitTimeout, stop.Token);
        (ending.IsCompleted).ShouldBeFalse();
        await stop.CancelAsync();

        var result = await ending.WaitAsync(TimeSpan.FromSeconds(20), _ct);

        (result.Outcome).ShouldBe(MtpServerSession.Outcome.Cancelled);
        (process.Process.HasExited).ShouldBeTrue();
    }

    [Fact]
    public async Task MissingHostExecutable_ReturnsNotStarted()
    {
        var result = await MtpServerSession.RunAsync(
            $"piston-missing-host-{Guid.NewGuid():N}",
            Path.GetTempPath(),
            MtpServerSession.DiscoverMethod,
            tests: null,
            _ => { },
            _ct);

        (result.Outcome).ShouldBe(MtpServerSession.Outcome.NotStarted);
        (result.Error).StartsWith("Could not start the test host:", StringComparison.Ordinal).ShouldBeTrue();
        (result.Stderr).ShouldBeEmpty();
    }

    [Fact]
    public async Task HostExitingBeforeConnect_ReturnsDrainedStderr()
    {
        var result = await MtpServerSession.RunAsync(
            typeof(TestProcessHost.Program).Assembly.Location,
            Path.GetTempPath(),
            MtpServerSession.DiscoverMethod,
            tests: null,
            _ => { },
            _ct);

        (result.Outcome).ShouldBe(MtpServerSession.Outcome.NotStarted);
        (result.Stderr).ShouldBe(["Test host failed before connecting."]);
    }

    [Fact]
    public async Task HostStallingBeforeInitialize_TimesOut()
    {
        var (outcome, error) = await ExchangeAsync(MtpServerSession.DiscoverMethod, Short, async (host, ct) =>
        {
            _ = await ReadAsync(host, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }, _ct);

        (outcome).ShouldBe(MtpServerSession.Outcome.TimedOut);
        (error).Contains("initialization", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task HostStallingDuringDiscovery_TimesOut()
    {
        var (outcome, error) = await ExchangeAsync(MtpServerSession.DiscoverMethod, Short, async (host, ct) =>
        {
            await InitializeAsync(host, ct);
            _ = await ReadAsync(host, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }, _ct);

        (outcome).ShouldBe(MtpServerSession.Outcome.TimedOut);
        (error).Contains("discovery", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task SlowTestExecution_IsNotBoundedByStageTimeouts()
    {
        // Initialization gets enough time to succeed under load; execution then outlasts both stage timeouts.
        var timeouts = new MtpServerSession.StageTimeouts(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200));
        var (outcome, error) = await ExchangeAsync(MtpServerSession.RunMethod, timeouts, async (host, ct) =>
        {
            await InitializeAsync(host, ct);
            _ = await ReadAsync(host, ct);
            await Task.Delay(TimeSpan.FromSeconds(2.5), ct);
            await WriteAsync(host, """{"jsonrpc":"2.0","id":2,"result":{}}""", ct);
            await Task.Delay(Timeout.Infinite, ct);
        }, _ct);

        (outcome).ShouldBe(MtpServerSession.Outcome.Completed);
        (error).ShouldBeNull();
    }

    [Fact]
    public async Task RejectedDiscovery_CompletesWithError()
    {
        var (outcome, error) = await ExchangeAsync(MtpServerSession.DiscoverMethod, Generous, async (host, ct) =>
        {
            await InitializeAsync(host, ct);
            _ = await ReadAsync(host, ct);
            await WriteAsync(host, """{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"nope"}}""", ct);
            await Task.Delay(Timeout.Infinite, ct);
        }, _ct);

        (outcome).ShouldBe(MtpServerSession.Outcome.Completed);
        (error).ShouldBe("nope");
    }

    [Fact]
    public async Task CallerCancellation_IsDistinctFromTimeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var (outcome, error) = await ExchangeAsync(
            MtpServerSession.DiscoverMethod,
            new MtpServerSession.StageTimeouts(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)),
            async (host, ct) =>
            {
                _ = await ReadAsync(host, ct);
                await Task.Delay(Timeout.Infinite, ct);
            },
            cts.Token);

        (outcome).ShouldBe(MtpServerSession.Outcome.Cancelled);
        (error).ShouldBeNull();
    }

    [Fact]
    public async Task Connection_ServesSeveralRequestsAfterOneInitialize()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, _ct);
        using var server = await listener.AcceptTcpClientAsync(_ct);

        var hostTask = Task.Run(async () =>
        {
            var host = server.GetStream();
            await InitializeAsync(host, _ct);
            var ids = new List<int>();
            for (var i = 0; i < 2; i++)
            {
                using var request = await ReadAsync(host, _ct);
                var id = request.RootElement.GetProperty("id").GetInt32();
                ids.Add(id);
                await WriteAsync(host, $$$"""{"jsonrpc":"2.0","method":"testing/testUpdates/tests","params":{"changes":[{"node":{"uid":"t{{{id}}}"}}]}}""", _ct);
                await WriteAsync(host, $$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{}}""", _ct);
            }

            return ids;
        }, _ct);

        using var connection = new MtpServerSession.Connection(client.GetStream());
        var uids = new List<string?>();
        ((await connection.InitializeAsync(Generous.Initialize, _ct)).Outcome).ShouldBe(MtpServerSession.Outcome.Completed);
        var first = await connection.RequestAsync(MtpServerSession.DiscoverMethod, null, n => uids.Add(n[0].GetProperty("uid").GetString()), Generous, _ct);
        var second = await connection.RequestAsync(MtpServerSession.RunMethod, null, n => uids.Add(n[0].GetProperty("uid").GetString()), Generous, _ct);

        (first).ShouldBe((MtpServerSession.Outcome.Completed, (string?)null));
        (second).ShouldBe((MtpServerSession.Outcome.Completed, (string?)null));
        (connection.ReportedNodes).ShouldBeTrue();
        (await hostTask.WaitAsync(TimeSpan.FromSeconds(20), _ct)).ShouldBe([2, 3]);
        (uids).ShouldBe(["t2", "t3"]);
    }

    [Fact]
    public async Task PassiveNode_RequestGoesToTheTestHostThatConnectsNext()
    {
        // As a test host controller (coverage) does: the first connection is a passive node that only
        // pushes attachments, and the test host it launches connects next and serves the request.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var (controllerClient, controllerServer) = await ConnectAsync(listener, _ct);
        using var controllerClientLifetime = controllerClient;
        using var controllerServerLifetime = controllerServer;
        TcpClient? hostServer = null;

        var controllerTask = Task.Run(async () =>
        {
            var controller = controllerServer.GetStream();
            using var initialize = await ReadAsync(controller, _ct);
            await WriteAsync(controller,
                """{"jsonrpc":"2.0","id":1,"result":{"capabilities":{"testing":{"multipleConnectionProvider":true}}}}""", _ct);
            await WriteAsync(controller,
                """{"jsonrpc":"2.0","method":"testing/testUpdates/attachments","params":{"attachments":[{"uri":"file:///r.cobertura.xml"}]}}""", _ct);
            try
            {
                using var unexpected = await ReadAsync(controller, _ct);
                return unexpected.RootElement.GetProperty("method").GetString();
            }
            catch (IOException)
            {
                return null;
            }
        }, _ct);

        async Task<Stream?> AcceptNextAsync(CancellationToken ct)
        {
            var (client, server) = await ConnectAsync(listener, ct);
            hostServer = server;
            _ = Task.Run(async () =>
            {
                var host = server.GetStream();
                await InitializeAsync(host, _ct);
                using var request = await ReadAsync(host, _ct);
                (request.RootElement.GetProperty("method").GetString()).ShouldBe(MtpServerSession.RunMethod);
                await WriteAsync(host, """{"jsonrpc":"2.0","method":"testing/testUpdates/tests","params":{"changes":[{"node":{"uid":"t1"}}]}}""", _ct);
                await WriteAsync(host, """{"jsonrpc":"2.0","id":2,"result":{}}""", _ct);
            }, _ct);
            return client.GetStream();
        }

        var uids = new List<string?>();
        var (outcome, error) = await MtpServerSession.ExchangeAsync(
                controllerClient.GetStream(), MtpServerSession.RunMethod, tests: null,
                nodes => uids.Add(nodes[0].GetProperty("uid").GetString()), Generous, _ct, AcceptNextAsync)
            .WaitAsync(TimeSpan.FromSeconds(20), _ct);

        using var hostServerLifetime = hostServer;
        ((outcome, error)).ShouldBe((MtpServerSession.Outcome.Completed, (string?)null));
        (uids).ShouldBe(["t1"]);
        (await controllerTask.WaitAsync(TimeSpan.FromSeconds(20), _ct)).ShouldBeNull();
    }

    [Fact]
    public async Task PassiveNode_WithoutAFurtherConnection_IsNotStarted()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var (client, server) = await ConnectAsync(listener, _ct);
        using var clientLifetime = client;
        using var serverLifetime = server;
        var controllerTask = Task.Run(async () =>
        {
            using var initialize = await ReadAsync(server.GetStream(), _ct);
            await WriteAsync(server.GetStream(),
                """{"jsonrpc":"2.0","id":1,"result":{"capabilities":{"testing":{"multipleConnectionProvider":true}}}}""", _ct);
        }, _ct);

        var (outcome, _) = await MtpServerSession.ExchangeAsync(
                client.GetStream(), MtpServerSession.RunMethod, tests: null, _ => { }, Generous, _ct, _ => Task.FromResult<Stream?>(null))
            .WaitAsync(TimeSpan.FromSeconds(20), _ct);
        await controllerTask;

        (outcome).ShouldBe(MtpServerSession.Outcome.NotStarted);
    }

    [Fact]
    public void CreateStartInfo_AppendsHostArguments()
    {
        var psi = MtpServerSession.CreateStartInfo("/sln/bin/Tests.dll", "/sln", 1234, "--coverage --results-directory \"/tmp/r\"");

        (psi.Arguments).EndsWith("--client-port 1234 --coverage --results-directory \"/tmp/r\"", StringComparison.Ordinal).ShouldBeTrue();
        (psi.Environment[MtpServerSession.DotnetTestWorkingDirectoryVariable]).ShouldBe("/sln");
    }

    [Fact]
    public void CreateStartInfo_DoesNotMarkColdHostsWarm()
    {
        // Even when this test itself runs in a warm host.
        var psi = MtpServerSession.CreateStartInfo("/sln/bin/Tests.dll", "/sln", 1234);

        (psi.Environment.ContainsKey(MtpServerSession.WarmHostVariable)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("/sln/bin/Tests.dll", "dotnet")]
    [InlineData("/sln/bin/Tests", "/sln/bin/Tests")]
    public void CreateStartInfo_StartsTheHostInTheSolutionDirectory(string appPath, string fileName)
    {
        var psi = MtpServerSession.CreateStartInfo(appPath, "/sln", 1234);

        (psi.WorkingDirectory).ShouldBe("/sln");
        (psi.Environment[MtpServerSession.DotnetTestWorkingDirectoryVariable]).ShouldBe("/sln");
        (psi.FileName).ShouldBe(fileName);
        (psi.Arguments).EndsWith("--server --client-host 127.0.0.1 --client-port 1234", StringComparison.Ordinal).ShouldBeTrue();
    }

    // ── Fake host ─────────────────────────────────────────────────────────────

    private static async Task<(MtpServerSession.Outcome Outcome, string? Error)> ExchangeAsync(
        string method,
        MtpServerSession.StageTimeouts timeouts,
        Func<NetworkStream, CancellationToken, Task> host,
        CancellationToken ct = default)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var server = await listener.AcceptTcpClientAsync();

        using var stopHost = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var hostTask = Task.Run(async () =>
        {
            try
            {
                await host(server.GetStream(), stopHost.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }
        });

        try
        {
            return await MtpServerSession.ExchangeAsync(client.GetStream(), method, tests: null, _ => { }, timeouts, ct)
                .WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await stopHost.CancelAsync();
            await hostTask;
        }
    }

    private static async Task<(TcpClient Client, TcpClient Server)> ConnectAsync(TcpListener listener, CancellationToken ct)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        return (client, await listener.AcceptTcpClientAsync(ct));
    }

    private static async Task InitializeAsync(NetworkStream host, CancellationToken ct)
    {
        using var initialize = await ReadAsync(host, ct);
        (initialize.RootElement.GetProperty("method").GetString()).ShouldBe("initialize");
        await WriteAsync(host, """{"jsonrpc":"2.0","id":1,"result":{}}""", ct);
    }

    private static async Task<JsonDocument> ReadAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, ct) == 0)
            {
                throw new IOException("Closed.");
            }

            _ = header.Append((char)one[0]);
        }

        var length = int.Parse(header.ToString().Split(':')[1].Trim(), CultureInfo.InvariantCulture);
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        return JsonDocument.Parse(body);
    }

    private static async Task WriteAsync(NetworkStream stream, string json, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(json);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n"), ct);
        await stream.WriteAsync(body, ct);
    }
}
