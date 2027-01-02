// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.IO.Pipelines;
using System.Runtime.CompilerServices;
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
            _ = Interlocked.Increment(ref calls);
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
        Assert.Equal("affected result", await PollUntilFinishedAsync(operations, id));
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
        using var operations = new McpOperations(TimeSpan.FromSeconds(1));
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = await operations.StartAsync("verify", true, token => result.Task.WaitAsync(token), _ct);
        var poll = operations.GetAsync(OperationId(pending), _ct);
        result.SetResult("Verdict: Passed");

        Assert.Equal("Verdict: Passed", await poll);
    }

    [Fact]
    public async Task VerificationNotYetStarted_IsSharedAndCanFinishDuringPoll()
    {
        using var operations = new McpOperations(TimeSpan.FromSeconds(1));
        var decision = new McpOperations.Decision();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Run(CancellationToken token) => completion.Task.WaitAsync(token);
        var pending = await operations.StartAsync("verify", true, Run, _ct, () => decision.IsDecided);
        var duplicate = await operations.StartAsync("verify", true, Run, _ct, () => decision.IsDecided);
        Assert.Equal(OperationId(pending), OperationId(duplicate));

        var poll = operations.GetAsync(OperationId(pending), _ct);
        decision.Start();
        Assert.True(decision.IsDecided);
        decision.Track(completion.Task);
        Assert.False(decision.IsDecided);
        completion.SetResult("Verdict: Passed");
        Assert.Equal("Verdict: Passed", await poll);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilterChange_DoesNotSharePendingOperations(bool verification)
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(100));
        var verificationResult = new TaskCompletionSource<VerificationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var affectedResult = new TaskCompletionSource<AffectedRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StubEngine { VerificationTask = verificationResult.Task, AffectedRunTask = affectedResult.Task };
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "App.slnx");
        var testTools = new TestTools(engine, NullMcpCallRecorder.Instance, operations: operations);
        var coverageTools = new CoverageTools(engine, NullMcpCallRecorder.Instance, operations: operations);
        Task<string> Start() => verification
            ? testTools.VerifyAsync(ct: _ct)
            : coverageTools.RunAffectedTestsAsync(files: ["changed.cs"], ct: _ct);

        var first = await Start();
        engine.SetFilter("FullyQualifiedName~Example");
        var second = await Start();
        var duplicate = await Start();

        Assert.NotEqual(OperationId(first), OperationId(second));
        Assert.Equal(OperationId(second), OperationId(duplicate));
        verificationResult.SetResult(new VerificationResult(VerificationVerdict.Passed, null,
            VerificationSource.Reused, 1, null, null));
        affectedResult.SetResult(new AffectedRun(new ImpactAnalysisResult([], [], false, false), null, false));
    }

    [Fact]
    public void Decision_DoesNotRetainCompletedTaskResult()
    {
        var decision = new McpOperations.Decision();
        decision.Start();
        var result = TrackCompletedResult(decision);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.True(decision.IsDecided);
        Assert.False(result.IsAlive);
        GC.KeepAlive(decision);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TrackCompletedResult(McpOperations.Decision decision)
    {
        var result = new object();
        var reference = new WeakReference(result);
        decision.Track(Task.FromResult(result));
        return reference;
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
            _ = Interlocked.Increment(ref calls);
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
    public async Task DecidedVerification_IsNotSharedOrReturnedDuringRecording()
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(500));
        using var recorder = new BlockingRecorder(_ct);
        var engine = new StubEngine
        {
            NextVerification = new VerificationResult(VerificationVerdict.Passed, null,
                VerificationSource.Reused, 1, null, null),
        };
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "App.slnx");
        var tools = new TestTools(engine, recorder, operations: operations);

        try
        {
            var pending = await tools.VerifyAsync(ct: _ct);
            await recorder.Entered.Task.WaitAsync(_ct);
            var poll = operations.GetAsync(OperationId(pending), _ct);
            engine.NextVerification = new VerificationResult(VerificationVerdict.Stale, "Source changed.",
                VerificationSource.None, 1, null, null);
            var current = await tools.VerifyAsync(ct: _ct);
            Assert.Contains("Verdict: Stale", current);
            recorder.Release.Set();
            var response = await poll;
            if (response.StartsWith("Status: Pending", StringComparison.Ordinal))
            {
                response = await PollUntilFinishedAsync(operations, OperationId(pending));
            }
            Assert.Contains("Call verify again", response);
            Assert.DoesNotContain("Verdict: Passed", response);
        }
        finally
        {
            recorder.Release.Set();
        }
    }

    [Fact]
    public async Task DecidedAffectedRequest_IsNotSharedDuringRecording()
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(500));
        using var recorder = new BlockingRecorder(_ct);
        var engine = new StubEngine
        {
            AffectedRun = new AffectedRun(new ImpactAnalysisResult([], [], false, false), null, false),
        };
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "App.slnx");
        var tools = new CoverageTools(engine, recorder, operations: operations);

        try
        {
            var pending = await tools.RunAffectedTestsAsync(files: ["changed.cs"], ct: _ct);
            await recorder.Entered.Task.WaitAsync(_ct);
            var current = await tools.RunAffectedTestsAsync(files: ["changed.cs"], ct: _ct);
            Assert.StartsWith("Status: Pending", pending);
            Assert.Contains("\"scope\"", current);
            Assert.Equal(2, engine.AffectedRunInputs.Count);
        }
        finally
        {
            recorder.Release.Set();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialWait_ReportsAvailabilityChanges(bool retained)
    {
        using var operations = new McpOperations(TimeSpan.FromSeconds(5));
        var verificationResult = new TaskCompletionSource<VerificationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var affectedResult = new TaskCompletionSource<AffectedRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StubEngine
        {
            VerificationTask = verificationResult.Task,
            AffectedRunTask = affectedResult.Task,
        };
        engine.State.SolutionPath = Path.Combine(Path.GetTempPath(), "App.slnx");
        var verifyAvailability = new EngineAvailability();
        var verify = new TestTools(engine, NullMcpCallRecorder.Instance, verifyAvailability,
            retained ? operations : null);
        var verification = verify.VerifyAsync(ct: _ct);
        await engine.VerificationStarted.Task.WaitAsync(_ct);
        verifyAvailability.SetWorktreeDeleted("gone");
        verificationResult.SetResult(new VerificationResult(VerificationVerdict.Passed, null,
            VerificationSource.Reused, 1, null, null));
        var verificationError = await Assert.ThrowsAsync<McpException>(() => verification);
        Assert.Equal(verifyAvailability.Reason, verificationError.Message);

        var affectedAvailability = new EngineAvailability();
        var affected = new CoverageTools(engine, NullMcpCallRecorder.Instance, affectedAvailability,
            retained ? operations : null);
        var request = affected.RunAffectedTestsAsync(files: ["changed.cs"], ct: _ct);
        await engine.AffectedRunStarted.Task.WaitAsync(_ct);
        affectedAvailability.SetWorktreeDeleted("gone");
        affectedResult.SetResult(new AffectedRun(new ImpactAnalysisResult([], [], false, false), null, false));
        var affectedError = await Assert.ThrowsAsync<McpException>(() => request);
        Assert.Equal(affectedAvailability.Reason, affectedError.Message);
    }

    [Fact]
    public async Task Poll_ReportsAvailabilityChangesBeforeAndDuringWait()
    {
        using var operations = new McpOperations(TimeSpan.FromMilliseconds(500));
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = await operations.StartAsync("affected", false, token => completion.Task.WaitAsync(token), _ct);
        var availability = new EngineAvailability();
        var tools = new OperationTools(operations, availability);
        var poll = tools.GetAsync(OperationId(pending), _ct);
        availability.SetWorktreeDeleted("gone");
        completion.SetResult("old result");

        var during = await Assert.ThrowsAsync<McpException>(() => poll);
        Assert.Equal(availability.Reason, during.Message);
        var before = await Assert.ThrowsAsync<McpException>(() => tools.GetAsync("missing", _ct));
        Assert.Equal(availability.Reason, before.Message);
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
            CallToolResult finished;
            string text;
            do
            {
                finished = await client.CallToolAsync("get_mcp_operation",
                    new Dictionary<string, object?> { ["operationId"] = id },
                    cancellationToken: clientTimeout.Token);
                text = Assert.Single(finished.Content.OfType<TextContentBlock>()).Text;
            }
            while (text.StartsWith("Status: Pending", StringComparison.Ordinal));
            Assert.NotEqual(true, finished.IsError);
            Assert.Contains("\"scope\": \"none\"", text);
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

    private async Task<string> PollUntilFinishedAsync(McpOperations operations, string id)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string result;
        do
        {
            result = await operations.GetAsync(id, timeout.Token);
        }
        while (result.StartsWith("Status: Pending", StringComparison.Ordinal));
        return result;
    }

    private sealed class BlockingRecorder(CancellationToken ct) : IMcpCallRecorder, IDisposable
    {
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public void Record(string toolName, string? paramsSummary, string? resultSummary, double durationMs, bool succeeded)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _ = Entered.TrySetResult();
                Release.Wait(ct);
            }
        }

        public void Dispose() => Release.Dispose();
    }
}
