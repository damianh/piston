// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Scheduling;

public sealed class EngineSchedulerTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private static readonly InPlaceWorkspace Workspace = new(
        new WorkspaceId("test"),
        @"C:\repo",
        @"C:\repo\test.sln",
        "test",
        0);

    [Fact]
    public async Task WorkInputStampIsAvailableToTheExecutorAndQueue()
    {
        await using var scheduler = new EngineScheduler();
        var stamp = new WorkInputStamp(SourceInputScope.ForDirectory(Path.GetTempPath()),
            new SourceFingerprint("test", "abc", 3), 9);
        WorkInputStamp? observed = null;
        var ticket = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((context, _) =>
            {
                observed = context.InputStamp;
                return Task.CompletedTask;
            })) with
        { InputStamp = stamp });

        Assert.Equal(WorkState.Done, (await ticket.Completion.WaitAsync(_ct)).State);
        await scheduler.SettledAsync().WaitAsync(_ct);
        Assert.Equal(stamp, observed);
        Assert.Equal(stamp, Assert.Single(scheduler.Snapshot.Items, item => item.Id == ticket.Id).InputStamp);
    }

    [Fact]
    public async Task SnapshotShowsWorkRunningBeforeExecutorRuns()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        for (var i = 0; i < 20; i++)
        {
            WorkState? observedState = null;
            var ticket = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((context, _) =>
                {
                    observedState = scheduler.Snapshot.Items
                        .FirstOrDefault(item => item.Id == context.Id)?.State;
                    return Task.CompletedTask;
                })));

            Assert.Equal(WorkState.Done, (await ticket.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Running, observedState);
        }
    }

    [Fact]
    public async Task SnapshotShowsTerminalStateBeforeCompletionResolves()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        for (var i = 0; i < 20; i++)
        {
            var done = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
            Assert.Equal(WorkState.Done, (await done.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, Assert.Single(scheduler.Snapshot.Items, item => item.Id == done.Id).State);

            var started = NewSignal();
            var cancelled = scheduler.Submit(Request(WorkKind.LoadGraph, WorkLane.Bulk,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                })));
            await started.Task.WaitAsync(_ct);
            scheduler.Cancel(cancelled.Id, "Stop.");
            Assert.Equal(WorkState.Cancelled, (await cancelled.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Cancelled, Assert.Single(scheduler.Snapshot.Items, item => item.Id == cancelled.Id).State);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThrowingCancellationCallbackDoesNotStopScheduler(bool reset)
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                using var registration = ct.Register(() => throw new InvalidOperationException("Cancellation failed."));
                _ = started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            })));
        await started.Task.WaitAsync(_ct);

        if (reset)
        {
            scheduler.Reset();
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        else
        {
            Assert.True(await scheduler.TryCancelAsync(work.Id).WaitAsync(_ct));
        }

        Assert.Equal(reset ? WorkState.Superseded : WorkState.Cancelled,
            (await work.Completion.WaitAsync(_ct)).State);
        var next = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
        Assert.Equal(WorkState.Done, (await next.Completion.WaitAsync(_ct)).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SourceChangesSupersedeOnlyAffectedRunningOrQueuedWork(bool affectedRunning)
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var root = Path.Combine(Path.GetTempPath(), "piston-scheduler-scope");
        var solution = Path.Combine(root, "App.slnx");
        var projectA = Path.Combine(root, "A", "A.csproj");
        var projectB = Path.Combine(root, "B", "B.csproj");
        var scopeA = SourceInputScope.ForProjectClosure(solution, [projectA], []);
        var scopeB = SourceInputScope.ForProjectClosure(solution, [projectB], []);
        var fingerprint = new SourceFingerprint("test", "same", 1);
        var stampA = new WorkInputStamp(scopeA, fingerprint, 7);
        var stampB = new WorkInputStamp(scopeB, fingerprint, 7);
        var started = NewSignal();
        var release = NewSignal();
        var firstStamp = affectedRunning ? stampA : stampB;
        var secondStamp = affectedRunning ? stampB : stampA;
        var running = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })) with
        { InputStamp = firstStamp });
        await started.Task.WaitAsync(_ct);
        var queued = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = secondStamp });

        try
        {
            scheduler.InvalidateInputs(Workspace, 8, [Path.Combine(root, "A", "Test.cs")]);
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(affectedRunning ? WorkState.Superseded : WorkState.Done,
            (await running.Completion.WaitAsync(_ct)).State);
        Assert.Equal(affectedRunning ? WorkState.Done : WorkState.Superseded,
            (await queued.Completion.WaitAsync(_ct)).State);

        // A late submission with identical content still predates the observed change.
        var stale = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = stampA });
        var current = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = stampA with { Generation = 8 } });
        Assert.Equal(WorkState.Superseded, (await stale.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await current.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task SourceChangeHistoryConservativelyRejectsOlderStampsAfterEviction()
    {
        await using var scheduler = new EngineScheduler();
        var root = Path.Combine(Path.GetTempPath(), "piston-scheduler-history");
        var scope = SourceInputScope.ForProjectClosure(Path.Combine(root, "App.slnx"),
            [Path.Combine(root, "A", "A.csproj")], []);
        var stamp = new WorkInputStamp(scope, new SourceFingerprint("test", "same", 1), 0);
        for (var generation = 1; generation <= 257; generation++)
        {
            scheduler.InvalidateInputs(Workspace, generation, [Path.Combine(root, "B", "Test.cs")]);
        }
        await scheduler.SettledAsync().WaitAsync(_ct);

        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask));
        var old = scheduler.Submit(request with { InputStamp = stamp });
        var recent = scheduler.Submit(request with { InputStamp = stamp with { Generation = 1 } });
        Assert.Equal(WorkState.Superseded, (await old.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await recent.Completion.WaitAsync(_ct)).State);
    }

    [Theory]
    [InlineData("Other.csproj")]
    [InlineData("custom.targets")]
    [InlineData("custom.props")]
    [InlineData("Other.slnx")]
    public async Task BuildInputsOutsideAProjectClosureInvalidateAllSourceWork(string fileName)
    {
        await using var scheduler = new EngineScheduler();
        var root = Path.Combine(Path.GetTempPath(), "piston-scheduler-global");
        var scope = SourceInputScope.ForProjectClosure(Path.Combine(root, "App.slnx"),
            [Path.Combine(root, "A", "A.csproj")], []);
        var stamp = new WorkInputStamp(scope, new SourceFingerprint("test", "same", 1), 0);
        scheduler.InvalidateInputs(Workspace, 1, [Path.Combine(root, "B", fileName)]);

        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = stamp };
        var stale = scheduler.Submit(request);
        var current = scheduler.Submit(request with { InputStamp = stamp with { Generation = 1 } });
        Assert.Equal(WorkState.Superseded, (await stale.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await current.Completion.WaitAsync(_ct)).State);
    }

    [Theory]
    [InlineData(WorkKind.TestProject)]
    [InlineData(WorkKind.Discover)]
    [InlineData(WorkKind.MapCoverage)]
    public async Task RecordedChangesRejectLateAndCompletedWorkWithoutCancellingItsExecution(WorkKind kind)
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var root = Path.Combine(Path.GetTempPath(), "piston-scheduler-recorded");
        var scope = SourceInputScope.ForProjectClosure(Path.Combine(root, "App.slnx"),
            [Path.Combine(root, "A", "A.csproj")], []);
        var stamp = new WorkInputStamp(scope, new SourceFingerprint("test", "same", 1), 0);
        var started = NewSignal();
        var release = NewSignal();
        var running = scheduler.Submit(Request(kind, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })) with
        { InputStamp = stamp });
        try
        {
            await started.Task.WaitAsync(_ct);
            scheduler.InvalidateInputs(Workspace, 1, [Path.Combine(root, "A", "Test.cs")], supersedeLive: false);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(running.Completion.IsCompleted);

            var late = scheduler.Submit(Request(kind, WorkLane.Bulk,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
            { InputStamp = stamp });
            Assert.Equal(WorkState.Superseded, (await late.Completion.WaitAsync(_ct)).State);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(WorkState.Superseded, (await running.Completion.WaitAsync(_ct)).State);
    }

    [Theory]
    [InlineData(WorkKind.TestProject)]
    [InlineData(WorkKind.Discover)]
    [InlineData(WorkKind.MapCoverage)]
    public async Task RecordedUnrelatedChangesDoNotSupersedeRunningWork(WorkKind kind)
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var root = Path.Combine(Path.GetTempPath(), "piston-scheduler-recorded-unrelated");
        var scope = SourceInputScope.ForProjectClosure(Path.Combine(root, "App.slnx"),
            [Path.Combine(root, "A", "A.csproj")], []);
        var stamp = new WorkInputStamp(scope, new SourceFingerprint("test", "same", 1), 0);
        var started = NewSignal();
        var release = NewSignal();
        var running = scheduler.Submit(Request(kind, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })) with
        { InputStamp = stamp });
        try
        {
            await started.Task.WaitAsync(_ct);
            scheduler.InvalidateInputs(Workspace, 1, [Path.Combine(root, "B", "Test.cs")], supersedeLive: false);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(running.Completion.IsCompleted);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(WorkState.Done, (await running.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task UnknownSourceChangesInvalidateAllProjectClosures()
    {
        await using var scheduler = new EngineScheduler();
        var root = Path.Combine(Path.GetTempPath(), "piston-scheduler-unknown");
        var solution = Path.Combine(root, "App.slnx");
        var project = Path.Combine(root, "A", "A.csproj");
        var workspaceScope = SourceInputScope.ForProjects(solution, [project], []);
        var projectScope = SourceInputScope.ForProjectClosure(solution, [project], []);
        var unknown = Path.Combine(root, "unowned", "Test.cs");
        var known = Path.Combine(root, "A", "Test.cs");
        Assert.True(PistonOrchestrator.HasUnknownSourceInputs(null, [known]));
        Assert.True(PistonOrchestrator.HasUnknownSourceInputs(SourceInputScope.ForDirectory(root), [known]));
        Assert.True(PistonOrchestrator.HasUnknownSourceInputs(workspaceScope, [unknown]));
        Assert.False(PistonOrchestrator.HasUnknownSourceInputs(workspaceScope, [known]));

        scheduler.InvalidateInputs(Workspace, 1, [unknown],
            invalidateAll: PistonOrchestrator.HasUnknownSourceInputs(workspaceScope, [unknown]));
        var stamp = new WorkInputStamp(projectScope, new SourceFingerprint("test", "same", 1), 0);
        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = stamp };
        Assert.Equal(WorkState.Superseded, (await scheduler.Submit(request).Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done,
            (await scheduler.Submit(request with { InputStamp = stamp with { Generation = 1 } }).Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task UnknownProjectInputsUseGenerationToRejectLateWork()
    {
        await using var scheduler = new EngineScheduler();
        scheduler.InvalidateInputs(Workspace, 8, [Path.Combine(Path.GetTempPath(), "changed.cs")]);
        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputGeneration = 7 };
        Assert.Equal(WorkState.Superseded, (await scheduler.Submit(request).Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done,
            (await scheduler.Submit(request with { InputGeneration = 8 }).Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task EarlierChangeDeliveredLateDoesNotSupersedeNewerUnknownInputs()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var release = NewSignal();
        var running = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })) with
        { InputGeneration = 8 });
        try
        {
            await started.Task.WaitAsync(_ct);
            scheduler.InvalidateInputs(Workspace, 7, [Path.Combine(Path.GetTempPath(), "changed.cs")]);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(running.Completion.IsCompleted);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(WorkState.Done, (await running.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task SourceChangesDoNotCrossWorkspacesAndRejectUnknownLiveInputs()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var otherWorkspace = Workspace with { Id = new WorkspaceId("other") };
        var started = NewSignal();
        var release = NewSignal();
        var unknown = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })));
        await started.Task.WaitAsync(_ct);
        scheduler.InvalidateInputs(otherWorkspace, 1, [Path.Combine(Path.GetTempPath(), "changed.cs")]);
        await scheduler.SettledAsync().WaitAsync(_ct);
        Assert.False(unknown.Completion.IsCompleted);
        scheduler.InvalidateInputs(Workspace, 1, [Path.Combine(Path.GetTempPath(), "changed.cs")]);
        _ = release.TrySetResult();
        Assert.Equal(WorkState.Superseded, (await unknown.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task AttachmentsDoNotCrossInputStamps()
    {
        await using var scheduler = new EngineScheduler();
        scheduler.SetPaused(true);
        var scope = SourceInputScope.ForDirectory(Path.GetTempPath());
        var stamp = new WorkInputStamp(scope, new SourceFingerprint("test", "abc", 3), 9);
        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        {
            Automatic = true,
            AttachKey = "same-selection",
            InputStamp = stamp,
        };
        var original = scheduler.Submit(request);
        var same = scheduler.Submit(request with
        {
            InputStamp = stamp with { Scope = SourceInputScope.ForDirectory(Path.GetTempPath()) },
        });
        var changedContent = scheduler.Submit(request with
        {
            InputStamp = stamp with { Fingerprint = new SourceFingerprint("test", "def", 3) },
        });
        var changedGeneration = scheduler.Submit(request with { InputStamp = stamp with { Generation = 10 } });
        var changedScope = scheduler.Submit(request with
        {
            InputStamp = stamp with { Scope = SourceInputScope.ForDirectory(Path.Combine(Path.GetTempPath(), "other")) },
        });
        var unknown = scheduler.Submit(request with { InputStamp = null });
        await scheduler.SettledAsync().WaitAsync(_ct);

        Assert.False(original.Attached);
        Assert.True(same.Attached);
        Assert.False(changedContent.Attached);
        Assert.False(changedGeneration.Attached);
        Assert.False(changedScope.Attached);
        Assert.False(unknown.Attached);

        scheduler.SetPaused(false);
        _ = await Task.WhenAll(original.Completion, same.Completion, changedContent.Completion,
            changedGeneration.Completion, changedScope.Completion, unknown.Completion).WaitAsync(_ct);
    }

    [Fact]
    public async Task QueueActionsReportWhetherAnItemWasEligible()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var release = NewSignal();
        var running = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })));
        await started.Task.WaitAsync(_ct);
        var waiting = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));

        try
        {
            Assert.False(await scheduler.TryRunNextAsync(running.Id).WaitAsync(_ct));
            Assert.False(await scheduler.TryCancelAsync(new WorkId(999)).WaitAsync(_ct));
            Assert.True(await scheduler.TryRunNextAsync(waiting.Id).WaitAsync(_ct));
            Assert.Equal(WorkLane.Interactive, Assert.Single(scheduler.Snapshot.Items, item => item.Id == waiting.Id).Lane);
            Assert.True(await scheduler.TryCancelAsync(waiting.Id, "Cancelled by user.").WaitAsync(_ct));
            Assert.False(await scheduler.TryCancelAsync(waiting.Id).WaitAsync(_ct));
            Assert.False(await scheduler.TryRunNextAsync(waiting.Id).WaitAsync(_ct));
            Assert.Equal(WorkState.Cancelled, (await waiting.Completion.WaitAsync(_ct)).State);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(WorkState.Done, (await running.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task UserCancellationAcknowledgesBeforeCallbacksUnwindButKeepsTheLease()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var resources = new DelayedReleaseResources();
        var started = NewSignal();
        var cancellationReached = NewSignal();
        var release = NewSignal();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((context, ct) =>
            {
                // Leave the registration attached so the executor can return before the callback.
                _ = ct.Register(() =>
                {
                    _ = cancellationReached.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                });
                _ = started.TrySetResult();
                return cancellationReached.Task;
            })) with
        { External = resources });

        try
        {
            await started.Task.WaitAsync(_ct);
            var cancel = scheduler.TryCancelAsync(work.Id, "Cancelled by user.", WorkCancellationOrigin.User);
            await cancellationReached.Task.WaitAsync(_ct);
            Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(5), _ct));
            Assert.False(work.Completion.IsCompleted);
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);
            var item = Assert.Single(scheduler.Snapshot.Items, item => item.Id == work.Id);
            Assert.True(item.IsCancelling);
            Assert.Contains(item.Events, entry => entry.Text == "Cancellation requested.");
            Assert.False(await scheduler.TryCancelAsync(work.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct));
            _ = await Assert.ThrowsAsync<TimeoutException>(() => resources.Disposing.Task.WaitAsync(TimeSpan.FromMilliseconds(100), _ct));

            _ = release.TrySetResult();
            await resources.Disposing.Task.WaitAsync(_ct);
            Assert.False(work.Completion.IsCompleted);
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);
        }
        finally
        {
            _ = release.TrySetResult();
            _ = resources.Release.TrySetResult();
        }

        Assert.Equal(WorkState.Cancelled, (await work.Completion.WaitAsync(_ct)).State);
        Assert.False(Assert.Single(scheduler.Snapshot.Items, item => item.Id == work.Id).IsCancelling);
    }

    [Fact]
    public async Task AcceptedUserCancellationIsNotOverwrittenByALaterCancellation()
    {
        await using var scheduler = new EngineScheduler();
        var started = NewSignal();
        var release = NewSignal();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (_, _) =>
            {
                _ = started.TrySetResult();
                await release.Task;
            })));
        await started.Task.WaitAsync(_ct);
        try
        {
            Assert.True(await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct));
            Assert.False(await scheduler.TryCancelAsync(work.Id, "Internal cancellation.").WaitAsync(_ct));
        }
        finally
        {
            _ = release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Cancelled, result.State);
        Assert.Equal(WorkCancellationOrigin.User, result.CancellationOrigin);
        Assert.Equal("Cancelled by user.", result.Reason);
    }

    [Fact]
    public async Task SupersedingAnUnwindingUserCancellationDoesNotOverwriteIt()
    {
        await using var scheduler = new EngineScheduler();
        var started = NewSignal();
        var release = NewSignal();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (_, _) =>
            {
                _ = started.TrySetResult();
                await release.Task;
            })));
        await started.Task.WaitAsync(_ct);
        try
        {
            Assert.True(await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct));
            scheduler.Supersede(work.Id, new WorkId(123));
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.Null(Assert.Single(scheduler.Snapshot.Items, item => item.Id == work.Id).SupersededBy);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Cancelled, result.State);
        Assert.Equal(WorkCancellationOrigin.User, result.CancellationOrigin);
        Assert.Equal("Cancelled by user.", result.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetPreservesAcceptedCancellationWhileWorkUnwinds(bool externalWait)
    {
        await using var scheduler = new EngineScheduler();
        var started = NewSignal();
        var release = NewSignal();
        var gate = new UnwindingExternalResources();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (_, _) =>
            {
                _ = started.TrySetResult();
                await release.Task;
            })) with
        { External = externalWait ? gate : null });
        await (externalWait ? gate.Started.Task : started.Task).WaitAsync(_ct);
        try
        {
            Assert.True(await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct));
            Assert.True(Assert.Single(scheduler.Snapshot.Items, item => item.Id == work.Id).IsCancelling);
            scheduler.Reset();
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        finally
        {
            _ = release.TrySetResult();
            _ = gate.Release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Cancelled, result.State);
        Assert.Equal(WorkCancellationOrigin.User, result.CancellationOrigin);
        Assert.Equal("Cancelled by user.", result.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausePreservesAcceptedCancellationWhileWorkUnwinds(bool externalWait)
    {
        await using var scheduler = new EngineScheduler();
        var started = NewSignal();
        var release = NewSignal();
        var gate = new UnwindingExternalResources();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (_, _) =>
            {
                _ = started.TrySetResult();
                await release.Task;
            })) with
        { Automatic = true, External = externalWait ? gate : null });
        await (externalWait ? gate.Started.Task : started.Task).WaitAsync(_ct);
        try
        {
            Assert.True(await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct));
            scheduler.SetPaused(true);
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        finally
        {
            _ = release.TrySetResult();
            _ = gate.Release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Cancelled, result.State);
        Assert.Equal(WorkCancellationOrigin.User, result.CancellationOrigin);
        Assert.Equal("Cancelled by user.", result.Reason);
    }

    [Fact]
    public async Task ForegroundDemandDoesNotRequeueAnUnwindingUserCancellation()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var release = NewSignal();
        var background = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (_, _) =>
            {
                _ = started.TrySetResult();
                await release.Task;
            })));
        await started.Task.WaitAsync(_ct);
        WorkTicket foreground;
        try
        {
            Assert.True(await scheduler.TryCancelAsync(
                background.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct));
            foreground = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        var result = await background.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Cancelled, result.State);
        Assert.Equal(WorkCancellationOrigin.User, result.CancellationOrigin);
        Assert.Equal("Cancelled by user.", result.Reason);
        Assert.Equal(WorkState.Done, (await foreground.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task InteractiveWorkRunsBeforeQueuedBulkWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var firstStarted = NewSignal();
        var firstRelease = NewSignal();
        var order = new ConcurrentQueue<string>();
        var first = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                order.Enqueue("first");
                _ = firstStarted.TrySetResult();
                await firstRelease.Task.WaitAsync(ct);
            })));
        await firstStarted.Task.WaitAsync(_ct);

        var bulkStarted = NewSignal();
        var bulk = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                order.Enqueue("bulk");
                _ = bulkStarted.TrySetResult();
                return Task.CompletedTask;
            })));
        var interactiveStarted = NewSignal();
        var interactive = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) =>
            {
                order.Enqueue("interactive");
                _ = interactiveStarted.TrySetResult();
                return Task.CompletedTask;
            })));
        await scheduler.SettledAsync();

        _ = firstRelease.TrySetResult();
        _ = await first.Completion.WaitAsync(_ct);
        await interactiveStarted.Task.WaitAsync(_ct);
        _ = await interactive.Completion.WaitAsync(_ct);
        await bulkStarted.Task.WaitAsync(_ct);
        _ = await bulk.Completion.WaitAsync(_ct);

        Assert.Equal(["first", "interactive", "bulk"], order);
    }

    [Fact]
    public async Task FailedLastTimeWorkPrecedesOtherWorkInItsLane()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var blockerStarted = NewSignal();
        var blockerRelease = NewSignal();
        var blocker = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = blockerStarted.TrySetResult();
                await blockerRelease.Task.WaitAsync(ct);
            })));
        await blockerStarted.Task.WaitAsync(_ct);

        var order = new ConcurrentQueue<string>();
        var ordinaryStarted = NewSignal();
        var ordinary = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                order.Enqueue("ordinary");
                _ = ordinaryStarted.TrySetResult();
                return Task.CompletedTask;
            })));
        var failedStarted = NewSignal();
        var failed = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                order.Enqueue("failed");
                _ = failedStarted.TrySetResult();
                return Task.CompletedTask;
            })) with
        { FailedLastTime = true });

        _ = blockerRelease.TrySetResult();
        _ = await blocker.Completion.WaitAsync(_ct);
        await failedStarted.Task.WaitAsync(_ct);
        _ = await failed.Completion.WaitAsync(_ct);
        await ordinaryStarted.Task.WaitAsync(_ct);
        _ = await ordinary.Completion.WaitAsync(_ct);
        Assert.Equal(["failed", "ordinary"], order);
    }

    [Fact]
    public async Task ExpressSlotIsOnlyAssignedToInteractiveWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var bulkStarted = NewSignal();
        var bulkRelease = NewSignal();
        var firstBulk = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = bulkStarted.TrySetResult();
                await bulkRelease.Task.WaitAsync(ct);
            })));
        await bulkStarted.Task.WaitAsync(_ct);

        var secondBulkStarted = NewSignal();
        var secondBulk = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = secondBulkStarted.TrySetResult();
                return Task.CompletedTask;
            })));
        var interactiveStarted = NewSignal();
        var interactiveRelease = NewSignal();
        var interactive = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = interactiveStarted.TrySetResult();
                await interactiveRelease.Task.WaitAsync(ct);
            })));

        await interactiveStarted.Task.WaitAsync(_ct);
        try
        {
            await scheduler.SettledAsync();
            var snapshot = scheduler.Snapshot;
            Assert.Equal(1, snapshot.Workers.Busy);
            Assert.Equal(1, snapshot.Workers.ExpressBusy);
            Assert.Equal(-1, Assert.Single(snapshot.Items, item => item.Id == interactive.Id).Worker);
            Assert.False(secondBulkStarted.Task.IsCompleted);
        }
        finally
        {
            _ = interactiveRelease.TrySetResult();
            _ = bulkRelease.TrySetResult();
        }

        _ = await interactive.Completion.WaitAsync(_ct);
        _ = await firstBulk.Completion.WaitAsync(_ct);
        await secondBulkStarted.Task.WaitAsync(_ct);
        _ = await secondBulk.Completion.WaitAsync(_ct);
    }

    [Fact]
    public async Task InteractiveWorkUsesExpressCapacityBeforeBlockingABulkWorker()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var interactiveStarted = NewSignal();
        var releaseInteractive = NewSignal();
        var interactive = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = interactiveStarted.TrySetResult();
                await releaseInteractive.Task.WaitAsync(ct);
            })));
        var bulkStarted = NewSignal();
        var releaseBulk = NewSignal();
        WorkTicket? bulk = null;
        try
        {
            await interactiveStarted.Task.WaitAsync(_ct);
            bulk = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = bulkStarted.TrySetResult();
                    await releaseBulk.Task.WaitAsync(ct);
                })));
            await bulkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync();
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);
            Assert.Equal(1, scheduler.Snapshot.Workers.ExpressBusy);
        }
        finally
        {
            _ = releaseInteractive.TrySetResult();
            _ = releaseBulk.TrySetResult();
        }

        _ = await interactive.Completion.WaitAsync(_ct);
        _ = await bulk!.Completion.WaitAsync(_ct);
    }

    [Fact]
    public async Task RunningInteractiveWorkMovesToFreedExpressCapacity()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var firstStarted = NewSignal();
        var firstRelease = NewSignal();
        var first = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = firstStarted.TrySetResult();
                await firstRelease.Task.WaitAsync(ct);
            })));
        var secondStarted = NewSignal();
        var secondRelease = NewSignal();
        var second = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = secondStarted.TrySetResult();
                await secondRelease.Task.WaitAsync(ct);
            })));
        var bulkStarted = NewSignal();
        var bulkRelease = NewSignal();
        WorkTicket? bulk = null;
        try
        {
            await Task.WhenAll(firstStarted.Task, secondStarted.Task).WaitAsync(_ct);
            bulk = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = bulkStarted.TrySetResult();
                    await bulkRelease.Task.WaitAsync(ct);
                })));
            _ = firstRelease.TrySetResult();
            await bulkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync();
            Assert.Equal(-1, Assert.Single(scheduler.Snapshot.Items, item => item.Id == second.Id).Worker);
        }
        finally
        {
            _ = firstRelease.TrySetResult();
            _ = secondRelease.TrySetResult();
            _ = bulkRelease.TrySetResult();
        }

        _ = await Task.WhenAll(first.Completion, second.Completion, bulk!.Completion).WaitAsync(_ct);
    }

    [Fact]
    public async Task DemotedSharedWorkReleasesExpressCapacityForInteractiveDemand()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var firstStarted = NewSignal();
        var firstRelease = NewSignal();
        var first = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = firstStarted.TrySetResult();
                await firstRelease.Task.WaitAsync(ct);
            })));
        var secondStarted = NewSignal();
        var secondRelease = NewSignal();
        WorkTicket? second = null;
        try
        {
            await firstStarted.Task.WaitAsync(_ct);
            Assert.True(await scheduler.TryUpdateSharedDemandAsync(first.Id, WorkLane.Bulk, explicitDemand: false));
            second = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = secondStarted.TrySetResult();
                    await secondRelease.Task.WaitAsync(ct);
                })));
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync();
            Assert.Equal(1, Assert.Single(scheduler.Snapshot.Items, item => item.Id == first.Id).Worker);
            Assert.Equal(-1, Assert.Single(scheduler.Snapshot.Items, item => item.Id == second.Id).Worker);
        }
        finally
        {
            _ = firstRelease.TrySetResult();
            _ = secondRelease.TrySetResult();
        }

        _ = await Task.WhenAll(first.Completion, second!.Completion).WaitAsync(_ct);
    }

    [Fact]
    public async Task DemotedExpressWorkExchangesSlotsWithRunningInteractiveWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var firstStarted = NewSignal();
        var firstRelease = NewSignal();
        var first = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = firstStarted.TrySetResult();
                await firstRelease.Task.WaitAsync(ct);
            })));
        var secondStarted = NewSignal();
        var secondRelease = NewSignal();
        var second = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = secondStarted.TrySetResult();
                await secondRelease.Task.WaitAsync(ct);
            })));
        try
        {
            await Task.WhenAll(firstStarted.Task, secondStarted.Task).WaitAsync(_ct);
            Assert.True(await scheduler.TryUpdateSharedDemandAsync(first.Id, WorkLane.Bulk, explicitDemand: false));
            Assert.Equal(1, Assert.Single(scheduler.Snapshot.Items, item => item.Id == first.Id).Worker);
            Assert.Equal(-1, Assert.Single(scheduler.Snapshot.Items, item => item.Id == second.Id).Worker);
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);
            Assert.Equal(1, scheduler.Snapshot.Workers.ExpressBusy);
        }
        finally
        {
            _ = firstRelease.TrySetResult();
            _ = secondRelease.TrySetResult();
        }

        _ = await Task.WhenAll(first.Completion, second.Completion).WaitAsync(_ct);
    }

    [Fact]
    public async Task BlockedResourceDoesNotPreventIndependentWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var key = ResourceKey.Outputs(Workspace, "project-a");
        var exclusiveStarted = NewSignal();
        var exclusiveRelease = NewSignal();
        var exclusive = scheduler.Submit(Request(WorkKind.Build, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = exclusiveStarted.TrySetResult();
                await exclusiveRelease.Task.WaitAsync(ct);
            })) with
        {
            Claims = [new ResourceClaim(key, ResourceMode.Exclusive)],
        });
        await exclusiveStarted.Task.WaitAsync(_ct);

        var sharedStarted = NewSignal();
        var shared = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = sharedStarted.TrySetResult();
                return Task.CompletedTask;
            })) with
        {
            Claims = [new ResourceClaim(key, ResourceMode.Shared)],
        });
        var independentStarted = NewSignal();
        var independent = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = independentStarted.TrySetResult();
                return Task.CompletedTask;
            })));

        await independentStarted.Task.WaitAsync(_ct);
        Assert.False(sharedStarted.Task.IsCompleted);
        _ = exclusiveRelease.TrySetResult();
        _ = await exclusive.Completion.WaitAsync(_ct);
        await sharedStarted.Task.WaitAsync(_ct);
        _ = await shared.Completion.WaitAsync(_ct);
        _ = await independent.Completion.WaitAsync(_ct);
    }

    [Fact]
    public async Task OpposingSharedClaimsReserveAgainstLaterCompatibleWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 3, expressSlots: 0));
        var key = ResourceKey.InstrumentedOutputs(Workspace);
        var firstStarted = NewSignal();
        var secondStarted = NewSignal();
        var releaseMapping = NewSignal();
        var releaseReader = NewSignal();
        WorkTicket Mapping(TaskCompletionSource started) => scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await releaseMapping.Task.WaitAsync(ct);
            })) with
        { Claims = [new ResourceClaim(key, ResourceMode.AlternateShared)] });
        var first = Mapping(firstStarted);
        var second = Mapping(secondStarted);
        await Task.WhenAll(firstStarted.Task, secondStarted.Task).WaitAsync(_ct);

        var readerStarted = NewSignal();
        var reader = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = readerStarted.TrySetResult();
                await releaseReader.Task.WaitAsync(ct);
            })) with
        { Claims = [new ResourceClaim(key, ResourceMode.Shared)] });
        await scheduler.SettledAsync().WaitAsync(_ct);
        var laterStarted = NewSignal();
        var later = Mapping(laterStarted);
        try
        {
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(readerStarted.Task.IsCompleted);
            Assert.False(laterStarted.Task.IsCompleted);
            _ = releaseMapping.TrySetResult();
            await readerStarted.Task.WaitAsync(_ct);
            Assert.False(laterStarted.Task.IsCompleted);
        }
        finally
        {
            _ = releaseMapping.TrySetResult();
            _ = releaseReader.TrySetResult();
        }
        _ = await Task.WhenAll(first.Completion, second.Completion, reader.Completion, later.Completion).WaitAsync(_ct);
        Assert.True(laterStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task ResetRejectsLateCompletionFromPriorEpoch()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var release = NewSignal();
        var ticket = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (_, _) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(_ct);
            })));
        await started.Task.WaitAsync(_ct);

        scheduler.Reset();
        await scheduler.SettledAsync();
        Assert.Equal(1, scheduler.Snapshot.Epoch);
        _ = release.TrySetResult();

        var result = await ticket.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Superseded, result.State);
    }

    [Fact]
    public async Task AttachedInteractiveRequestPromotesQueuedWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var blockerStarted = NewSignal();
        var blockerRelease = NewSignal();
        var blocker = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = blockerStarted.TrySetResult();
                await blockerRelease.Task.WaitAsync(ct);
            })));
        await blockerStarted.Task.WaitAsync(_ct);

        var targetStarted = NewSignal();
        var targetRelease = NewSignal();
        var target = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = targetStarted.TrySetResult();
                await targetRelease.Task.WaitAsync(ct);
            })) with
        { AttachKey = "same-input" });
        var attached = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { AttachKey = "same-input" });
        await scheduler.SettledAsync();

        Assert.True(attached.Attached);
        Assert.NotEqual(target.Id, attached.Id);
        Assert.Equal(WorkLane.Interactive, Assert.Single(scheduler.Snapshot.Items, item => item.Id == target.Id).Lane);
        _ = blockerRelease.TrySetResult();
        _ = await blocker.Completion.WaitAsync(_ct);
        await targetStarted.Task.WaitAsync(_ct);
        _ = targetRelease.TrySetResult();
        Assert.Equal(WorkState.Done, (await target.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await attached.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task CancelByAttachedTicketIdCancelsTheSharedWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var original = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            })) with
        { AttachKey = "same-input" });
        await started.Task.WaitAsync(_ct);
        var attached = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { AttachKey = "same-input" });

        // The cancellation is posted before the loop necessarily processes the attachment.
        scheduler.Cancel(attached.Id);
        Assert.Equal(WorkState.Cancelled, (await attached.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Cancelled, (await original.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task AttachmentsAreScopedToWorkspaceGenerationAndWorkKind()
    {
        await using var scheduler = new EngineScheduler();
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var executor = new DelegateWorkExecutor((_, _) => Task.CompletedTask);
        var request = Request(WorkKind.TestProject, WorkLane.Bulk, executor) with
        { Automatic = true, AttachKey = "same-input" };
        var original = scheduler.Submit(request);
        var otherWorkspace = scheduler.Submit(request with
        {
            Workspace = Workspace with { Id = new WorkspaceId("other") },
        });
        var otherOutputs = scheduler.Submit(request with
        {
            Workspace = Workspace with { OutputIdentity = "other-output" },
        });
        var otherGeneration = scheduler.Submit(request with
        {
            Workspace = Workspace with { Generation = 1 },
        });
        var otherKind = scheduler.Submit(request with { Kind = WorkKind.Discover });
        var attached = scheduler.Submit(request);
        await scheduler.SettledAsync().WaitAsync(_ct);

        Assert.False(original.Attached);
        Assert.False(otherWorkspace.Attached);
        Assert.False(otherOutputs.Attached);
        Assert.False(otherGeneration.Attached);
        Assert.False(otherKind.Attached);
        Assert.True(attached.Attached);
        Assert.Equal(5, scheduler.Snapshot.Items.Count(item => item.State == WorkState.Held));

        scheduler.SetPaused(false);
        foreach (var ticket in new[] { original, otherWorkspace, otherOutputs, otherGeneration, otherKind, attached })
        {
            Assert.Equal(WorkState.Done, (await ticket.Completion.WaitAsync(_ct)).State);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedChangesSupersedeStaleHeldWorkBeforeDispatch(bool runNext)
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var root = Path.Combine(Path.GetTempPath(), "piston-scheduler-held-inputs");
        var solution = Path.Combine(root, "App.slnx");
        var scopeA = SourceInputScope.ForProjectClosure(solution, [Path.Combine(root, "A", "A.csproj")], []);
        var scopeB = SourceInputScope.ForProjectClosure(solution, [Path.Combine(root, "B", "B.csproj")], []);
        var fingerprint = new SourceFingerprint("test", "same", 1);
        var staleStarted = NewSignal();
        var unaffectedStarted = NewSignal();
        scheduler.SetPaused(true);
        var stale = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = staleStarted.TrySetResult();
                return Task.CompletedTask;
            })) with
        { Automatic = true, InputStamp = new WorkInputStamp(scopeA, fingerprint, 1) });
        var unaffected = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = unaffectedStarted.TrySetResult();
                return Task.CompletedTask;
            })) with
        { Automatic = true, InputStamp = new WorkInputStamp(scopeB, fingerprint, 1) });
        scheduler.InvalidateInputs(Workspace, 2, [Path.Combine(root, "A", "Test.cs")], supersedeLive: false);
        await scheduler.SettledAsync().WaitAsync(_ct);
        Assert.False(stale.Completion.IsCompleted);
        Assert.False(unaffected.Completion.IsCompleted);

        if (runNext)
        {
            Assert.True(await scheduler.TryRunNextAsync(stale.Id).WaitAsync(_ct));
            Assert.True(await scheduler.TryRunNextAsync(unaffected.Id).WaitAsync(_ct));
        }
        else
        {
            scheduler.SetPaused(false);
        }

        Assert.Equal(WorkState.Superseded, (await stale.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await unaffected.Completion.WaitAsync(_ct)).State);
        Assert.False(staleStarted.Task.IsCompleted);
        Assert.True(unaffectedStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task NewRequestDoesNotAttachToWorkBeingCancelled()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var cancelled = NewSignal();
        var release = NewSignal();
        var replacementRelease = NewSignal();
        var original = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                _ = started.TrySetResult();
                await cancelled.Task;
                await release.Task;
            })) with
        { AttachKey = "same-input" });
        await started.Task.WaitAsync(_ct);
        try
        {
            Assert.True(await scheduler.TryCancelAsync(original.Id).WaitAsync(_ct));
            await cancelled.Task.WaitAsync(_ct);
            var replacementRuns = 0;
            var replacementStarted = NewSignal();
            var replacement = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = Interlocked.Increment(ref replacementRuns);
                    _ = replacementStarted.TrySetResult();
                    await replacementRelease.Task.WaitAsync(ct);
                })) with
            { AttachKey = "same-input" });
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(replacement.Attached);
            _ = release.TrySetResult();

            Assert.Equal(WorkState.Cancelled, (await original.Completion.WaitAsync(_ct)).State);
            await replacementStarted.Task.WaitAsync(_ct);
            var attached = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) => throw new InvalidOperationException("Attached work must not execute twice.")))
                with
            { AttachKey = "same-input" });
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.True(attached.Attached);
            _ = replacementRelease.TrySetResult();
            Assert.Equal(WorkState.Done, (await replacement.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await attached.Completion.WaitAsync(_ct)).State);
            Assert.Equal(1, replacementRuns);
        }
        finally
        {
            _ = release.TrySetResult();
            _ = replacementRelease.TrySetResult();
        }
    }

    [Fact]
    public async Task RunNextRejectsCancelledExternalWaitThatIsStillUnwinding()
    {
        await using var scheduler = new EngineScheduler();
        var resources = new UnwindingExternalResources();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { External = resources });
        await resources.Started.Task.WaitAsync(_ct);
        try
        {
            Assert.False(work.CancellationAccepted);
            Assert.True(await scheduler.TryCancelAsync(work.Id).WaitAsync(_ct));
            Assert.True(work.CancellationAccepted);
            Assert.False(work.Completion.IsCompleted);
            Assert.False(await scheduler.TryRunNextAsync(work.Id).WaitAsync(_ct));
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }

        Assert.Equal(WorkState.Cancelled, (await work.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task CancellingDependencyCancelsQueuedDependents()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var release = NewSignal();
        var prerequisite = scheduler.Submit(Request(WorkKind.Build, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await release.Task.WaitAsync(ct);
            })));
        await started.Task.WaitAsync(_ct);

        var dependent = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        {
            DependsOn = [prerequisite.Id],
        });
        await scheduler.SettledAsync();
        scheduler.Cancel(prerequisite.Id, "Cancelled by test.");

        Assert.Equal(WorkState.Cancelled, (await prerequisite.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Cancelled, (await dependent.Completion.WaitAsync(_ct)).State);
        Assert.False(release.Task.IsCompleted);
    }

    [Fact]
    public async Task SelfDependencyFailsInsteadOfWaitingForever()
    {
        await using var scheduler = new EngineScheduler();
        var ticket = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { DependsOn = [new WorkId(1)] });

        var result = await ticket.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Failed, result.State);
        Assert.Contains("depend on itself", result.Reason);
    }

    [Fact]
    public async Task CompletedDependenciesRemainSatisfiedAfterTerminalHistoryIsEvicted()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(
            workers: 2, expressSlots: 0, finishedRetained: 0));
        var firstStarted = NewSignal();
        var firstRelease = NewSignal();
        var secondStarted = NewSignal();
        var secondRelease = NewSignal();
        var first = scheduler.Submit(Request(WorkKind.Build, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = firstStarted.TrySetResult();
                await firstRelease.Task.WaitAsync(ct);
            })));
        var second = scheduler.Submit(Request(WorkKind.Build, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = secondStarted.TrySetResult();
                await secondRelease.Task.WaitAsync(ct);
            })));
        await firstStarted.Task.WaitAsync(_ct);
        await secondStarted.Task.WaitAsync(_ct);
        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { DependsOn = [first.Id, second.Id] };
        var beforeCompletion = scheduler.Submit(request);
        await scheduler.SettledAsync();
        _ = firstRelease.TrySetResult();
        _ = await first.Completion.WaitAsync(_ct);
        var afterCompletion = scheduler.Submit(request);
        await scheduler.SettledAsync();

        for (var index = 0; index < 4097; index++)
        {
            var history = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
            { NeedsWorker = false });
            _ = await history.Completion.WaitAsync(_ct);
        }

        _ = secondRelease.TrySetResult();
        Assert.Equal(WorkState.Done, (await beforeCompletion.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await afterCompletion.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task FailingSnapshotSubscriberDoesNotStopTheScheduler()
    {
        await using var scheduler = new EngineScheduler();
        scheduler.Changed += _ => throw new InvalidOperationException("Subscriber failed.");
        var notified = NewSignal();
        scheduler.Changed += _ => notified.TrySetResult();

        var ticket = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));

        Assert.Equal(WorkState.Done, (await ticket.Completion.WaitAsync(_ct)).State);
        await notified.Task.WaitAsync(_ct);
        await scheduler.SettledAsync().WaitAsync(_ct);
    }

    [Fact]
    public async Task ExternalResourceGateMustReturnALease()
    {
        await using var scheduler = new EngineScheduler();
        var executed = false;
        var ticket = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                executed = true;
                return Task.CompletedTask;
            })) with
        { External = new NullLeaseResources() });

        var result = await ticket.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Failed, result.State);
        Assert.Contains("returned no lease", result.Reason);
        Assert.False(executed);
    }

    [Fact]
    public async Task ExternalResourceWaitDoesNotOccupyWorker()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var external = new GateExternalResources();
        var workStarted = NewSignal();
        var waiting = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = workStarted.TrySetResult();
                return Task.CompletedTask;
            })) with
        { External = external });
        await external.Started.Task.WaitAsync(_ct);

        var independentStarted = NewSignal();
        var independent = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = independentStarted.TrySetResult();
                return Task.CompletedTask;
            })));
        await independentStarted.Task.WaitAsync(_ct);
        _ = await independent.Completion.WaitAsync(_ct);
        await scheduler.SettledAsync();
        Assert.False(workStarted.Task.IsCompleted);
        Assert.Equal(0, scheduler.Snapshot.Workers.Busy);

        _ = external.Release.TrySetResult();
        await workStarted.Task.WaitAsync(_ct);
        _ = await waiting.Completion.WaitAsync(_ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalCheckReportsOnlyConfirmedWaitsEvenIfAnotherItemBlocksDispatch(bool holdsLocalClaim)
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: holdsLocalClaim ? 2 : 1, expressSlots: 0));
        var external = new GateExternalResources(initialReason: null);
        var claim = new ResourceClaim(new ResourceKey(Workspace.Id, "project-output"), ResourceMode.Exclusive);
        var waiting = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { External = external, Claims = [claim] });
        var blockerStarted = NewSignal();
        var releaseBlocker = NewSignal();

        try
        {
            await external.Started.Task.WaitAsync(_ct);
            Assert.Equal(WorkState.Ready, Assert.Single(scheduler.Snapshot.Items, item => item.Id == waiting.Id).State);

            var blocker = scheduler.Submit(Request(WorkKind.Build, WorkLane.Interactive,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = blockerStarted.TrySetResult();
                    await releaseBlocker.Task.WaitAsync(ct);
                })) with
            { Claims = holdsLocalClaim ? [claim] : [] });
            await blockerStarted.Task.WaitAsync(_ct);

            const string externalReason = "Waiting for exclusive test resources.";
            var realWait = new TestResourceWait(TestResourceWaitState.Waiting, ["port:5432"], true,
                [new TestResourceBlocker("port:5432", TestResourceBlockerKind.Held, 17, "/other", "Other.csproj", DateTimeOffset.UnixEpoch)],
                0, DateTimeOffset.UnixEpoch, null);
            external.ReportWait(new WaitingFor(externalReason) { TestResources = realWait });
            await scheduler.SettledAsync().WaitAsync(_ct);

            var item = Assert.Single(scheduler.Snapshot.Items, item => item.Id == waiting.Id);
            Assert.Equal(WorkState.WaitingForResource, item.State);
            Assert.Equal(realWait, item.WaitingFor?.TestResources);
            Assert.Equal(holdsLocalClaim ? "Waiting for project-output." : externalReason, item.WaitingFor?.Text);
            _ = Assert.Single(item.Events, entry => entry.Text == externalReason);

            _ = external.Release.TrySetResult();
            _ = releaseBlocker.TrySetResult();
            Assert.Equal(WorkState.Done, (await blocker.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await waiting.Completion.WaitAsync(_ct)).State);
        }
        finally
        {
            _ = external.Release.TrySetResult();
            _ = releaseBlocker.TrySetResult();
        }
    }

    [Fact]
    public async Task WorkerAndClaimsRemainHeldUntilExternalLeaseIsReleased()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var resources = new DelayedReleaseResources();
        var first = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { External = resources });
        await resources.Disposing.Task.WaitAsync(_ct);
        var secondStarted = NewSignal();
        WorkTicket second;
        try
        {
            await scheduler.SettledAsync();
            Assert.False(first.Completion.IsCompleted);
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);
            second = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
                new DelegateWorkExecutor((_, _) =>
                {
                    _ = secondStarted.TrySetResult();
                    return Task.CompletedTask;
                })));
            await scheduler.SettledAsync();
            Assert.False(secondStarted.Task.IsCompleted);
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }

        Assert.Equal(WorkState.Done, (await first.Completion.WaitAsync(_ct)).State);
        await secondStarted.Task.WaitAsync(_ct);
        _ = await second.Completion.WaitAsync(_ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDuringLeaseReleaseDoesNotSignalTheExecutionToken(bool runBeforeRelease)
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var allowAcquire = NewSignal();
        var releaseWorker = NewSignal();
        var resources = new DelayedReleaseResources(allowAcquire.Task);
        var executed = NewSignal();
        var work = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = executed.TrySetResult();
                return Task.CompletedTask;
            })) with
        { External = resources });
        try
        {
            var token = await resources.Acquiring.Task.WaitAsync(_ct);
            if (!runBeforeRelease)
            {
                var workerStarted = NewSignal();
                _ = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
                    new DelegateWorkExecutor((context, ct) =>
                    {
                        _ = workerStarted.TrySetResult();
                        return releaseWorker.Task.WaitAsync(ct);
                    })));
                await workerStarted.Task.WaitAsync(_ct);
            }

            _ = allowAcquire.TrySetResult();
            await resources.Disposing.Task.WaitAsync(_ct);
            Assert.Equal(runBeforeRelease, executed.Task.IsCompleted);

            Assert.True(await scheduler.TryCancelAsync(work.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct));
            Assert.False(token.IsCancellationRequested);
            Assert.False(work.Completion.IsCompleted);
            Assert.True(Assert.Single(scheduler.Snapshot.Items, item => item.Id == work.Id).IsCancelling);
            Assert.False(await scheduler.TryCancelAsync(work.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct));
        }
        finally
        {
            _ = allowAcquire.TrySetResult();
            _ = resources.Release.TrySetResult();
            _ = releaseWorker.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Cancelled, result.State);
        Assert.Equal(WorkCancellationOrigin.User, result.CancellationOrigin);
    }

    [Fact]
    public async Task ControlWorkDoesNotNeedAWorkerSlot()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workerStarted = NewSignal();
        var workerRelease = NewSignal();
        var worker = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = workerStarted.TrySetResult();
                await workerRelease.Task.WaitAsync(ct);
            })));
        await workerStarted.Task.WaitAsync(_ct);

        var controlStarted = NewSignal();
        var control = scheduler.Submit(Request(WorkKind.LoadGraph, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = controlStarted.TrySetResult();
                return Task.CompletedTask;
            })) with
        { NeedsWorker = false });

        await controlStarted.Task.WaitAsync(_ct);
        Assert.Equal(1, scheduler.Snapshot.Workers.Busy);
        _ = await control.Completion.WaitAsync(_ct);
        _ = workerRelease.TrySetResult();
        _ = await worker.Completion.WaitAsync(_ct);
    }

    [Fact]
    public async Task SynchronousExecutorCannotBlockTheSchedulerLoop()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        using var release = new SemaphoreSlim(0, 1);
        var started = NewSignal();
        var worker = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((context, ct) =>
            {
                _ = started.TrySetResult();
                release.Wait(ct);
                return Task.CompletedTask;
            })));
        await started.Task.WaitAsync(_ct);
        try
        {
            scheduler.SetPaused(true);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.True(scheduler.Snapshot.Paused);
        }
        finally
        {
            _ = release.Release();
        }

        Assert.Equal(WorkState.Done, (await worker.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task ExternalLeaseReleaseFailureFailsTheItem()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var ticket = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { External = new FailingReleaseResources() });

        var result = await ticket.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Failed, result.State);
        Assert.Contains("release failed", result.Reason);
    }

    [Fact]
    public async Task InteractiveWorkPreemptsAndRequeuesBackgroundWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var backgroundStarted = NewSignal();
        var attempts = 0;
        var background = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    _ = backgroundStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
            })));
        await backgroundStarted.Task.WaitAsync(_ct);

        var interactiveStarted = NewSignal();
        var interactive = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = interactiveStarted.TrySetResult();
                return Task.CompletedTask;
            })));
        await interactiveStarted.Task.WaitAsync(_ct);
        _ = await interactive.Completion.WaitAsync(_ct);
        Assert.Equal(WorkState.Done, (await background.Completion.WaitAsync(_ct)).State);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task RunNextPreemptsBackgroundAtItsConcurrencyLimitEvenWithFreeWorkers()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var firstStarted = NewSignal();
        var attempts = 0;
        var first = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    _ = firstStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
            })) with
        { ConcurrencyGroup = "backfill", ConcurrencyLimit = 1 });
        await firstStarted.Task.WaitAsync(_ct);
        var second = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { ConcurrencyGroup = "backfill", ConcurrencyLimit = 1 });
        await WaitForStateAsync(scheduler, second.Id, WorkState.WaitingForResource);
        Assert.True(await scheduler.TryRunNextAsync(second.Id).WaitAsync(_ct));

        Assert.Equal(WorkState.Done, (await second.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await first.Completion.WaitAsync(_ct)).State);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task BackgroundWorkersExpandCapacityOnlyWhenForegroundIsIdle()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0, backgroundWorkers: 2));
        var active = 0;
        var allStarted = NewSignal();
        var releaseBackground = NewSignal();
        var attempts = new int[3];

        WorkTicket SubmitBg(int index) => scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                var attempt = Interlocked.Increment(ref attempts[index]);
                if (attempt == 1)
                {
                    if (Interlocked.Increment(ref active) == 3)
                    {
                        _ = allStarted.TrySetResult();
                    }

                    await releaseBackground.Task.WaitAsync(ct);
                }
            })));

        var bg0 = SubmitBg(0);
        var bg1 = SubmitBg(1);
        var bg2 = SubmitBg(2);
        try
        {
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.Equal(3, scheduler.Snapshot.Workers.Busy);
            Assert.Equal(3, scheduler.Snapshot.Workers.Total);

            var fgStarted = NewSignal();
            var fgRelease = NewSignal();
            var fg = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = fgStarted.TrySetResult();
                    await fgRelease.Task.WaitAsync(ct);
                })));

            await fgStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await WaitForStateAsync(scheduler, bg0.Id, WorkState.Ready);
            await WaitForStateAsync(scheduler, bg1.Id, WorkState.Ready);
            await WaitForStateAsync(scheduler, bg2.Id, WorkState.Ready);
            await scheduler.SettledAsync().WaitAsync(_ct);
            // Background-only workers must be vacated while foreground work runs.
            Assert.Equal(1, scheduler.Snapshot.Workers.Total);
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);

            _ = releaseBackground.TrySetResult();
            _ = fgRelease.TrySetResult();
            Assert.Equal(WorkState.Done, (await fg.Completion.WaitAsync(_ct)).State);
            var bgResults = await Task.WhenAll(bg0.Completion, bg1.Completion, bg2.Completion).WaitAsync(_ct);
            Assert.All(bgResults, result => Assert.Equal(WorkState.Done, result.State));
            Assert.Contains(attempts, count => count >= 2);
        }
        finally
        {
            _ = releaseBackground.TrySetResult();
        }
    }

    [Fact]
    public async Task PromotedBackgroundSlotEntryOccupiesNormalCapacityAndPreemptsBackground()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0, backgroundWorkers: 1));
        var bgNormalStarted = NewSignal();
        var bgExtraStarted = NewSignal();
        var releaseNormal = NewSignal();
        var releaseExtra = NewSignal();
        var bgNormalAttempts = 0;

        var bgNormal = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref bgNormalAttempts) == 1)
                {
                    _ = bgNormalStarted.TrySetResult();
                    await releaseNormal.Task.WaitAsync(ct);
                }
            })));
        await bgNormalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        var bgExtra = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = bgExtraStarted.TrySetResult();
                await releaseExtra.Task.WaitAsync(ct);
            })));
        await bgExtraStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await scheduler.SettledAsync().WaitAsync(_ct);
        Assert.Equal(2, scheduler.Snapshot.Workers.Total);
        Assert.Equal(2, scheduler.Snapshot.Workers.Busy);

        try
        {
            var dependent = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
            { DependsOn = [bgExtra.Id] });

            var fgStarted = NewSignal();
            var fg = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) =>
                {
                    _ = fgStarted.TrySetResult();
                    return Task.CompletedTask;
                })));

            await WaitForStateAsync(scheduler, bgNormal.Id, WorkState.Ready);
            await scheduler.SettledAsync().WaitAsync(_ct);

            Assert.False(fgStarted.Task.IsCompleted);
            Assert.Equal(WorkState.Ready, scheduler.Snapshot.Items.Single(item => item.Id == fg.Id).State);
            Assert.Equal(1, scheduler.Snapshot.Items.Single(item => item.Id == bgExtra.Id).Worker);
            Assert.Equal(1, scheduler.Snapshot.Workers.Total);
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);

            _ = releaseExtra.TrySetResult();
            _ = releaseNormal.TrySetResult();
            await fgStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.Equal(WorkState.Done, (await bgExtra.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await dependent.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await fg.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await bgNormal.Completion.WaitAsync(_ct)).State);
            Assert.True(bgNormalAttempts >= 2);
        }
        finally
        {
            _ = releaseExtra.TrySetResult();
            _ = releaseNormal.TrySetResult();
        }
    }

    [Fact]
    public async Task PromotedBackgroundSlotEntryClaimsNormalSlotFreedByExpressPromotion()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1, backgroundWorkers: 1));
        var bgNormalStarted = NewSignal();
        var bgExtraStarted = NewSignal();
        var releaseNormal = NewSignal();
        var releaseExtra = NewSignal();

        var bgNormal = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = bgNormalStarted.TrySetResult();
                await releaseNormal.Task.WaitAsync(ct);
            })));
        await bgNormalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        var bgExtra = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = bgExtraStarted.TrySetResult();
                await releaseExtra.Task.WaitAsync(ct);
            })));
        await bgExtraStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await scheduler.SettledAsync().WaitAsync(_ct);

        try
        {
            var bulkDependent = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
            { DependsOn = [bgNormal.Id, bgExtra.Id] });
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.Equal(2, scheduler.Snapshot.Workers.Total);
            Assert.Equal(2, scheduler.Snapshot.Workers.Busy);

            var interactiveDependent = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
            { DependsOn = [bgNormal.Id] });

            var fgBulkStarted = NewSignal();
            var fgBulk = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
                new DelegateWorkExecutor((_, _) =>
                {
                    _ = fgBulkStarted.TrySetResult();
                    return Task.CompletedTask;
                })));

            await scheduler.SettledAsync().WaitAsync(_ct);

            Assert.False(fgBulkStarted.Task.IsCompleted);
            Assert.Equal(WorkState.Ready, scheduler.Snapshot.Items.Single(item => item.Id == fgBulk.Id).State);
            Assert.Equal(-1, scheduler.Snapshot.Items.Single(item => item.Id == bgNormal.Id).Worker);
            Assert.Equal(1, scheduler.Snapshot.Items.Single(item => item.Id == bgExtra.Id).Worker);
            Assert.Equal(1, scheduler.Snapshot.Workers.Total);
            Assert.Equal(1, scheduler.Snapshot.Workers.Busy);
            Assert.Equal(1, scheduler.Snapshot.Workers.ExpressBusy);

            _ = releaseNormal.TrySetResult();
            _ = releaseExtra.TrySetResult();
            await fgBulkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.Equal(WorkState.Done, (await bgNormal.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await bgExtra.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await bulkDependent.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await interactiveDependent.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await fgBulk.Completion.WaitAsync(_ct)).State);
        }
        finally
        {
            _ = releaseNormal.TrySetResult();
            _ = releaseExtra.TrySetResult();
        }
    }

    [Fact]
    public async Task BackgroundWorkDoesNotUseBackgroundSlotsWhileForegroundIsActive()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0, backgroundWorkers: 2));
        var fgStarted = NewSignal();
        var fgRelease = NewSignal();
        var fg = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = fgStarted.TrySetResult();
                await fgRelease.Task.WaitAsync(ct);
            })));
        await fgStarted.Task.WaitAsync(_ct);

        var bg1Started = NewSignal();
        var bg2Started = NewSignal();
        var bgRelease = NewSignal();
        var bg1 = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = bg1Started.TrySetResult();
                await bgRelease.Task.WaitAsync(ct);
            })));
        var bg2 = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = bg2Started.TrySetResult();
                await bgRelease.Task.WaitAsync(ct);
            })));

        try
        {
            await bg1Started.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(bg2Started.Task.IsCompleted);
            Assert.Equal(2, scheduler.Snapshot.Workers.Total);
            Assert.Equal(2, scheduler.Snapshot.Workers.Busy);

            // Releasing foreground lets bg2 start immediately on a normal/background slot.
            _ = fgRelease.TrySetResult();
            await bg2Started.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            _ = bgRelease.TrySetResult();
            Assert.Equal(WorkState.Done, (await fg.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await bg1.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await bg2.Completion.WaitAsync(_ct)).State);
        }
        finally
        {
            _ = fgRelease.TrySetResult();
            _ = bgRelease.TrySetResult();
        }
    }

    [Fact]
    public async Task ConcurrencyCapacityIsHeldUntilExternalLeaseIsReleased()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var resources = new DelayedReleaseResources();
        var first = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { ConcurrencyGroup = "backfill", ConcurrencyLimit = 1, External = resources });
        await resources.Disposing.Task.WaitAsync(_ct);
        var secondStarted = NewSignal();
        var second = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = secondStarted.TrySetResult();
                return Task.CompletedTask;
            })) with
        { ConcurrencyGroup = "backfill", ConcurrencyLimit = 1 });
        try
        {
            await WaitForStateAsync(scheduler, second.Id, WorkState.WaitingForResource);
            Assert.False(secondStarted.Task.IsCompleted);
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }
        _ = await first.Completion.WaitAsync(_ct);
        _ = await second.Completion.WaitAsync(_ct);
        Assert.True(secondStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task BulkExternalWorkPreemptsBackgroundWithoutOccupyingAWorkerWhileWaiting()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var firstStart = NewSignal();
        var secondStart = NewSignal();
        var attempts = 0;
        var background = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    _ = firstStart.TrySetResult();
                }
                else
                {
                    _ = secondStart.TrySetResult();
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            })));
        await firstStart.Task.WaitAsync(_ct);

        var resources = new GateExternalResources();
        var foreground = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { External = resources });
        await resources.Started.Task.WaitAsync(_ct);
        await secondStart.Task.WaitAsync(_ct);
        _ = resources.Release.TrySetResult();

        Assert.Equal(WorkState.Done, (await foreground.Completion.WaitAsync(_ct)).State);
        scheduler.Cancel(background.Id);
        Assert.Equal(WorkState.Cancelled, (await background.Completion.WaitAsync(_ct)).State);
        Assert.True(attempts >= 2);
    }

    [Fact]
    public async Task InteractiveWorkPreemptsBackgroundHoldingAConflictingResourceEvenWithExpressCapacity()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var key = ResourceKey.Outputs(Workspace, "project");
        var started = NewSignal();
        var background = scheduler.Submit(Request(WorkKind.MapCoverage, WorkLane.Background,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            })) with
        { Claims = [new ResourceClaim(key, ResourceMode.Exclusive)] });
        await started.Task.WaitAsync(_ct);

        var interactive = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        {
            Claims = [new ResourceClaim(key, ResourceMode.Shared)],
        });

        Assert.Equal(WorkState.Done, (await interactive.Completion.WaitAsync(_ct)).State);
        scheduler.Cancel(background.Id);
        Assert.Equal(WorkState.Cancelled, (await background.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task CancelWhilePausedRunIsUnwindingDoesNotRequeueIt()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var cancelled = NewSignal();
        var finish = NewSignal();
        var automatic = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _ = cancelled.TrySetResult();
                    await finish.Task.WaitAsync(_ct);
                }
            })) with
        { Automatic = true });
        await started.Task.WaitAsync(_ct);
        scheduler.SetPaused(true);
        await cancelled.Task.WaitAsync(_ct);
        scheduler.Cancel(automatic.Id);
        await scheduler.SettledAsync();
        _ = finish.TrySetResult();

        Assert.Equal(WorkState.Cancelled, (await automatic.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task PauseRequeuesStartedAdmissionAndHoldsPendingAdmission()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var attempts = 0;
        var first = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Interactive,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    _ = started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
            })) with
        { Automatic = true, NeedsWorker = false });
        await started.Task.WaitAsync(_ct);
        scheduler.SetPaused(true);
        var second = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { Automatic = true, NeedsWorker = false });
        await WaitForStateAsync(scheduler, first.Id, WorkState.Held);
        Assert.Contains(scheduler.Snapshot.Items, item => item.Id == second.Id && item.State == WorkState.Held);
        Assert.False(first.Completion.IsCompleted);
        Assert.False(second.Completion.IsCompleted);

        scheduler.SetPaused(false);
        Assert.Equal(WorkState.Done, (await first.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await second.Completion.WaitAsync(_ct)).State);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task PauseRequeuesAutomaticWorkButAllowsExplicitWork()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var firstStarted = NewSignal();
        var autoStarts = 0;
        var automatic = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref autoStarts) == 1)
                {
                    _ = firstStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
            })) with
        { Automatic = true });
        await firstStarted.Task.WaitAsync(_ct);

        scheduler.SetPaused(true);
        await WaitForStateAsync(scheduler, automatic.Id, WorkState.Held);
        var explicitStarted = NewSignal();
        var explicitWork = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) =>
            {
                _ = explicitStarted.TrySetResult();
                return Task.CompletedTask;
            })));
        await explicitStarted.Task.WaitAsync(_ct);
        Assert.False(automatic.Completion.IsCompleted);
        _ = await explicitWork.Completion.WaitAsync(_ct);

        scheduler.SetPaused(false);
        Assert.Equal(WorkState.Done, (await automatic.Completion.WaitAsync(_ct)).State);
        Assert.Equal(2, autoStarts);
    }

    [Fact]
    public async Task SharedChildFollowsItsRemainingCoordinatorsWhilePaused()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var parentStarted = NewSignal();
        var releaseParents = NewSignal();
        var firstParent = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = parentStarted.TrySetResult();
                await releaseParents.Task.WaitAsync(ct);
            })) with
        { Automatic = true, ContinueOnPause = true, NeedsWorker = false });
        var secondParent = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((context, ct) => releaseParents.Task.WaitAsync(ct)))
            with
        { Automatic = true, ContinueOnPause = true, NeedsWorker = false });
        var started = NewSignal();
        var restarted = NewSignal();
        var releaseChild = NewSignal();
        var attempts = 0;
        var child = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    _ = started.TrySetResult();
                }
                else
                {
                    _ = restarted.TrySetResult();
                }
                await releaseChild.Task.WaitAsync(ct);
            })) with
        { Automatic = true });
        scheduler.AddAutomaticParent(child.Id, firstParent.Id);
        scheduler.AddAutomaticParent(child.Id, secondParent.Id);
        try
        {
            await Task.WhenAll(parentStarted.Task, started.Task).WaitAsync(_ct);
            scheduler.SetPaused(true);
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Id == firstParent.Id && item.State == WorkState.Running);

            Assert.True(await scheduler.TryUpdateSharedDemandAsync(firstParent.Id, WorkLane.Interactive, explicitDemand: true));
            await restarted.Task.WaitAsync(_ct);
            Assert.Equal(WorkLane.Interactive, Assert.Single(scheduler.Snapshot.Items, item => item.Id == child.Id).Lane);
            Assert.True(await scheduler.TryUpdateSharedDemandAsync(secondParent.Id, WorkLane.Bulk, explicitDemand: true));
            Assert.True(await scheduler.TryUpdateSharedDemandAsync(firstParent.Id, WorkLane.Bulk, explicitDemand: false));
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Id == child.Id
                && item.State == WorkState.Running && item.Lane == WorkLane.Bulk);

            scheduler.RemoveAutomaticParent(child.Id, secondParent.Id);
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            Assert.False(child.Completion.IsCompleted);
            scheduler.SetPaused(false);
            _ = releaseChild.TrySetResult();
            Assert.Equal(WorkState.Done, (await child.Completion.WaitAsync(_ct)).State);
        }
        finally
        {
            _ = releaseChild.TrySetResult();
            _ = releaseParents.TrySetResult();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task CoordinatorPriorityPromotesAndDemotesItsPausedChild()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var blockerStarted = NewSignal();
        var releaseBlocker = NewSignal();
        var releaseParent = NewSignal();
        var childStarted = NewSignal();
        var releaseChild = NewSignal();
        var blocker = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = blockerStarted.TrySetResult();
                await releaseBlocker.Task.WaitAsync(ct);
            })));
        var parent = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((context, ct) => releaseParent.Task.WaitAsync(ct)))
            with
        { Automatic = true, ContinueOnPause = true, NeedsWorker = false });
        await blockerStarted.Task.WaitAsync(_ct);
        scheduler.SetPaused(true);
        var child = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = childStarted.TrySetResult();
                await releaseChild.Task.WaitAsync(ct);
            })) with
        { Automatic = true, AutomaticParent = parent.Id });
        try
        {
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            Assert.True(await scheduler.TryUpdateSharedDemandAsync(parent.Id, WorkLane.Interactive, explicitDemand: true));
            await childStarted.Task.WaitAsync(_ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var running = Assert.Single(scheduler.Snapshot.Items, item => item.Id == child.Id);
            Assert.Equal(WorkLane.Interactive, running.Lane);
            Assert.Equal(-1, running.Worker);

            Assert.True(await scheduler.TryUpdateSharedDemandAsync(parent.Id, WorkLane.Bulk, explicitDemand: false));
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            Assert.Equal(WorkLane.Bulk, Assert.Single(scheduler.Snapshot.Items, item => item.Id == child.Id).Lane);
            _ = releaseBlocker.TrySetResult();
            _ = releaseChild.TrySetResult();
            scheduler.SetPaused(false);
            Assert.Equal(WorkState.Done, (await child.Completion.WaitAsync(_ct)).State);
            Assert.Equal(WorkState.Done, (await blocker.Completion.WaitAsync(_ct)).State);
        }
        finally
        {
            _ = releaseBlocker.TrySetResult();
            _ = releaseChild.TrySetResult();
            _ = releaseParent.TrySetResult();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task CancellingACoordinatorWithdrawsItsInheritedDemandImmediately()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var parentStarted = NewSignal();
        var parentCancelled = NewSignal();
        var releaseParent = NewSignal();
        var childStarted = NewSignal();
        var childCancelling = NewSignal();
        var releaseChild = NewSignal();
        var parent = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = parentStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _ = parentCancelled.TrySetResult();
                    await releaseParent.Task;
                    throw;
                }
            })) with
        { Automatic = true, ContinueOnPause = true, NeedsWorker = false });
        await parentStarted.Task.WaitAsync(_ct);
        scheduler.SetPaused(true);
        var child = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((context, ct) =>
            {
                _ = ct.Register(() =>
                {
                    _ = childCancelling.TrySetResult();
                    releaseChild.Task.GetAwaiter().GetResult();
                });
                _ = childStarted.TrySetResult();
                return childCancelling.Task;
            })) with
        { Automatic = true, AutomaticParent = parent.Id });
        try
        {
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            Assert.True(await scheduler.TryUpdateSharedDemandAsync(parent.Id, WorkLane.Interactive, explicitDemand: true));
            await childStarted.Task.WaitAsync(_ct);

            var cancel = scheduler.TryCancelAsync(parent.Id, origin: WorkCancellationOrigin.User);
            await childCancelling.Task.WaitAsync(_ct);
            Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(5), _ct));
            await parentCancelled.Task.WaitAsync(_ct);
            _ = releaseChild.TrySetResult();
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            Assert.False(parent.Completion.IsCompleted);
            Assert.Equal(WorkLane.Bulk, Assert.Single(scheduler.Snapshot.Items, item => item.Id == child.Id).Lane);
        }
        finally
        {
            _ = releaseParent.TrySetResult();
            _ = releaseChild.TrySetResult();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task ResetSupersedesPausedCoordinatorAndItsHeldChild()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var parentStarted = NewSignal();
        var childStarted = NewSignal();
        var parent = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = parentStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            })) with
        { Automatic = true, ContinueOnPause = true, NeedsWorker = false });
        var child = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = childStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            })) with
        { Automatic = true, AutomaticParent = parent.Id });
        await Task.WhenAll(parentStarted.Task, childStarted.Task).WaitAsync(_ct);
        scheduler.SetPaused(true);
        await WaitForStateAsync(scheduler, child.Id, WorkState.Held);

        scheduler.Reset();

        Assert.Equal(WorkState.Superseded, (await parent.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Superseded, (await child.Completion.WaitAsync(_ct)).State);
    }

    [Fact]
    public async Task ExplicitAttachmentRunsHeldWorkAndItsPrerequisiteWhilePaused()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var order = new ConcurrentQueue<string>();
        var prerequisite = scheduler.Submit(Request(WorkKind.Build, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                order.Enqueue("build");
                return Task.CompletedTask;
            })) with
        { Automatic = true });
        var automatic = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) =>
            {
                order.Enqueue("test");
                return Task.CompletedTask;
            })) with
        { Automatic = true, AttachKey = "same-test", DependsOn = [prerequisite.Id] });
        await scheduler.SettledAsync().WaitAsync(_ct);
        Assert.False(automatic.Completion.IsCompleted);

        var attached = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => throw new InvalidOperationException("Attached work must not execute twice.")))
            with
        { AttachKey = "same-test" });
        Assert.Equal(WorkState.Done, (await attached.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await automatic.Completion.WaitAsync(_ct)).State);
        Assert.True(attached.Attached);
        Assert.Equal(["build", "test"], order);
        Assert.True(scheduler.Snapshot.Paused);
    }

    [Fact]
    public async Task ExplicitAttachmentRestartsAutomaticWorkBeingPaused()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var started = NewSignal();
        var cancelled = NewSignal();
        var release = NewSignal();
        var attempts = 0;
        var automatic = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor(async (context, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    using var registration = ct.Register(() => cancelled.TrySetResult());
                    _ = started.TrySetResult();
                    await cancelled.Task;
                    await release.Task;
                }
            })) with
        { Automatic = true, AttachKey = "same-test" });
        await started.Task.WaitAsync(_ct);
        scheduler.SetPaused(true);
        await cancelled.Task.WaitAsync(_ct);
        var attached = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => throw new InvalidOperationException("Attached work must not execute twice.")))
            with
        { AttachKey = "same-test" });
        try
        {
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.True(attached.Attached);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(WorkState.Done, (await attached.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await automatic.Completion.WaitAsync(_ct)).State);
        Assert.Equal(2, attempts);
        Assert.True(scheduler.Snapshot.Paused);
    }

    [Fact]
    public async Task ExplicitDependentRunsItsAutomaticPrerequisiteWhilePaused()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var prerequisite = scheduler.Submit(Request(WorkKind.Build, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { Automatic = true });
        var requested = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { DependsOn = [prerequisite.Id] });

        Assert.Equal(WorkState.Done, (await requested.Completion.WaitAsync(_ct)).State);
        Assert.Equal(WorkState.Done, (await prerequisite.Completion.WaitAsync(_ct)).State);
        Assert.True(scheduler.Snapshot.Paused);
    }

    [Fact]
    public async Task RunNextRunsHeldAutomaticWorkWithoutResumingTheQueue()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var automatic = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { Automatic = true });
        await scheduler.SettledAsync().WaitAsync(_ct);
        Assert.True(await scheduler.TryRunNextAsync(automatic.Id).WaitAsync(_ct));

        Assert.Equal(WorkState.Done, (await automatic.Completion.WaitAsync(_ct)).State);
        Assert.True(scheduler.Snapshot.Paused);
    }

    [Fact]
    public async Task TimelineAndFinishedItemsRespectConfiguredBounds()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(
            workers: 1, expressSlots: 0, finishedRetained: 1, timelineCapacity: 3));
        var first = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((context, _) =>
            {
                for (var index = 0; index < 10; index++)
                {
                    context.Note($"step-{index}");
                }

                return Task.CompletedTask;
            })));
        _ = await first.Completion.WaitAsync(_ct);
        await scheduler.SettledAsync();
        var firstItem = Assert.Single(scheduler.Snapshot.Items);
        Assert.Equal(3, firstItem.Events.Count);
        Assert.Equal("Enqueued", firstItem.Events[0].Text);
        Assert.Equal("Done", firstItem.Events[^1].Text);
        Assert.Equal(10, firstItem.EventsDropped);

        var second = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
        _ = await second.Completion.WaitAsync(_ct);
        await scheduler.SettledAsync();

        var snapshot = scheduler.Snapshot;
        var item = Assert.Single(snapshot.Items);
        Assert.Equal(second.Id, item.Id);
        Assert.Equal(1, snapshot.FinishedDropped);
    }

    private static WorkRequest Request(WorkKind kind, WorkLane lane, IWorkExecutor executor) =>
        new(kind, lane, Workspace, executor);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class GateExternalResources(string? initialReason = "Waiting for a test resource.") : IExternalResources
    {
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();

        public string? Description => initialReason;
        public Action<WaitingFor> ReportWait { get; private set; } = null!;

        public async ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken)
        {
            ReportWait = onWaiting;
            _ = Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new NoopLease();
        }
    }

    private sealed class UnwindingExternalResources : IExternalResources
    {
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();
        public string Description => "Waiting for a test resource.";

        public async ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken)
        {
            _ = Started.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return new NoopLease();
        }
    }

    private sealed class NoopLease : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NullLeaseResources : IExternalResources
    {
        public string Description => "Waiting for a test resource.";

        public ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IAsyncDisposable>(null!);
    }

    private sealed class DelayedReleaseResources(Task? allowAcquire = null) : IExternalResources, IAsyncDisposable
    {
        public TaskCompletionSource<CancellationToken> Acquiring { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposing { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();
        public string Description => "Waiting for a test resource.";

        public async ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken)
        {
            _ = Acquiring.TrySetResult(cancellationToken);
            if (allowAcquire is not null)
            {
                await allowAcquire.WaitAsync(cancellationToken);
            }

            return this;
        }

        public async ValueTask DisposeAsync()
        {
            _ = Disposing.TrySetResult();
            await Release.Task;
        }
    }

    private sealed class FailingReleaseResources : IExternalResources, IAsyncDisposable
    {
        public string Description => "Waiting for a test resource.";

        public ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IAsyncDisposable>(this);

        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException("release failed"));
    }

    private async Task WaitForStateAsync(EngineScheduler scheduler, WorkId id, WorkState state)
    {
        var signal = NewSignal();
        void OnChanged(QueueSnapshot snapshot)
        {
            if (snapshot.Items.Any(item => item.Id == id && item.State == state))
            {
                _ = signal.TrySetResult();
            }
        }

        scheduler.Changed += OnChanged;
        try
        {
            OnChanged(scheduler.Snapshot);
            await signal.Task.WaitAsync(_ct);
        }
        finally
        {
            scheduler.Changed -= OnChanged;
        }
    }
}
