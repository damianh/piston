// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Net.WebSockets;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Piston.Engine;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Piston.Hosting.Protocol;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Piston.Protocol.Transports;
using Xunit;

namespace Piston.Tests.Protocol;

public sealed class ProtocolRouterTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static string UniquePipeName() =>
        $"piston-router-{Guid.NewGuid():N}";

    [Fact]
    public async Task BrowserWebSocket_CanReadVersionButNotProcessInfo()
    {
        await using var router = new ProtocolRouter(new StubEngine());

        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        _ = app.UseWebSockets();
        _ = app.Map("/ws", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await router.AddWebSocketSessionAsync(socket, context.RequestAborted);
        });
        await app.StartAsync(_ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/ws"), _ct);
        var buffer = new byte[64 * 1024];
        _ = await client.ReceiveAsync(buffer.AsMemory(), _ct);

        var version = await SendRequestAsync(client, buffer, "version", ProtocolMethods.DaemonVersion);
        Assert.Null(version.Error);
        var expectedVersion = typeof(ProtocolRouter).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.NotNull(expectedVersion);
        Assert.Equal(expectedVersion, version.Result?.GetValue<string>());

        var processInfo = await SendRequestAsync(client, buffer, "info", ProtocolMethods.DaemonInfo);
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, processInfo.Error?.Code);

        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", _ct);
    }

    private async Task<JsonRpcResponse> SendRequestAsync(
        ClientWebSocket client, byte[] buffer, string id, string method)
    {
        var request = JsonRpcSerializer.Serialize(new JsonRpcRequest(id, method));
        await client.SendAsync(request, WebSocketMessageType.Text, true, _ct);
        var received = await client.ReceiveAsync(buffer.AsMemory(), _ct);
        return Assert.IsType<JsonRpcResponse>(
            JsonRpcSerializer.DeserializeMessage(buffer.AsMemory(0, received.Count)));
    }

    [Fact]
    public async Task QueueIsIncludedOnConnectAndChangesAreBroadcast()
    {
        var pipeName = UniquePipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var engine = new StubEngine();
        engine.PublishQueue(engine.Queue with
        {
            Items =
            [
                new QueueItem(
                    new WorkId(42), WorkKind.TestProject, @"C:\repo\tests.csproj", null,
                    WorkState.WaitingForResource, 1, null, WorkLane.Interactive,
                    new WorkOrigin("Targeted", [@"C:\repo\A.cs"], "run-1"),
                    "Example", 1, new WorkProgress(2, 3), DateTimeOffset.UnixEpoch, null, null,
                    new WaitingFor("Outputs", new WorkId(7)), null,
                    [new QueueEvent(DateTimeOffset.UnixEpoch, "Queued")], 0, null)
                {
                    InputStamp = new WorkInputStamp(
                        SourceInputScope.ForDirectory(Path.GetTempPath()), new SourceFingerprint("test", "abc", 3), 9),
                },
            ],
        });
        await using var router = new ProtocolRouter(engine, new NamedPipeListener(pipeName));
        var routerTask = router.RunAsync(cts.Token);
        await using var client = new NamedPipeClientTransport(pipeName);
        await client.ConnectAsync(cts.Token);

        var initial = JsonRpcSerializer.DeserializeNotification(await client.ReceiveAsync(cts.Token));
        Assert.Equal(0, initial.Params!["queue"]!["version"]!.GetValue<long>());
        Assert.Equal(2, initial.Params["queue"]!["workers"]!["total"]!.GetValue<int>());
        var item = initial.Params["queue"]!["items"]![0]!;
        Assert.Equal(42, item["id"]!.GetValue<long>());
        Assert.Equal("Interactive", item["lane"]!.GetValue<string>());
        Assert.Equal("WaitingForResource", item["state"]!.GetValue<string>());
        Assert.Equal(7, item["waitingFor"]!["item"]!.GetValue<long>());
        Assert.Equal("run-1", item["origin"]!["runId"]!.GetValue<string>());
        Assert.Equal(2, item["progress"]!["done"]!.GetValue<int>());
        Assert.Equal("Queued", item["events"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("abc", item["inputStamp"]!["fingerprint"]!["value"]!.GetValue<string>());
        Assert.Equal(9, item["inputStamp"]!["generation"]!.GetValue<long>());

        var waiting = Assert.Single(engine.Queue.Items);
        engine.PublishQueue(engine.Queue with
        {
            Version = 1,
            Paused = true,
            Items =
            [
                waiting with
                {
                    IsCancelling = true,
                    WaitingFor = new WaitingFor("Waiting for exclusive test resources.")
                    {
                        TestResources = new TestResourceWait(TestResourceWaitState.Waiting, ["port:5432"], true,
                            [new TestResourceBlocker("port:5432", TestResourceBlockerKind.Held, 17, @"C:\other", "Other.csproj", DateTimeOffset.UnixEpoch)],
                            0, DateTimeOffset.UnixEpoch, null),
                    },
                },
            ],
        });
        var update = JsonRpcSerializer.DeserializeNotification(await client.ReceiveAsync(cts.Token));
        Assert.Equal(ProtocolMethods.EngineQueueSnapshot, update.Method);
        Assert.Equal(1, update.Params!["version"]!.GetValue<long>());
        Assert.True(update.Params["paused"]!.GetValue<bool>());
        var updated = update.Params["items"]![0]!;
        Assert.True(updated["isCancelling"]!.GetValue<bool>());
        var blocker = updated["waitingFor"]!["testResources"]!["blockedBy"]![0]!;
        Assert.Equal("port:5432", blocker["resource"]!.GetValue<string>());
        Assert.Equal(@"C:\other", blocker["worktree"]!.GetValue<string>());

        await cts.CancelAsync();
        await routerTask;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task EngineActivity_IsMappedAndBroadcastToClient()
    {
        var pipeName = UniquePipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var router = new ProtocolRouter(new StubEngine(), new NamedPipeListener(pipeName));
        var routerTask = router.RunAsync(cts.Token);
        await using var client = new NamedPipeClientTransport(pipeName);
        await client.ConnectAsync(cts.Token);
        _ = await client.ReceiveAsync(cts.Token);
        var activity = new BuildCompletedActivityEvent("/repo/Test.slnx", false, 12.5, ["CS0001"])
        {
            Timestamp = DateTimeOffset.UnixEpoch,
        };
        var proxy = new ActivityEventSinkProxy();
        proxy.SetSink(router);

        proxy.Emit(activity);

        var notification = JsonRpcSerializer.DeserializeNotification(await client.ReceiveAsync(cts.Token));
        Assert.Equal(ProtocolMethods.ActivityEvent, notification.Method);
        Assert.Equal(ActivityEventTypes.BuildCompleted, notification.Params!["type"]!.GetValue<string>());
        Assert.Equal(DateTimeOffset.UnixEpoch, notification.Params["timestamp"]!.GetValue<DateTimeOffset>());
        Assert.Equal("/repo/Test.slnx", notification.Params["solutionPath"]!.GetValue<string>());
        Assert.False(notification.Params["data"]!["succeeded"]!.GetValue<bool>());
        Assert.Equal("CS0001", notification.Params["data"]!["errors"]![0]!.GetValue<string>());

        await cts.CancelAsync();
        await routerTask;
    }

    [Fact]
    public async Task ActivityGetLog_BackfillsEventsEmittedBeforeClientConnected()
    {
        var pipeName = UniquePipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var router = new ProtocolRouter(new StubEngine(), new NamedPipeListener(pipeName));
        var routerTask = router.RunAsync(cts.Token);
        router.Emit(ActivityEventFactory.McpToolCall("/repo/Test.slnx", "get_test_results", null, "ok", 1.5, true));
        router.Emit(ActivityEventFactory.BuildCompleted("/repo/Test.slnx", true, 900, []));

        await using var client = new NamedPipeClientTransport(pipeName);
        await client.ConnectAsync(cts.Token);
        _ = await client.ReceiveAsync(cts.Token);
        await client.SendAsync(JsonRpcSerializer.Serialize(new JsonRpcRequest("log-1", ProtocolMethods.ActivityGetLog)), cts.Token);

        var response = JsonRpcSerializer.DeserializeResponse(await client.ReceiveAsync(cts.Token));

        Assert.Null(response.Error);
        var log = JsonRpcSerializer.DeserializeParams<ActivityLogResponse>(response.Result)!;
        Assert.Equal(
            [ActivityEventTypes.McpToolCall, ActivityEventTypes.BuildCompleted],
            log.Events.Select(e => e.Type));
        Assert.Equal("get_test_results", log.Events[0].Data!["toolName"]!.GetValue<string>());

        await cts.CancelAsync();
        await routerTask;
    }

    [Fact]
    public async Task Emit_AssignsDistinctIds_AndHistoryReplaysSameIdsAsLiveEvents()
    {
        var pipeName = UniquePipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var router = new ProtocolRouter(new StubEngine(), new NamedPipeListener(pipeName));
        var routerTask = router.RunAsync(cts.Token);
        await using var client = new NamedPipeClientTransport(pipeName);
        await client.ConnectAsync(cts.Token);
        _ = await client.ReceiveAsync(cts.Token);
        var first = ActivityEventFactory.McpToolCall("/repo/Test.slnx", "get_test_results", null, "ok", 1.5, true);
        var second = ActivityEventFactory.McpToolCall("/repo/Test.slnx", "run_tests", null, "ok", 2.5, true);
        first = first with { Timestamp = DateTimeOffset.UnixEpoch };
        second = second with { Timestamp = DateTimeOffset.UnixEpoch };

        router.Emit(first);
        router.Emit(second);

        var liveIds = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var notification = JsonRpcSerializer.DeserializeNotification(await client.ReceiveAsync(cts.Token));
            liveIds.Add(notification.Params!["id"]!.GetValue<string>());
        }

        await client.SendAsync(JsonRpcSerializer.Serialize(new JsonRpcRequest("log-1", ProtocolMethods.ActivityGetLog)), cts.Token);
        var response = JsonRpcSerializer.DeserializeResponse(await client.ReceiveAsync(cts.Token));
        var log = JsonRpcSerializer.DeserializeParams<ActivityLogResponse>(response.Result)!;

        Assert.NotEqual(liveIds[0], liveIds[1]);
        Assert.Equal(liveIds, log.Events.Select(e => e.Id));

        await cts.CancelAsync();
        await routerTask;
    }

    private static async Task<(NamedPipeClientTransport client, Task readerTask, List<object> received)>
        ConnectClientAsync(string pipeName, CancellationToken ct)
    {
        var client = new NamedPipeClientTransport(pipeName);
        await client.ConnectAsync(ct);

        var received = new List<object>();
        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var bytes = await client.ReceiveAsync(ct);
                    var msg = JsonRpcSerializer.DeserializeMessage(bytes);
                    lock (received)
                    {
                        received.Add(msg);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }, ct);

        return (client, readerTask, received);
    }

    // ── Client connects → receives state snapshot ────────────────────────────

    [Fact]
    public async Task ClientConnects_ReceivesStateSnapshot()
    {
        var pipeName = UniquePipeName();
        var engine = new StubEngine();
        var listener = new NamedPipeListener(pipeName);
        var router = new ProtocolRouter(engine, listener);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var routerTask = Task.Run(() => router.RunAsync(cts.Token), cts.Token);

        var (client, readerTask, received) = await ConnectClientAsync(pipeName, cts.Token);

        // Wait for snapshot
        await WaitForConditionAsync(() => { lock (received) { return received.Count >= 1; } }, TimeSpan.FromSeconds(5));

        lock (received)
        {
            var first = received[0];
            var notification = Assert.IsType<JsonRpcNotification>(first);
            Assert.Equal(ProtocolMethods.EngineStateSnapshot, notification.Method);
        }

        await cts.CancelAsync();
        await client.DisposeAsync();
        await router.DisposeAsync();
    }

    // ── Client sends an engine command → receives success response ──

    [Theory]
    [InlineData(ProtocolMethods.EngineForceRun)]
    [InlineData(ProtocolMethods.EngineReset)]
    [InlineData(ProtocolMethods.EnginePause)]
    [InlineData(ProtocolMethods.EngineResume)]
    public async Task ClientSendsEngineCommand_EngineMethodCalled_ReceivesResponse(string method)
    {
        var pipeName = UniquePipeName();
        var engine = new StubEngine();
        var listener = new NamedPipeListener(pipeName);
        var router = new ProtocolRouter(engine, listener);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _ = Task.Run(() => router.RunAsync(cts.Token), cts.Token);

        var client = new NamedPipeClientTransport(pipeName);
        await client.ConnectAsync(cts.Token);

        // Drain the initial snapshot
        _ = await client.ReceiveAsync(cts.Token);

        var request = new JsonRpcRequest("req-1", method);
        await client.SendAsync(JsonRpcSerializer.Serialize(request), cts.Token);

        // Read response
        var responseBytes = await client.ReceiveAsync(cts.Token);
        var response = JsonRpcSerializer.DeserializeResponse(responseBytes);

        Assert.Equal("req-1", response.Id);
        Assert.Null(response.Error);
        Assert.Equal(method == ProtocolMethods.EngineForceRun, engine.ForceRunCalled);
        Assert.Equal(method == ProtocolMethods.EngineReset, engine.ResetCalled);
        Assert.Equal(method == ProtocolMethods.EnginePause, engine.PauseCalled);
        Assert.Equal(method == ProtocolMethods.EngineResume, engine.ResumeCalled);

        await cts.CancelAsync();
        await client.DisposeAsync();
        await router.DisposeAsync();
    }

    // ── Unknown method → -32601 error response ────────────────────────────────

    [Theory]
    [InlineData("unknown/method")]
    [InlineData("diagnostics/getAll")]
    public async Task ClientSendsUnknownMethod_ReceivesMethodNotFoundError(string method)
    {
        var pipeName = UniquePipeName();
        var engine = new StubEngine();
        var listener = new NamedPipeListener(pipeName);
        var router = new ProtocolRouter(engine, listener);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _ = Task.Run(() => router.RunAsync(cts.Token), cts.Token);

        var client = new NamedPipeClientTransport(pipeName);
        await client.ConnectAsync(cts.Token);

        // Drain snapshot
        _ = await client.ReceiveAsync(cts.Token);

        var request = new JsonRpcRequest("req-x", method);
        await client.SendAsync(JsonRpcSerializer.Serialize(request), cts.Token);

        var responseBytes = await client.ReceiveAsync(cts.Token);
        var response = JsonRpcSerializer.DeserializeResponse(responseBytes);

        Assert.NotNull(response.Error);
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, response.Error!.Code);

        await cts.CancelAsync();
        await client.DisposeAsync();
        await router.DisposeAsync();
    }

    // ── Engine state change → client receives notification ────────────────────

    [Fact]
    public async Task EngineStateChange_ClientReceivesNotification()
    {
        var pipeName = UniquePipeName();
        var engine = new StubEngine();
        var listener = new NamedPipeListener(pipeName);
        var router = new ProtocolRouter(engine, listener);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _ = Task.Run(() => router.RunAsync(cts.Token), cts.Token);

        var (client, _, received) = await ConnectClientAsync(pipeName, cts.Token);

        // Wait for initial snapshot
        await WaitForConditionAsync(() => { lock (received) { return received.Count >= 1; } }, TimeSpan.FromSeconds(5));

        var countBefore = received.Count;

        // Trigger state change
        engine.TriggerStateChange();

        await WaitForConditionAsync(
            () => { lock (received) { return received.Count > countBefore; } },
            TimeSpan.FromSeconds(5));

        lock (received)
        {
            // After state change, router broadcasts: stateSnapshot + phaseChanged
            // We just verify that at least one stateSnapshot notification was received
            var snapshots = received.Skip(countBefore)
                .OfType<JsonRpcNotification>()
                .Where(n => n.Method == ProtocolMethods.EngineStateSnapshot)
                .ToList();
            Assert.NotEmpty(snapshots);
        }

        await cts.CancelAsync();
        await client.DisposeAsync();
        await router.DisposeAsync();
    }

    // ── Two clients → both receive notifications ──────────────────────────────

    [Fact]
    public async Task TwoClients_BothReceiveNotifications()
    {
        var pipeName = UniquePipeName();
        var engine = new StubEngine();
        var listener = new NamedPipeListener(pipeName);
        var router = new ProtocolRouter(engine, listener);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _ = Task.Run(() => router.RunAsync(cts.Token), cts.Token);

        var (client1, _, received1) = await ConnectClientAsync(pipeName, cts.Token);
        var (client2, _, received2) = await ConnectClientAsync(pipeName, cts.Token);

        // Wait for both initial snapshots
        await WaitForConditionAsync(
            () => { lock (received1) { return received1.Count >= 1; } },
            TimeSpan.FromSeconds(5));
        await WaitForConditionAsync(
            () => { lock (received2) { return received2.Count >= 1; } },
            TimeSpan.FromSeconds(5));

        var count1 = received1.Count;
        var count2 = received2.Count;

        engine.TriggerStateChange();

        await WaitForConditionAsync(
            () =>
            {
                lock (received1) lock (received2)
                {
                    return received1.Count > count1 && received2.Count > count2;
                }
            },
            TimeSpan.FromSeconds(5));

        Assert.True(received1.Count > count1);
        Assert.True(received2.Count > count2);

        await cts.CancelAsync();
        await client1.DisposeAsync();
        await client2.DisposeAsync();
        await router.DisposeAsync();
    }

    // ── One client disconnects, remaining client unaffected ───────────────────

    [Fact]
    public async Task OneClientDisconnects_RemainingClientUnaffected()
    {
        var pipeName = UniquePipeName();
        var engine = new StubEngine();
        var listener = new NamedPipeListener(pipeName);
        var router = new ProtocolRouter(engine, listener);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _ = Task.Run(() => router.RunAsync(cts.Token), cts.Token);

        var (client1, _, received1) = await ConnectClientAsync(pipeName, cts.Token);
        var (client2, _, received2) = await ConnectClientAsync(pipeName, cts.Token);

        // Wait for initial snapshots
        await WaitForConditionAsync(
            () => { lock (received1) { return received1.Count >= 1; } }, TimeSpan.FromSeconds(5));
        await WaitForConditionAsync(
            () => { lock (received2) { return received2.Count >= 1; } }, TimeSpan.FromSeconds(5));

        // Disconnect client1
        await client1.DisposeAsync();

        // Small delay for cleanup
        await Task.Delay(200, _ct);

        var count2 = received2.Count;

        // Trigger state change — client2 should still receive it
        engine.TriggerStateChange();

        await WaitForConditionAsync(
            () => { lock (received2) { return received2.Count > count2; } },
            TimeSpan.FromSeconds(5));

        Assert.True(received2.Count > count2);

        await cts.CancelAsync();
        await client2.DisposeAsync();
        await router.DisposeAsync();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }
        Assert.Fail("Condition was not met within timeout.");
    }

    // ── Stub engine ───────────────────────────────────────────────────────────

    private sealed class StubEngine : IEngine, IQueueSource
    {
        public bool ForceRunCalled { get; private set; }
        public PistonState State { get; } = new();
        public QueueSnapshot Queue { get; private set; } = new(0, 0, new WorkerStats(2, 0, 1, 0), false, [], 0);
        public event Action<QueueSnapshot>? QueueChanged;

        public void PublishQueue(QueueSnapshot queue)
        {
            Queue = queue;
            QueueChanged?.Invoke(queue);
        }

        public Task StartAsync(string solutionPath) => Task.CompletedTask;

        public Task ForceRunAsync()
        {
            ForceRunCalled = true;
            return Task.CompletedTask;
        }

        public bool ResetCalled { get; private set; }

        public Task ResetAsync()
        {
            ResetCalled = true;
            return Task.CompletedTask;
        }

        public void Stop() { }

        public bool PauseCalled { get; private set; }

        public void Pause() => PauseCalled = true;

        public bool ResumeCalled { get; private set; }

        public void Resume() => ResumeCalled = true;

        public void SetFilter(string? filter) { }

        public void ClearResults() { }

        public void Dispose() { }

        public void TriggerStateChange() => State.NotifyChanged();
    }
}
