// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.IO.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Piston.Engine;
using Piston.Engine.Models;
using Piston.Engine.Verification;
using Piston.Mcp;
using Piston.Mcp.Tools;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class McpOperationsTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task PendingRequest_CanBeResumedWithoutStartingAnotherOperation()
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(50));
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<string> Run(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            _ = started.TrySetResult();
            return result.Task.WaitAsync(token);
        }

        var first = operations.StartAsync("affected", false, Run, _ct);
        await started.Task.WaitAsync(_ct);
        var pending = await first;
        var id = OperationId(pending);
        var duplicate = await operations.StartAsync("affected", false, Run, _ct);
        Assert.Equal(id, OperationId(duplicate));
        Assert.Equal(1, calls);

        result.SetResult("affected result");
        Assert.Equal("affected result", await operations.GetAsync(id, _ct));
    }

    [Fact]
    public async Task VerificationResult_IsNotReturnedAsCurrentAfterPolling()
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(50));
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = await operations.StartAsync("verify", true, token => result.Task.WaitAsync(token), _ct);
        var id = OperationId(pending);
        result.SetResult("Verdict: Passed");
        Assert.Equal("Verdict: Passed",
            await operations.StartAsync("verify", true, token => result.Task.WaitAsync(token), _ct));

        var response = await operations.GetAsync(id, _ct);

        Assert.Contains("Call verify again", response);
        Assert.DoesNotContain("Verdict: Passed", response);
    }

    [Fact]
    public async Task VerificationFinishingDuringPoll_ReturnsVerdict()
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(50));
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = await operations.StartAsync("verify", true, token => result.Task.WaitAsync(token), _ct);
        var poll = operations.GetAsync(OperationId(pending), _ct);
        result.SetResult("Verdict: Passed");

        Assert.Equal("Verdict: Passed", await poll);
    }

    [Fact]
    public async Task CancellingTransportWait_DoesNotCancelOperation()
    {
        using var operations = new McpOperations(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<string> Run(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            started.SetResult();
            return await result.Task.WaitAsync(token);
        }

        var waiting = operations.StartAsync("affected", false, Run, cancellation.Token);
        await started.Task.WaitAsync(_ct);
        await cancellation.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        var retry = operations.StartAsync("affected", false, Run, _ct);
        result.SetResult("finished");
        Assert.Equal("finished", await retry);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task UnknownOperation_IsAnError()
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(50));
        var error = await Assert.ThrowsAsync<McpException>(() => operations.GetAsync("missing", _ct));
        Assert.Contains("not found or has expired", error.Message);
    }

    [Fact]
    public async Task OperationTimeoutException_IsReportedRatherThanTreatedAsPending()
    {
        using var operations = new McpOperations(TimeSpan.FromSeconds(5));

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            operations.StartAsync("affected", false,
                _ => Task.FromException<string>(new TimeoutException("engine timeout")), _ct));

        Assert.Equal("engine timeout", error.Message);
    }

    [Fact]
    public async Task FinishedVerification_IsRecheckedAgainstCurrentSource()
    {
        using var operations = new McpOperations(TimeSpan.FromSeconds(1));
        var completion = new TaskCompletionSource<VerificationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StubEngine { VerificationTask = completion.Task };
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "App.slnx");
        var tools = new TestTools(engine, NullMcpCallRecorder.Instance, operations: operations);

        var pending = await tools.VerifyAsync(ct: _ct);
        completion.SetResult(new VerificationResult(VerificationVerdict.Passed, null,
            VerificationSource.Reused, 1, null, null));
        Assert.Contains("Verdict: Passed", await tools.VerifyAsync(ct: _ct));
        var finished = await operations.GetAsync(OperationId(pending), _ct);
        Assert.Contains("Call verify again", finished);
        Assert.DoesNotContain("Verdict: Passed", finished);

        engine.VerificationTask = null;
        engine.NextVerification = new VerificationResult(VerificationVerdict.Stale, "Source changed.",
            VerificationSource.None, 1, null, null);
        var current = await tools.VerifyAsync(ct: _ct);
        Assert.Contains("Verdict: Stale", current);
        Assert.DoesNotContain("Verdict: Passed", current);
    }

    [Fact]
    public async Task StdioClient_ResumesAffectedRequestWithoutWaitingForClientTimeout()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var completion = new TaskCompletionSource<AffectedRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StubEngine { AffectedRunTask = completion.Task };
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "App.slnx");
        var builder = Host.CreateEmptyApplicationBuilder(null);
        _ = builder.Services.AddSingleton<IEngine>(engine);
        _ = builder.Services.AddPistonMcpTools()
            .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());
        _ = builder.Services.AddSingleton(new McpOperations(TimeSpan.FromMilliseconds(50)));
        using var host = builder.Build();
        await host.StartAsync(_ct);
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
                cancellationToken: _ct);
            using var clientTimeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            clientTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var pending = await client.CallToolAsync("run_affected_tests",
                new Dictionary<string, object?> { ["files"] = new[] { "changed.cs" } },
                cancellationToken: clientTimeout.Token);
            Assert.NotEqual(true, pending.IsError);
            var id = OperationId(Assert.Single(pending.Content.OfType<TextContentBlock>()).Text);
            await engine.AffectedRunStarted.Task.WaitAsync(clientTimeout.Token);
            Assert.NotNull(engine.RunAffectedFiles);

            completion.SetResult(new AffectedRun(
                new ImpactAnalysisResult([], [], false, false) { Explanation = "No tests affected." }, null, false));
            var finished = await client.CallToolAsync("get_mcp_operation",
                new Dictionary<string, object?> { ["operationId"] = id },
                cancellationToken: clientTimeout.Token);
            Assert.NotEqual(true, finished.IsError);
            Assert.Contains("\"scope\": \"none\"", Assert.Single(finished.Content.OfType<TextContentBlock>()).Text);
        }
        finally
        {
            await toServer.Writer.CompleteAsync();
            await host.StopAsync(_ct);
        }
    }

    private static string OperationId(string pending)
    {
        var line = pending.Split('\n').Single(l => l.StartsWith("Operation: ", StringComparison.Ordinal));
        return line["Operation: ".Length..];
    }
}
