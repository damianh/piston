// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class SharedTestCoordinatorTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-shared-test-").FullName;

    [Fact]
    public async Task InteractiveDemandPromotesQueuedExecutionAndSurvivesAnotherRequesterCancelling()
    {
        var (project, stamp, workspace) = CreateInputs();
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        using var bulkCancellation = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        scheduler.SetPaused(true);
        var bulk = Run(runner, project, stamp, new TestRunCallbacks
        {
            Automatic = true,
            Lane = WorkLane.Bulk,
        }, bulkCancellation.Token);
        try
        {
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.Equal(WorkState.Held, Assert.Single(scheduler.Snapshot.Items).State);
            var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var manualProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var manual = Run(runner, project, stamp, new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                OnProjectStarted = _ => manualStarted.TrySetResult(),
                OnProjectProgress = (_, _) => manualProgress.TrySetResult(),
            }, _ct);
            await Task.WhenAll(strategy.Started.Task, manualStarted.Task, manualProgress.Task).WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var item = Assert.Single(scheduler.Snapshot.Items);
            Assert.Equal(WorkLane.Interactive, item.Lane);
            Assert.Equal(WorkState.Running, item.State);

            await bulkCancellation.CancelAsync();
            Assert.True(Assert.Single((await bulk.WaitAsync(Timeout, _ct)).Projects).Cancelled);
            Assert.False(manual.IsCompleted);
            _ = strategy.Release.TrySetResult();
            Assert.False(Assert.Single((await manual.WaitAsync(Timeout, _ct)).Projects).Cancelled);
            Assert.Equal(1, strategy.Calls);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task SharedArtifactsRemainUntilEveryRequesterReleasesThem()
    {
        var (project, stamp, workspace) = CreateInputs();
        var resultsDirectory = Directory.CreateDirectory(Path.Combine(_root, "results")).FullName;
        var report = Path.Combine(resultsDirectory, "coverage.xml");
        await File.WriteAllTextAsync(report, "coverage", _ct);
        var strategy = new GatedStrategy(resultsDirectory, report);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var first = Run(runner, project, stamp, new TestRunCallbacks(), _ct, coverage: true);
        try
        {
            await strategy.Started.Task.WaitAsync(Timeout, _ct);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Run(runner, project, stamp, new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                OnProjectStarted = _ => secondStarted.TrySetResult(),
            }, _ct, coverage: true);
            await secondStarted.Task.WaitAsync(Timeout, _ct);
            _ = strategy.Release.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(Timeout, _ct);

            Assert.Equal(1, strategy.Calls);
            Assert.Equal(report, Assert.Single(results[0].CoverageReportPaths));
            Assert.Equal(report, Assert.Single(results[1].CoverageReportPaths));
            RunnerTemporaryDirectories.CleanUp(results[0].Projects);
            RunnerTemporaryDirectories.CleanUp(results[0].Projects);
            Assert.True(File.Exists(report));
            RunnerTemporaryDirectories.CleanUp(results[1].Projects);
            Assert.False(Directory.Exists(resultsDirectory));
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task WithdrawingExplicitDemandRestoresAutomaticPause()
    {
        var (project, stamp, workspace) = CreateInputs();
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        using var explicitCancellation = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        scheduler.SetPaused(true);
        var automatic = Run(runner, project, stamp, new TestRunCallbacks { Automatic = true }, _ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var heldAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Changed += snapshot =>
            {
                if (snapshot.Items.Any(item => item.Kind == WorkKind.TestProject && item.State == WorkState.Held))
                {
                    _ = heldAgain.TrySetResult();
                }
            };
            var explicitRun = Run(runner, project, stamp,
                new TestRunCallbacks { Lane = WorkLane.Interactive }, explicitCancellation.Token);
            await strategy.Started.Task.WaitAsync(Timeout, _ct);
            await explicitCancellation.CancelAsync();
            Assert.True(Assert.Single((await explicitRun.WaitAsync(Timeout, _ct)).Projects).Cancelled);
            await heldAgain.Task.WaitAsync(Timeout, _ct);
            Assert.False(automatic.IsCompleted);

            scheduler.SetPaused(false);
            _ = strategy.Release.TrySetResult();
            var result = await automatic.WaitAsync(Timeout, _ct);
            Assert.False(Assert.Single(result.Projects).Cancelled);
            RunnerTemporaryDirectories.CleanUp(result.Projects);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task ProgressCallbackFailureDoesNotFailAnotherRequester()
    {
        var (project, stamp, workspace) = CreateInputs();
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var first = Run(runner, project, stamp, new TestRunCallbacks
        {
            OnProjectProgress = (_, _) => throw new InvalidOperationException("progress callback"),
        }, _ct);
        try
        {
            await strategy.Started.Task.WaitAsync(Timeout, _ct);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Run(runner, project, stamp, new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                OnProjectStarted = _ => secondStarted.TrySetResult(),
            }, _ct);
            await secondStarted.Task.WaitAsync(Timeout, _ct);
            _ = strategy.Release.TrySetResult();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(Timeout, _ct));
            Assert.Equal("progress callback", error.Message);
            var result = await second.WaitAsync(Timeout, _ct);
            Assert.False(Assert.Single(result.Projects).Cancelled);
            Assert.Equal(1, strategy.Calls);
            RunnerTemporaryDirectories.CleanUp(result.Projects);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task FailedProjectCallbackReleasesResultsFromOtherProjects()
    {
        var (projectA, stamp, workspace) = CreateInputs();
        var projectB = Path.Combine(Path.GetDirectoryName(projectA)!, "B.Tests.csproj");
        await File.WriteAllTextAsync(projectB, "<Project />", _ct);
        stamp = stamp with { Fingerprint = Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(stamp.Scope)) };
        var directories = new Dictionary<string, string>
        {
            [projectA] = Directory.CreateDirectory(Path.Combine(_root, "results-a")).FullName,
            [projectB] = Directory.CreateDirectory(Path.Combine(_root, "results-b")).FullName,
        };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var runner = new ScheduledTestRunnerService(new ResultDirectoriesStrategy(directories), scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [projectA] = stamp, [projectB] = stamp },
            OnProjectProgress = (project, _) =>
            {
                if (project == projectB)
                {
                    throw new InvalidOperationException("project progress failed");
                }
            },
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunTestsAsync(projectA, [projectA, projectB], null, false, callbacks, _ct).WaitAsync(Timeout, _ct));
        Assert.Equal("project progress failed", error.Message);
        Assert.All(directories.Values, directory => Assert.False(Directory.Exists(directory)));
    }

    [Fact]
    public async Task UnsharedCompletionCallbackFailureReleasesTheResult()
    {
        var (project, _, workspace) = CreateInputs();
        var directory = Directory.CreateDirectory(Path.Combine(_root, "results")).FullName;
        await using var scheduler = new EngineScheduler();
        var runner = new ScheduledTestRunnerService(
            new ResultDirectoriesStrategy(new Dictionary<string, string> { [project] = directory }),
            scheduler, workspace, resources: null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunTestsAsync(project, [project], null, false, new TestRunCallbacks
            {
                OnProjectCompleted = _ => throw new InvalidOperationException("completion callback failed"),
            }, _ct).WaitAsync(Timeout, _ct));
        Assert.Equal("completion callback failed", error.Message);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task CancellingUnsharedWorkReleasesAResultReturnedAfterCancellation()
    {
        var (project, _, workspace) = CreateInputs();
        var directory = Directory.CreateDirectory(Path.Combine(_root, "results")).FullName;
        var strategy = new GatedStrategy(directory, ignoreCancellation: true);
        await using var scheduler = new EngineScheduler();
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        try
        {
            var run = runner.RunTestsAsync(project, [project], null, false, new TestRunCallbacks(), _ct);
            await strategy.Started.Task.WaitAsync(Timeout, _ct);
            var item = Assert.Single(scheduler.Snapshot.Items, entry => entry.Kind == WorkKind.TestProject);
            Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User));
            _ = strategy.Release.TrySetResult();
            Assert.True(Assert.Single((await run.WaitAsync(Timeout, _ct)).Projects).Cancelled);
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DifferentFilterOrCoverageDoesNotShareExecution(bool differentFilter)
    {
        var (project, stamp, workspace) = CreateInputs();
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var first = Run(runner, project, stamp, new TestRunCallbacks(), _ct);
        try
        {
            await strategy.Started.Task.WaitAsync(Timeout, _ct);
            var second = Run(runner, project, stamp, new TestRunCallbacks { Lane = WorkLane.Interactive }, _ct,
                filter: differentFilter ? "Name=Example" : null, coverage: !differentFilter);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            Assert.Equal(2, scheduler.Snapshot.Items.Count(item => item.Kind == WorkKind.TestProject));
            _ = strategy.Release.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(Timeout, _ct);
            Assert.Equal(2, strategy.Calls);
            foreach (var result in results)
            {
                RunnerTemporaryDirectories.CleanUp(result.Projects);
            }
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task CancellingSharedQueueItemCancelsEveryRequester()
    {
        var (project, stamp, workspace) = CreateInputs();
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 1));
        var runner = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var first = Run(runner, project, stamp, new TestRunCallbacks(), _ct);
        try
        {
            await strategy.Started.Task.WaitAsync(Timeout, _ct);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Run(runner, project, stamp, new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                OnProjectStarted = _ => secondStarted.TrySetResult(),
            }, _ct);
            await secondStarted.Task.WaitAsync(Timeout, _ct);
            var item = Assert.Single(scheduler.Snapshot.Items, entry => entry.Kind == WorkKind.TestProject);
            Assert.True(await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User));
            var results = await Task.WhenAll(first, second).WaitAsync(Timeout, _ct);
            Assert.All(results, result => Assert.True(Assert.Single(result.Projects).Cancelled));
            Assert.Equal(1, strategy.Calls);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    private (string Project, WorkInputStamp Stamp, InPlaceWorkspace Workspace) CreateInputs()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var project = Path.Combine(source, "A.Tests.csproj");
        File.WriteAllText(project, "<Project />");
        var scope = SourceInputScope.ForDirectory(source);
        var stamp = new WorkInputStamp(scope, Assert.IsType<SourceFingerprint>(SourceFingerprinter.TryCompute(scope)), 0);
        return (project, stamp, new InPlaceWorkspace(new WorkspaceId(_root), _root,
            Path.Combine(_root, "App.slnx"), _root, 0));
    }

    private static Task<TestRunResult> Run(
        ScheduledTestRunnerService runner, string project, WorkInputStamp stamp, TestRunCallbacks callbacks,
        CancellationToken ct, string? filter = null, bool coverage = false) =>
        runner.RunTestsAsync(project, [project], filter, coverage, callbacks with
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        }, ct);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class ResultDirectoriesStrategy(IReadOnlyDictionary<string, string> directories) : ITestExecutionStrategy
    {
        public bool CanExecute(string projectPath) => true;

        public Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            onProgress?.Invoke([new TestSuite("Tests",
                [new TestResult("Tests.One", "One", TestStatus.Running, TimeSpan.Zero, null, null, null, null)],
                DateTimeOffset.UtcNow, TimeSpan.Zero)]);
            return Task.FromResult(new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false)
            {
                TemporaryDirectories = [directories[request.ProjectPath]],
            });
        }
    }

    private sealed class GatedStrategy(
        string? resultsDirectory = null, string? coverageReport = null, bool ignoreCancellation = false)
        : ITestExecutionStrategy
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _calls);
            onProgress?.Invoke([new TestSuite("A.Tests",
                [new TestResult("A.Tests.One", "One", TestStatus.Running, TimeSpan.Zero, null, null, null, null)],
                DateTimeOffset.UtcNow, TimeSpan.Zero)]);
            _ = Started.TrySetResult();
            if (ignoreCancellation)
            {
                await Release.Task;
            }
            else
            {
                await Release.Task.WaitAsync(ct);
            }
            return new ProjectTestResult(request.ProjectPath, [], null,
                coverageReport is null ? [] : [coverageReport], Crashed: false)
            {
                TemporaryDirectories = resultsDirectory is null ? [] : [resultsDirectory],
            };
        }
    }
}
