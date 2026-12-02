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

        ((await ticket.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        await scheduler.SettledAsync().WaitAsync(_ct);
        (observed).ShouldBe(stamp);
        ((scheduler.Snapshot.Items).Where(item => item.Id == ticket.Id).ShouldHaveSingleItem().InputStamp).ShouldBe(stamp);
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

            ((await ticket.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            (observedState).ShouldBe(WorkState.Running);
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
            ((await done.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((scheduler.Snapshot.Items).Where(item => item.Id == done.Id).ShouldHaveSingleItem().State).ShouldBe(WorkState.Done);

            var started = NewSignal();
            var cancelled = scheduler.Submit(Request(WorkKind.LoadGraph, WorkLane.Bulk,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                })));
            await started.Task.WaitAsync(_ct);
            scheduler.Cancel(cancelled.Id, "Stop.");
            ((await cancelled.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
            ((scheduler.Snapshot.Items).Where(item => item.Id == cancelled.Id).ShouldHaveSingleItem().State).ShouldBe(WorkState.Cancelled);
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
            (await scheduler.TryCancelAsync(work.Id).WaitAsync(_ct)).ShouldBeTrue();
        }

        ((await work.Completion.WaitAsync(_ct)).State).ShouldBe(reset ? WorkState.Superseded : WorkState.Cancelled);
        var next = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
        ((await next.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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

        ((await running.Completion.WaitAsync(_ct)).State).ShouldBe(affectedRunning ? WorkState.Superseded : WorkState.Done);
        ((await queued.Completion.WaitAsync(_ct)).State).ShouldBe(affectedRunning ? WorkState.Done : WorkState.Superseded);

        // A late submission with identical content still predates the observed change.
        var stale = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = stampA });
        var current = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = stampA with { Generation = 8 } });
        ((await stale.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        ((await current.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
        ((await old.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        ((await recent.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
        ((await stale.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        ((await current.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
            (running.Completion.IsCompleted).ShouldBeFalse();

            var late = scheduler.Submit(Request(kind, WorkLane.Bulk,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
            { InputStamp = stamp });
            ((await late.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        ((await running.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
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
            (running.Completion.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = release.TrySetResult();
        }

        ((await running.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
        (PistonOrchestrator.HasUnknownSourceInputs(null, [known])).ShouldBeTrue();
        (PistonOrchestrator.HasUnknownSourceInputs(SourceInputScope.ForDirectory(root), [known])).ShouldBeTrue();
        (PistonOrchestrator.HasUnknownSourceInputs(workspaceScope, [unknown])).ShouldBeTrue();
        (PistonOrchestrator.HasUnknownSourceInputs(workspaceScope, [known])).ShouldBeFalse();

        scheduler.InvalidateInputs(Workspace, 1, [unknown],
            invalidateAll: PistonOrchestrator.HasUnknownSourceInputs(workspaceScope, [unknown]));
        var stamp = new WorkInputStamp(projectScope, new SourceFingerprint("test", "same", 1), 0);
        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputStamp = stamp };
        ((await scheduler.Submit(request).Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        ((await scheduler.Submit(request with { InputStamp = stamp with { Generation = 1 } }).Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
    }

    [Fact]
    public async Task UnknownProjectInputsUseGenerationToRejectLateWork()
    {
        await using var scheduler = new EngineScheduler();
        scheduler.InvalidateInputs(Workspace, 8, [Path.Combine(Path.GetTempPath(), "changed.cs")]);
        var request = Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { InputGeneration = 7 };
        ((await scheduler.Submit(request).Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        ((await scheduler.Submit(request with { InputGeneration = 8 }).Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
            (running.Completion.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = release.TrySetResult();
        }

        ((await running.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
        (unknown.Completion.IsCompleted).ShouldBeFalse();
        scheduler.InvalidateInputs(Workspace, 1, [Path.Combine(Path.GetTempPath(), "changed.cs")]);
        _ = release.TrySetResult();
        ((await unknown.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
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

        (original.Attached).ShouldBeFalse();
        (same.Attached).ShouldBeTrue();
        (changedContent.Attached).ShouldBeFalse();
        (changedGeneration.Attached).ShouldBeFalse();
        (changedScope.Attached).ShouldBeFalse();
        (unknown.Attached).ShouldBeFalse();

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
            (await scheduler.TryRunNextAsync(running.Id).WaitAsync(_ct)).ShouldBeFalse();
            (await scheduler.TryCancelAsync(new WorkId(999)).WaitAsync(_ct)).ShouldBeFalse();
            (await scheduler.TryRunNextAsync(waiting.Id).WaitAsync(_ct)).ShouldBeTrue();
            ((scheduler.Snapshot.Items).Where(item => item.Id == waiting.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Interactive);
            (await scheduler.TryCancelAsync(waiting.Id, "Cancelled by user.").WaitAsync(_ct)).ShouldBeTrue();
            (await scheduler.TryCancelAsync(waiting.Id).WaitAsync(_ct)).ShouldBeFalse();
            (await scheduler.TryRunNextAsync(waiting.Id).WaitAsync(_ct)).ShouldBeFalse();
            ((await waiting.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        ((await running.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
            (await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
            (await scheduler.TryCancelAsync(work.Id, "Internal cancellation.").WaitAsync(_ct)).ShouldBeFalse();
        }
        finally
        {
            _ = release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Cancelled);
        (result.CancellationOrigin).ShouldBe(WorkCancellationOrigin.User);
        (result.Reason).ShouldBe("Cancelled by user.");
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
            (await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
            scheduler.Supersede(work.Id, new WorkId(123));
            await scheduler.SettledAsync().WaitAsync(_ct);
            ((scheduler.Snapshot.Items).Where(item => item.Id == work.Id).ShouldHaveSingleItem().SupersededBy).ShouldBeNull();
        }
        finally
        {
            _ = release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Cancelled);
        (result.CancellationOrigin).ShouldBe(WorkCancellationOrigin.User);
        (result.Reason).ShouldBe("Cancelled by user.");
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
            (await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
            scheduler.Reset();
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        finally
        {
            _ = release.TrySetResult();
            _ = gate.Release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Cancelled);
        (result.CancellationOrigin).ShouldBe(WorkCancellationOrigin.User);
        (result.Reason).ShouldBe("Cancelled by user.");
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
            (await scheduler.TryCancelAsync(
                work.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
            scheduler.SetPaused(true);
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        finally
        {
            _ = release.TrySetResult();
            _ = gate.Release.TrySetResult();
        }

        var result = await work.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Cancelled);
        (result.CancellationOrigin).ShouldBe(WorkCancellationOrigin.User);
        (result.Reason).ShouldBe("Cancelled by user.");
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
            (await scheduler.TryCancelAsync(
                background.Id, "Cancelled by user.", WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
            foreground = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
            await scheduler.SettledAsync().WaitAsync(_ct);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        var result = await background.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Cancelled);
        (result.CancellationOrigin).ShouldBe(WorkCancellationOrigin.User);
        (result.Reason).ShouldBe("Cancelled by user.");
        ((await foreground.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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

        (order).ShouldBe(["first", "interactive", "bulk"]);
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
        (order).ShouldBe(["failed", "ordinary"]);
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
            (snapshot.Workers.Busy).ShouldBe(1);
            (snapshot.Workers.ExpressBusy).ShouldBe(1);
            ((snapshot.Items).Where(item => item.Id == interactive.Id).ShouldHaveSingleItem().Worker).ShouldBe(-1);
            (secondBulkStarted.Task.IsCompleted).ShouldBeFalse();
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
            (scheduler.Snapshot.Workers.Busy).ShouldBe(1);
            (scheduler.Snapshot.Workers.ExpressBusy).ShouldBe(1);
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
            ((scheduler.Snapshot.Items).Where(item => item.Id == second.Id).ShouldHaveSingleItem().Worker).ShouldBe(-1);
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
            (await scheduler.TryUpdateSharedDemandAsync(first.Id, WorkLane.Bulk, explicitDemand: false)).ShouldBeTrue();
            second = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = secondStarted.TrySetResult();
                    await secondRelease.Task.WaitAsync(ct);
                })));
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync();
            ((scheduler.Snapshot.Items).Where(item => item.Id == first.Id).ShouldHaveSingleItem().Worker).ShouldBe(1);
            ((scheduler.Snapshot.Items).Where(item => item.Id == second.Id).ShouldHaveSingleItem().Worker).ShouldBe(-1);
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
            (await scheduler.TryUpdateSharedDemandAsync(first.Id, WorkLane.Bulk, explicitDemand: false)).ShouldBeTrue();
            ((scheduler.Snapshot.Items).Where(item => item.Id == first.Id).ShouldHaveSingleItem().Worker).ShouldBe(1);
            ((scheduler.Snapshot.Items).Where(item => item.Id == second.Id).ShouldHaveSingleItem().Worker).ShouldBe(-1);
            (scheduler.Snapshot.Workers.Busy).ShouldBe(1);
            (scheduler.Snapshot.Workers.ExpressBusy).ShouldBe(1);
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
        (sharedStarted.Task.IsCompleted).ShouldBeFalse();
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
            (readerStarted.Task.IsCompleted).ShouldBeFalse();
            (laterStarted.Task.IsCompleted).ShouldBeFalse();
            _ = releaseMapping.TrySetResult();
            await readerStarted.Task.WaitAsync(_ct);
            (laterStarted.Task.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = releaseMapping.TrySetResult();
            _ = releaseReader.TrySetResult();
        }
        _ = await Task.WhenAll(first.Completion, second.Completion, reader.Completion, later.Completion).WaitAsync(_ct);
        (laterStarted.Task.IsCompleted).ShouldBeTrue();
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
        (scheduler.Snapshot.Epoch).ShouldBe(1);
        _ = release.TrySetResult();

        var result = await ticket.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Superseded);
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

        (attached.Attached).ShouldBeTrue();
        (attached.Id).ShouldNotBe(target.Id);
        ((scheduler.Snapshot.Items).Where(item => item.Id == target.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Interactive);
        _ = blockerRelease.TrySetResult();
        _ = await blocker.Completion.WaitAsync(_ct);
        await targetStarted.Task.WaitAsync(_ct);
        _ = targetRelease.TrySetResult();
        ((await target.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        ((await attached.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
        ((await attached.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
        ((await original.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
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

        (original.Attached).ShouldBeFalse();
        (otherWorkspace.Attached).ShouldBeFalse();
        (otherOutputs.Attached).ShouldBeFalse();
        (otherGeneration.Attached).ShouldBeFalse();
        (otherKind.Attached).ShouldBeFalse();
        (attached.Attached).ShouldBeTrue();
        (scheduler.Snapshot.Items.Count(item => item.State == WorkState.Held)).ShouldBe(5);

        scheduler.SetPaused(false);
        foreach (var ticket in new[] { original, otherWorkspace, otherOutputs, otherGeneration, otherKind, attached })
        {
            ((await ticket.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
        (stale.Completion.IsCompleted).ShouldBeFalse();
        (unaffected.Completion.IsCompleted).ShouldBeFalse();

        if (runNext)
        {
            (await scheduler.TryRunNextAsync(stale.Id).WaitAsync(_ct)).ShouldBeTrue();
            (await scheduler.TryRunNextAsync(unaffected.Id).WaitAsync(_ct)).ShouldBeTrue();
        }
        else
        {
            scheduler.SetPaused(false);
        }

        ((await stale.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        ((await unaffected.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (staleStarted.Task.IsCompleted).ShouldBeFalse();
        (unaffectedStarted.Task.IsCompleted).ShouldBeTrue();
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
            (await scheduler.TryCancelAsync(original.Id).WaitAsync(_ct)).ShouldBeTrue();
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
            (replacement.Attached).ShouldBeFalse();
            _ = release.TrySetResult();

            ((await original.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
            await replacementStarted.Task.WaitAsync(_ct);
            var attached = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
                new DelegateWorkExecutor((_, _) => throw new InvalidOperationException("Attached work must not execute twice.")))
                with
            { AttachKey = "same-input" });
            await scheduler.SettledAsync().WaitAsync(_ct);
            (attached.Attached).ShouldBeTrue();
            _ = replacementRelease.TrySetResult();
            ((await replacement.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await attached.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            (replacementRuns).ShouldBe(1);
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
            (work.CancellationAccepted).ShouldBeFalse();
            (await scheduler.TryCancelAsync(work.Id).WaitAsync(_ct)).ShouldBeTrue();
            (work.CancellationAccepted).ShouldBeTrue();
            (work.Completion.IsCompleted).ShouldBeFalse();
            (await scheduler.TryRunNextAsync(work.Id).WaitAsync(_ct)).ShouldBeFalse();
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }

        ((await work.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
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

        ((await prerequisite.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
        ((await dependent.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
        (release.Task.IsCompleted).ShouldBeFalse();
    }

    [Fact]
    public async Task SelfDependencyFailsInsteadOfWaitingForever()
    {
        await using var scheduler = new EngineScheduler();
        var ticket = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { DependsOn = [new WorkId(1)] });

        var result = await ticket.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Failed);
        (result.Reason).ShouldContain("depend on itself");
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
        ((await beforeCompletion.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        ((await afterCompletion.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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

        ((await ticket.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
        (result.State).ShouldBe(WorkState.Failed);
        (result.Reason).ShouldContain("returned no lease");
        (executed).ShouldBeFalse();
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
        (workStarted.Task.IsCompleted).ShouldBeFalse();
        (scheduler.Snapshot.Workers.Busy).ShouldBe(0);

        _ = external.Release.TrySetResult();
        await workStarted.Task.WaitAsync(_ct);
        _ = await waiting.Completion.WaitAsync(_ct);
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
            (first.Completion.IsCompleted).ShouldBeFalse();
            (scheduler.Snapshot.Workers.Busy).ShouldBe(1);
            second = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
                new DelegateWorkExecutor((_, _) =>
                {
                    _ = secondStarted.TrySetResult();
                    return Task.CompletedTask;
                })));
            await scheduler.SettledAsync();
            (secondStarted.Task.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }

        ((await first.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        await secondStarted.Task.WaitAsync(_ct);
        _ = await second.Completion.WaitAsync(_ct);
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
        (scheduler.Snapshot.Workers.Busy).ShouldBe(1);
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
            (scheduler.Snapshot.Paused).ShouldBeTrue();
        }
        finally
        {
            _ = release.Release();
        }

        ((await worker.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
    }

    [Fact]
    public async Task ExternalLeaseReleaseFailureFailsTheItem()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var ticket = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)) with
        { External = new FailingReleaseResources() });

        var result = await ticket.Completion.WaitAsync(_ct);
        (result.State).ShouldBe(WorkState.Failed);
        (result.Reason).ShouldContain("release failed");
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
        ((await background.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (attempts).ShouldBe(2);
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
        (await scheduler.TryRunNextAsync(second.Id).WaitAsync(_ct)).ShouldBeTrue();

        ((await second.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        ((await first.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (attempts).ShouldBe(2);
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
            (scheduler.Snapshot.Workers.Busy).ShouldBe(3);
            (scheduler.Snapshot.Workers.Total).ShouldBe(3);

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
            (scheduler.Snapshot.Workers.Total).ShouldBe(1);
            (scheduler.Snapshot.Workers.Busy).ShouldBe(1);

            _ = releaseBackground.TrySetResult();
            _ = fgRelease.TrySetResult();
            ((await fg.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            var bgResults = await Task.WhenAll(bg0.Completion, bg1.Completion, bg2.Completion).WaitAsync(_ct);
            foreach (var result in bgResults)
{
    (result.State).ShouldBe(WorkState.Done);
};
            (attempts).Any(count => count >= 2).ShouldBeTrue();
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
        (scheduler.Snapshot.Workers.Total).ShouldBe(2);
        (scheduler.Snapshot.Workers.Busy).ShouldBe(2);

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

            (fgStarted.Task.IsCompleted).ShouldBeFalse();
            (scheduler.Snapshot.Items.Single(item => item.Id == fg.Id).State).ShouldBe(WorkState.Ready);
            (scheduler.Snapshot.Items.Single(item => item.Id == bgExtra.Id).Worker).ShouldBe(1);
            (scheduler.Snapshot.Workers.Total).ShouldBe(1);
            (scheduler.Snapshot.Workers.Busy).ShouldBe(1);

            _ = releaseExtra.TrySetResult();
            _ = releaseNormal.TrySetResult();
            await fgStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            ((await bgExtra.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await dependent.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await fg.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await bgNormal.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            (bgNormalAttempts >= 2).ShouldBeTrue();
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
            (scheduler.Snapshot.Workers.Total).ShouldBe(2);
            (scheduler.Snapshot.Workers.Busy).ShouldBe(2);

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

            (fgBulkStarted.Task.IsCompleted).ShouldBeFalse();
            (scheduler.Snapshot.Items.Single(item => item.Id == fgBulk.Id).State).ShouldBe(WorkState.Ready);
            (scheduler.Snapshot.Items.Single(item => item.Id == bgNormal.Id).Worker).ShouldBe(-1);
            (scheduler.Snapshot.Items.Single(item => item.Id == bgExtra.Id).Worker).ShouldBe(1);
            (scheduler.Snapshot.Workers.Total).ShouldBe(1);
            (scheduler.Snapshot.Workers.Busy).ShouldBe(1);
            (scheduler.Snapshot.Workers.ExpressBusy).ShouldBe(1);

            _ = releaseNormal.TrySetResult();
            _ = releaseExtra.TrySetResult();
            await fgBulkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            ((await bgNormal.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await bgExtra.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await bulkDependent.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await interactiveDependent.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await fgBulk.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
            (bg2Started.Task.IsCompleted).ShouldBeFalse();
            (scheduler.Snapshot.Workers.Total).ShouldBe(2);
            (scheduler.Snapshot.Workers.Busy).ShouldBe(2);

            // Releasing foreground lets bg2 start immediately on a normal/background slot.
            _ = fgRelease.TrySetResult();
            await bg2Started.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            _ = bgRelease.TrySetResult();
            ((await fg.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await bg1.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await bg2.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
            (secondStarted.Task.IsCompleted).ShouldBeFalse();
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }
        _ = await first.Completion.WaitAsync(_ct);
        _ = await second.Completion.WaitAsync(_ct);
        (secondStarted.Task.IsCompleted).ShouldBeTrue();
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

        ((await foreground.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        scheduler.Cancel(background.Id);
        ((await background.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
        (attempts >= 2).ShouldBeTrue();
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

        ((await interactive.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        scheduler.Cancel(background.Id);
        ((await background.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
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

        ((await automatic.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Cancelled);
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
        (scheduler.Snapshot.Items).Any(item => item.Id == second.Id && item.State == WorkState.Held).ShouldBeTrue();
        (first.Completion.IsCompleted).ShouldBeFalse();
        (second.Completion.IsCompleted).ShouldBeFalse();

        scheduler.SetPaused(false);
        ((await first.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        ((await second.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (attempts).ShouldBe(2);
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
        (automatic.Completion.IsCompleted).ShouldBeFalse();
        _ = await explicitWork.Completion.WaitAsync(_ct);

        scheduler.SetPaused(false);
        ((await automatic.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (autoStarts).ShouldBe(2);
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
            (scheduler.Snapshot.Items).Any(item => item.Id == firstParent.Id && item.State == WorkState.Running).ShouldBeTrue();

            (await scheduler.TryUpdateSharedDemandAsync(firstParent.Id, WorkLane.Interactive, explicitDemand: true)).ShouldBeTrue();
            await restarted.Task.WaitAsync(_ct);
            ((scheduler.Snapshot.Items).Where(item => item.Id == child.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Interactive);
            (await scheduler.TryUpdateSharedDemandAsync(secondParent.Id, WorkLane.Bulk, explicitDemand: true)).ShouldBeTrue();
            (await scheduler.TryUpdateSharedDemandAsync(firstParent.Id, WorkLane.Bulk, explicitDemand: false)).ShouldBeTrue();
            await scheduler.SettledAsync().WaitAsync(_ct);
            (scheduler.Snapshot.Items).Any(item => item.Id == child.Id
                && item.State == WorkState.Running && item.Lane == WorkLane.Bulk).ShouldBeTrue();

            scheduler.RemoveAutomaticParent(child.Id, secondParent.Id);
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            (child.Completion.IsCompleted).ShouldBeFalse();
            scheduler.SetPaused(false);
            _ = releaseChild.TrySetResult();
            ((await child.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
            (await scheduler.TryUpdateSharedDemandAsync(parent.Id, WorkLane.Interactive, explicitDemand: true)).ShouldBeTrue();
            await childStarted.Task.WaitAsync(_ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var running = (scheduler.Snapshot.Items).Where(item => item.Id == child.Id).ShouldHaveSingleItem();
            (running.Lane).ShouldBe(WorkLane.Interactive);
            (running.Worker).ShouldBe(-1);

            (await scheduler.TryUpdateSharedDemandAsync(parent.Id, WorkLane.Bulk, explicitDemand: false)).ShouldBeTrue();
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            ((scheduler.Snapshot.Items).Where(item => item.Id == child.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Bulk);
            _ = releaseBlocker.TrySetResult();
            _ = releaseChild.TrySetResult();
            scheduler.SetPaused(false);
            ((await child.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            ((await blocker.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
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
            new DelegateWorkExecutor(async (context, ct) =>
            {
                _ = childStarted.TrySetResult();
                await releaseChild.Task.WaitAsync(ct);
            })) with
        { Automatic = true, AutomaticParent = parent.Id });
        try
        {
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            (await scheduler.TryUpdateSharedDemandAsync(parent.Id, WorkLane.Interactive, explicitDemand: true)).ShouldBeTrue();
            await childStarted.Task.WaitAsync(_ct);

            (await scheduler.TryCancelAsync(parent.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
            await parentCancelled.Task.WaitAsync(_ct);
            await WaitForStateAsync(scheduler, child.Id, WorkState.Held);
            (parent.Completion.IsCompleted).ShouldBeFalse();
            ((scheduler.Snapshot.Items).Where(item => item.Id == child.Id).ShouldHaveSingleItem().Lane).ShouldBe(WorkLane.Bulk);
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

        ((await parent.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
        ((await child.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Superseded);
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
        (automatic.Completion.IsCompleted).ShouldBeFalse();

        var attached = scheduler.Submit(Request(WorkKind.TestProject, WorkLane.Interactive,
            new DelegateWorkExecutor((_, _) => throw new InvalidOperationException("Attached work must not execute twice.")))
            with
        { AttachKey = "same-test" });
        ((await attached.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        ((await automatic.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (attached.Attached).ShouldBeTrue();
        (order).ShouldBe(["build", "test"]);
        (scheduler.Snapshot.Paused).ShouldBeTrue();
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
            (attached.Attached).ShouldBeTrue();
        }
        finally
        {
            _ = release.TrySetResult();
        }

        ((await attached.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        ((await automatic.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (attempts).ShouldBe(2);
        (scheduler.Snapshot.Paused).ShouldBeTrue();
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

        ((await requested.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        ((await prerequisite.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (scheduler.Snapshot.Paused).ShouldBeTrue();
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
        (await scheduler.TryRunNextAsync(automatic.Id).WaitAsync(_ct)).ShouldBeTrue();

        ((await automatic.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
        (scheduler.Snapshot.Paused).ShouldBeTrue();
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
        var firstItem = (scheduler.Snapshot.Items).ShouldHaveSingleItem();
        (firstItem.Events.Count).ShouldBe(3);
        (firstItem.Events[0].Text).ShouldBe("Enqueued");
        (firstItem.Events[^1].Text).ShouldBe("Done");
        (firstItem.EventsDropped).ShouldBe(10);

        var second = scheduler.Submit(Request(WorkKind.Plan, WorkLane.Bulk,
            new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
        _ = await second.Completion.WaitAsync(_ct);
        await scheduler.SettledAsync();

        var snapshot = scheduler.Snapshot;
        var item = (snapshot.Items).ShouldHaveSingleItem();
        (item.Id).ShouldBe(second.Id);
        (snapshot.FinishedDropped).ShouldBe(1);
    }

    private static WorkRequest Request(WorkKind kind, WorkLane lane, IWorkExecutor executor) =>
        new(kind, lane, Workspace, executor);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class GateExternalResources : IExternalResources
    {
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();

        public string Description => "Waiting for a test resource.";

        public async ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
        {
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

        public async ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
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

        public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IAsyncDisposable>(null!);
    }

    private sealed class DelayedReleaseResources : IExternalResources, IAsyncDisposable
    {
        public TaskCompletionSource Disposing { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();
        public string Description => "Waiting for a test resource.";

        public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IAsyncDisposable>(this);

        public async ValueTask DisposeAsync()
        {
            _ = Disposing.TrySetResult();
            await Release.Task;
        }
    }

    private sealed class FailingReleaseResources : IExternalResources, IAsyncDisposable
    {
        public string Description => "Waiting for a test resource.";

        public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken) =>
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
