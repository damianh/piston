// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TimeoutTestExecutionStrategyTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task SlowTest_FailsAsTimedOutAndKeepsFinishedTests()
    {
        var inner = new HangingStrategy([Test("T.Done", TestStatus.Passed), Test("T.Slow", TestStatus.Running)]);
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (result.TimedOut).ShouldBe(new TestTimeout("T.Slow", TimeSpan.FromMilliseconds(100)));
        (inner.Cancelled).ShouldBeTrue();
        var suite = (result.Suites).ShouldHaveSingleItem();
        (suite.Name).ShouldBe("T");
        var tests = suite.Tests;
        (tests.Single(t => t.FullyQualifiedName == "T.Done").Status).ShouldBe(TestStatus.Passed);
        var slow = tests.Single(t => t.FullyQualifiedName == "T.Slow");
        (slow.Status).ShouldBe(TestStatus.Failed);
        (slow.ErrorMessage).StartsWith("Timed out after ", StringComparison.Ordinal).ShouldBeTrue();
        (slow.ErrorMessage).Contains("test timeout (100 ms)", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task OtherRunningTests_BecomeNotRun()
    {
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)])
        {
            Later = [Test("T.Slow", TestStatus.Running), Test("T.Other", TestStatus.Running)],
        };
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (result.TimedOut?.Test).ShouldBe("T.Slow");
        var tests = (result.Suites).ShouldHaveSingleItem().Tests;
        (tests.Single(t => t.FullyQualifiedName == "T.Other").Status).ShouldBe(TestStatus.NotRun);
    }

    [Fact]
    public async Task RunThatFinishesInTime_IsUnchanged()
    {
        var suite = new TestSuite("T", [Test("T.Fast", TestStatus.Passed)], DateTimeOffset.UtcNow, TimeSpan.Zero);
        var inner = new CompletingStrategy(new ProjectTestResult("/p/T.csproj", [suite], null, [], Crashed: false));
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromSeconds(30));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (result).ShouldBeSameAs(inner.Result);
    }

    [Fact]
    public async Task CallerCancellation_IsNotATimeout()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)]);
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromSeconds(30));
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, cts.Token);

        (result.TimedOut).ShouldBeNull();
        (result.Suites).ShouldBeEmpty();
    }

    [Fact]
    public async Task WaitsForTimerCallbacksBeforeDisposingTheCancellationSource()
    {
        var suite = new TestSuite("T", [Test("T.Fast", TestStatus.Passed)], DateTimeOffset.UtcNow, TimeSpan.Zero);
        var inner = new CompletingStrategy(new ProjectTestResult("/p/T.csproj", [suite], null, [], Crashed: false),
            reportRunning: true);
        var time = new DeferredTimerTimeProvider();
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100), time);

        var execution = strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);
        try
        {
            (time.Timer!.AsyncDisposalStarted).ShouldBeTrue();
            (execution.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = time.Release.TrySetResult();
        }

        (await execution.WaitAsync(TimeSpan.FromSeconds(10), _ct)).ShouldBeSameAs(inner.Result);
        (inner.Token.IsCancellationRequested).ShouldBeTrue();
    }

    [Fact]
    public async Task Progress_IsForwarded()
    {
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)]);
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(50));
        var forwarded = 0;

        _ = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), _ => forwarded++, _ct);

        (forwarded > 0).ShouldBeTrue();
    }

    [Fact]
    public async Task NoTimeout_LetsTheRunGoOnUntilStopped()
    {
        var inner = new HangingStrategy([Test("T.Done", TestStatus.Passed), Test("T.Slow", TestStatus.Running)]);
        var strategy = new TimeoutTestExecutionStrategy(inner, () => null);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = strategy.ExecuteAsync(
            new ProjectTestRequest("/p/T.csproj", null, false), _ => reported.TrySetResult(), _ct);
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await Task.Delay(200, _ct);
        (execution.IsCompleted).ShouldBeFalse();

        var stop = strategy.Stop();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (stop).ShouldBe(new StopTestResult(true, "/p/T.csproj", "T.Slow"));
        (result.TimedOut).ShouldBe(new TestTimeout("T.Slow", null, Stopped: true));
        var suite = (result.Suites).ShouldHaveSingleItem();
        (suite.Name).ShouldBe("T");
        var tests = suite.Tests;
        (tests.Single(t => t.FullyQualifiedName == "T.Done").Status).ShouldBe(TestStatus.Passed);
        var slow = tests.Single(t => t.FullyQualifiedName == "T.Slow");
        (slow.Status).ShouldBe(TestStatus.Failed);
        (slow.ErrorMessage).StartsWith("Stopped after ", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Stop_TargetsTheRequestedProjectOnly()
    {
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)]);
        var strategy = new TimeoutTestExecutionStrategy(inner, () => null);
        var started = new CountdownEvent(2);
        var first = strategy.ExecuteAsync(new ProjectTestRequest(Rooted("A.csproj"), null, false), _ => Signal(started), _ct);
        var second = strategy.ExecuteAsync(new ProjectTestRequest(Rooted("B.csproj"), null, false), _ => Signal(started), _ct);
        (started.Wait(TimeSpan.FromSeconds(10), _ct)).ShouldBeTrue();

        (strategy.Stop(Rooted("C.csproj")).Stopped).ShouldBeFalse();
        var stop = strategy.Stop(Rooted("B.csproj"));

        (stop.ProjectPath).ShouldBe(Rooted("B.csproj"));
        var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (secondResult.TimedOut!.Stopped).ShouldBeTrue();
        ((secondResult.Suites).ShouldHaveSingleItem().Name).ShouldBe("B");
        (first.IsCompleted).ShouldBeFalse();
        _ = strategy.Stop();
        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        ((firstResult.Suites).ShouldHaveSingleItem().Name).ShouldBe("A");

        static void Signal(CountdownEvent e)
        {
            if (!e.IsSet)
            {
                _ = e.Signal();
            }
        }
    }

    [Fact]
    public void Stop_WithoutRunningProjects_StopsNothing()
    {
        var strategy = new TimeoutTestExecutionStrategy(new HangingStrategy([]), () => null);

        (strategy.Stop()).ShouldBe(new StopTestResult(false));
    }

    [Fact]
    public async Task Timeout_CapturesDiagnosticsBeforeCancelling()
    {
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running) with { Method = "T.Slow()" }]);
        var attachment = new TestAttachment("/tmp/dump.dmp", "hang-1.dmp", null);
        var diagnostics = new FakeDiagnostics(inner, new HangDiagnosticsResult("   at T.Slow()", [attachment]));
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100)) { Diagnostics = diagnostics };

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        var capture = (diagnostics.Captures).ShouldHaveSingleItem();
        ((capture.ProjectPath, capture.Test, capture.Method)).ShouldBe(("/p/T.csproj", "T.Slow", "T.Slow()"));
        (diagnostics.CancelledBeforeCapture).ShouldBeFalse();
        var slow = ((result.Suites).ShouldHaveSingleItem().Tests).ShouldHaveSingleItem();
        (slow.Status).ShouldBe(TestStatus.Failed);
        (slow.StackTrace).ShouldBe("   at T.Slow()");
        (slow.Attachments).ShouldContain(attachment);
    }

    [Fact]
    public async Task FailingDiagnostics_StillCancelTheRun()
    {
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)]);
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100))
        {
            Diagnostics = new FakeDiagnostics(inner, null, new InvalidOperationException("boom")),
        };

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (inner.Cancelled).ShouldBeTrue();
        (result.TimedOut?.Test).ShouldBe("T.Slow");
    }

    [Fact]
    public async Task StalledDiagnostics_StillCancelTheRun()
    {
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)]);
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100))
        {
            Diagnostics = new FakeDiagnostics(inner, null) { Stall = true },
            DiagnosticsTimeout = TimeSpan.FromMilliseconds(200),
        };

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (inner.Cancelled).ShouldBeTrue();
        (result.TimedOut?.Test).ShouldBe("T.Slow");
    }

    [Fact]
    public async Task RunnerReturningEarlierResultsOnCancellation_StillTimesOut()
    {
        // A multi-target project returns the frameworks that finished when a later one is cancelled.
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)])
        {
            Finished = [Test("T.Earlier", TestStatus.Passed)],
        };
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (result.TimedOut?.Test).ShouldBe("T.Slow");
        var tests = result.Suites.SelectMany(s => s.Tests).ToList();
        (tests.Single(t => t.FullyQualifiedName == "T.Earlier").Status).ShouldBe(TestStatus.Passed);
        (tests.Single(t => t.FullyQualifiedName == "T.Slow").Status).ShouldBe(TestStatus.Failed);
    }

    [Fact]
    public async Task InterruptedRun_KeepsEveryFinishedResultSharingAKey()
    {
        var inner = new HangingStrategy([Test("T.Dup", TestStatus.Running), Test("T.Slow", TestStatus.Running)])
        {
            Finished = [Test("T.Dup", TestStatus.Failed) with { Output = "first" }, Test("T.Dup", TestStatus.Passed)],
        };
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        var duplicates = result.Suites.SelectMany(s => s.Tests).Where(t => t.FullyQualifiedName == "T.Dup").ToList();
        (duplicates.Select(t => t.Status)).ShouldBe([TestStatus.Failed, TestStatus.Passed]);
        (duplicates[0].Output).ShouldBe("first");
    }

    [Fact]
    public async Task InterruptedRun_WhoseTimedOutTestFinished_StillReportsTheTimeout()
    {
        // The test finished while diagnostics were captured; a later target framework was then cancelled.
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)])
        {
            Finished = [Test("T.Slow", TestStatus.Passed)],
        };
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (result.TimedOut?.Test).ShouldBe("T.Slow");
        (result.Suites.SelectMany(s => s.Tests).Single().Status).ShouldBe(TestStatus.Passed);
    }

    [Fact]
    public async Task InterruptedRun_KeepsTemporaryDirectoriesForCleanup()
    {
        var coverageDirectory = Path.Combine(Path.GetTempPath(), $"piston-{Guid.NewGuid():N}");
        var inner = new HangingStrategy([Test("T.Slow", TestStatus.Running)])
        {
            Finished = [Test("T.Earlier", TestStatus.Passed)],
            CoverageReportPaths = [Path.Combine(coverageDirectory, "net9.0", "a.cobertura.xml")],
            TemporaryDirectories = [Rooted("attachments"), coverageDirectory],
        };
        var strategy = new TimeoutTestExecutionStrategy(inner, TimeSpan.FromMilliseconds(100));

        var result = await strategy.ExecuteAsync(new ProjectTestRequest("/p/T.csproj", null, false), null, _ct);

        (result.CoverageReportPaths).ShouldBeEmpty();
        (result.TemporaryDirectories).ShouldBe([Rooted("attachments"), coverageDirectory]);
    }

    private static string Rooted(string file) => Path.Combine(Path.GetTempPath(), "piston-stop", file);

    private sealed class FakeDiagnostics(HangingStrategy inner, HangDiagnosticsResult? result, Exception? error = null)
        : IHangDiagnostics
    {
        public List<HangCapture> Captures { get; } = [];
        public bool CancelledBeforeCapture { get; private set; }
        public bool Stall { get; init; }

        public Task<HangDiagnosticsResult?> CaptureAsync(HangCapture capture, CancellationToken ct)
        {
            Captures.Add(capture);
            CancelledBeforeCapture = inner.Cancelled;
            if (Stall)
            {
                // Like a synchronous stack read that never observes the token.
                return new TaskCompletionSource<HangDiagnosticsResult?>().Task;
            }

            return error is null ? Task.FromResult(result) : Task.FromException<HangDiagnosticsResult?>(error);
        }
    }

    private static TestResult Test(string name, TestStatus status) =>
        new(name, name, status, TimeSpan.Zero, null, null, null, null);

    // Reports its tests, then waits for cancellation and returns an empty result, as the real runners do.
    private sealed class HangingStrategy(IReadOnlyList<TestResult> tests) : ITestExecutionStrategy
    {
        public IReadOnlyList<TestResult>? Later { get; init; }
        public IReadOnlyList<TestResult> Finished { get; init; } = [];
        public IReadOnlyList<string> CoverageReportPaths { get; init; } = [];
        public IReadOnlyList<string> TemporaryDirectories { get; init; } = [];
        public bool Cancelled { get; private set; }

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            onProgress?.Invoke([new TestSuite("…", tests, DateTimeOffset.UtcNow, TimeSpan.Zero)]);
            if (Later is { } later)
            {
                await Task.Delay(20, CancellationToken.None);
                onProgress?.Invoke([new TestSuite("…", later, DateTimeOffset.UtcNow, TimeSpan.Zero)]);
            }

            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
            }

            IReadOnlyList<TestSuite> finished = Finished.Count == 0
                ? []
                : [new TestSuite("T", Finished, DateTimeOffset.UtcNow, TimeSpan.Zero)];
            return new ProjectTestResult(request.ProjectPath, finished, null, CoverageReportPaths, Crashed: false)
            {
                TemporaryDirectories = TemporaryDirectories,
            };
        }
    }

    private sealed class CompletingStrategy(ProjectTestResult result, bool reportRunning = false) : ITestExecutionStrategy
    {
        public ProjectTestResult Result => result;
        public CancellationToken Token { get; private set; }

        public bool CanExecute(string projectPath) => true;

        public Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            Token = ct;
            if (reportRunning)
            {
                onProgress?.Invoke([.. result.Suites.Select(s => s with
                {
                    Tests = [.. s.Tests.Select(t => t with { Status = TestStatus.Running })],
                })]);
            }

            return Task.FromResult(result);
        }
    }

    private sealed class DeferredTimerTimeProvider : TimeProvider
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DeferredTimer? Timer { get; private set; }
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            Timer = new DeferredTimer(this, callback, state);

        public sealed class DeferredTimer(DeferredTimerTimeProvider time, TimerCallback callback, object? state) : ITimer
        {
            public bool AsyncDisposalStarted { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }

            public async ValueTask DisposeAsync()
            {
                AsyncDisposalStarted = true;
                await time.Release.Task;
                time._now = time._now.AddSeconds(1);
                callback(state);
            }
        }
    }
}
