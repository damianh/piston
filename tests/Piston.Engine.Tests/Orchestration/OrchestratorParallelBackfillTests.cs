// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Coverage;
using Piston.Engine.Execution;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Piston.Engine.Tests.Coverage;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorParallelBackfillTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-parallel-backfill-").FullName;
    private readonly string _reportsDir = Directory.CreateTempSubdirectory("piston-parallel-backfill-reports-").FullName;
    private readonly PistonState _state = new();
    private readonly SqliteCoverageStore _store = new();
    private readonly StubFileWatcherService _watcher = new();
    private readonly RecordingProcessor _processor = new();
    private readonly ParallelRunner _runner;
    private readonly ProvenanceImpactAnalyzer _analyzer;
    private readonly PistonOrchestrator _orchestrator;
    private readonly string _projectA;
    private readonly string _projectB;
    private readonly string _projectC;
    private readonly string _solution;

    public OrchestratorParallelBackfillTests()
    {
        _solution = Path.Combine(_root, "App.slnx");
        _projectA = Path.Combine(_root, "A.Tests.csproj");
        _projectB = Path.Combine(_root, "B.Tests.csproj");
        _projectC = Path.Combine(_root, "C.Tests.csproj");
        File.WriteAllText(_solution, "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { }");
        foreach (var project in new[] { _projectA, _projectB, _projectC })
        {
            _ = Directory.CreateDirectory(OutputDirectory(project));
        }

        _runner = new ParallelRunner(_root, [_projectA, _projectB, _projectC], _reportsDir);
        _analyzer = new ProvenanceImpactAnalyzer([_projectA, _projectB, _projectC]);
        _orchestrator = new PistonOrchestrator(
            _watcher, new ProvenanceBuildService(), _runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 3,
            BackfillOutputDirectory = OutputDirectory,
        };
    }

    public void Dispose()
    {
        _runner.ReleaseAll();
        _ = _runner.FinishCancellation.TrySetResult();
        _orchestrator.Dispose();
        _store.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        try { Directory.Delete(_reportsDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ScheduledBackfillPlanningCanBeCancelledFromTheQueue()
    {
        _runner.UnitCounts[_projectA] = 2;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(_ct);
        await orchestrator.StartAsync(_solution);
        await scheduler.SettledAsync().WaitAsync(_ct);
        var startup = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Startup" && item.State == WorkState.Held).ShouldHaveSingleItem();
        (await scheduler.TryRunNextAsync(startup.Id).WaitAsync(_ct)).ShouldBeTrue();
        await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
            item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Held));
        var planning = (scheduler.Snapshot.Items).Where(item =>
            item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill").ShouldHaveSingleItem();
        (await scheduler.TryCancelAsync(planning.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
        await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.MapCoverage).ShouldBeFalse();
        (_processor.Recorded).ShouldBeEmpty();
    }

    [Fact]
    public async Task RunningBackfillNextWhilePausedRunsItsMeasurements()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            var pass = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Running).ShouldHaveSingleItem();
            orchestrator.Pause();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == pass.Id && item.State == WorkState.Held));
            (await scheduler.TryRunNextAsync(pass.Id).WaitAsync(_ct)).ShouldBeTrue();
            await WaitForAsync(() => _runner.ActiveCount == 1);
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

            (orchestrator.IsPaused).ShouldBeTrue();
            (_processor.Recorded.Count).ShouldBe(2);
            var measurements = scheduler.Snapshot.Items.Where(item =>
                item.Kind == WorkKind.MapCoverage && item.Lane == WorkLane.Interactive).ToArray();
            (measurements.Length).ShouldBe(2);
            foreach (var item in measurements)
{
    (item.State).ShouldBe(WorkState.Done);
};
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task CancellingBackfillPassStopsItsRunningMeasurements()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1
                && scheduler.Snapshot.Items.Count(item => item.Kind == WorkKind.MapCoverage) == 2
                && scheduler.Snapshot.Items.Any(item =>
                    item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill"
                    && item.Progress is { Done: 0, Total: 2 }));
            var pass = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Running).ShouldHaveSingleItem();
            (await scheduler.TryCancelAsync(pass.Id, origin: WorkCancellationOrigin.User).WaitAsync(_ct)).ShouldBeTrue();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);

            (_runner.ActiveCount).ShouldBe(0);
            (_runner.CancelledCount > 0).ShouldBeTrue();
            (_processor.Recorded).ShouldBeEmpty();
            foreach (var item in scheduler.Snapshot.Items.Where(item => item.Kind == WorkKind.MapCoverage))
{
    (item.State).ShouldBe(WorkState.Cancelled);
};
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task PausedBackfillIsHeldAndResumesTheSamePass()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            var pass = (scheduler.Snapshot.Items).Where(item =>
                item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Running).ShouldHaveSingleItem();
            orchestrator.Pause();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
                item.Id == pass.Id && item.State == WorkState.Held));
            (_runner.ActiveCount).ShouldBe(0);
            (_runner.CancelledCount > 0).ShouldBeTrue();

            orchestrator.Resume();
            await WaitForAsync(() => _runner.ActiveCount == 1);
            (scheduler.Snapshot.Items).Any(item =>
                item.Id == pass.Id && item.State == WorkState.Running).ShouldBeTrue();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            (_processor.Recorded.Count).ShouldBe(2);
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task SchedulerShutdownDrainsBackfillAndItsMeasurements()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1
                && scheduler.Snapshot.Items.Count(item => item.Kind == WorkKind.MapCoverage) == 2);
            await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

            (_runner.ActiveCount).ShouldBe(0);
            (_runner.CancelledCount > 0).ShouldBeTrue();
            (_processor.Recorded).ShouldBeEmpty();
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task ResetWaitsForBackfillToReleaseOutputsBeforeRestarting()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.BlockUnits = true;
        _runner.BlockCancellation = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            var reset = orchestrator.ResetAsync();
            await WaitForAsync(() => _runner.CancelledCount > 0);
            (reset.IsCompleted).ShouldBeFalse();
            (_processor.Recorded).ShouldBeEmpty();

            _ = _runner.FinishCancellation.TrySetResult();
            await reset.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            (_processor.Recorded.Count).ShouldBe(2);
        }
        finally
        {
            _ = _runner.FinishCancellation.TrySetResult();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task FailedScheduledBackfillIsVisibleAndDoesNotPreventTheNextPass()
    {
        _runner.UnitCounts[_projectA] = 1;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
            StartBackfillDiscovery = () => throw new InvalidOperationException("Discovery failed."),
        };

        await orchestrator.StartAsync(_solution);
        await WaitForAsync(() => scheduler.Snapshot.Items.Any(item =>
            item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Failed));
        await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        orchestrator.StartBackfillDiscovery = () => { };
        _ = await orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(15), _ct);
        await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        _ = (_processor.Recorded).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("unknown")]
    [InlineData("hardlink")]
    public async Task ScheduledBackfillQueuesEveryUnitAndSerializesUnsafeOutputs(string outputCase)
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.UnitCounts[_projectB] = 2;
        _runner.UnitCounts[_projectC] = 2;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA, _projectB, _projectC];
        _analyzer.ProjectClosureScope = project =>
            (SourceInputScope.ForProjectClosure(_solution, [project], []), null);
        var shared = Directory.CreateDirectory(Path.Combine(_root, "shared-output")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(shared, "nested")).FullName;
        if (outputCase == "hardlink")
        {
            var target = Path.Combine(shared, "Target.dll");
            File.WriteAllText(target, "binary");
            CoverageOutputIsolationTests.CreateHardLinkForTest(Path.Combine(OutputDirectory(_projectC), "Target.dll"), target);
        }
        var expectedActive = outputCase == "hardlink" ? 1 : 2;
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 3, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 3,
            BackfillOutputDirectory = project => project == _projectA ? shared
                : project == _projectB ? outputCase == "unknown" ? null : nested : OutputDirectory(project),
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => scheduler.Snapshot.Items.Count(item => item.Kind == WorkKind.MapCoverage) == 6
                && _runner.ActiveCount == expectedActive);
            var items = scheduler.Snapshot.Items.Where(item => item.Kind == WorkKind.MapCoverage).ToArray();
            (items.Count(item => item.State == WorkState.Running)).ShouldBe(expectedActive);
            if (outputCase == "nested")
            {
                (_runner.ActiveFor(_projectA) + _runner.ActiveFor(_projectB)).ShouldBe(1);
                (_runner.ActiveFor(_projectC)).ShouldBe(1);
            }
            else if (outputCase == "unknown")
            {
                (_runner.ActiveFor(_projectA)).ShouldBe(1);
                (_runner.ActiveFor(_projectB)).ShouldBe(0);
                (_runner.ActiveFor(_projectC)).ShouldBe(1);
            }
            foreach (var item in items)
{
    (item.Origin.Trigger).ShouldBe("Backfill");
};
            foreach (var item in items)
{
    (item.InputStamp?.Fingerprint.Algorithm).ShouldBe(SourceInputScope.ProjectClosureAlgorithm);
};

            var cancelled = items.First(item => item.State != WorkState.Running);
            (await scheduler.TryCancelAsync(cancelled.Id, origin: WorkCancellationOrigin.User)).ShouldBeTrue();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

            (_processor.Recorded.Count).ShouldBe(5);
            (_runner.Started).Any(unit => unit.Filter == cancelled.Scope).ShouldBeFalse();
            (_runner.MaxActive).ShouldBe(expectedActive);
            foreach (var active in _runner.ActiveSnapshots)
{
    (active.GetValueOrDefault(_projectA) + active.GetValueOrDefault(_projectB)).ShouldBeInRange(0, 1);
};
            if (outputCase == "unknown")
            {
                foreach (var active in _runner.ActiveSnapshots)
{
    {
                    if (active.GetValueOrDefault(_projectB) > 0)
                    {
                        (active.GetValueOrDefault(_projectA) + active.GetValueOrDefault(_projectC)).ShouldBe(0);
                    }
                }
};
            }
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task ScheduledBackfillRespectsItsCapacityWithoutHidingQueuedUnits()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.UnitCounts[_projectB] = 2;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA, _projectB];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 3, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 1,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => scheduler.Snapshot.Items.Count(item => item.Kind == WorkKind.MapCoverage) == 4
                && _runner.ActiveCount == 1);
            _ = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.MapCoverage && item.State == WorkState.Running).ShouldHaveSingleItem();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

            (_processor.Recorded.Count).ShouldBe(4);
            (_runner.MaxActive).ShouldBe(1);
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task ChangedProjectClosureDuringRecordingDoesNotPublishBackfill()
    {
        _runner.UnitCounts[_projectA] = 1;
        _analyzer.TestProjects = [_projectA];
        var changed = false;
        var original = SourceInputScope.ForProjectClosure(_solution, [_projectA], []);
        var expanded = SourceInputScope.ForProjectClosure(_solution, [_projectA], [Path.Combine(_root, "Code.cs")]);
        _analyzer.ProjectClosureScope = _ => (changed ? expanded : original, null);
        _processor.BeforeRecord = () =>
        {
            changed = true;
            return Task.CompletedTask;
        };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        await orchestrator.StartAsync(_solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);
        await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (changed).ShouldBeTrue();
        (_processor.Recorded).ShouldBeEmpty();
        (_store.GetUnits(_projectA, ImpactGranularity.Class)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SupersededMeasurementDoesNotPublishCoverageOrCountAsCompleted()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        _analyzer.ProjectClosureScope = project =>
            (SourceInputScope.ForProjectClosure(_solution, [project], []), null);
        var progress = new ConcurrentQueue<ImpactBackfillProgress>();
        _state.StateChanged += () =>
        {
            if (_state.ImpactBackfill is { } current)
            {
                progress.Enqueue(current);
            }
        };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Changed { }");
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);

            (_processor.Recorded).ShouldBeEmpty();
            (progress).ShouldNotBeEmpty();
            foreach (var item in progress)
{
    (item.Completed).ShouldBe(0);
};
            ((scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.MapCoverage).ShouldHaveSingleItem().State).ShouldBe(WorkState.Superseded);
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task ForegroundBuildCanStartWhileBackfillFinishesPublishing()
    {
        _runner.UnitCounts[_projectA] = 1;
        _analyzer.TestProjects = [_projectA];
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _processor.BeforeRecord = async () =>
        {
            _ = publishing.TrySetResult();
            await release.Task;
        };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        var build = new ProvenanceBuildService();
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await publishing.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            orchestrator.BackfillGranularity = null;
            var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            build.DuringBuild = () => building.TrySetResult();
            var foreground = orchestrator.RequestRunAsync();

            await building.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            (foreground.IsCompleted).ShouldBeFalse();
            _ = release.TrySetResult();
            ((await foreground.WaitAsync(TimeSpan.FromSeconds(15), _ct))!.Status).ShouldBe(TestRunStatus.Completed);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task UncoordinatedBuildWaitsUntilBackfillFinishesPublishing()
    {
        _runner.UnitCounts[_projectA] = 1;
        _analyzer.TestProjects = [_projectA];
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _processor.BeforeRecord = async () =>
        {
            _ = publishing.TrySetResult();
            await release.Task;
        };
        await using var scheduler = new EngineScheduler();
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        var build = new ProvenanceBuildService();
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), build, runner, _analyzer, _state, _store, _processor, true,
            NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await publishing.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            orchestrator.BackfillGranularity = null;
            var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            build.DuringBuild = () => building.TrySetResult();
            var foreground = orchestrator.RequestRunAsync();

            (building.Task.IsCompleted).ShouldBeFalse();
            _ = release.TrySetResult();
            await building.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            ((await foreground.WaitAsync(TimeSpan.FromSeconds(15), _ct))!.Status).ShouldBe(TestRunStatus.Completed);
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task ForegroundBuildWaitsForCancelledBackfillToReleaseOutputs()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.BlockUnits = true;
        _runner.BlockCancellation = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        var build = new ProvenanceBuildService();
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            orchestrator.BackfillGranularity = null;
            var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            build.DuringBuild = () => building.TrySetResult();
            var foreground = orchestrator.RequestRunAsync();
            await WaitForAsync(() => _runner.CancelledCount == 1
                && scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.Build && item.State == WorkState.WaitingForResource));
            (building.Task.IsCompleted).ShouldBeFalse();

            _ = _runner.FinishCancellation.TrySetResult();
            await building.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            ((await foreground.WaitAsync(TimeSpan.FromSeconds(15), _ct))!.Status).ShouldBe(TestRunStatus.Completed);
        }
        finally
        {
            _ = _runner.FinishCancellation.TrySetResult();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task BuildReusingSelectionWaitsForCancelledMappingToReleaseOutputs()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.BlockUnits = true;
        _runner.BlockCancellation = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        var build = new ProvenanceBuildService();
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            orchestrator.BackfillGranularity = null;
            var selected = orchestrator.RunSelectedAsync(new TestSelection([TestProjectNames.ProjectId(_root, _projectA)]));
            await WaitForAsync(() => _runner.CancelledCount == 1
                && scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.TestProject
                    && item.Origin.Trigger == "Targeted" && item.State == WorkState.WaitingForResource));
            (_state.CurrentRun?.Build?.Status).ShouldBe(BuildStatus.Skipped);
            (selected.IsCompleted).ShouldBeFalse();

            _ = _runner.FinishCancellation.TrySetResult();
            ((await selected.WaitAsync(TimeSpan.FromSeconds(15), _ct)).Status).ShouldBe(TestRunStatus.Completed);
        }
        finally
        {
            _ = _runner.FinishCancellation.TrySetResult();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task SelectedRunPreemptsAndResumesTheSameBackfillPass()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.BlockUnits = true;
        _runner.BlockCancellation = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        var build = new ProvenanceBuildService();
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 1,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            var pass = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Running).ShouldHaveSingleItem();
            var passTask = orchestrator.BackfillTask;
            var first = _runner.Started.First();
            _ = first.Release.TrySetResult();
            await WaitForAsync(() => _processor.Recorded.Count == 1 && _runner.Started.Count == 2);

            var selected = orchestrator.RunSelectedAsync(new TestSelection([TestProjectNames.ProjectId(_root, _projectA)]));
            await WaitForAsync(() => _runner.CancelledCount == 1
                && scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.TestProject
                    && item.Origin.Trigger == "Targeted" && item.State == WorkState.WaitingForResource));
            (scheduler.Snapshot.Items).Any(item => item.Id == pass.Id && item.State == WorkState.Running).ShouldBeTrue();
            (selected.IsCompleted).ShouldBeFalse();

            _ = _runner.FinishCancellation.TrySetResult();
            ((await selected.WaitAsync(TimeSpan.FromSeconds(15), _ct)).Status).ShouldBe(TestRunStatus.Completed);
            await WaitForAsync(() => _runner.Started.Count == 3 && _runner.ActiveCount == 1);
            (scheduler.Snapshot.Items).Any(item => item.Id == pass.Id && item.State == WorkState.Running).ShouldBeTrue();
            (_runner.Started.Count(unit => unit.Filter == first.Filter)).ShouldBe(1);

            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await passTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            (scheduler.Snapshot.Items).Any(item => item.Id == pass.Id && item.State == WorkState.Done).ShouldBeTrue();
            (_processor.Recorded.Count >= 2).ShouldBeTrue();
        }
        finally
        {
            _ = _runner.FinishCancellation.TrySetResult();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task ForcedBuildPreemptsBackfillAndSchedulesFreshMeasurements()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.BlockUnits = true;
        _runner.BlockCancellation = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        var build = new ProvenanceBuildService();
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(build, scheduler, workspace), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            var pass = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Running).ShouldHaveSingleItem();
            var passTask = orchestrator.BackfillTask;
            var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            build.DuringBuild = () => building.TrySetResult();

            var forced = orchestrator.RequestRunAsync();
            await WaitForAsync(() => _runner.CancelledCount > 0
                && scheduler.Snapshot.Items.Any(item => item.Kind == WorkKind.Build && item.State == WorkState.WaitingForResource));
            (building.Task.IsCompleted).ShouldBeFalse();
            (scheduler.Snapshot.Items).Any(item => item.Id == pass.Id && item.State == WorkState.Running).ShouldBeTrue();

            _ = _runner.FinishCancellation.TrySetResult();
            await building.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            ((await forced.WaitAsync(TimeSpan.FromSeconds(15), _ct))!.Status).ShouldBe(TestRunStatus.Completed);
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await passTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            (scheduler.Snapshot.Items).Any(item => item.Id == pass.Id && item.State == WorkState.Done).ShouldBeTrue();
            (_processor.Recorded).ShouldNotBeEmpty();
        }
        finally
        {
            _ = _runner.FinishCancellation.TrySetResult();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task ExplicitRunWhilePausedKeepsTheHeldBackfillPass()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ScheduledBuildService(new ProvenanceBuildService(), scheduler, workspace),
            runner, _analyzer, _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1);
            var pass = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Backfill" && item.State == WorkState.Running).ShouldHaveSingleItem();
            var passTask = orchestrator.BackfillTask;
            orchestrator.Pause();
            await WaitForAsync(() => scheduler.Snapshot.Items.Any(item => item.Id == pass.Id && item.State == WorkState.Held));

            var selected = await orchestrator.RunSelectedAsync(new TestSelection(
                [TestProjectNames.ProjectId(_root, _projectA)])).WaitAsync(TimeSpan.FromSeconds(15), _ct);
            (selected.Status).ShouldBe(TestRunStatus.Completed);
            (scheduler.Snapshot.Items).Any(item => item.Id == pass.Id && item.State == WorkState.Held).ShouldBeTrue();

            orchestrator.Resume();
            await WaitForAsync(() => _runner.ActiveCount == 1);
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await passTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            (scheduler.Snapshot.Items).Any(item => item.Id == pass.Id && item.State == WorkState.Done).ShouldBeTrue();
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task ScheduledBackfillMachineWaitDoesNotBlockAnotherOutput()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.UnitCounts[_projectB] = 1;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA, _projectB];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 3, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var gate = new BlockingBackfillResources(_projectA, () => _state.LastRun is { Status: TestRunStatus.Completed });
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, gate);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 1,
            BackfillOutputDirectory = OutputDirectory,
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await gate.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await WaitForAsync(() => _runner.Started.Any(unit => unit.Project == _projectB));
            (_runner.ActiveFor(_projectA)).ShouldBe(0);
            (_runner.ActiveFor(_projectB)).ShouldBe(1);
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            _ = gate.Release.TrySetResult();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            (_processor.Recorded.Count).ShouldBe(2);
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            _ = gate.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task DynamicBackfillRunsMultipleUnitsOfSameProjectConcurrentlyAndReportsActiveCount()
    {
        _runner.UnitCounts[_projectA] = 4;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0, backgroundWorkers: 3));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 4,
            BackfillIsolation = project => new BackfillProjectIsolation(
                BackfillIsolationMode.Dynamic, [OutputDirectory(project)]),
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 4 && _state.ImpactBackfill?.ActiveCount == 4);
            (_runner.ActiveFor(_projectA)).ShouldBe(4);
            (_state.ImpactBackfill!.ActiveCount).ShouldBe(4);

            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

            (_processor.Recorded.Count).ShouldBe(4);
            (_runner.MaxActive).ShouldBe(4);
            (_state.ImpactBackfill).ShouldBeNull();
        }
        finally
        {
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task PreparedImpactBatchCommitPublishesConcurrentUnitsWithRealCoverageProcessor()
    {
        var sourceFile = Path.Combine(_root, "Code.cs");
        File.WriteAllText(sourceFile, """
            namespace Demo;
            public static class Code
            {
                public static int One() => 1;
                public static int Two() => 2;
            }
            """);
        File.SetLastWriteTimeUtc(sourceFile, DateTime.UtcNow.AddMinutes(-5));
        _runner.UnitCounts[_projectA] = 2;
        _runner.UnitCounts[_projectB] = 2;
        _runner.ReportContentFactory = (_, filter) =>
        {
            var hitLine = filter is not null && filter.Contains("C01", StringComparison.Ordinal) ? 4 : 5;
            return $"""
                <?xml version="1.0" encoding="utf-8"?>
                <coverage version="1.9" timestamp="1700000000">
                  <sources><source>{_root}</source></sources>
                  <packages>
                    <package name="Demo">
                      <classes>
                        <class filename="{sourceFile}">
                          <lines>
                            <line number="4" hits="{(hitLine == 4 ? 1 : 0)}" />
                            <line number="5" hits="{(hitLine == 5 ? 1 : 0)}" />
                          </lines>
                        </class>
                      </classes>
                    </package>
                  </packages>
                </coverage>
                """;
        };
        _analyzer.TestProjects = [_projectA, _projectB];
        _analyzer.ProjectClosureScope = project =>
            (SourceInputScope.ForProjectClosure(_solution, [project], [sourceFile]), null);
        var realProcessor = new CoverageProcessor(new CoberturaParser());
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0, backgroundWorkers: 2));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, realProcessor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 4,
            BackfillIsolation = project => new BackfillProjectIsolation(
                BackfillIsolationMode.Dynamic, [OutputDirectory(project)]),
        };

        await orchestrator.StartAsync(_solution);
        await WaitForAsync(() => _runner.Completed.Count == 4);
        await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_store.GetUnits(_projectA, ImpactGranularity.Class).Count).ShouldBe(2);
        (_store.GetUnits(_projectB, ImpactGranularity.Class).Count).ShouldBe(2);
        var executors = _store.GetTestsExecuting(sourceFile);
        (executors.Count).ShouldBe(4);
    }

    [Fact]
    public async Task PreparedImpactBatchCommitRetriesHealthyProjectWhenSiblingClosureChanges()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "ProjA")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "ProjB")).FullName;
        var projA = Path.Combine(dirA, "A.Tests.csproj");
        var projB = Path.Combine(dirB, "B.Tests.csproj");
        var fileA = Path.Combine(dirA, "A.cs");
        var fileB = Path.Combine(dirB, "B.cs");
        File.WriteAllText(projA, "<Project />");
        File.WriteAllText(projB, "<Project />");
        File.WriteAllText(fileA, "class A { int X() => 1; }");
        File.WriteAllText(fileB, "class B { int Y() => 2; }");
        File.SetLastWriteTimeUtc(fileA, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(fileB, DateTime.UtcNow.AddMinutes(-5));
        _ = Directory.CreateDirectory(OutputDirectory(projA));
        _ = Directory.CreateDirectory(OutputDirectory(projB));

        var runnerStub = new ParallelRunner(_root, [projA, projB], _reportsDir)
        {
            BlockUnits = true,
            ReportContentFactory = (project, _) =>
            {
                var file = project == projA ? fileA : fileB;
                return $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <coverage version="1.9" timestamp="1700000000">
                      <sources><source>{_root}</source></sources>
                      <packages>
                        <package name="Demo">
                          <classes>
                            <class filename="{file}">
                              <lines><line number="1" hits="1" /></lines>
                            </class>
                          </classes>
                        </package>
                      </packages>
                    </coverage>
                    """;
            },
        };
        runnerStub.UnitCounts[projA] = 1;
        runnerStub.UnitCounts[projB] = 1;

        var invalidateProjBClosure = false;
        var analyzer = new ProvenanceImpactAnalyzer([projA, projB])
        {
            ProjectClosureScope = project =>
                invalidateProjBClosure && project == projB
                    ? (null, "Project B closure invalidated.")
                    : (SourceInputScope.ForProjectClosure(_solution, [project], []), null),
        };
        var state = new PistonState();
        var observingStore = new ObservingImpactStore(_store);
        var realProcessor = new CoverageProcessor(new CoberturaParser());
        var bothEnqueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0, backgroundWorkers: 2));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(runnerStub, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, analyzer,
            state, observingStore, realProcessor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 4,
            BackfillIsolation = project => new BackfillProjectIsolation(
                BackfillIsolationMode.Dynamic, [OutputDirectory(project)]),
            BeforeBackfillCommitDrain = async (pendingCount, ct) =>
            {
                if (pendingCount >= 2)
                {
                    _ = bothEnqueued.TrySetResult();
                }

                await bothEnqueued.Task.WaitAsync(ct);
            },
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (runnerStub.Started.Count < 2 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, _ct);
            }

            (runnerStub.Started.Count).ShouldBe(2);
            // Invalidate only projB's closure scope before both measurements commit.
            invalidateProjBClosure = true;

            runnerStub.BlockUnits = false;
            runnerStub.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

            var attempts = observingStore.CommitAttempts.ToArray();
            (attempts.Length).ShouldBe(2);
            (attempts[0].Published).ShouldBeFalse();
            (attempts[0].Projects).ShouldBe([projA, projB]);
            (attempts[1].Published).ShouldBeTrue();
            (attempts[1].Projects).ShouldBe([projA]);

            // projA's closure stayed clean and must be committed; projB's stale measurement must be rejected.
            _ = (_store.GetUnits(projA, ImpactGranularity.Class)).ShouldHaveSingleItem();
            (_store.GetUnits(projB, ImpactGranularity.Class)).ShouldBeEmpty();
        }
        finally
        {
            _ = bothEnqueued.TrySetResult();
            runnerStub.BlockUnits = false;
            runnerStub.ReleaseAll();
        }
    }

    [Fact]
    public async Task BackfillActiveCountTracksExecutionAndDropsToZeroWhileCommitsAreBlocked()
    {
        var sourceFile = Path.Combine(_root, "ActiveCountCode.cs");
        File.WriteAllText(sourceFile, "namespace Demo; public static class ActiveCountCode { public static int X() => 1; }");
        File.SetLastWriteTimeUtc(sourceFile, DateTime.UtcNow.AddMinutes(-5));
        _runner.UnitCounts[_projectA] = 8;
        _runner.ReportContentFactory = (_, _) => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <coverage version="1.9" timestamp="1700000000">
              <sources><source>{_root}</source></sources>
              <packages>
                <package name="Demo">
                  <classes>
                    <class filename="{sourceFile}">
                      <lines><line number="1" hits="1" /></lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """;

        var commitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockFirstCommit = 0;
        var observingStore = new ObservingImpactStore(_store)
        {
            BeforeStoreImpactAsync = async () =>
            {
                if (Interlocked.Exchange(ref blockFirstCommit, 1) == 0)
                {
                    _ = commitEntered.TrySetResult();
                    await releaseCommit.Task.WaitAsync(_ct);
                }
            },
        };
        var scope = SourceInputScope.ForProjectClosure(_solution, [_projectA], [sourceFile]);
        _analyzer.TestProjects = [_projectA];
        _analyzer.ProjectClosureScope = _ => (scope, null);

        var observedProgress = new ConcurrentQueue<ImpactBackfillProgress>();
        _state.StateChanged += () =>
        {
            if (_state.ImpactBackfill is { } current)
            {
                observedProgress.Enqueue(current);
            }
        };

        var processor = new CountingPreparedProcessor(new CoverageProcessor(new CoberturaParser()));
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, observingStore, processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 2,
            BackfillIsolation = project => new BackfillProjectIsolation(
                BackfillIsolationMode.Dynamic, [OutputDirectory(project)]),
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await commitEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await WaitForAsync(() =>
                _runner.Completed.Count == 8
                && processor.PreparedCount == 4
                && scheduler.Snapshot.Items.Count(item =>
                    item.Kind == WorkKind.MapCoverage && item.State == WorkState.Done) == 8);

            (_state.ImpactBackfill).ShouldNotBeNull();
            (_state.ImpactBackfill!.ActiveCount).ShouldBe(0);
            (_state.ImpactBackfill.Completed).ShouldBe(0);
            (observedProgress).Any(item => item.ActiveCount > 0).ShouldBeTrue();
            foreach (var item in observedProgress)
{
    (item.ActiveCount).ShouldBeInRange(0, 2);
};
        }
        finally
        {
            _ = releaseCommit.TrySetResult();
        }

        await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        (_store.GetUnits(_projectA, ImpactGranularity.Class).Count).ShouldBe(8);
        (_state.ImpactBackfill).ShouldBeNull();
        foreach (var item in observedProgress)
{
    (item.ActiveCount).ShouldBeInRange(0, 2);
};
        (observedProgress).Any(item => item.Completed == 8 && item.Total == 8 && item.ActiveCount == 0).ShouldBeTrue();
    }

    [Fact]
    public async Task PreparedImpactBoundsInFlightPreparationsWhileCommitIsBlocked()
    {
        var sourceFile = Path.Combine(_root, "BoundedCode.cs");
        File.WriteAllText(sourceFile, "namespace Demo; public static class BoundedCode { public static int X() => 1; }");
        File.SetLastWriteTimeUtc(sourceFile, DateTime.UtcNow.AddMinutes(-5));
        _runner.UnitCounts[_projectA] = 8;
        _runner.ReportContentFactory = (_, _) => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <coverage version="1.9" timestamp="1700000000">
              <sources><source>{_root}</source></sources>
              <packages>
                <package name="Demo">
                  <classes>
                    <class filename="{sourceFile}">
                      <lines><line number="1" hits="1" /></lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """;
        var commitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCommit = new ManualResetEventSlim(false);
        var blockFirstCommit = 0;
        var scope = SourceInputScope.ForProjectClosure(_solution, [_projectA], [sourceFile]);
        _analyzer.TestProjects = [_projectA];
        _analyzer.ProjectClosureScope = project =>
        {
            _ = project;
            if (_runner.Completed.Count > 0 && Interlocked.Exchange(ref blockFirstCommit, 1) == 0)
            {
                _ = commitEntered.TrySetResult();
                _ = releaseCommit.Wait(TimeSpan.FromSeconds(15), _ct);
            }

            return (scope, null);
        };

        var processor = new CountingPreparedProcessor(new CoverageProcessor(new CoberturaParser()));
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 2,
            BackfillIsolation = project => new BackfillProjectIsolation(
                BackfillIsolationMode.Dynamic, [OutputDirectory(project)]),
        };

        try
        {
            await orchestrator.StartAsync(_solution);
            await commitEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await WaitForAsync(() => _runner.Completed.Count == 8 && processor.PreparedCount == 4);
            // Give any unbounded worker a brief window to prove no 5th preparation starts while commit is blocked.
            await Task.Delay(100, _ct);
            (processor.PreparedCount).ShouldBe(4);
        }
        finally
        {
            releaseCommit.Set();
        }

        await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        (processor.PreparedCount).ShouldBe(8);
        (_store.GetUnits(_projectA, ImpactGranularity.Class).Count).ShouldBe(8);
    }

    [Fact]
    public async Task MeasurementsRunConcurrentlyWithinTheLimit_AndPublishCompleteProgress()
    {
        _runner.UnitCounts[_projectA] = 3;
        _runner.UnitCounts[_projectB] = 3;
        _runner.UnitCounts[_projectC] = 2;
        _runner.BlockUnits = true;
        var progress = new ConcurrentQueue<ImpactBackfillProgress>();
        _state.StateChanged += () =>
        {
            if (_state.ImpactBackfill is { } current)
            {
                progress.Enqueue(current);
            }
        };

        await StartAsync();
        await WaitForAsync(() => _runner.ActiveCount == 3 && _runner.Started.Count == 3);
        (_runner.Started.Count).ShouldBe(3);
        (_processor.Recorded).ShouldBeEmpty();

        _runner.BlockUnits = false;
        _runner.ReleaseAll();
        await WaitForAsync(() => _processor.Recorded.Count == 8);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_runner.MaxActive).ShouldBe(3);
        (_store.GetUnits(_projectA, ImpactGranularity.Class).Count).ShouldBe(3);
        (_store.GetUnits(_projectB, ImpactGranularity.Class).Count).ShouldBe(3);
        (_store.GetUnits(_projectC, ImpactGranularity.Class).Count).ShouldBe(2);
        (_runner.MaxActiveFor(_projectA)).ShouldBe(1);
        (_runner.MaxActiveFor(_projectB)).ShouldBe(1);
        (_runner.MaxActiveFor(_projectC)).ShouldBe(1);
        foreach (var unit in _runner.Started)
{
    (unit.Callbacks.ReuseDiscovery).ShouldBeTrue();
};
        foreach (var unit in _runner.Started)
{
    {
            (unit.Callbacks.Origin.Trigger).ShouldBe("Backfill");
            (unit.Callbacks.Origin.RunId).ShouldBe(_state.LastRun?.RunId);
        }
};
        foreach (var item in progress)
{
    (item.Completed).ShouldBeInRange(0, item.Total);
};
        (progress).Any(item => item.Completed == 8 && item.Total == 8).ShouldBeTrue();
        (_state.ImpactBackfill).ShouldBeNull();
    }

    [Fact]
    public async Task MixedProjectsBackfillOnlyMeasuredProjectsAndResumeAfterCollectorAppears()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.UnitCounts[_projectB] = 1;
        _ = _runner.ProjectsWithoutCoverage.Add(_projectB);
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(_projectB) && _processor.Recorded.Count == 1);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_state.ProjectCoverage[_projectA].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[_projectB].Status).ShouldBe(CoverageCollectionStatus.Unavailable);
        (_state.ProjectCoverage[_projectB].RunId).ShouldBe(_state.LastRun!.RunId);
        (_state.LastRun.Status).ShouldBe(TestRunStatus.Completed);
        (_state.LastRun.Tests.Count()).ShouldBe(2);
        foreach (var test in _state.LastRun.Tests)
{
    (test.Status).ShouldBe(TestStatus.Passed);
};
        (_processor.Recorded.SelectMany(record => record.Units).Select(unit => unit.ProjectPath)).ShouldBe([_projectA]);
        (_runner.Started).Any(unit => unit.Project == _projectB).ShouldBeFalse();

        _ = _runner.ProjectsWithoutCoverage.Remove(_projectB);
        var recovered = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(15), _ct);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_state.ProjectCoverage[_projectB].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[_projectB].RunId).ShouldBe(recovered!.RunId);
        (_processor.Recorded.SelectMany(record => record.Units)).Any(unit => unit.ProjectPath == _projectB).ShouldBeTrue();
    }

    [Fact]
    public async Task CancellationDrainsAllMeasurements_BeforeForegroundRun()
    {
        _runner.UnitCounts[_projectA] = 3;
        _runner.UnitCounts[_projectB] = 3;
        _runner.UnitCounts[_projectC] = 2;
        _runner.BlockUnits = true;
        _runner.BlockCancellation = true;
        await StartAsync();
        await WaitForAsync(() => _runner.ActiveCount == 3 && _runner.Started.Count == 3);

        _orchestrator.BackfillGranularity = null;
        var foreground = _orchestrator.RequestRunAsync();
        await WaitForAsync(() => _runner.CancelledCount == 3);
        (foreground.IsCompleted).ShouldBeFalse();
        (_runner.Started.Count).ShouldBe(3);

        _runner.FinishCancellation.SetResult();
        var result = await foreground.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (result!.Status).ShouldBe(TestRunStatus.Completed);
        (_processor.Recorded).ShouldBeEmpty();
        (_state.ProjectResourceWaits).ShouldBeEmpty();
    }

    [Fact]
    public async Task MeasurementsForTheSameProjectAreSerialized_WithoutBlockingAnotherProject()
    {
        _runner.UnitCounts[_projectA] = 3;
        _runner.UnitCounts[_projectB] = 3;
        _runner.BlockUnits = true;
        _orchestrator.BackfillConcurrency = 2;

        await StartAsync();
        await WaitForAsync(() => _runner.Started.Any(unit => unit.Project == _projectA)
            && _runner.Started.Any(unit => unit.Project == _projectB));
        (_runner.ActiveFor(_projectA)).ShouldBe(1);
        (_runner.ActiveFor(_projectB)).ShouldBe(1);

        _runner.BlockUnits = false;
        _runner.ReleaseAll();
        await WaitForAsync(() => _processor.Recorded.Count == 6);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_runner.MaxActiveFor(_projectA)).ShouldBe(1);
        (_runner.MaxActive).ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectsWithOverlappingOutputsAreSerialized_WithoutBlockingAnotherOutput(bool nested)
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.UnitCounts[_projectB] = 2;
        _runner.UnitCounts[_projectC] = 2;
        _runner.BlockUnits = true;
        var shared = Directory.CreateDirectory(Path.Combine(_root, "shared-output")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "shared-output-other")).FullName;
        var alias = nested
            ? Directory.CreateDirectory(Path.Combine(shared, "nested")).FullName
            : OperatingSystem.IsWindows()
                ? shared
                : Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), shared).FullName;
        _orchestrator.BackfillOutputDirectory = project => project == _projectC ? other : project == _projectB ? alias : shared;

        await StartAsync();
        await WaitForAsync(() => _runner.Started.Count == 2);
        (_runner.ActiveFor(_projectA) + _runner.ActiveFor(_projectB)).ShouldBe(1);
        (_runner.ActiveFor(_projectC)).ShouldBe(1);

        _runner.BlockUnits = false;
        _runner.ReleaseAll();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        (_processor.Recorded.Count).ShouldBe(6);
        (_runner.MaxActive).ShouldBe(2);
        foreach (var active in _runner.ActiveSnapshots)
{
    (active.GetValueOrDefault(_projectA) + active.GetValueOrDefault(_projectB)).ShouldBeInRange(0, 1);
};
    }

    [Fact]
    public async Task UnknownOutputForcesASerialPass()
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.UnitCounts[_projectB] = 2;
        _runner.BlockUnits = true;
        _orchestrator.BackfillOutputDirectory = project => project == _projectB ? null : project;

        await StartAsync();
        await WaitForAsync(() => _runner.Started.Count == 1);
        (_runner.ActiveCount).ShouldBe(1);

        _runner.BlockUnits = false;
        _runner.ReleaseAll();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        (_processor.Recorded.Count).ShouldBe(4);
        (_runner.MaxActive).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedOutputFilesForceASerialPass(bool hardLink)
    {
        _runner.UnitCounts[_projectA] = 2;
        _runner.UnitCounts[_projectB] = 2;
        _runner.BlockUnits = true;
        var target = Path.Combine(OutputDirectory(_projectA), "Target.dll");
        File.WriteAllText(target, "binary");
        var link = Path.Combine(OutputDirectory(_projectB), "Target.dll");
        if (hardLink)
        {
            CoverageOutputIsolationTests.CreateHardLinkForTest(link, target);
        }
        else
        {
            try
            {
                _ = File.CreateSymbolicLink(link, target);
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
            {
                Assert.Skip("Creating symbolic links is not permitted on this Windows machine.");
            }
        }

        await StartAsync();
        await WaitForAsync(() => _runner.Started.Count >= 1);
        await Task.Delay(100, _ct);
        _ = (_runner.Started).ShouldHaveSingleItem();
        _runner.BlockUnits = false;
        _runner.ReleaseAll();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_processor.Recorded.Count).ShouldBe(4);
        (_runner.MaxActive).ShouldBe(1);
    }

    [Fact]
    public async Task FinishingOneMeasurement_DoesNotEraseAnotherMeasurementsResourceWait()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.UnitCounts[_projectB] = 1;
        _runner.BlockUnits = true;
        _orchestrator.BackfillConcurrency = 2;
        await StartAsync();
        await WaitForAsync(() => _runner.Started.Count == 2);
        var units = _runner.Started.ToArray();
        var waiting = units.Single(unit => unit.Project == _projectA);
        var running = units.Single(unit => unit.Project == _projectB);
        var now = DateTimeOffset.UtcNow;
        waiting.Callbacks.OnProjectWaiting!(_projectA, new TestResourceWait(
            TestResourceWaitState.Waiting, ["port:5432"], false, [], 0, now, null));
        (_state.ProjectStatuses[_projectA]).ShouldBe(ProjectRunStatus.WaitingForResources);

        running.Release.SetResult();
        await WaitForAsync(() => _runner.Completed.Contains(running.Filter));
        (_state.ProjectStatuses[_projectA]).ShouldBe(ProjectRunStatus.WaitingForResources);
        (_state.ProjectResourceWaits.ContainsKey(_projectA)).ShouldBeTrue();

        waiting.Callbacks.OnProjectStarted!(_projectA);
        (_state.ProjectStatuses[_projectA]).ShouldBe(ProjectRunStatus.Running);
        (_state.ProjectResourceWaits).ShouldBeEmpty();
        waiting.Release.SetResult();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_state.ProjectStatuses[_projectA]).ShouldBe(ProjectRunStatus.Completed);
        (_state.ProjectResourceWaits).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProgressShowsAMeasurementThatIsStillRunning()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.UnitCounts[_projectB] = 1;
        _runner.BlockUnits = true;
        _orchestrator.BackfillConcurrency = 2;
        await StartAsync();
        await WaitForAsync(() => _runner.Started.Count == 2);
        var units = _runner.Started.ToArray();
        var displayed = units.Single(unit => unit.Project == _state.ImpactBackfill!.ProjectPath);
        var other = units.Single(unit => unit.Project != displayed.Project);

        displayed.Release.SetResult();
        await WaitForAsync(() => _state.ImpactBackfill is { Completed: 1 });
        (_state.ImpactBackfill!.ProjectPath).ShouldBe(other.Project);

        other.Release.SetResult();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
    }

    [Fact]
    public async Task PreemptedMeasurementIsNotReportedAsRunningWhileWaitingToResume()
    {
        _runner.UnitCounts[_projectA] = 1;
        _runner.BlockUnits = true;
        _analyzer.TestProjects = [_projectA];
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, _solution, _root, 0);
        var runner = new ScheduledTestRunnerService(new RunnerStrategy(_runner, _solution), scheduler, workspace, resources: null);
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _analyzer,
            _state, _store, _processor, true, NullActivityEventSink.Instance, scheduler, workspace)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
            BackfillConcurrency = 1,
            BackfillOutputDirectory = OutputDirectory,
        };
        var foregroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForeground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await orchestrator.StartAsync(_solution);
            await WaitForAsync(() => _runner.ActiveCount == 1 && _state.ImpactBackfill?.ProjectPath == _projectA);
            var foreground = scheduler.Submit(new WorkRequest(WorkKind.Plan, WorkLane.Interactive, workspace,
                new DelegateWorkExecutor(async (context, ct) =>
                {
                    _ = foregroundStarted.TrySetResult();
                    await releaseForeground.Task.WaitAsync(ct);
                })));
            await foregroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);

            (_state.ImpactBackfill).ShouldNotBeNull();
            (_state.ImpactBackfill.CurrentUnit).ShouldBeNull();
            (_state.ImpactBackfill.ProjectPath).ShouldBeNull();

            _ = releaseForeground.TrySetResult();
            ((await foreground.Completion.WaitAsync(_ct)).State).ShouldBe(WorkState.Done);
            await WaitForAsync(() => _runner.Started.Count == 2 && _state.ImpactBackfill?.ProjectPath == _projectA);
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
            await orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            _ = (_processor.Recorded).ShouldHaveSingleItem();
        }
        finally
        {
            _ = releaseForeground.TrySetResult();
            _runner.BlockUnits = false;
            _runner.ReleaseAll();
        }
    }

    [Fact]
    public async Task FailedMeasurementsAreNotRetriedOnTheNextPass()
    {
        _runner.UnitCounts[_projectA] = 6;
        _runner.FailedFilters.UnionWith([
            "FullyQualifiedName~A.Tests.C00.",
            "FullyQualifiedName~A.Tests.C01.",
        ]);
        await StartAsync();
        await WaitForAsync(() => _runner.Started.Count == 6 && _processor.Recorded.Count == 4);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        (_processor.Recorded.Count).ShouldBe(4);

        _ = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(15), _ct);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_runner.Started.Count).ShouldBe(6);
        (_processor.Recorded.Count).ShouldBe(4);
    }

    [Fact]
    public async Task SourceChangeCancelsInFlightMeasurements_WithoutStartingQueuedUnits()
    {
        _runner.UnitCounts[_projectA] = 3;
        _runner.UnitCounts[_projectB] = 3;
        _runner.UnitCounts[_projectC] = 2;
        _runner.BlockUnits = true;
        await StartAsync();
        await WaitForAsync(() => _runner.ActiveCount == 3 && _runner.Started.Count == 3);
        _orchestrator.BackfillGranularity = null;
        var now = DateTimeOffset.UtcNow;

        _watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(Path.Combine(_root, "Code.cs"), WatcherChangeTypes.Changed, now)], now));
        await WaitForAsync(() => _runner.CancelledCount == 3);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(15), _ct);

        (_runner.Started.Count).ShouldBe(3);
        (_processor.Recorded).ShouldBeEmpty();
    }

    private async Task StartAsync()
    {
        _analyzer.TestProjects = [.. _runner.UnitCounts.Where(item => item.Value > 0).Select(item => item.Key)];
        await _orchestrator.StartAsync(_solution);
        await WaitForAsync(() => _state.LastRun is { Trigger: TestRunTrigger.Startup });
    }

    private string OutputDirectory(string project) => Path.Combine(_root, "output", Path.GetFileNameWithoutExtension(project));

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue($"Condition was not met. Run={_state.LastRun?.Status}/{_state.LastRun?.Freshness}; " +
                $"backfill={_orchestrator.BackfillTask.Status}; started={_runner.Started.Count}; active={_runner.ActiveCount}; " +
                $"recorded={_processor.Recorded.Count}; " +
                $"suites={string.Join(", ", _state.TestSuites.Select(suite => $"{suite.Name}/{suite.ProjectId}/{suite.Tests.Count}"))}");
            await Task.Delay(10, _ct);
        }
    }

    private sealed class BlockingBackfillResources(string blockedProject, Func<bool> enabled) : ITestResourceGate
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TestResourceNeeds Resolve(string projectPath) => TestResourceNeeds.None(projectPath);

        public async Task<TestResourceLease> AcquireAsync(
            TestResourceNeeds needs, Action<TestResourceWait> onWaiting, CancellationToken ct)
        {
            if (needs.ProjectPath == blockedProject && enabled())
            {
                _ = Waiting.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }

            return TestResourceLease.Uncoordinated(needs);
        }
    }

    private sealed class CountingPreparedProcessor(ICoverageProcessor inner) : ICoverageProcessor
    {
        private int _preparedCount;
        public int PreparedCount => Volatile.Read(ref _preparedCount);

        public bool SupportsPreparedImpact => inner.SupportsPreparedImpact;

        public Task<CoverageProcessingResult> ProcessCoverageAsync(
            long runId,
            IReadOnlyList<string> coberturaXmlPaths,
            IReadOnlyList<string> testFqns,
            ICoverageStore store,
            bool isFullRun = false,
            string? sourceRoot = null,
            CoverageImpactOptions? impact = null,
            Func<Action, bool>? commit = null) =>
            inner.ProcessCoverageAsync(runId, coberturaXmlPaths, testFqns, store, isFullRun, sourceRoot, impact, commit);

        public Task<CoverageProcessingResult> RecordImpactAsync(
            long runId,
            CoverageImpactOptions impact,
            IImpactMapStore store,
            string? sourceRoot = null,
            Func<Action, bool>? commit = null) =>
            inner.RecordImpactAsync(runId, impact, store, sourceRoot, commit);

        public PreparedImpact PrepareImpact(
            long runId,
            CoverageImpactOptions impact,
            string? sourceRoot = null)
        {
            _ = Interlocked.Increment(ref _preparedCount);
            return inner.PrepareImpact(runId, impact, sourceRoot);
        }
    }

    private sealed class ObservingImpactStore(SqliteCoverageStore inner) : ICoverageStore, IImpactMapStore
    {
        public sealed record CommitAttempt(IReadOnlyList<string> Projects, bool Published);

        public ConcurrentQueue<CommitAttempt> CommitAttempts { get; } = new();

        public Func<Task>? BeforeStoreImpactAsync { get; set; }

        public Task InitializeAsync(string solutionDirectory) => inner.InitializeAsync(solutionDirectory);

        public long CreateRunId() => inner.CreateRunId();

        public Task<bool> StorePublicationAsync(CoveragePublication publication, Func<Action, bool>? commit = null) =>
            inner.StorePublicationAsync(publication, commit);

        public Task StoreCoverageAsync(long runId, IReadOnlyDictionary<string, IReadOnlyList<TestLineCoverage>> testCoverageMap) =>
            inner.StoreCoverageAsync(runId, testCoverageMap);

        public IReadOnlyList<string> GetTestsCoveringFile(string filePath) => inner.GetTestsCoveringFile(filePath);

        public IReadOnlyList<string> GetTestsCoveringLines(string filePath, int startLine, int endLine) =>
            inner.GetTestsCoveringLines(filePath, startLine, endLine);

        public bool HasCoverageData(string filePath) => inner.HasCoverageData(filePath);

        public Task MarkFileStaleAsync(string filePath) => inner.MarkFileStaleAsync(filePath);

        public Task StoreReportAsync(long runId, IReadOnlyList<CoverageReportFile> files, bool isFullRun) =>
            inner.StoreReportAsync(runId, files, isFullRun);

        public IReadOnlyList<CoverageFileSummary> GetReportFiles() => inner.GetReportFiles();

        public CoverageFileSummary? GetReportFile(string filePath) => inner.GetReportFile(filePath);

        public IReadOnlyList<LineCoverage> GetReportLines(string filePath) => inner.GetReportLines(filePath);

        public IReadOnlyList<LineSpan> GetReportStaleLines(string filePath) => inner.GetReportStaleLines(filePath);

        public Task RecordImpactAsync(ImpactRecording recording) => inner.RecordImpactAsync(recording);

        public async Task<bool> StoreImpactAsync(IReadOnlyList<ImpactRecording> recordings, Func<Action, bool>? commit = null)
        {
            if (BeforeStoreImpactAsync is { } beforeStore)
            {
                await beforeStore().ConfigureAwait(false);
            }

            var published = await inner.StoreImpactAsync(recordings, commit).ConfigureAwait(false);
            CommitAttempts.Enqueue(new CommitAttempt(
                recordings.Select(recording => recording.ProjectPath)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray(),
                published));
            return published;
        }

        public ImpactSelection SelectTests(IReadOnlyList<ChangedFile> changes) => inner.SelectTests(changes);

        public bool HasProjectFileCoverage(string projectPath, string filePath) =>
            inner.HasProjectFileCoverage(projectPath, filePath);

        public Task MarkChangedAsync(IReadOnlyList<ChangedFile> changes) => inner.MarkChangedAsync(changes);

        public IReadOnlyList<ImpactUnitInfo> GetUnits(string projectPath, ImpactGranularity granularity) =>
            inner.GetUnits(projectPath, granularity);

        public ImpactStoreStats GetStats() => inner.GetStats();

        public Task RemoveUnitsAsync(string projectPath, ImpactGranularity granularity, IReadOnlyCollection<string> unitKeys) =>
            inner.RemoveUnitsAsync(projectPath, granularity, unitKeys);

        public IReadOnlyList<ImpactExecutor> GetTestsExecuting(string filePath) => inner.GetTestsExecuting(filePath);

        public void Dispose()
        {
        }
    }

    private sealed class RunnerStrategy(ParallelRunner runner, string solution) : ITestExecutionStrategy
    {
        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            var result = await runner.RunTestsAsync(solution, [request.ProjectPath], request.Filter, request.CollectCoverage, onProgress, ct);
            return (result.Projects).ShouldHaveSingleItem();
        }
    }

    private sealed class ParallelRunner(string solutionDirectory, IReadOnlyList<string> projects, string? reportsDirectory = null) : ITestRunnerService
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, int> _activeByProject = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _maxByProject = new(StringComparer.Ordinal);
        private int _active;
        private int _maxActive;
        private int _cancelled;

        public Dictionary<string, int> UnitCounts { get; } = projects.ToDictionary(project => project, _ => 0, StringComparer.Ordinal);
        public HashSet<string> FailedFilters { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ProjectsWithoutCoverage { get; } = new(StringComparer.Ordinal);
        public Func<string, string?, string>? ReportContentFactory { get; set; }
        public ConcurrentQueue<UnitControl> Started { get; } = new();
        public ConcurrentQueue<string> Completed { get; } = new();
        public ConcurrentQueue<IReadOnlyDictionary<string, int>> ActiveSnapshots { get; } = new();
        public TaskCompletionSource FinishCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool BlockUnits;
        public bool BlockCancellation { get; set; }
        public int CancelledCount => Volatile.Read(ref _cancelled);

        public int ActiveCount { get { lock (_gate) { return _active; } } }
        public int MaxActive { get { lock (_gate) { return _maxActive; } } }
        public int ActiveFor(string project) { lock (_gate) { return _activeByProject.GetValueOrDefault(project); } }
        public int MaxActiveFor(string project) { lock (_gate) { return _maxByProject.GetValueOrDefault(project); } }

        public void ReleaseAll()
        {
            foreach (var unit in Started)
            {
                _ = unit.Release.TrySetResult();
            }
        }

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, string? filter, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            RunTestsAsync(solutionPath, null, filter, false, onProgress, null, ct);

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            RunTestsAsync(solutionPath, testProjectPaths, filter, collectCoverage, onProgress, null, ct);

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, Action<ProjectTestResult>? onProjectCompleted, CancellationToken ct) =>
            RunTestsAsync(solutionPath, testProjectPaths, filter, collectCoverage,
                new TestRunCallbacks { OnProjectCompleted = onProjectCompleted }, ct);

        public async Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            TestRunCallbacks callbacks, CancellationToken ct)
        {
            if (filter is null)
            {
                var results = (testProjectPaths ?? projects).Select(project => Result(project, null, collectCoverage)).ToList();
                foreach (var result in results)
                {
                    callbacks.OnProjectStarted?.Invoke(result.ProjectPath);
                    callbacks.OnProjectCompleted?.Invoke(result);
                }

                return new TestRunResult(
                    [.. results.SelectMany(result => result.Suites)], null,
                    [.. results.SelectMany(result => result.CoverageReportPaths)])
                { Projects = results };
            }

            var project = (testProjectPaths!).ShouldHaveSingleItem();
            var control = new UnitControl(project, filter, callbacks);
            lock (_gate)
            {
                _active++;
                _maxActive = Math.Max(_maxActive, _active);
                _activeByProject[project] = _activeByProject.GetValueOrDefault(project) + 1;
                _maxByProject[project] = Math.Max(_maxByProject.GetValueOrDefault(project), _activeByProject[project]);
                ActiveSnapshots.Enqueue(new Dictionary<string, int>(_activeByProject, StringComparer.Ordinal));
            }

            try
            {
                callbacks.OnProjectResourcesAcquired?.Invoke(project);
                callbacks.OnProjectStarted?.Invoke(project);
                Started.Enqueue(control);
                if (BlockUnits)
                {
                    try
                    {
                        await control.Release.Task.WaitAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        _ = Interlocked.Increment(ref _cancelled);
                        if (BlockCancellation)
                        {
                            await FinishCancellation.Task;
                        }

                        throw;
                    }
                }

                var result = Result(project, filter, collectCoverage);
                callbacks.OnProjectCompleted?.Invoke(result);
                Completed.Enqueue(filter);
                return new TestRunResult(result.Suites, result.RunnerError, result.CoverageReportPaths) { Projects = [result] };
            }
            finally
            {
                lock (_gate)
                {
                    _active--;
                    _activeByProject[project]--;
                }
            }
        }

        private ProjectTestResult Result(string project, string? filter, bool collectCoverage)
        {
            var name = TestProjectNames.SuiteName(project);
            var prefix = filter?.Replace("FullyQualifiedName~", "", StringComparison.Ordinal);
            var tests = Enumerable.Range(0, UnitCounts[project])
                .Select(index => $"{name}.C{index:00}.Test")
                .Where(test => prefix is null || test.StartsWith(prefix, StringComparison.Ordinal))
                .Select(test => new TestResult(test, test, TestStatus.Passed, TimeSpan.Zero, null, null, null, null))
                .ToList();
            var suite = new TestSuite(name, tests, DateTimeOffset.UtcNow, TimeSpan.Zero)
            {
                ProjectId = TestProjectNames.ProjectId(solutionDirectory, project),
            };
            var failed = filter is not null && FailedFilters.Contains(filter);
            string[] reports;
            if (collectCoverage && !failed && !ProjectsWithoutCoverage.Contains(project))
            {
                if (ReportContentFactory is { } factory)
                {
                    var reportPath = Path.Combine(reportsDirectory ?? Path.GetTempPath(), $"{Guid.NewGuid():N}.cobertura.xml");
                    File.WriteAllText(reportPath, factory(project, filter));
                    reports = [reportPath];
                }
                else
                {
                    reports = [$"/nowhere/{Guid.NewGuid():N}.cobertura.xml"];
                }
            }
            else
            {
                reports = [];
            }
            return new ProjectTestResult(project, [suite], failed ? "failed" : null, reports, Crashed: failed)
            {
                CoverageIssue = collectCoverage && ProjectsWithoutCoverage.Contains(project) ? "Collector missing." : null,
            };
        }
    }

    private sealed record UnitControl(string Project, string Filter, TestRunCallbacks Callbacks)
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class RecordingProcessor : ICoverageProcessor
    {
        public ConcurrentQueue<CoverageImpactOptions> Recorded { get; } = new();
        public Func<Task>? BeforeRecord { get; set; }

        public Task<CoverageProcessingResult> ProcessCoverageAsync(
            long runId, IReadOnlyList<string> coberturaXmlPaths, IReadOnlyList<string> testFqns, ICoverageStore store,
            bool isFullRun, string? sourceRoot, CoverageImpactOptions? impact, Func<Action, bool>? commit) =>
            Task.FromResult(SuccessfulReports(coberturaXmlPaths) with
            {
                PublicationRejected = commit is not null && !commit(() => { }),
            });

        public async Task<CoverageProcessingResult> RecordImpactAsync(
            long runId, CoverageImpactOptions impact, IImpactMapStore store, string? sourceRoot, Func<Action, bool>? commit)
        {
            if (BeforeRecord is { } beforeRecord)
            {
                await beforeRecord();
            }
            var recordings = impact.Units.Select(unit => new ImpactRecording(
                unit.ProjectPath, impact.Granularity, unit.UnitKey, runId, unit.TestFqns, [], unit.Merge)
            {
                TestResultKeys = unit.TestResultKeys,
            }).ToArray();

            var stored = await store.StoreImpactAsync(recordings, commit);
            if (stored)
            {
                Recorded.Enqueue(impact);
            }
            return SuccessfulReports(impact.Units.SelectMany(unit => unit.ReportPaths)) with { PublicationRejected = !stored };
        }

        private static CoverageProcessingResult SuccessfulReports(IEnumerable<string> paths) =>
            new(paths.Distinct(StringComparer.Ordinal)
                .ToDictionary(path => path, _ => new CoverageReportResult(1, null), StringComparer.Ordinal));
    }

}
