// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestRunnerServiceCapacityTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly List<string> _inputDirectories = [];

    public void Dispose()
    {
        foreach (var directory in _inputDirectories.Where(Directory.Exists))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private string CreateInputDirectory()
    {
        var directory = Directory.CreateTempSubdirectory("piston-scheduled-input-").FullName;
        _inputDirectories.Add(directory);
        return directory;
    }

    [Fact]
    public async Task DirectSolutionRun_ReportsProjectCompleted()
    {
        var strategy = new GatedStrategy();
        strategy.ReleaseDiscovery();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var completed = new List<ProjectTestResult>();

        var result = await sut.RunTestsAsync(
            "/w/App.slnx",
            testProjectPaths: null,
            filter: null,
            collectCoverage: false,
            new TestRunCallbacks { OnProjectCompleted = completed.Add },
            CancellationToken.None);

        var single = (completed).ShouldHaveSingleItem();
        (single.ProjectPath).ShouldBe("/w/App.slnx");
        _ = (result.Suites).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ScheduledDiscoverySharesCapacityWithExecution()
    {
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);

        await AssertExecutionWaitsForDiscoveryAsync(sut, strategy);
    }

    [Fact]
    public async Task EquivalentDiscoveryPromotesSharedWorkAndSurvivesOneRequesterCancelling()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered] };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var firstResults = new List<TestResult>();
        var secondResults = new List<TestResult>();
        var inputs = new Dictionary<string, WorkInputStamp> { [project] = stamp };
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(ct);
        var first = sut.DiscoverTestsAsync([project], null, (_, tests) => firstResults.AddRange(tests),
            new TestRunCallbacks { Automatic = true, Lane = WorkLane.Bulk, ProjectInputStamps = inputs },
            firstCancellation.Token);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            ((scheduler.Snapshot.Items).ShouldHaveSingleItem().State).ShouldBe(WorkState.Held);
            var second = sut.DiscoverTestsAsync([project], null, (_, tests) => secondResults.AddRange(tests),
                new TestRunCallbacks { Lane = WorkLane.Interactive, ProjectInputStamps = inputs }, ct);
            await strategy.DiscoveryStarted.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var item = (scheduler.Snapshot.Items).ShouldHaveSingleItem();
            (item.Lane).ShouldBe(WorkLane.Interactive);
            (item.State).ShouldBe(WorkState.Running);

            await firstCancellation.CancelAsync();
            await first.WaitAsync(ct);
            strategy.ReleaseDiscovery();
            await second.WaitAsync(ct);

            _ = (strategy.DiscoveryRequests).ShouldHaveSingleItem();
            (firstResults).ShouldBeEmpty();
            (secondResults).ShouldBe([discovered]);
        }
        finally
        {
            strategy.ReleaseDiscovery();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task SharedDiscoveryStreamsAndReplaysProgressAfterItsFirstRequesterLeaves()
    {
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var one = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var two = new TestResult("A.Tests.Two", "Two", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new StreamingDiscoveryStrategy([one, two]);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var firstSnapshots = new ConcurrentQueue<IReadOnlyList<TestResult>>();
        var secondSnapshots = new ConcurrentQueue<IReadOnlyList<TestResult>>();
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = sut.DiscoverTestsAsync([project], null, (_, tests) => firstSnapshots.Enqueue(tests),
            callbacks, firstCancellation.Token);
        try
        {
            await strategy.Started.Task.WaitAsync(_ct);
            var second = sut.DiscoverTestsAsync([project], null, (_, tests) => secondSnapshots.Enqueue(tests), callbacks, _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            strategy.Publish([one]);
            ((firstSnapshots).ShouldHaveSingleItem()).ShouldBe([one]);
            ((secondSnapshots).ShouldHaveSingleItem()).ShouldBe([one]);

            await firstCancellation.CancelAsync();
            await first.WaitAsync(_ct);
            strategy.Publish([one, two]);
            _ = (firstSnapshots).ShouldHaveSingleItem();
            (secondSnapshots.Last()).ShouldBe([one, two]);
            (second.IsCompleted).ShouldBeFalse();

            var third = sut.DiscoverTestsAsync([project], null, (projectPath, tests) =>
            {
                (tests).ShouldBe([one, two]);
                _ = replayed.TrySetResult();
                throw new InvalidOperationException("late callback");
            }, callbacks, _ct);
            await replayed.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
            _ = strategy.Release.TrySetResult();
            await second.WaitAsync(_ct);
            var error = await (() => third.WaitAsync(_ct)).ShouldThrowExactlyAsync<InvalidOperationException>();
            (error.Message).ShouldBe("late callback");
            (strategy.Calls).ShouldBe(1);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task WithdrawingExplicitDiscoveryDemandRestoresAutomaticPause()
    {
        var ct = _ct;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var inputs = new Dictionary<string, WorkInputStamp> { [project] = stamp };
        using var explicitCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scheduler.SetPaused(true);
        var automatic = sut.DiscoverTestsAsync([project], null, (_, _) => { },
            new TestRunCallbacks { Automatic = true, Lane = WorkLane.Bulk, ProjectInputStamps = inputs }, ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            var heldAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Changed += snapshot =>
            {
                if (snapshot.Items.Any(item => item.Kind == WorkKind.Discover && item.State == WorkState.Held))
                {
                    _ = heldAgain.TrySetResult();
                }
            };
            var explicitRun = sut.DiscoverTestsAsync([project], null, (_, _) => { },
                new TestRunCallbacks { Lane = WorkLane.Interactive, ProjectInputStamps = inputs },
                explicitCancellation.Token);
            await strategy.DiscoveryStarted.WaitAsync(ct);
            await explicitCancellation.CancelAsync();
            await explicitRun.WaitAsync(ct);
            await heldAgain.Task.WaitAsync(ct);

            var item = (scheduler.Snapshot.Items).ShouldHaveSingleItem();
            (item.Lane).ShouldBe(WorkLane.Bulk);
            (item.State).ShouldBe(WorkState.Held);
            (automatic.IsCompleted).ShouldBeFalse();

            scheduler.SetPaused(false);
            strategy.ReleaseDiscovery();
            await automatic.WaitAsync(ct);
        }
        finally
        {
            strategy.ReleaseDiscovery();
            scheduler.SetPaused(false);
        }
    }

    [Fact]
    public async Task DiscoveryWithDifferentFiltersDoesNotShareWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], "first", (_, _) => { }, callbacks, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        var second = sut.DiscoverTestsAsync([project], "second", (_, _) => { }, callbacks, ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            (scheduler.Snapshot.Items.Count(item => item.Kind == WorkKind.Discover)).ShouldBe(2);
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }
        await Task.WhenAll(first, second).WaitAsync(ct);
        (strategy.DiscoveryRequests.Count).ShouldBe(2);
    }

    [Fact]
    public async Task DiscoveryAfterResetDoesNotAttachToOldEpochWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered], IgnoreDiscoveryCancellation = true };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var oldResults = new List<TestResult>();
        var newResults = new List<TestResult>();
        var first = sut.DiscoverTestsAsync([project], null, (_, tests) => oldResults.AddRange(tests), callbacks, ct);
        try
        {
            await strategy.DiscoveryStarted.WaitAsync(ct);
            scheduler.Reset();
            await scheduler.SettledAsync().WaitAsync(ct);
            var second = sut.DiscoverTestsAsync([project], null, (_, tests) => newResults.AddRange(tests), callbacks, ct);
            await strategy.SecondDiscoveryStarted.WaitAsync(ct);
            strategy.ReleaseDiscovery();
            await Task.WhenAll(first, second).WaitAsync(ct);

            (oldResults).ShouldBeEmpty();
            (newResults).ShouldBe([discovered]);
            (strategy.DiscoveryRequests.Count).ShouldBe(2);
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }
    }

    [Fact]
    public async Task WithdrawingDiscoveryDuringSchedulerShutdownDoesNotThrow()
    {
        var ct = _ct;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var strategy = new GatedStrategy { IgnoreDiscoveryCancellation = true };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, firstCancellation.Token);
        try
        {
            await strategy.DiscoveryStarted.WaitAsync(ct);
            var second = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var stopping = scheduler.DisposeAsync().AsTask();

            await firstCancellation.CancelAsync();
            await first.WaitAsync(ct);
            strategy.ReleaseDiscovery();
            await Task.WhenAll(second, stopping).WaitAsync(ct);
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }
    }

    [Fact]
    public async Task DiscoveryCallbackFailureDoesNotFailAnotherRequester()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered] };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => throw new InvalidOperationException("callback"),
            callbacks, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        var results = new List<TestResult>();
        var second = sut.DiscoverTestsAsync([project], null, (_, tests) => results.AddRange(tests), callbacks, ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        strategy.ReleaseDiscovery();

        var error = await (() => first.WaitAsync(ct)).ShouldThrowExactlyAsync<InvalidOperationException>();
        await second.WaitAsync(ct);
        (error.Message).ShouldBe("callback");
        (results).ShouldBe([discovered]);
        _ = (strategy.DiscoveryRequests).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CancellingLastDiscoveryRequesterCancelsQueuedWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scheduler.SetPaused(true);
        var discovery = sut.DiscoverTestsAsync([project], null, (_, _) => { },
            new TestRunCallbacks
            {
                Automatic = true,
                ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
            }, request.Token);
        await scheduler.SettledAsync().WaitAsync(ct);
        await request.CancelAsync();
        await discovery.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);

        ((scheduler.Snapshot.Items).ShouldHaveSingleItem().State).ShouldBe(WorkState.Cancelled);
        (strategy.DiscoveryRequests).ShouldBeEmpty();
    }

    [Fact]
    public async Task CancellingSharedDiscoveryFromQueueCancelsEveryRequester()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        var second = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = (scheduler.Snapshot.Items).ShouldHaveSingleItem();
        (await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct)).ShouldBeTrue();

        var firstError = await (() => first.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledDiscoveryCancelledException>();
        var secondError = await (() => second.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledDiscoveryCancelledException>();
        (firstError.Projects).ShouldBe([project]);
        (secondError.Projects).ShouldBe([project]);
        _ = (strategy.DiscoveryRequests).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task QueueCancellationWinsAgainstConcurrentDiscoveryAttachment()
    {
        var ct = _ct;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var callbacks = new TestRunCallbacks
        {
            ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
        };
        var first = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
        using var releaseLoop = new ManualResetEventSlim();
        var blockedLoop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await strategy.DiscoveryStarted.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var item = (scheduler.Snapshot.Items).ShouldHaveSingleItem();
            var armed = 1;
            scheduler.Changed += snapshot =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    _ = blockedLoop.TrySetResult();
                    releaseLoop.Wait(ct);
                }
            };
            scheduler.Note(item.Id, "Hold scheduler for cancellation race.");
            await blockedLoop.Task.WaitAsync(ct);

            var cancellation = scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User);
            var second = sut.DiscoverTestsAsync([project], null, (_, _) => { }, callbacks, ct);
            releaseLoop.Set();

            (await cancellation.WaitAsync(ct)).ShouldBeTrue();
            _ = await (() => first.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledDiscoveryCancelledException>();
            _ = await (() => second.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledDiscoveryCancelledException>();
            _ = (strategy.DiscoveryRequests).ShouldHaveSingleItem();
        }
        finally
        {
            releaseLoop.Set();
            strategy.ReleaseDiscovery();
        }
    }

    [Fact]
    public async Task DiscoveryDoesNotPublishResultsWhenItsInputsChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var project = Path.Combine(root, "A.Tests.csproj");
        var file = Path.Combine(root, "Code.cs");
        File.WriteAllText(file, "class Before {}");
        var scope = SourceInputScope.ForDirectory(root);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 0);
        var discovered = new TestResult("A.Tests.One", "One", TestStatus.NotRun, TimeSpan.Zero, null, null, null, null);
        var strategy = new GatedStrategy { DiscoveredResults = [discovered], ReportPartialDiscovery = true };
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "App.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var results = new List<TestResult>();
        var discovery = sut.DiscoverTestsAsync([project], null, (_, tests) => results.AddRange(tests),
            new TestRunCallbacks { ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp } }, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        File.WriteAllText(file, "class After {}");
        strategy.ReleaseDiscovery();
        await discovery.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);

        (results).ShouldBeEmpty();
        ((scheduler.Snapshot.Items).ShouldHaveSingleItem().State).ShouldBe(WorkState.Superseded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingDiscoveryReportsOnlyTheCancelledProject(bool cancelRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var discovery = sut.DiscoverTestsAsync([@"C:\repo\A.csproj", @"C:\repo\B.csproj"], null, (_, _) => { }, ct);
        await strategy.DiscoveryStarted.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        string cancelled;
        try
        {
            var item = (scheduler.Snapshot.Items).Where(item => item.State == (cancelRunning ? WorkState.Running : WorkState.Ready)).ShouldHaveSingleItem();
            cancelled = (item.Project).ShouldBeOfType<string>();
            (await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct)).ShouldBeTrue();
        }
        finally
        {
            strategy.ReleaseDiscovery();
        }

        var error = await (() => discovery.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledDiscoveryCancelledException>();
        (error.Projects).ShouldBe([cancelled]);
        (strategy.DiscoveryRequests).Any(project => project != cancelled).ShouldBeTrue();
    }

    [Fact]
    public async Task ScheduledDiscoveryInheritsRunPriorityAndOrigin()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        scheduler.SetPaused(true);
        await scheduler.SettledAsync().WaitAsync(ct);
        var discovery = sut.DiscoverTestsAsync([@"C:\repo\A.csproj", @"C:\repo\B.csproj"], null, (_, _) => { },
            new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                Automatic = true,
                Origin = new WorkOrigin("FileChange", [@"C:\repo\A.cs"], "run-1"),
                FailedProjects = new HashSet<string>(StringComparer.Ordinal) { @"C:\repo\B.csproj" },
            }, ct);
        try
        {
            await scheduler.SettledAsync().WaitAsync(ct);
            var items = scheduler.Snapshot.Items.Where(item => item.Kind == WorkKind.Discover).ToArray();
            (items.Length).ShouldBe(2);
            foreach (var item in items)
{
    {
                (item.State).ShouldBe(WorkState.Held);
                (item.Lane).ShouldBe(WorkLane.Interactive);
                (item.Origin.RunId).ShouldBe("run-1");
                (item.Origin.Trigger).ShouldBe("FileChange");
                (item.Origin.ChangedFiles).ShouldBe([@"C:\repo\A.cs"]);
            }
};
            scheduler.SetPaused(false);
            await strategy.DiscoveryStarted.WaitAsync(ct);
            ((strategy.DiscoveryRequests).ShouldHaveSingleItem()).ShouldBe(@"C:\repo\B.csproj");
        }
        finally
        {
            strategy.ReleaseDiscovery();
            scheduler.SetPaused(false);
        }
        await discovery.WaitAsync(ct);
    }

    [Fact]
    public async Task ScheduledDiscoverySubmitsPreviouslyFailedProjectsFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var projects = new GatedDiscoveryProjects();
        var discovery = Task.Run(() => sut.DiscoverTestsAsync(projects, null, (_, _) => { },
            new TestRunCallbacks
            {
                FailedProjects = new HashSet<string>(StringComparer.Ordinal) { @"C:\repo\B.csproj" },
            }, ct), ct);

        try
        {
            await projects.EnumeratingSecond.Task.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.Discover).ShouldBeFalse();
            _ = projects.Release.TrySetResult();
            await strategy.DiscoveryStarted.WaitAsync(ct);
            ((strategy.DiscoveryRequests).ShouldHaveSingleItem()).ShouldBe(@"C:\repo\B.csproj");
        }
        finally
        {
            _ = projects.Release.TrySetResult();
            strategy.ReleaseDiscovery();
        }

        await discovery.WaitAsync(ct);
    }

    [Fact]
    public async Task ScheduledRunsExposeOneItemPerProject()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        var scope = SourceInputScope.ForDirectory(CreateInputDirectory());
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 9);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var origin = new WorkOrigin("FileChange", [@"C:\repo\A.cs"], "run-1");
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks
            {
                Lane = WorkLane.Interactive,
                Origin = origin,
                Attempt = 2,
                FailedProjects = new HashSet<string>(StringComparer.Ordinal) { @"C:\repo\B.csproj" },
                ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [@"C:\repo\B.csproj"] = stamp },
            }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        try
        {
            var items = scheduler.Snapshot.Items.Where(item => item.Kind == WorkKind.TestProject).ToArray();
            (items.Length).ShouldBe(2);
            ((items).Where(item => item.State == WorkState.Running).ShouldHaveSingleItem().Project).ShouldBe(@"C:\repo\B.csproj");
            _ = (items).Where(item => item.State != WorkState.Running).ShouldHaveSingleItem();
            ((items).Where(item => item.Project == @"C:\repo\B.csproj").ShouldHaveSingleItem().InputStamp).ShouldBe(stamp);
            ((items).Where(item => item.Project == @"C:\repo\A.csproj").ShouldHaveSingleItem().InputStamp).ShouldBeNull();
            foreach (var item in items)
{
    {
                (item.Lane).ShouldBe(WorkLane.Interactive);
                (item.Origin.RunId).ShouldBe("run-1");
                (item.Origin.Trigger).ShouldBe("FileChange");
                (item.Origin.ChangedFiles).ShouldBe([@"C:\repo\A.cs"]);
                (item.Attempt).ShouldBe(2);
            }
};
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        (result.Projects.Count).ShouldBe(2);
        (result.Projects.Select(project => project.ProjectPath)).ShouldBe([@"C:\repo\A.csproj", @"C:\repo\B.csproj"]);
        foreach (var project in result.Projects)
{
    (project.Crashed).ShouldBeFalse();
};
        foreach (var project in result.Projects)
{
    (project.Superseded).ShouldBeFalse();
};
    }

    [Fact]
    public async Task ConcurrentRequestsForSameProjectSerializeWithoutBlockingOtherProjects()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        _ = Directory.CreateDirectory(Path.Combine(root, "A"));
        var project = Path.Combine(root, "A", "A.csproj");
        var alias = Path.Combine(root, "A", "..", "A", "A.csproj");
        var other = Path.Combine(root, "B.csproj");
        var strategy = new ProjectBlockingStrategy(project, other);
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId(root), root, Path.Combine(root, "test.slnx"), root, 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        Task<TestRunResult> Run(string target) =>
            sut.RunTestsAsync(workspace.SolutionPath, [target], null, false, new TestRunCallbacks(), ct);

        var first = Run(project);
        await strategy.FirstStarted.Task.WaitAsync(ct);
        var same = Run(alias);
        var independent = Run(other);
        try
        {
            await strategy.OtherStarted.Task.WaitAsync(ct);
            await scheduler.SettledAsync().WaitAsync(ct);
            var blocked = (scheduler.Snapshot.Items).Where(item => item.Project == alias).ShouldHaveSingleItem();
            (blocked.State).ShouldBe(WorkState.WaitingForResource);
            (strategy.Requests.Count).ShouldBe(2);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        _ = await Task.WhenAll(first, same, independent).WaitAsync(ct);
        (strategy.Requests.Count).ShouldBe(3);
    }

    [Theory]
    [InlineData("unchanged", false, false)]
    [InlineData("changed", true, false)]
    [InlineData("unreadable", true, false)]
    [InlineData("changed", true, true)]
    public async Task ScheduledProjectRejectsChangedOrUnverifiableInputs(string change, bool superseded, bool mapping)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = CreateInputDirectory();
        var source = Path.Combine(directory, "Test.cs");
        await File.WriteAllTextAsync(source, "original", ct);
        var scope = SourceInputScope.ForDirectory(directory);
        var stamp = new WorkInputStamp(scope, (SourceFingerprinter.TryCompute(scope)).ShouldBeOfType<SourceFingerprint>(), 1);
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), directory, Path.Combine(directory, "test.slnx"), "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        const string project = @"C:\repo\A.csproj";
        ProjectTestResult? discarded = null;
        var kind = mapping ? WorkKind.MapCoverage : WorkKind.TestProject;
        var run = sut.RunTestsAsync(workspace.SolutionPath, [project], null, false,
            new TestRunCallbacks
            {
                Kind = kind,
                ProjectInputStamps = new Dictionary<string, WorkInputStamp> { [project] = stamp },
                OnDiscardedProjectResult = result => discarded = result,
            }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        try
        {
            if (change == "changed")
            {
                await File.WriteAllTextAsync(source, "changed", ct);
            }
            else if (change == "unreadable")
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        ((result.Projects).ShouldHaveSingleItem().Superseded).ShouldBe(superseded);
        (discarded is not null).ShouldBe(superseded);
        ((scheduler.Snapshot.Items).Where(item => item.Kind == kind).ShouldHaveSingleItem().State).ShouldBe(superseded ? WorkState.Superseded : WorkState.Done);
    }

    [Fact]
    public async Task StaleQueuedProjectIsSupersededBeforeExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var directoryA = CreateInputDirectory();
        var directoryB = CreateInputDirectory();
        var sourceB = Path.Combine(directoryB, "Test.cs");
        await File.WriteAllTextAsync(sourceB, "original", ct);
        var scopeA = SourceInputScope.ForDirectory(directoryA);
        var scopeB = SourceInputScope.ForDirectory(directoryB);
        const string projectA = @"C:\repo\A.csproj";
        const string projectB = @"C:\repo\B.csproj";
        var stamps = new Dictionary<string, WorkInputStamp>
        {
            [projectA] = new(scopeA, (SourceFingerprinter.TryCompute(scopeA)).ShouldBeOfType<SourceFingerprint>(), 1),
            [projectB] = new(scopeB, (SourceFingerprinter.TryCompute(scopeB)).ShouldBeOfType<SourceFingerprint>(), 1),
        };
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), directoryA, Path.Combine(directoryA, "test.slnx"), "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [projectA, projectB], null, false,
            new TestRunCallbacks { ProjectInputStamps = stamps }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        try
        {
            ((scheduler.Snapshot.Items).Where(item => item.Project == projectB).ShouldHaveSingleItem().State).ShouldBe(WorkState.Ready);
            await File.WriteAllTextAsync(sourceB, "changed", ct);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        ((result.Projects).Where(project => project.ProjectPath == projectA).ShouldHaveSingleItem().Superseded).ShouldBeFalse();
        ((result.Projects).Where(project => project.ProjectPath == projectB).ShouldHaveSingleItem().Superseded).ShouldBeTrue();
        (strategy.Requests).ShouldBe([projectA]);
    }

    [Fact]
    public async Task ChangedGenerationSupersedesUnstampedProjectBeforeExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateInputDirectory();
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler();
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), root, Path.Combine(root, "test.slnx"), "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        scheduler.InvalidateInputs(workspace, 2, [Path.Combine(root, "changed.cs")]);

        var run = await sut.RunTestsAsync(workspace.SolutionPath, [Path.Combine(root, "A.csproj")], null, false,
            new TestRunCallbacks { InputGeneration = 1 }, ct).WaitAsync(ct);

        ((run.Projects).ShouldHaveSingleItem().Superseded).ShouldBeTrue();
        (strategy.Requests).ShouldBeEmpty();
    }

    [Fact]
    public async Task CancellingScheduledProjectDoesNotProduceSuccessfulResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj"],
            null, false, new TestRunCallbacks(), ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = (scheduler.Snapshot.Items).Where(item => item.State == WorkState.Running).ShouldHaveSingleItem();
        scheduler.Cancel(item.Id, "Cancelled by user.");

        var result = await run.WaitAsync(ct);
        var project = (result.Projects).ShouldHaveSingleItem();
        (project.Cancelled).ShouldBeTrue();
        (project.Crashed).ShouldBeFalse();
        (project.Suites).ShouldBeEmpty();
        (result.RunnerError).ShouldBeNull();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task InterruptingOneProjectPreservesTheOtherProject(bool supersede, bool interruptRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var completed = new ConcurrentQueue<ProjectTestResult>();
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks { OnProjectCompleted = completed.Enqueue }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        string interrupted;
        try
        {
            var item = (scheduler.Snapshot.Items).Where(item => item.State == (interruptRunning ? WorkState.Running : WorkState.Ready)).ShouldHaveSingleItem();
            interrupted = (item.Project).ShouldBeOfType<string>();
            if (supersede)
            {
                scheduler.Supersede(item.Id);
            }
            else
            {
                (await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct)).ShouldBeTrue();
            }
            await scheduler.SettledAsync().WaitAsync(ct);
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        (result.RunnerError).ShouldBeNull();
        var discarded = (result.Projects).Where(project => project.ProjectPath == interrupted).ShouldHaveSingleItem();
        (discarded.Superseded).ShouldBe(supersede);
        (discarded.Cancelled).ShouldBe(!supersede);
        (discarded.Crashed).ShouldBeFalse();
        (discarded.Suites).ShouldBeEmpty();
        var unaffected = (result.Projects).Where(project => project.ProjectPath != interrupted).ShouldHaveSingleItem();
        (unaffected.Superseded).ShouldBeFalse();
        (unaffected.Cancelled).ShouldBeFalse();
        (unaffected.Crashed).ShouldBeFalse();
        (completed.Count).ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedProjectDiscardsLateRunnerArtifacts(bool supersede)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new CancelledResultStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        ProjectTestResult? abandoned = null;
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"], null, false,
            new TestRunCallbacks { OnDiscardedProjectResult = result => abandoned = result }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = (scheduler.Snapshot.Items).Where(item => item.State == WorkState.Running).ShouldHaveSingleItem();
        if (supersede)
        {
            scheduler.Supersede(item.Id);
        }
        else
        {
            (await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct)).ShouldBeTrue();
        }

        var result = await run.WaitAsync(ct);
        (abandoned).ShouldBeSameAs(strategy.Result);
        var project = (result.Projects).ShouldHaveSingleItem();
        (project.Superseded).ShouldBe(supersede);
        (project.Cancelled).ShouldBe(!supersede);
        (result.Suites).ShouldBeEmpty();
        (result.CoverageReportPaths).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingScheduledRetryLeavesOtherProjectsRunning(bool cancelRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks { Attempt = 1 }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        string cancelled;
        try
        {
            var item = (scheduler.Snapshot.Items).Where(item => item.State == (cancelRunning ? WorkState.Running : WorkState.Ready)).ShouldHaveSingleItem();
            cancelled = (item.Project).ShouldBeOfType<string>();
            (await scheduler.TryCancelAsync(item.Id).WaitAsync(ct)).ShouldBeTrue();
        }
        finally
        {
            _ = strategy.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        ((result.Projects).Where(project => project.ProjectPath == cancelled).ShouldHaveSingleItem().Cancelled).ShouldBeTrue();
        ((result.Projects).Where(project => project.ProjectPath != cancelled).ShouldHaveSingleItem().Cancelled).ShouldBeFalse();
    }

    [Fact]
    public async Task UserCancelledCoverageMappingIsNotReportedAsACrashedProject()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new BlockingStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"],
            "class", true, new TestRunCallbacks { Kind = WorkKind.MapCoverage, Lane = WorkLane.Background }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = (scheduler.Snapshot.Items).Where(item => item.State == WorkState.Running).ShouldHaveSingleItem();
        (await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct)).ShouldBeTrue();

        _ = await (() => run.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledMapCoverageCancelledException>();
    }

    [Fact]
    public async Task UserCancelledMappingPreservesLateRunnerArtifactsForCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new CancelledResultStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"],
            "class", true, new TestRunCallbacks { Kind = WorkKind.MapCoverage, Lane = WorkLane.Background }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = (scheduler.Snapshot.Items).Where(item => item.State == WorkState.Running).ShouldHaveSingleItem();
        (await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User).WaitAsync(ct)).ShouldBeTrue();

        var error = await (() => run.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledMapCoverageCancelledException>();
        (error.PartialResult).ShouldBeSameAs(strategy.Result);
    }

    [Fact]
    public async Task PreemptedMappingReleasesLateArtifactsBeforeRestarting()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new CancelledResultStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var abandoned = new TaskCompletionSource<ProjectTestResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"], "class", true,
            new TestRunCallbacks
            {
                Kind = WorkKind.MapCoverage,
                Lane = WorkLane.Background,
                OnDiscardedProjectResult = result => abandoned.TrySetResult(result),
                OnProjectInterrupted = project => interrupted.TrySetResult(project),
            }, ct);
        await strategy.Started.Task.WaitAsync(ct);
        await scheduler.SettledAsync().WaitAsync(ct);
        var item = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.MapCoverage).ShouldHaveSingleItem();
        try
        {
            var foreground = scheduler.Submit(new WorkRequest(WorkKind.Plan, WorkLane.Interactive, workspace,
                new DelegateWorkExecutor((_, _) => Task.CompletedTask)));
            ((await foreground.Completion.WaitAsync(ct)).State).ShouldBe(WorkState.Done);
            (await interrupted.Task.WaitAsync(ct)).ShouldBe(@"C:\repo\A.csproj");
            (await abandoned.Task.WaitAsync(ct)).ShouldBeSameAs(strategy.Result);
        }
        finally
        {
            _ = await scheduler.TryCancelAsync(item.Id, origin: WorkCancellationOrigin.User);
        }

        _ = await (() => run.WaitAsync(ct)).ShouldThrowExactlyAsync<ScheduledMapCoverageCancelledException>();
    }

    [Fact]
    public async Task FailedResourceReleaseDiscardsTheCompletedMappingResult()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(new GatedStrategy(), scheduler, workspace, new FailingReleaseGate());
        ProjectTestResult? discarded = null;
        var result = await sut.RunTestsAsync(workspace.SolutionPath, [@"C:\repo\A.csproj"], "class", true,
            new TestRunCallbacks
            {
                Kind = WorkKind.MapCoverage,
                Lane = WorkLane.Background,
                OnDiscardedProjectResult = project => discarded = project,
            }, ct).WaitAsync(ct);

        (discarded).ShouldNotBeNull();
        (discarded.ProjectPath).ShouldBe(@"C:\repo\A.csproj");
        ((result.Projects).ShouldHaveSingleItem().Crashed).ShouldBeTrue();
        (result.RunnerError).ShouldContain("Could not release external resources");
    }

    [Fact]
    public async Task ScheduledMachineResourceWaitLeavesWorkerFree()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new GatedStrategy();
        var resources = new BlockingResourceGate();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 1, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources);
        var run = sut.RunTestsAsync(@"C:\repo\test.slnx", [@"C:\repo\A.csproj", @"C:\repo\B.csproj"],
            null, false, new TestRunCallbacks(), ct);
        await resources.Waiting.Task.WaitAsync(ct);
        try
        {
            await strategy.ExecutionStarted.WaitAsync(ct);
            ((strategy.Requests).ShouldHaveSingleItem().ProjectPath).ShouldBe(@"C:\repo\B.csproj");
        }
        finally
        {
            _ = resources.Release.TrySetResult();
        }

        var result = await run.WaitAsync(ct);
        (result.Projects.Count).ShouldBe(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RunTestsAsync_ForwardsDiscoveryReuseToEveryRequest(int projects)
    {
        var strategy = new GatedStrategy();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(strategy, scheduler, workspace, resources: null);
        var targets = projects == 0 ? null : Enumerable.Range(0, projects).Select(index => $"/w/{index}.csproj").ToArray();

        _ = await sut.RunTestsAsync(
            "/w/App.slnx", targets, filter: "Name=Test", collectCoverage: true,
            new TestRunCallbacks { ReuseDiscovery = true }, TestContext.Current.CancellationToken);

        (strategy.Requests.Count).ShouldBe(Math.Max(1, projects));
        foreach (var request in strategy.Requests)
{
    (request.ReuseDiscovery).ShouldBeTrue();
};
    }

    [Fact]
    public async Task ScheduledProjectsIsolateExceptionsAndReportProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        var events = new ConcurrentQueue<string>();
        await using var scheduler = new EngineScheduler(new SchedulerOptions(workers: 2, expressSlots: 0));
        var workspace = new InPlaceWorkspace(new WorkspaceId("test"), @"C:\repo", @"C:\repo\test.slnx", "test", 0);
        var sut = new ScheduledTestRunnerService(new ReportingStrategy(), scheduler, workspace, resources: null);
        var result = await sut.RunTestsAsync(workspace.SolutionPath, ["bad.csproj", "good.csproj"], null, false,
            new TestRunCallbacks
            {
                OnProjectStarted = project => events.Enqueue($"start {project}"),
                OnProjectProgress = (project, _) => events.Enqueue($"progress {project}"),
                OnProjectCompleted = project => events.Enqueue($"done {project.ProjectPath}"),
            }, ct);

        var bad = (result.Projects).Where(project => project.ProjectPath == "bad.csproj").ShouldHaveSingleItem();
        (bad.Crashed).ShouldBeTrue();
        (bad.RunnerError).ShouldContain("project crash");
        ((result.Projects).Where(project => project.ProjectPath == "good.csproj").ShouldHaveSingleItem().Crashed).ShouldBeFalse();
        var observed = events.ToList();
        (observed).ShouldContain("start good.csproj");
        (observed).ShouldContain("progress good.csproj");
        (observed).ShouldContain("done good.csproj");
        (observed.IndexOf("start good.csproj") < observed.IndexOf("progress good.csproj")).ShouldBeTrue();
        (observed.IndexOf("progress good.csproj") < observed.IndexOf("done good.csproj")).ShouldBeTrue();
        (observed).ShouldContain("done bad.csproj");
    }

    private static async Task AssertExecutionWaitsForDiscoveryAsync(ITestRunnerService sut, GatedStrategy strategy)
    {
        var discovery = sut.DiscoverTestsAsync(["/w/A.csproj"], null, (_, _) => { }, CancellationToken.None);
        await strategy.DiscoveryStarted.WaitAsync(TimeSpan.FromSeconds(10));

        var run = sut.RunTestsAsync(
            "/w/App.slnx",
            ["/w/B.csproj"],
            filter: null,
            collectCoverage: false,
            new TestRunCallbacks(),
            CancellationToken.None);

        var early = await Task.WhenAny(strategy.ExecutionStarted, Task.Delay(TimeSpan.FromMilliseconds(200)));
        (early).ShouldNotBeSameAs(strategy.ExecutionStarted);

        strategy.ReleaseDiscovery();
        await discovery.WaitAsync(TimeSpan.FromSeconds(10));
        _ = await run.WaitAsync(TimeSpan.FromSeconds(10));

        (strategy.MaxConcurrency).ShouldBe(1);
    }

    private sealed class GatedDiscoveryProjects : IReadOnlyList<string>
    {
        public TaskCompletionSource EnumeratingSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count => 2;
        public string this[int index] => index switch
        {
            0 => @"C:\repo\A.csproj",
            1 => @"C:\repo\B.csproj",
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };

        public IEnumerator<string> GetEnumerator()
        {
            yield return this[0];
            _ = EnumeratingSecond.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            yield return this[1];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class BlockingStrategy : ITestExecutionStrategy
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Requests { get; } = new();

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            Requests.Enqueue(request.ProjectPath);
            _ = Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false);
        }
    }

    private sealed class ProjectBlockingStrategy(string first, string other) : ITestExecutionStrategy
    {
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OtherStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Requests { get; } = new();

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            Requests.Enqueue(request.ProjectPath);
            if (request.ProjectPath == first)
            {
                _ = FirstStarted.TrySetResult();
            }
            else if (request.ProjectPath == other)
            {
                _ = OtherStarted.TrySetResult();
            }

            await Release.Task.WaitAsync(ct);
            return new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false);
        }
    }

    private sealed class ReportingStrategy : ITestExecutionStrategy
    {
        public bool CanExecute(string projectPath) => true;

        public Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            if (request.ProjectPath == "bad.csproj")
            {
                throw new InvalidOperationException("project crash");
            }

            onProgress?.Invoke([new TestSuite("live", [], DateTimeOffset.UnixEpoch, TimeSpan.Zero)]);
            return Task.FromResult(new ProjectTestResult(request.ProjectPath, [], null, [], Crashed: false));
        }
    }

    private sealed class CancelledResultStrategy : ITestExecutionStrategy
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProjectTestResult Result { get; } = new(@"C:\repo\A.csproj", [], null, [], Crashed: false)
        {
            TemporaryDirectories = [@"C:\temp\piston-cancelled"],
        };

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct)
        {
            _ = Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                return Result;
            }

            throw new InvalidOperationException("The delay should only complete through cancellation.");
        }
    }

    private sealed class FailingReleaseGate : ITestResourceGate
    {
        public TestResourceNeeds Resolve(string projectPath) => TestResourceNeeds.None(projectPath);

        public Task<TestResourceLease> AcquireAsync(
            TestResourceNeeds needs, Action<TestResourceWait> onWaiting, CancellationToken ct) =>
            Task.FromResult(new TestResourceLease(needs, null, [], () => throw new InvalidOperationException("Release failed.")));
    }

    private sealed class BlockingResourceGate : ITestResourceGate
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TestResourceNeeds Resolve(string projectPath) => TestResourceNeeds.None(projectPath);

        public async Task<TestResourceLease> AcquireAsync(
            TestResourceNeeds needs, Action<TestResourceWait> onWaiting, CancellationToken ct)
        {
            if (needs.ProjectPath.EndsWith(@"A.csproj", StringComparison.Ordinal))
            {
                _ = Waiting.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }

            return TestResourceLease.Uncoordinated(needs);
        }
    }

    private sealed class StreamingDiscoveryStrategy(IReadOnlyList<TestResult> results) : ITestExecutionStrategy
    {
        private Action<IReadOnlyList<TestResult>>? _onPartial;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        public bool CanExecute(string projectPath) => true;

        public Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<IReadOnlyList<TestResult>> DiscoverAsync(
            string projectPath, string? filter, Action<IReadOnlyList<TestResult>>? onPartial, CancellationToken ct)
        {
            Calls++;
            _onPartial = onPartial;
            _ = Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return results;
        }

        public void Publish(IReadOnlyList<TestResult> tests) => _onPartial?.Invoke(tests);
    }

    private sealed class GatedStrategy : ITestExecutionStrategy
    {
        private readonly TaskCompletionSource _discoveryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondDiscoveryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _discoveryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _executionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _maxConcurrency;

        public Task DiscoveryStarted => _discoveryStarted.Task;

        public Task SecondDiscoveryStarted => _secondDiscoveryStarted.Task;

        public Task ExecutionStarted => _executionStarted.Task;

        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public ConcurrentQueue<ProjectTestRequest> Requests { get; } = new();
        public ConcurrentQueue<string> DiscoveryRequests { get; } = new();
        public IReadOnlyList<TestResult> DiscoveredResults { get; init; } = [];
        public bool ReportPartialDiscovery { get; init; }
        public bool IgnoreDiscoveryCancellation { get; init; }

        public void ReleaseDiscovery() => _discoveryGate.TrySetResult();

        public bool CanExecute(string projectPath) => true;

        public async Task<ProjectTestResult> ExecuteAsync(
            ProjectTestRequest request,
            Action<IReadOnlyList<TestSuite>>? onProgress,
            CancellationToken ct)
        {
            Enter();
            try
            {
                Requests.Enqueue(request);
                _ = _executionStarted.TrySetResult();
                await Task.Yield();
                var suite = new TestSuite(request.ProjectPath, [], DateTimeOffset.UtcNow, TimeSpan.Zero);
                return new ProjectTestResult(request.ProjectPath, [suite], null, [], Crashed: false);
            }
            finally
            {
                _ = Interlocked.Decrement(ref _active);
            }
        }

        public async Task<IReadOnlyList<TestResult>> DiscoverAsync(
            string projectPath,
            string? filter,
            Action<IReadOnlyList<TestResult>>? onPartial,
            CancellationToken ct)
        {
            Enter();
            try
            {
                DiscoveryRequests.Enqueue(projectPath);
                _ = _discoveryStarted.TrySetResult();
                if (DiscoveryRequests.Count > 1)
                {
                    _ = _secondDiscoveryStarted.TrySetResult();
                }
                await _discoveryGate.Task.WaitAsync(IgnoreDiscoveryCancellation ? CancellationToken.None : ct);
                if (ReportPartialDiscovery)
                {
                    onPartial?.Invoke(DiscoveredResults);
                }
                return DiscoveredResults;
            }
            finally
            {
                _ = Interlocked.Decrement(ref _active);
            }
        }

        private void Enter()
        {
            var active = Interlocked.Increment(ref _active);
            int seen;
            while (active > (seen = Volatile.Read(ref _maxConcurrency))
                && Interlocked.CompareExchange(ref _maxConcurrency, active, seen) != seen)
            {
            }
        }
    }
}
