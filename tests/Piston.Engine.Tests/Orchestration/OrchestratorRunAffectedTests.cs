// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

/// <summary>Running affected tests waits for the engine's own run of an edit and reuses it when it tested the same files.</summary>
public sealed class OrchestratorRunAffectedTests : IDisposable
{
    private static readonly string[] Projects = ["/src/A.Tests/A.Tests.csproj", "/src/B.Tests/B.Tests.csproj"];

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-affected-run-{Guid.NewGuid():N}");
    private readonly PistonState _state = new();
    private readonly StubFileWatcherService _watcher = new();
    private readonly ProvenanceTestRunner _runner = new();
    private readonly ProvenanceImpactAnalyzer _impact = new(Projects);
    private readonly PistonOrchestrator _orchestrator;

    public OrchestratorRunAffectedTests()
    {
        _ = Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "App.slnx"), "<Solution />");
        File.WriteAllText(FileA, "class A { }");
        _orchestrator = new PistonOrchestrator(_watcher, new ProvenanceBuildService(), _runner, _impact, _state);
    }

    public void Dispose()
    {
        _orchestrator.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string FileA => Path.Combine(_root, "A.cs");
    private string FileB => Path.Combine(_root, "B.cs");

    private async Task StartAsync()
    {
        await _orchestrator.StartAsync(Path.Combine(_root, "App.slnx"));
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
    }

    private async Task ChangeAsync(string file)
    {
        _watcher.TriggerChange(Batch(file));
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
    }

    private static FileChangeBatch Batch(string file) =>
        new([new FileChangeEvent(file, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow);

    private async Task WaitForQueueAsync(EngineScheduler scheduler, Func<QueueSnapshot, bool> condition)
    {
        var matched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(QueueSnapshot snapshot)
        {
            if (condition(snapshot))
            {
                _ = matched.TrySetResult();
            }
        }

        scheduler.Changed += Check;
        try
        {
            Check(scheduler.Snapshot);
            await matched.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        }
        finally
        {
            scheduler.Changed -= Check;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleFileChangeIsAdmittedThroughTheScheduler(bool promoteAffected)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ProvenanceBuildService(), new ProvenanceTestRunner(), _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var completed = new TaskCompletionSource<TestRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.StateChanged += () =>
        {
            if (state.LastRun is { Trigger: TestRunTrigger.FileChange } run)
            {
                _ = completed.TrySetResult(run);
            }
        };
        scheduler.SetPaused(true);
        Task<AffectedRun>? affected = null;
        Task? drained = null;
        try
        {
            await scheduler.SettledAsync().WaitAsync(_ct);
            watcher.TriggerChange(Batch(FileA));
            await scheduler.SettledAsync().WaitAsync(_ct);

            var item = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Origin.Trigger == "File change" && item.State == WorkState.Held);
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.Contains(FileA, item.Origin.ChangedFiles);
            Assert.Null(state.CurrentRun);
            drained = orchestrator.AwaitPipelinesDrainedAsync(_ct);
            Assert.False(drained.IsCompleted);

            affected = orchestrator.RunAffectedAsync([FileA], _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(affected.IsCompleted);
            if (promoteAffected)
            {
                var admission = Assert.Single(scheduler.Snapshot.Items, item => item.Origin.Trigger == "Affected");
                Assert.True(await scheduler.TryRunNextAsync(admission.Id).WaitAsync(_ct));
            }
        }
        finally
        {
            scheduler.SetPaused(false);
        }

        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        Assert.NotNull(drained);
        await drained.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        Assert.Equal(TestRunStatus.Completed, result.Status);
        Assert.Contains(FileA, result.ChangedFiles);
        Assert.NotNull(affected);
        var affectedResult = await affected.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        Assert.True(affectedResult.Reused);
        Assert.Equal(result.RunId, affectedResult.Run!.RunId);
    }

    [Fact]
    public async Task FileChangeQueuesAfterCancellingAnUncoordinatedRun()
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<TestRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.StateChanged += () =>
        {
            if (state.LastRun is { Trigger: TestRunTrigger.FileChange } run)
            {
                _ = completed.TrySetResult(run);
            }
        };
        runner.DuringRun = () =>
        {
            runner.DuringRun = null;
            _ = entered.TrySetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(30));
        };

        var previous = orchestrator.RequestRunAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            watcher.TriggerChange(Batch(FileA));
            await scheduler.SettledAsync().WaitAsync(_ct);
            var item = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Origin.Trigger == "File change" && item.State == WorkState.WaitingForResource);
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.False(completed.Task.IsCompleted);
        }
        finally
        {
            _ = release.TrySetResult();
        }

        Assert.Equal(TestRunStatus.Cancelled, (await previous.WaitAsync(TimeSpan.FromSeconds(30), _ct))!.Status);
        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        Assert.Equal(TestRunStatus.Completed, result.Status);
        Assert.Contains(FileA, result.ChangedFiles);
    }

    [Fact]
    public async Task EarlierAffectedDemandWaitsForAFileChangeQueuedBehindIt()
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.DuringRun = () =>
        {
            runner.DuringRun = null;
            _ = entered.TrySetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };

        try
        {
            var previous = orchestrator.RequestRunAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var affected = orchestrator.RunAffectedAsync([FileA], _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            File.WriteAllText(FileA, "class Edited { }");
            watcher.TriggerChange(Batch(FileA));
            await scheduler.SettledAsync().WaitAsync(_ct);
            _ = release.TrySetResult();

            Assert.Equal(TestRunStatus.Cancelled, (await previous.WaitAsync(TimeSpan.FromSeconds(10), _ct))!.Status);
            var result = await affected.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.True(result.Reused);
            Assert.Equal(TestRunTrigger.FileChange, result.Run!.Trigger);
            Assert.Contains(FileA, result.Run.ChangedFiles);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task PausingReleasesExplicitDemandWaitingForAFileChange()
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ProvenanceBuildService(), new ProvenanceTestRunner(), _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        scheduler.SetPaused(true);
        try
        {
            await scheduler.SettledAsync().WaitAsync(_ct);
            watcher.TriggerChange(Batch(FileA));
            await scheduler.SettledAsync().WaitAsync(_ct);
            var affected = orchestrator.RunAffectedAsync([FileA], _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(affected.IsCompleted);

            orchestrator.Pause();
            var result = await affected.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);

            Assert.Equal(TestRunStatus.Completed, result.Run!.Status);
            Assert.True(orchestrator.IsPaused);
            Assert.Contains(scheduler.Snapshot.Items, item =>
                item.Origin.Trigger == "File change" && item.State == WorkState.Cancelled
                && item.Reason == "The changes were covered by another run.");
            orchestrator.Resume();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);
            Assert.Equal(2, state.RecentRuns.Count);
        }
        finally
        {
            orchestrator.Resume();
            scheduler.SetPaused(false);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FullRunRequestQueuesWithoutCancellingAnActiveRun(bool cancel, bool runNext)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource<WorkId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        };
        scheduler.Changed += OnQueueChanged;
        var change = Task.Run(() => watcher.TriggerChange(Batch(FileA)), _ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            var selectiveId = Assert.IsType<TestRunRecord>(state.CurrentRun).RunId;
            var full = orchestrator.RequestRunAsync();
            try
            {
                var id = await queued.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
                Assert.Equal(selectiveId, state.CurrentRun?.RunId);
                if (cancel)
                {
                    Assert.True(await scheduler.TryCancelAsync(id, "Cancelled by user.", WorkCancellationOrigin.User));
                    Assert.Equal(TestRunStatus.Cancelled, (await full.WaitAsync(TimeSpan.FromSeconds(30), _ct))!.Status);
                    Assert.Equal(selectiveId, state.CurrentRun?.RunId);
                }
                else if (runNext)
                {
                    Assert.True(await scheduler.TryRunNextAsync(id));
                }
            }
            finally
            {
                _ = release.TrySetResult();
            }

            var result = await full.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            Assert.Equal(cancel ? TestRunStatus.Cancelled : TestRunStatus.Completed, result!.Status);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);
            if (!cancel)
            {
                Assert.True(result.IsFullScope);
            }
            Assert.Equal(TestRunStatus.Completed, Assert.Single(state.RecentRuns, run => run.RunId == selectiveId).Status);
            Assert.Equal(cancel ? 1 : 2, calls);
            if (runNext)
            {
                await scheduler.SettledAsync().WaitAsync(_ct);
                Assert.Contains(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Plan
                    && item.Origin.RunId == result.RunId && item.Lane == WorkLane.Interactive);
            }
        }
        finally
        {
            _ = release.TrySetResult();
            scheduler.Changed -= OnQueueChanged;
            await change.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        }

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            if (snapshot.Items.FirstOrDefault(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests"
                && item.Lane == WorkLane.Bulk && item.State == WorkState.WaitingForResource) is { } item)
            {
                _ = queued.TrySetResult(item.Id);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task QueuedFullRequestsShareOnlyEquivalentInputs(bool changeSource, bool cancel)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstQueued = new TaskCompletionSource<WorkId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        };
        scheduler.Changed += OnQueueChanged;
        var change = Task.Run(() => watcher.TriggerChange(Batch(FileA)), _ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            var first = orchestrator.RequestRunAsync();
            var firstId = await firstQueued.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            if (changeSource)
            {
                File.WriteAllText(FileB, "class B { }");
            }
            var second = orchestrator.RequestRunAsync();
            await secondQueued.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            if (cancel)
            {
                Assert.True(await scheduler.TryCancelAsync(firstId, origin: WorkCancellationOrigin.User));
            }
            _ = release.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), _ct);
            Assert.All(results, result => Assert.Equal(
                cancel ? TestRunStatus.Cancelled : TestRunStatus.Completed, result!.Status));
            if (changeSource)
            {
                Assert.NotEqual(results[0]!.RunId, results[1]!.RunId);
            }
            else
            {
                Assert.Equal(results[0]!.RunId, results[1]!.RunId);
            }
            Assert.Equal(cancel ? 1 : changeSource ? 3 : 2, calls);
        }
        finally
        {
            _ = release.TrySetResult();
            scheduler.Changed -= OnQueueChanged;
            await change.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        }

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            var items = snapshot.Items.Where(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Run tests" && item.State == WorkState.WaitingForResource).ToArray();
            if (items.Length > 0)
            {
                _ = firstQueued.TrySetResult(items[0].Id);
            }
            if (changeSource ? items.Length == 2
                : items.Any(item => item.Events.Any(e => e.Text == "Attached equivalent full-run request.")))
            {
                _ = secondQueued.TrySetResult();
            }
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task FullRequestAttachesToEquivalentStartupWithoutOwningItsCancellation(
        bool changeSource, bool changeFilter, bool cancel)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var runner = new ProvenanceTestRunner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        };
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        scheduler.Changed += OnQueueChanged;
        try
        {
            await orchestrator.StartAsync(solution);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            var startupId = state.CurrentRun!.RunId;
            if (changeSource)
            {
                File.WriteAllText(FileB, "class B { }");
            }
            if (changeFilter)
            {
                state.TestFilter = "FullyQualifiedName=Different.Test";
            }

            var request = orchestrator.RequestRunAsync();
            await admitted.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            if (cancel)
            {
                var item = Assert.Single(scheduler.Snapshot.Items,
                    item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests");
                Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User));
            }

            _ = release.TrySetResult();
            var result = await request.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);
            var startup = Assert.Single(state.RecentRuns, run => run.RunId == startupId);
            Assert.Equal(changeSource ? TestRunStatus.Incomplete : TestRunStatus.Completed, startup.Status);
            Assert.Equal(cancel ? TestRunStatus.Cancelled : TestRunStatus.Completed, result!.Status);
            if (!cancel)
            {
                Assert.Equal(!changeSource && !changeFilter, result.RunId == startupId);
            }
            Assert.Equal(changeSource || changeFilter ? 2 : 1, calls);
        }
        finally
        {
            _ = release.TrySetResult();
            scheduler.Changed -= OnQueueChanged;
        }

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            if (snapshot.Items.Any(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests"
                && (changeSource || changeFilter
                    ? item.State == WorkState.WaitingForResource
                    : item.Events.Any(e => e.Text == "Attached equivalent full-run request."))))
            {
                _ = admitted.TrySetResult();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachedFullRequestKeepsStartupExplicitUntilItIsWithdrawn(bool cancel)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var runner = new ProvenanceTestRunner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        WorkId? startupItem = null;
        runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        };
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        scheduler.Changed += OnQueueChanged;
        try
        {
            await orchestrator.StartAsync(solution);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            startupItem = Assert.Single(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.Origin.RunId is null).Id;
            var startupRun = state.CurrentRun!.RunId;
            var request = orchestrator.RequestRunAsync();
            await attached.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);

            orchestrator.Pause();
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Id == startupItem && item.State == WorkState.Running);
            if (cancel)
            {
                var explicitItem = Assert.Single(scheduler.Snapshot.Items,
                    item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests");
                Assert.True(await scheduler.TryCancelAsync(explicitItem.Id, origin: WorkCancellationOrigin.User));
                Assert.Equal(TestRunStatus.Cancelled, (await request.WaitAsync(TimeSpan.FromSeconds(30), _ct))!.Status);
            }

            _ = release.TrySetResult();
            if (cancel)
            {
                await held.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
                Assert.True(state.IsPaused);
                orchestrator.Resume();
                await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(TimeSpan.FromSeconds(30), _ct);
                Assert.Contains(state.RecentRuns, run => run.RunId == startupRun && run.Status == TestRunStatus.Cancelled);
                Assert.Contains(state.RecentRuns, run => run.Trigger == TestRunTrigger.Startup
                    && run.RunId != startupRun && run.Status == TestRunStatus.Completed);
                Assert.Equal(2, calls);
            }
            else
            {
                var result = await request.WaitAsync(TimeSpan.FromSeconds(30), _ct);
                Assert.Equal(TestRunStatus.Completed, result!.Status);
                Assert.Equal(startupRun, result.RunId);
                Assert.True(state.IsPaused);
                Assert.Equal(1, calls);
            }
        }
        finally
        {
            _ = release.TrySetResult();
            orchestrator.Resume();
            scheduler.Changed -= OnQueueChanged;
        }

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            if (snapshot.Items.Any(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests"
                && item.Events.Any(e => e.Text == "Attached equivalent full-run request.")))
            {
                _ = attached.TrySetResult();
            }
            if (startupItem is { } id && snapshot.Items.Any(item => item.Id == id && item.State == WorkState.Held))
            {
                _ = held.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task PausingBeforeStartupAnalysisHoldsItUntilResume()
    {
        var solution = Path.Combine(_root, "App.slnx");
        var directory = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var project = Path.Combine(directory, "A.Tests.csproj");
        File.WriteAllText(project, "<Project />");
        var impact = new ProvenanceImpactAnalyzer([project])
        {
            SourceScope = SourceInputScope.ForProjects(solution, [project], []),
            ProjectClosureScope = path => (SourceInputScope.ForProjectClosure(solution, [path], []), null),
        };
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new ProvenanceBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(new RunnerStrategy(_runner, solution), scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        var paused = 0;
        state.StateChanged += () =>
        {
            if (state.CurrentRun is { Trigger: TestRunTrigger.Startup, Status: TestRunStatus.Running }
                && Interlocked.Exchange(ref paused, 1) == 0)
            {
                orchestrator.Pause();
            }
        };
        try
        {
            await orchestrator.StartAsync(solution);
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.RunId is not null && item.State == WorkState.Held));
            Assert.DoesNotContain(scheduler.Snapshot.Items, item => item.Kind == WorkKind.Build);

            orchestrator.Resume();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.Equal(TestRunStatus.Completed, state.LastRun?.Status);
        }
        finally
        {
            orchestrator.Resume();
        }
    }

    [Fact]
    public async Task AttachedFullRequestKeepsCoordinatedStartupWorkRunningWhilePaused()
    {
        var solution = Path.Combine(_root, "App.slnx");
        var directory = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var project = Path.Combine(directory, "A.Tests.csproj");
        File.WriteAllText(project, "<Project />");
        var impact = new ProvenanceImpactAnalyzer([project])
        {
            SourceScope = SourceInputScope.ForProjects(solution, [project], []),
            ProjectClosureScope = path => (SourceInputScope.ForProjectClosure(solution, [path], []), null),
        };
        var strategy = new PartialChangeStrategy(project, Path.Combine(_root, "B.Tests.csproj"));
        var state = new PistonState();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new ProvenanceBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.StartedA.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var startupRun = state.CurrentRun!.RunId;
            var request = orchestrator.RequestRunAsync();
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests"
                && item.Events.Any(e => e.Text == "Attached equivalent full-run request.")));

            orchestrator.Pause();
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.False(strategy.CancelledA.Task.IsCompleted);
            Assert.Contains(scheduler.Snapshot.Items, item => item.Kind == WorkKind.TestProject
                && item.Project == project && item.State == WorkState.Running);

            var explicitItem = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests");
            Assert.True(await scheduler.TryCancelAsync(explicitItem.Id, origin: WorkCancellationOrigin.User));
            Assert.Equal(TestRunStatus.Cancelled, (await request.WaitAsync(TimeSpan.FromSeconds(10), _ct))!.Status);
            await strategy.CancelledA.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Kind == WorkKind.TestProject && item.Project == project && item.State == WorkState.Held));

            orchestrator.Resume();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var startup = Assert.Single(state.RecentRuns, run => run.RunId == startupRun);
            Assert.Equal(TestRunStatus.Completed, startup.Status);
            Assert.Equal(2, strategy.CallsFor(project));
        }
        finally
        {
            _ = strategy.ReleaseB.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, true)]
    public async Task RunningSelectedRequestsShareOnlyEquivalentInputs(
        bool changeSource, bool changeSelection, bool cancel, bool pendingChanges)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), runner, _impact, new PistonState(),
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        };
        scheduler.Changed += OnQueueChanged;
        try
        {
            var project = TestProjectNames.ProjectId(_root, Projects[0]);
            var first = orchestrator.RunSelectedAsync(new TestSelection([project], ["A.Tests.First"]));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var firstItem = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Targeted" && item.State == WorkState.Running);
            if (changeSource)
            {
                File.WriteAllText(FileB, "class B { }");
            }
            _watcher.HasPendingChanges = pendingChanges;
            var second = orchestrator.RunSelectedAsync(new TestSelection(
                [project], [changeSelection ? "A.Tests.Second" : "A.Tests.First"]));
            await secondQueued.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            if (cancel)
            {
                Assert.True(await scheduler.TryCancelAsync(firstItem.Id, origin: WorkCancellationOrigin.User));
            }

            _watcher.HasPendingChanges = false;
            _ = release.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), _ct);
            Assert.Equal(cancel ? TestRunStatus.Cancelled : changeSource ? TestRunStatus.Incomplete : TestRunStatus.Completed,
                results[0].Status);
            Assert.Equal(cancel ? TestRunStatus.Cancelled : TestRunStatus.Completed, results[1].Status);
            if (changeSource || changeSelection || pendingChanges)
            {
                Assert.NotEqual(results[0].RunId, results[1].RunId);
            }
            else
            {
                Assert.Equal(results[0].RunId, results[1].RunId);
            }
            Assert.Equal(changeSource || changeSelection || pendingChanges ? 2 : 1, calls);
        }
        finally
        {
            _ = release.TrySetResult();
            scheduler.Changed -= OnQueueChanged;
        }

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            var items = snapshot.Items.Where(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Targeted").ToArray();
            if (changeSource || changeSelection || pendingChanges ? items.Any(item => item.State == WorkState.WaitingForResource)
                : items.Any(item => item.Events.Any(e => e.Text == "Attached equivalent selected-run request.")))
            {
                _ = secondQueued.TrySetResult();
            }
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task QueuedSelectedRequestsShareOnlyEquivalentInputs(bool changeSource, bool changeSelection, bool cancel)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), runner, _impact, new PistonState(),
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        };
        var change = Task.Run(() => _watcher.TriggerChange(Batch(FileA)), _ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            var project = TestProjectNames.ProjectId(_root, Projects[0]);
            var first = orchestrator.RunSelectedAsync(new TestSelection([project], ["A.Tests.First"]));
            if (changeSource)
            {
                File.WriteAllText(FileB, "class B { }");
            }
            var second = orchestrator.RunSelectedAsync(new TestSelection(
                [project], [changeSelection ? "A.Tests.Second" : "A.Tests.First"]));
            await scheduler.SettledAsync().WaitAsync(_ct);
            var items = scheduler.Snapshot.Items.Where(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Targeted" && item.State == WorkState.WaitingForResource).ToArray();
            Assert.Equal(changeSource || changeSelection ? 2 : 1, items.Length);
            if (cancel)
            {
                Assert.True(await scheduler.TryCancelAsync(items[0].Id, origin: WorkCancellationOrigin.User));
            }

            _ = release.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), _ct);
            Assert.All(results, result => Assert.Equal(
                cancel ? TestRunStatus.Cancelled : TestRunStatus.Completed, result.Status));
            if (changeSource || changeSelection)
            {
                Assert.NotEqual(results[0].RunId, results[1].RunId);
            }
            else
            {
                Assert.Equal(results[0].RunId, results[1].RunId);
            }
            Assert.Equal(cancel ? 1 : changeSource || changeSelection ? 3 : 2, calls);
        }
        finally
        {
            _ = release.TrySetResult();
            await change.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task RunningFullRequestsShareOnlyEquivalentInputs(bool changeSource, bool changeFilter, bool cancel)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        };
        scheduler.Changed += OnQueueChanged;
        try
        {
            var first = orchestrator.RequestRunAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var firstItem = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Run tests" && item.State == WorkState.Running);
            if (changeSource)
            {
                File.WriteAllText(FileB, "class B { }");
            }
            if (changeFilter)
            {
                state.TestFilter = "FullyQualifiedName=Different.Test";
            }

            var second = orchestrator.RequestRunAsync();
            await secondQueued.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            if (cancel)
            {
                Assert.True(await scheduler.TryCancelAsync(firstItem.Id, origin: WorkCancellationOrigin.User));
            }

            _ = release.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), _ct);
            Assert.Equal(cancel ? TestRunStatus.Cancelled : changeSource ? TestRunStatus.Incomplete : TestRunStatus.Completed,
                results[0]!.Status);
            Assert.Equal(cancel ? TestRunStatus.Cancelled : TestRunStatus.Completed, results[1]!.Status);
            if (changeSource || changeFilter)
            {
                Assert.NotEqual(results[0]!.RunId, results[1]!.RunId);
            }
            else
            {
                Assert.Equal(results[0]!.RunId, results[1]!.RunId);
            }
            Assert.Equal(changeSource || changeFilter ? 2 : 1, calls);
        }
        finally
        {
            _ = release.TrySetResult();
            scheduler.Changed -= OnQueueChanged;
        }

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            var items = snapshot.Items.Where(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Run tests").ToArray();
            if (changeSource || changeFilter ? items.Any(item => item.State == WorkState.WaitingForResource)
                : items.Any(item => item.Events.Any(e => e.Text == "Attached equivalent full-run request.")))
            {
                _ = secondQueued.TrySetResult();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningRequestDoesNotAttachWhenItsAdmissionStampIsOutdated(bool selected)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var selectiveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSelective = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.DuringRun = () =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    _ = selectiveStarted.TrySetResult();
                    _ = releaseSelective.Task.Wait(TimeSpan.FromSeconds(30));
                    break;
                case 2:
                    _ = fullStarted.TrySetResult();
                    _ = releaseFull.Task.Wait(TimeSpan.FromSeconds(30));
                    break;
            }
        };
        scheduler.Changed += OnQueueChanged;
        var change = Task.Run(() => watcher.TriggerChange(Batch(FileA)), _ct);
        try
        {
            await selectiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            var first = RequestAsync();
            await firstQueued.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            File.WriteAllText(FileA, "class A { int B; }");
            _ = releaseSelective.TrySetResult();
            await fullStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);

            File.WriteAllText(FileA, "class A { }");
            var second = RequestAsync();
            await secondQueued.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            _ = releaseFull.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), _ct);

            Assert.NotEqual(results[0]!.RunId, results[1]!.RunId);
            Assert.Equal(3, calls);
        }
        finally
        {
            _ = releaseSelective.TrySetResult();
            _ = releaseFull.TrySetResult();
            scheduler.Changed -= OnQueueChanged;
            await change.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        }

        async Task<TestRunRecord> RequestAsync() => selected
            ? await orchestrator.RunSelectedAsync(new TestSelection([TestProjectNames.ProjectId(_root, Projects[0])]))
            : (await orchestrator.RequestRunAsync())!;

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            if (snapshot.Items.Any(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == (selected ? "Targeted" : "Run tests")
                && item.State == WorkState.WaitingForResource))
            {
                if (fullStarted.Task.IsCompleted)
                {
                    _ = secondQueued.TrySetResult();
                }
                else
                {
                    _ = firstQueued.TrySetResult();
                }
            }
        }
    }

    [Fact]
    public async Task WhileTheRunOfTheEditIsActive_WaitsForItAndReusesIt()
    {
        await StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            entered.SetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };
        // The stub runner blocks synchronously, so keep it off the test thread.
        _ = Task.Run(() => _watcher.TriggerChange(Batch(FileA)), _ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        var affected = _orchestrator.RunAffectedAsync([FileA], _ct);
        Assert.False(affected.IsCompleted);
        release.SetResult();
        var result = await affected;

        Assert.True(result.Reused);
        Assert.Equal(TestRunTrigger.FileChange, result.Run!.Trigger);
        Assert.Equal(TestRunStatus.Completed, result.Run.Status);
        Assert.Equal(2, _runner.Calls.Count); // the startup run and the edit's run
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledAffectedRequestWaitsInQueueAndCanBeCancelled(bool cancelCaller)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            entered.SetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };
        try
        {
            _ = Task.Run(() => _watcher.TriggerChange(Batch(FileA)), _ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var affected = orchestrator.RunAffectedAsync([FileA], caller.Token);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var item = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected");
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.NotEqual(WorkState.Running, item.State);

            if (cancelCaller)
            {
                caller.Cancel();
                _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => affected);
            }
            else
            {
                Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User));
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => affected);
                Assert.Contains("cancel", error.Message, StringComparison.OrdinalIgnoreCase);
            }

            _ = release.TrySetResult();
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.Equal(2, _runner.Calls.Count);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task ScheduledAffectedRequestRunsSelectedTestsAfterPlanning()
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        File.WriteAllText(FileA, "class Edited { }");

        var result = await orchestrator.RunAffectedAsync([FileA], _ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);

        Assert.False(result.Reused);
        Assert.Equal(TestRunTrigger.Targeted, result.Run!.Trigger);
        Assert.Equal(TestRunStatus.Completed, result.Run.Status);
        Assert.Contains(scheduler.Snapshot.Items,
            item => item.Origin.Trigger == "Affected" && item.State == WorkState.Done);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(0, false, true)]
    public async Task FileChangesPreserveUnaffectedScheduledProjectsAndCoalesceFollowUp(
        int pauseMode, bool globalChange, bool unknownChange)
    {
        var solution = Path.Combine(_root, "App.slnx");
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "B.Tests")).FullName;
        var projectA = Path.Combine(dirA, "A.Tests.csproj");
        var projectB = Path.Combine(dirB, "B.Tests.csproj");
        var fileA = Path.Combine(dirA, "Test.cs");
        var otherFileA = Path.Combine(dirA, "Other.cs");
        var secondFile = globalChange ? projectA : unknownChange ? Path.Combine(_root, "Unowned.cs") : otherFileA;
        File.WriteAllText(projectA, "<Project />");
        File.WriteAllText(projectB, "<Project />");
        File.WriteAllText(fileA, "class A { }");
        File.WriteAllText(otherFileA, "class Other { }");
        var projects = new[] { projectA, projectB };
        var impact = new ProvenanceImpactAnalyzer(projects)
        {
            SourceScope = SourceInputScope.ForProjects(solution, projects, []),
            ProjectClosureScope = project => (SourceInputScope.ForProjectClosure(solution, [project], []), null),
        };
        var strategy = new PartialChangeStrategy(projectA, projectB);
        var watcher = new StubFileWatcherService();
        var state = new PistonState();
        var fileRun = new TaskCompletionSource<TestRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.StateChanged += () =>
        {
            var completed = state.RecentRuns.FirstOrDefault(run =>
                run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed
                && run.ChangedFiles.Contains(fileA) && run.ChangedFiles.Contains(secondFile));
            if (completed is not null)
            {
                _ = fileRun.TrySetResult(completed);
            }
        };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var build = new ScheduledBuildService(new ProvenanceBuildService(), scheduler, workspace);
        await using var orchestrator = new PistonOrchestrator(
            watcher, build, runner, impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        using var releaseStartup = new ManualResetEventSlim();
        var startupBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startupReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startupId = "";
        runner.ProjectCompleted = (origin, result) =>
        {
            if (unknownChange && origin.RunId == startupId && result.ProjectPath == projectA && result.Superseded)
            {
                _ = startupBlocked.TrySetResult();
                _ = startupReleased.TrySetResult(releaseStartup.Wait(TimeSpan.FromSeconds(30)));
            }
        };
        try
        {
            await orchestrator.StartAsync(solution);
            await strategy.StartedA.Task.WaitAsync(_ct);
            await strategy.StartedB.Task.WaitAsync(_ct);
            startupId = state.CurrentRun!.RunId;
            var startup = orchestrator.AwaitRunAsync(startupId, _ct);
            File.WriteAllText(fileA, "class A { int X; }");
            watcher.TriggerChange(Batch(fileA));
            await strategy.CancelledA.Task.WaitAsync(_ct);
            if (unknownChange)
            {
                await startupBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            }
            if (pauseMode != 0)
            {
                orchestrator.Pause();
            }
            File.WriteAllText(secondFile, globalChange ? "<Project><PropertyGroup /></Project>" : "class Other { int Y; }");
            watcher.TriggerChange(Batch(secondFile));
            await scheduler.SettledAsync().WaitAsync(_ct);

            if (pauseMode == 0 && !unknownChange)
            {
                Assert.False(strategy.CancelledB.Task.IsCompleted);
            }
            else
            {
                await strategy.CancelledB.Task.WaitAsync(_ct);
            }
            await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                item.Origin.Trigger == "File change"
                && item.Origin.ChangedFiles.Contains(fileA) && item.Origin.ChangedFiles.Contains(secondFile)));
            if (pauseMode == 2)
            {
                _ = strategy.ReleaseB.TrySetResult();
                await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                    item.Kind == WorkKind.TestProject && item.Project == projectB && item.State == WorkState.Held));
                Assert.False(fileRun.Task.IsCompleted);
                Assert.NotNull(state.CurrentRun);
            }
            if (pauseMode != 0)
            {
                orchestrator.Resume();
            }
            _ = strategy.ReleaseB.TrySetResult();

            var completed = await fileRun.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            if (unknownChange)
            {
                await WaitForQueueAsync(scheduler, snapshot => snapshot.Items.Any(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "File change"
                    && item.Origin.ChangedFiles.Contains(fileA) && item.Origin.ChangedFiles.Contains(secondFile)
                    && item.State == WorkState.Done));
            }
            releaseStartup.Set();
            var original = (await startup.WaitAsync(_ct))!;
            if (unknownChange)
            {
                Assert.True(await startupReleased.Task.WaitAsync(_ct), "Startup completion barrier timed out.");
                Assert.Equal(2, state.Snapshot.VerifiedSinceChangeCount);
            }
            Assert.True(original.Status == TestRunStatus.Incomplete,
                $"Expected Incomplete, got {original.Status}: {original.StatusReason}");
            Assert.Equal(ProjectRunStatus.Superseded, Assert.Single(original.Projects, project => project.ProjectPath == projectA).Status);
            Assert.Equal(globalChange || unknownChange ? ProjectRunStatus.Superseded : ProjectRunStatus.Completed,
                Assert.Single(original.Projects, project => project.ProjectPath == projectB).Status);
            Assert.Equal(TestRunStatus.Completed, completed.Status);
            Assert.Contains(fileA, completed.ChangedFiles);
            Assert.Contains(secondFile, completed.ChangedFiles);
            Assert.Equal(globalChange || unknownChange ? projects : [projectA], completed.Context!.TestProjects);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.Equal(pauseMode != 0 || globalChange || unknownChange ? 2 : 1, strategy.CallsFor(projectB));
            Assert.Equal(0, state.PausedChangeCount);
        }
        finally
        {
            releaseStartup.Set();
            _ = strategy.ReleaseB.TrySetResult();
            orchestrator.Resume();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CompletedProjectChangedDuringStartupIsRequeuedWithoutRepeatingUnaffectedProjects(
        bool restoreSource, bool unknownInput)
    {
        var solution = Path.Combine(_root, "App.slnx");
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "B.Tests")).FullName;
        var projectA = Path.Combine(dirA, "A.Tests.csproj");
        var projectB = Path.Combine(dirB, "B.Tests.csproj");
        var fileA = Path.Combine(dirA, "Test.cs");
        File.WriteAllText(projectA, "<Project />");
        File.WriteAllText(projectB, "<Project />");
        File.WriteAllText(fileA, "class A { }");
        var projects = new[] { projectA, projectB };
        var impact = new ProvenanceImpactAnalyzer(projects)
        {
            SourceScope = SourceInputScope.ForProjects(solution, projects, []),
            ProjectClosureScope = project => project == projectA && unknownInput
                ? (null, "Project inputs are unavailable.")
                : (SourceInputScope.ForProjectClosure(solution, [project], []), null),
        };
        var watcher = new StubFileWatcherService();
        var state = new PistonState();
        var completedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedChange = new TaskCompletionSource<TestRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.StateChanged += () =>
        {
            if (state.ProjectStatuses.GetValueOrDefault(projectA) == ProjectRunStatus.Completed)
            {
                _ = completedA.TrySetResult();
            }
            if (state.RecentRuns.FirstOrDefault(run =>
                run.Trigger == TestRunTrigger.FileChange && run.Status == TestRunStatus.Completed) is { } run)
            {
                _ = completedChange.TrySetResult(run);
            }
        };
        var strategy = new CompletedBeforeChangeStrategy(projectB);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            watcher, new ScheduledBuildService(new ProvenanceBuildService(), scheduler, workspace),
            new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null),
            impact, state, null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        try
        {
            await orchestrator.StartAsync(solution);
            await completedA.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            await strategy.StartedB.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            var startupRun = orchestrator.AwaitRunAsync(state.CurrentRun!.RunId, _ct);
            File.WriteAllText(fileA, "class A { int X; }");
            watcher.TriggerChange(Batch(fileA));
            if (restoreSource)
            {
                File.WriteAllText(fileA, "class A { }");
                watcher.TriggerChange(Batch(fileA));
            }
            _ = strategy.ReleaseB.TrySetResult();

            var followUp = await completedChange.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            var startup = (await startupRun.WaitAsync(TimeSpan.FromSeconds(30), _ct))!;
            Assert.Equal(TestRunStatus.Incomplete, startup.Status);
            var staleProject = Assert.Single(startup.Projects, project => project.ProjectPath == projectA);
            Assert.Equal(ProjectRunStatus.Superseded, staleProject.Status);
            Assert.Equal(unknownInput ? ResultFreshness.Unknown : ResultFreshness.Stale, staleProject.Freshness);
            Assert.Equal(ProjectRunStatus.Completed,
                Assert.Single(startup.Projects, project => project.ProjectPath == projectB).Status);
            Assert.DoesNotContain(startup.Suites, suite => suite.ProjectId == TestProjectNames.ProjectId(_root, projectA));
            Assert.Contains(startup.Suites, suite => suite.ProjectId == TestProjectNames.ProjectId(_root, projectB));
            Assert.Equal(TestRunStatus.Completed, followUp.Status);
            Assert.Equal([projectA], followUp.Context!.TestProjects);
            Assert.Equal(2, strategy.CallsFor(projectA));
            Assert.Equal(1, strategy.CallsFor(projectB));
        }
        finally
        {
            _ = strategy.ReleaseB.TrySetResult();
        }
    }

    [Fact]
    public async Task FullAffectedRunKeepsInteractivePriorityThroughEveryStage()
    {
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, solution), scheduler, workspace, resources: null);
        var build = new ScheduledBuildService(new ProvenanceBuildService(), scheduler, workspace);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, build, runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace)
        {
            RetryFailedTests = 1,
        };
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        File.WriteAllText(FileA, "class Edited { }");
        _impact.PreviewResult = new ImpactAnalysisResult(Projects, Projects, RequiresGraphRebuild: false, IsFullRun: true);
        _runner.FailingTest = "A.Tests.Test1";
        _runner.FailuresRemaining = 1;

        var result = await orchestrator.RunAffectedAsync([FileA], _ct).WaitAsync(TimeSpan.FromSeconds(15), _ct);
        await scheduler.SettledAsync().WaitAsync(_ct);

        Assert.False(result.Reused);
        Assert.Equal(TestRunTrigger.Forced, result.Run!.Trigger);
        Assert.True(result.Run.IsFullScope);
        var admission = Assert.Single(scheduler.Snapshot.Items, item => item.Origin.Trigger == "Affected tests");
        Assert.Equal(WorkLane.Interactive, admission.Lane);
        Assert.Equal(WorkState.Done, admission.State);
        Assert.Contains(FileA, admission.Origin.ChangedFiles);
        var work = scheduler.Snapshot.Items.Where(item => item.Origin.RunId == result.Run.RunId).ToArray();
        Assert.Contains(work, item => item.Kind == WorkKind.Plan);
        Assert.Contains(work, item => item.Kind == WorkKind.Build);
        Assert.Contains(work, item => item.Kind == WorkKind.TestProject && item.Attempt == 0);
        Assert.Contains(work, item => item.Kind == WorkKind.TestProject && item.Attempt == 1);
        Assert.Contains(work, item => item.Kind == WorkKind.Publish);
        Assert.All(work, item => Assert.Equal(WorkLane.Interactive, item.Lane));

        var ordinary = await orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(15), _ct);
        var ordinaryWork = scheduler.Snapshot.Items.Where(item => item.Origin.RunId == ordinary!.RunId).ToArray();
        Assert.Contains(ordinaryWork, item => item.Kind == WorkKind.Build);
        Assert.All(ordinaryWork, item => Assert.Equal(WorkLane.Bulk, item.Lane));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingAffectedRunDoesNotStartItAgain(bool fullRun)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        File.WriteAllText(FileA, "class Edited { }");
        _impact.PreviewResult = new ImpactAnalysisResult([], [Projects[0]], false, fullRun);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            _ = entered.TrySetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };

        try
        {
            var affected = orchestrator.RunAffectedAsync([FileA], _ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var item = Assert.Single(scheduler.Snapshot.Items, item =>
                item.Kind == WorkKind.Plan && item.State == WorkState.Running
                && item.Origin.Trigger == (fullRun ? "Affected tests" : "Targeted"));
            Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User));
            _ = release.TrySetResult();

            var result = await affected.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.Equal(TestRunStatus.Cancelled, result.Run!.Status);
            Assert.Equal(2, _runner.Calls.Count);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task ScheduledProjectWorkCarriesItsCapturedClosureInputs()
    {
        var solution = Path.Combine(_root, "App.slnx");
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var projectFile = Path.Combine(projectDir, "A.Tests.csproj");
        File.WriteAllText(projectFile, "<Project />");
        var scope = SourceInputScope.ForProjectClosure(solution, [projectFile], []);
        _impact.ProjectClosureScope = project => project == Projects[0]
            ? (scope, null)
            : (null, "Unknown project inputs.");
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, solution), scheduler, workspace, resources: null);
        var build = new ScheduledBuildService(new ProvenanceBuildService(), scheduler, workspace);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, build, runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace)
        {
            RetryFailedTests = 1,
        };
        _runner.FailingTest = "A.Tests.Test1";
        _runner.FailuresRemaining = 1;

        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var run = Assert.IsType<TestRunRecord>(_state.LastRun);
        var fingerprint = Assert.Single(run.Projects, project => project.ProjectPath == Projects[0]).SourceBefore;
        Assert.NotNull(fingerprint);
        Assert.NotNull(run.SourceBefore);
        var stages = scheduler.Snapshot.Items.Where(item => item.Origin.RunId == run.RunId
            && item.Kind is WorkKind.Plan or WorkKind.Build or WorkKind.Publish).ToArray();
        Assert.Contains(stages, item => item.Kind == WorkKind.Plan);
        Assert.Contains(stages, item => item.Kind == WorkKind.Build);
        Assert.Contains(stages, item => item.Kind == WorkKind.Publish);
        Assert.All(stages, item =>
        {
            Assert.NotNull(item.InputStamp);
            Assert.Equal(run.SourceBefore, item.InputStamp.Fingerprint);
            Assert.True(item.InputStamp.Scope.Covers(solution));
        });
        var items = scheduler.Snapshot.Items.Where(item => item.Origin.RunId == run.RunId
            && item.Kind is WorkKind.Discover or WorkKind.TestProject).ToArray();
        Assert.Contains(items, item => item.Kind == WorkKind.Discover && item.Project == Projects[0]);
        Assert.Contains(items, item => item.Kind == WorkKind.TestProject && item.Project == Projects[0]);
        Assert.Contains(items, item => item.Kind == WorkKind.TestProject && item.Project == Projects[0] && item.Attempt == 1);
        Assert.All(items.Where(item => item.Project == Projects[0]), item =>
        {
            Assert.NotNull(item.InputStamp);
            Assert.Equal(fingerprint, item.InputStamp.Fingerprint);
            Assert.True(scope.HasSameInputs(item.InputStamp.Scope));
        });
        Assert.All(items.Where(item => item.Project == Projects[1]), item => Assert.Null(item.InputStamp));
    }

    [Fact]
    public async Task CancellingAffectedPlanningDoesNotStartSelectedTests()
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        File.WriteAllText(FileA, "class Edited { }");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _impact.OnPreview = () =>
        {
            entered.SetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };
        try
        {
            var affected = orchestrator.RunAffectedAsync([FileA], _ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var item = Assert.Single(scheduler.Snapshot.Items,
                item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Affected");
            Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User));
            _ = release.TrySetResult();
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => affected.WaitAsync(TimeSpan.FromSeconds(10), _ct));
            _ = Assert.Single(_runner.Calls);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledAffectedRequestHandlesResetOrStopWhileWaiting(bool reset)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            entered.SetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };
        try
        {
            _ = Task.Run(() => _watcher.TriggerChange(Batch(FileA)), _ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var affected = orchestrator.RunAffectedAsync([FileA], _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            Assert.Contains(scheduler.Snapshot.Items,
                item => item.Origin.Trigger == "Affected" && item.State == WorkState.WaitingForResource);

            if (reset)
            {
                var resetting = orchestrator.ResetAsync();
                _ = release.TrySetResult();
                await resetting.WaitAsync(TimeSpan.FromSeconds(10), _ct);
                var result = await affected.WaitAsync(TimeSpan.FromSeconds(10), _ct);
                Assert.True(result.Reused);
                Assert.Equal(TestRunTrigger.Forced, result.Run!.Trigger);
            }
            else
            {
                orchestrator.Stop();
                var error = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => affected.WaitAsync(TimeSpan.FromSeconds(10), _ct));
                Assert.Contains("stopped", error.Message, StringComparison.OrdinalIgnoreCase);
                _ = release.TrySetResult();
                await orchestrator.AwaitPipelinesDrainedAsync(_ct);
                Assert.Equal(2, _runner.Calls.Count);
            }
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task RunNextReordersAffectedRequestsWaitingForThePipeline()
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            entered.SetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };
        try
        {
            _ = Task.Run(() => _watcher.TriggerChange(Batch(FileA)), _ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var first = orchestrator.RunAffectedAsync([FileA], _ct);
            var second = orchestrator.RunAffectedAsync([FileB], _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var items = scheduler.Snapshot.Items.Where(item => item.Origin.Trigger == "Affected").ToArray();
            Assert.Equal(2, items.Length);
            var firstId = Assert.Single(items, item => item.Origin.ChangedFiles.Contains(FileA)).Id;
            var secondId = Assert.Single(items, item => item.Origin.ChangedFiles.Contains(FileB)).Id;
            Assert.True(await scheduler.TryRunNextAsync(secondId));

            _ = release.TrySetResult();
            _ = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var finished = scheduler.Snapshot.Items.Where(item => item.Origin.Trigger == "Affected").ToArray();
            var firstItem = Assert.Single(finished, item => item.Id == firstId);
            var secondItem = Assert.Single(finished, item => item.Id == secondId);
            Assert.True(secondItem.StartedAt < firstItem.StartedAt);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunNextCarriesAffectedPriorityThroughToTheSelectedRun(bool fullRun)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        await using var orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _impact, _state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            entered.SetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };
        try
        {
            _ = Task.Run(() => _watcher.TriggerChange(Batch(FileA)), _ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            _impact.PreviewResult = new ImpactAnalysisResult([], [Projects[0]], false, fullRun)
            {
                AffectedTestFqns = ["A.Tests.Affected"],
            };
            var project = TestProjectNames.ProjectId(_root, Projects[0]);
            var selected = orchestrator.RunSelectedAsync(new TestSelection([project], ["A.Tests.Selected"]));
            var affected = orchestrator.RunAffectedAsync([FileB], _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            var item = Assert.Single(scheduler.Snapshot.Items, item => item.Origin.Trigger == "Affected");
            Assert.True(await scheduler.TryRunNextAsync(item.Id));

            _ = release.TrySetResult();
            await Task.WhenAll(selected, affected).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.True((await affected).Run!.Sequence < (await selected).Sequence);
            if (!fullRun)
            {
                Assert.Contains("A.Tests.Affected", _runner.Calls[2].Filter, StringComparison.Ordinal);
            }
            Assert.Contains("A.Tests.Selected", _runner.Calls[3].Filter, StringComparison.Ordinal);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task FullRunOfThePresentSource_IsReused()
    {
        await StartAsync();

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.True(result.Reused);
        Assert.Equal(TestRunTrigger.Startup, result.Run!.Trigger);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeObservedDuringPlanningDoesNotReuseAnIdenticalOldResult(bool emptyPlan)
    {
        await StartAsync();
        var startup = _state.LastRun!;
        _orchestrator.Pause();
        if (emptyPlan)
        {
            _impact.PreviewResult = new ImpactAnalysisResult([], [], RequiresGraphRebuild: false, IsFullRun: false);
        }
        _impact.OnPreview = () =>
        {
            _impact.OnPreview = null;
            _watcher.TriggerChange(Batch(FileA));
        };

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.False(result.Reused);
        Assert.NotEqual(startup.RunId, result.Run!.RunId);
        Assert.Equal(TestRunTrigger.Forced, result.Run.Trigger);
        Assert.Equal(TestRunStatus.Completed, result.Run.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreliableFileMonitoringDoesNotReturnAnOldResult(bool duringPlanning)
    {
        await StartAsync();
        if (duringPlanning)
        {
            _impact.OnPreview = () => _watcher.MonitoringError = "Watcher overflow.";
        }
        else
        {
            _watcher.MonitoringError = "Watcher overflow.";
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _orchestrator.RunAffectedAsync([FileA], _ct));

        Assert.Contains("Watcher overflow.", error.Message);
        _ = Assert.Single(_runner.Calls);
    }

    [Fact]
    public async Task LatestRunAnalysedOtherFiles_RunsTheSelectedTests()
    {
        await StartAsync();
        await ChangeAsync(FileB);
        _impact.PreviewResult = new ImpactAnalysisResult([], [Projects[1]], RequiresGraphRebuild: false, IsFullRun: false)
        {
            AffectedTestFqns = ["B.Tests.Test1"],
        };

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.False(result.Reused);
        Assert.Equal(TestRunTrigger.Targeted, result.Run!.Trigger);
        Assert.Equal(TestRunStatus.Completed, result.Run.Status);
        var (targets, filter, _) = _runner.Calls[^1];
        Assert.Equal([Projects[1]], targets);
        Assert.Contains("B.Tests.Test1", filter, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceChangedSinceTheRunOfTheFiles_RunsAgain()
    {
        await StartAsync();
        await ChangeAsync(FileA);
        File.WriteAllText(FileA, "class Edited { }");

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.False(result.Reused);
        Assert.Equal(TestRunTrigger.Targeted, result.Run!.Trigger);
    }

    [Fact]
    public async Task RunNarrowedByTheUsersFilter_IsNotReused()
    {
        await StartAsync();
        _state.TestFilter = "Category=Fast";
        await ChangeAsync(FileA);

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.False(result.Reused);
    }

    [Fact]
    public async Task ChangesThatAffectNoTest_RunNothing()
    {
        await StartAsync();
        File.WriteAllText(FileA, "class Edited { }");
        _impact.PreviewResult = new ImpactAnalysisResult([], [], RequiresGraphRebuild: false, IsFullRun: false);

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.Null(result.Run);
        Assert.False(result.Reused);
        _ = Assert.Single(_runner.Calls);
    }

    [Fact]
    public async Task RunOfTheEditLeftNothingToSelect_IsStillReused()
    {
        await StartAsync();
        await ChangeAsync(FileA);
        // As the real analyzer after a run has measured the edited file: its content now matches the recording.
        _impact.PreviewResult = new ImpactAnalysisResult([], [], RequiresGraphRebuild: false, IsFullRun: false);

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.True(result.Reused);
        Assert.Equal(TestRunTrigger.FileChange, result.Run!.Trigger);
    }

    [Fact]
    public async Task FullPlanWhenARunStartedMeanwhile_WaitsForItInsteadOfSupersedingIt()
    {
        await StartAsync();
        File.WriteAllText(FileA, "class Edited { }");
        _impact.PreviewResult = new ImpactAnalysisResult(Projects, Projects, RequiresGraphRebuild: false, IsFullRun: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _impact.OnPreview = () =>
        {
            // The watcher raises another edit after the wait for active runs and before the full run is requested.
            _impact.OnPreview = null;
            _runner.DuringRun = () =>
            {
                _runner.DuringRun = null;
                entered.SetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(10));
            };
            _ = Task.Run(() => _watcher.TriggerChange(Batch(FileB)));
            _ = entered.Task.Wait(TimeSpan.FromSeconds(10));
        };

        var affected = Task.Run(() => _orchestrator.RunAffectedAsync([FileA], _ct), _ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        // Give the request time to reach the active run; releasing earlier would only make the test pass trivially.
        await Task.Delay(200, _ct);
        release.SetResult();
        var result = await affected;

        Assert.Equal(TestRunStatus.Completed, Assert.Single(_state.RecentRuns, r => r.Trigger == TestRunTrigger.FileChange).Status);
        Assert.False(result.Reused);
        Assert.Equal(TestRunTrigger.Forced, result.Run!.Trigger);
        Assert.Equal(TestRunStatus.Completed, result.Run.Status);
    }

    [Fact]
    public async Task OwnRunFinishedOnASourceThatChangedWhileItRan_RunsAgain()
    {
        await StartAsync();
        File.WriteAllText(FileA, "class Edited { }");
        _runner.DuringRun = () =>
        {
            // An edit the watcher has not raised yet when the run finishes.
            _runner.DuringRun = null;
            File.WriteAllText(FileA, "class EditedAgain { }");
        };

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.Equal(ResultFreshness.Current, result.Run!.Freshness);
        Assert.Equal(3, _runner.Calls.Count); // the startup run, the stale run and its replacement
    }

    [Fact]
    public async Task RunOfAFileDifferingOnlyInCase_IsReusedOnlyWhereCaseIsInsignificant()
    {
        await StartAsync();
        await ChangeAsync(FileA);

        var result = await _orchestrator.RunAffectedAsync([Path.Combine(_root, "a.cs")], _ct);

        Assert.Equal(OperatingSystem.IsWindows(), result.Reused);
    }

    [Fact]
    public async Task OwnRunSupersededByTheRunOfANewerEdit_ReusesThatRun()
    {
        await StartAsync();
        await ChangeAsync(FileB);
        _runner.DuringRun = () =>
        {
            // The watcher raises the edit while the requested run is testing: its run supersedes this one.
            _runner.DuringRun = null;
            _watcher.TriggerChange(Batch(FileA));
        };

        var result = await _orchestrator.RunAffectedAsync([FileA], _ct);

        Assert.True(result.Reused);
        Assert.Equal(TestRunTrigger.FileChange, result.Run!.Trigger);
        Assert.Equal(TestRunStatus.Completed, result.Run.Status);
    }

    private sealed class CompletedBeforeChangeStrategy(string projectB) : ITestExecutionStrategy
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
        public TaskCompletionSource StartedB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanExecute(string projectPath) => true;
        public int CallsFor(string projectPath) => _calls.GetValueOrDefault(projectPath);

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            var count = _calls.AddOrUpdate(request.ProjectPath, 1, (_, value) => value + 1);
            if (request.ProjectPath == projectB && count == 1)
            {
                _ = StartedB.TrySetResult();
                await ReleaseB.Task.WaitAsync(ct);
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var test = new TestResult(name + ".Test1", "Test1", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
            return new ProjectTestResult(request.ProjectPath,
                [new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero)], null, [], false);
        }
    }

    private sealed class PartialChangeStrategy(string projectA, string projectB) : ITestExecutionStrategy
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
        public TaskCompletionSource StartedA { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartedB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancelledA { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancelledB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallsFor(string project) => _calls.GetValueOrDefault(project);

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            if (_calls.AddOrUpdate(request.ProjectPath, 1, (_, count) => count + 1) == 1)
            {
                var isA = request.ProjectPath == projectA;
                if (!isA && request.ProjectPath != projectB)
                {
                    throw new InvalidOperationException($"Unexpected project: {request.ProjectPath}");
                }
                _ = (isA ? StartedA : StartedB).TrySetResult();
                try
                {
                    if (isA)
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    else
                    {
                        await ReleaseB.Task.WaitAsync(ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    _ = (isA ? CancelledA : CancelledB).TrySetResult();
                    throw;
                }
            }

            var name = Path.GetFileNameWithoutExtension(request.ProjectPath);
            var test = new TestResult(name + ".Test1", "Test1", TestStatus.Passed, TimeSpan.Zero, null, null, null, null);
            var suite = new TestSuite(name, [test], DateTimeOffset.UtcNow, TimeSpan.Zero);
            return new ProjectTestResult(request.ProjectPath, [suite], null, [], false);
        }
    }

    private sealed class RunnerStrategy(ProvenanceTestRunner runner, string solution) : ITestExecutionStrategy
    {
        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            var result = await runner.RunTestsAsync(
                solution, [request.ProjectPath], request.Filter, request.CollectCoverage, onProgress, ct);
            return Assert.Single(result.Projects);
        }
    }
}
