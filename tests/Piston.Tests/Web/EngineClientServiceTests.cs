// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Piston.Protocol.Dtos;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Piston.Web.Services;
using Xunit;

namespace Piston.Tests.Web;

public sealed class EngineClientServiceTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetDaemonVersion_ReadsVersionFromDaemon()
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        _ = app.UseWebSockets();
        _ = app.Map("/ws", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[4096];
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    await message.WriteAsync(buffer.AsMemory(0, received.Count), context.RequestAborted);
                }
                while (!received.EndOfMessage);

                var request = (JsonRpcRequest)JsonRpcSerializer.DeserializeMessage(message.ToArray());
                var result = request.Method == ProtocolMethods.DaemonVersion
                    ? JsonSerializer.SerializeToNode("2026.1101.2", JsonRpcSerializer.Options)
                    : null;
                await socket.SendAsync(
                    JsonRpcSerializer.Serialize(new JsonRpcResponse(request.Id, result)),
                    WebSocketMessageType.Text, true, context.RequestAborted);
            }
        });
        await app.StartAsync(_ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await using var client = new EngineClientService();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += () =>
        {
            if (client.IsConnected)
            {
                _ = connected.TrySetResult();
            }
        };
        await client.StartAsync(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/ws");
        await connected.Task.WaitAsync(_ct);

        Assert.Equal("2026.1101.2", await client.GetDaemonVersionAsync(_ct));
    }

    [Fact]
    public async Task QueueNotificationsIgnoreOlderSnapshots()
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        _ = app.UseWebSockets();
        _ = app.Map("/ws", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            foreach (var version in new long[] { 2, 1, 3 })
            {
                var queue = new QueueDto(version, 0, new QueueWorkersDto(1, 0, 1, 0), false, [], 0);
                var notification = new JsonRpcNotification(ProtocolMethods.EngineQueueSnapshot,
                    JsonSerializer.SerializeToNode(queue, JsonRpcSerializer.Options));
                await socket.SendAsync(JsonRpcSerializer.Serialize(notification), WebSocketMessageType.Text, true,
                    context.RequestAborted);
            }

            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
        });
        await app.StartAsync(_ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await using var client = new EngineClientService();
        var versions = new List<long>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.QueueChanged += queue =>
        {
            versions.Add(queue.Version);
            if (queue.Version == 3)
            {
                _ = received.TrySetResult();
            }
        };
        await client.StartAsync(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/ws");
        await received.Task.WaitAsync(_ct);

        Assert.Equal([2L, 3L], versions);
        Assert.Equal(3, client.CurrentQueue?.Version);
    }

    [Fact]
    public async Task QueueActionsSendIdsAndDistinguishRejectionFromProtocolErrors()
    {
        var requests = new List<(string Method, long Id)>();
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        _ = app.UseWebSockets();
        _ = app.Map("/ws", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[4096];
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    await message.WriteAsync(buffer.AsMemory(0, received.Count), context.RequestAborted);
                }
                while (!received.EndOfMessage);

                var request = (JsonRpcRequest)JsonRpcSerializer.DeserializeMessage(message.ToArray());
                if (request.Method is not (ProtocolMethods.EngineCancelQueueItem or ProtocolMethods.EngineRunQueueItemNext))
                {
                    await socket.SendAsync(JsonRpcSerializer.Serialize(new JsonRpcResponse(request.Id)),
                        WebSocketMessageType.Text, true, context.RequestAborted);
                    continue;
                }

                var command = request.Params!.Deserialize<QueueItemCommand>(JsonRpcSerializer.Options)!;
                requests.Add((request.Method, command.Id));
                var response = command.Id == 3
                    ? new JsonRpcResponse(request.Id, null, new JsonRpcError(-32601, "Unavailable"))
                    : new JsonRpcResponse(request.Id,
                        JsonSerializer.SerializeToNode(new QueueActionResponse(command.Id == 1), JsonRpcSerializer.Options));
                await socket.SendAsync(JsonRpcSerializer.Serialize(response), WebSocketMessageType.Text, true, context.RequestAborted);
            }
        });
        await app.StartAsync(_ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await using var client = new EngineClientService();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += () =>
        {
            if (client.IsConnected)
            {
                _ = connected.TrySetResult();
            }
        };
        await client.StartAsync(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/ws");
        await connected.Task.WaitAsync(_ct);

        Assert.Equal((true, (string?)null), await client.CancelQueueItemAsync(1));
        Assert.Equal((false, (string?)null), await client.RunQueueItemNextAsync(2));
        Assert.Equal((false, "Unavailable"), await client.CancelQueueItemAsync(3));
        Assert.Equal([
            (ProtocolMethods.EngineCancelQueueItem, 1L),
            (ProtocolMethods.EngineRunQueueItemNext, 2L),
            (ProtocolMethods.EngineCancelQueueItem, 3L),
        ], requests);
    }

    [Fact]
    public async Task GetStoredRunPair_ReceivesTwoLargeRuns()
    {
        var error = new string('x', 2048);
        var results = Enumerable.Range(0, 4200)
            .Select(i => new StoredTestResultDto("Tests", $"Test{i}", "Failed", 1, error, null))
            .ToArray();
        StoredRunDto Run(string id) => new(
            new StoredRunSummaryDto(id, "Forced", "Completed", "Full", true, "Current",
                DateTimeOffset.UnixEpoch, null, null, 0, results.Length, 0), results);
        var run = Run("r2");
        var pair = new StoredRunPairDto(run, Run("r1"));
        var singleBytes = JsonSerializer.SerializeToUtf8Bytes(run, JsonRpcSerializer.Options);
        var pairNode = JsonSerializer.SerializeToNode(pair, JsonRpcSerializer.Options);
        var pairBytes = JsonRpcSerializer.Serialize(new JsonRpcResponse("1", pairNode));
        Assert.True(singleBytes.Length < 16 * 1024 * 1024);
        Assert.True(pairBytes.Length > 16 * 1024 * 1024);

        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        _ = app.UseWebSockets();
        _ = app.Map("/ws", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[4096];
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    await message.WriteAsync(buffer.AsMemory(0, received.Count), context.RequestAborted);
                }
                while (!received.EndOfMessage);

                var request = (JsonRpcRequest)JsonRpcSerializer.DeserializeMessage(message.ToArray());
                var response = new JsonRpcResponse(request.Id,
                    request.Method == ProtocolMethods.HistoryGetRunPair ? pairNode : null);
                await socket.SendAsync(JsonRpcSerializer.Serialize(response), WebSocketMessageType.Text, true, context.RequestAborted);
            }
        });
        await app.StartAsync(_ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await using var client = new EngineClientService();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += () =>
        {
            if (client.IsConnected)
            {
                _ = connected.TrySetResult();
            }
        };
        await client.StartAsync(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/ws");
        await connected.Task.WaitAsync(_ct);

        var loaded = await client.GetStoredRunPairAsync("r2", "r1");

        Assert.Equal("r2", loaded?.Run?.Summary.RunId);
        Assert.Equal("r1", loaded?.Baseline?.Summary.RunId);
        Assert.Equal(results.Length, loaded?.Run?.Results.Count);
        Assert.Equal(results.Length, loaded?.Baseline?.Results.Count);
    }
}
