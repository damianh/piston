// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorResourceWaitTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task WaitingProject_IsShownWaitingForResources_UntilItStarts_AndItsResourcesAreRecorded()
    {
        var projects = new[] { "/w/a.csproj", "/w/b.csproj" };
        var state = new PistonState();
        var runner = new WaitingRunner();
        var observed = new ConcurrentQueue<(ProjectRunStatus? Status, bool Waiting)>();
        state.StateChanged += () => observed.Enqueue((
            state.ProjectStatuses.TryGetValue("/w/a.csproj", out var s) ? s : null,
            state.ProjectResourceWaits.ContainsKey("/w/a.csproj")));
        using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new StubBuildService(), runner, new StubImpactAnalyzer(projects), state);

        await orchestrator.StartAsync("/w/App.slnx");
        await runner.Completed.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        await WaitForAsync(() => state.LastRun?.Projects.Count == 2);

        (observed).ShouldContain((ProjectRunStatus.WaitingForResources, true));
        (observed).ShouldContain((ProjectRunStatus.Pending, false));
        (observed).ShouldContain((ProjectRunStatus.Running, false));
        (state.ProjectResourceWaits).ShouldBeEmpty();
        var outcome = (state.LastRun!.Projects).Where(p => p.ProjectPath == "/w/a.csproj").ShouldHaveSingleItem();
        (outcome.Resources!.Needs.Keys).ShouldBe(["port:5432"]);
        (outcome.Resources.Wait!.State).ShouldBe(TestResourceWaitState.Acquired);
        ((state.LastRun.Projects).Where(p => p.ProjectPath == "/w/b.csproj").ShouldHaveSingleItem().Resources).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryWaits_AreReportedAndCleared_OnAcquisitionOrCancellation(bool cancelRetry)
    {
        var state = new PistonState();
        var runner = new WaitingRunner(failFirstAttempt: true, cancelRetry);
        var observed = new ConcurrentQueue<(ProjectRunStatus? Status, bool Waiting)>();
        state.StateChanged += () =>
        {
            if (state.RetryStatus is not null)
            {
                observed.Enqueue((
                    state.ProjectStatuses.TryGetValue("/w/a.csproj", out var status) ? status : null,
                    state.ProjectResourceWaits.ContainsKey("/w/a.csproj")));
            }
        };
        using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new StubBuildService(), runner, new StubImpactAnalyzer(["/w/a.csproj"]), state)
        {
            RetryFailedTests = 1,
        };

        await orchestrator.StartAsync("/w/App.slnx");
        await WaitForAsync(() => state.LastRun is not null && state.CurrentRun is null);

        (observed).ShouldContain((ProjectRunStatus.WaitingForResources, true));
        (state.ProjectResourceWaits).ShouldBeEmpty();
        (state.RetryStatus).ShouldBeNull();
        (state.ProjectStatuses.Values).Any(s => s == ProjectRunStatus.WaitingForResources).ShouldBeFalse();
        if (cancelRetry)
        {
            (state.LastRun!.Status).ShouldBe(TestRunStatus.Cancelled);
        }
        else
        {
            (observed).ShouldContain((ProjectRunStatus.Pending, false));
            (observed).ShouldContain((ProjectRunStatus.Running, false));
            var test = (state.LastRun!.Suites.SelectMany(s => s.Tests)).ShouldHaveSingleItem();
            (test.Status).ShouldBe(TestStatus.Passed);
            _ = (test.Attempts).ShouldHaveSingleItem();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OlderSecondaryWorkCannotRestoreStaleResourceState(bool activeOwner)
    {
        var state = new PistonState();
        if (activeOwner)
        {
            state.CurrentRun = Run("old", 1);
        }
        state.ProjectStatuses = new Dictionary<string, ProjectRunStatus> { ["old"] = ProjectRunStatus.Completed };
        var wait = new TestResourceWait(TestResourceWaitState.Waiting, ["port:5432"], false, [], 0, DateTimeOffset.UtcNow, null);
        using var secondary = new SecondaryResourceState(state);
        using var work = secondary.StartRun();
        work.Update("old", wait);
        (state.ProjectStatuses["old"]).ShouldBe(ProjectRunStatus.WaitingForResources);

        state.Update(snapshot => snapshot with
        {
            CurrentRun = activeOwner ? Run("new", 2) : null,
            SessionTimelineRevision = snapshot.SessionTimelineRevision + 1,
            ProjectStatuses = new Dictionary<string, ProjectRunStatus> { ["new"] = ProjectRunStatus.Running },
            ProjectResourceWaits = new Dictionary<string, TestResourceWait> { ["new"] = wait },
        });
        work.Update("old", null, ProjectRunStatus.Running);
        work.Dispose();
        secondary.Dispose();

        ((state.ProjectStatuses).ShouldHaveSingleItem().Value).ShouldBe(ProjectRunStatus.Running);
        ((state.ProjectStatuses).ShouldHaveSingleItem().Key).ShouldBe("new");
        ((state.ProjectResourceWaits).ShouldHaveSingleItem().Key).ShouldBe("new");
    }

    private static TestRunRecord Run(string id, long sequence) => new()
    {
        RunId = id,
        EngineInstanceId = "engine",
        Sequence = sequence,
        Trigger = TestRunTrigger.Forced,
        RequestedAt = DateTimeOffset.UnixEpoch,
    };

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue("timed out");
            await Task.Delay(20, _ct);
        }
    }

    private sealed class WaitingRunner(bool failFirstAttempt = false, bool cancelRetry = false) : ITestRunnerService
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completed => _completed.Task;

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, string? filter, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            Action<IReadOnlyList<TestSuite>>? onProgress, Action<ProjectTestResult>? onProjectCompleted, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<TestRunResult> RunTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
            TestRunCallbacks callbacks, CancellationToken ct)
        {
            var since = DateTimeOffset.UtcNow;
            var needs = new TestResourceNeeds("/w/a.csproj", ["port:5432"], false, ["declared"]);
            var blocker = new TestResourceBlocker("port:5432", TestResourceBlockerKind.Held, 42, "/other", "/other/a.csproj", since);
            callbacks.OnProjectWaiting?.Invoke(
                "/w/a.csproj", new TestResourceWait(TestResourceWaitState.Waiting, needs.Keys, false, [blocker], 0, since, null));
            await Task.Delay(50, ct);
            if (filter is not null && cancelRetry)
            {
                throw new OperationCanceledException(ct);
            }

            var results = new List<ProjectTestResult>();
            foreach (var path in testProjectPaths ?? [])
            {
                callbacks.OnProjectResourcesAcquired?.Invoke(path);
                await Task.Delay(20, ct);
                callbacks.OnProjectStarted?.Invoke(path);
                await Task.Delay(20, ct);
                var name = Path.GetFileNameWithoutExtension(path);
                var suite = new TestSuite(name,
                    [new TestResult(name + ".T", "T",
                        failFirstAttempt && filter is null ? TestStatus.Failed : TestStatus.Passed,
                        TimeSpan.Zero, null, null, null, null)],
                    DateTimeOffset.UtcNow, TimeSpan.Zero);
                var result = new ProjectTestResult(path, [suite], null, [], Crashed: false);
                if (path == "/w/a.csproj")
                {
                    result = result with
                    {
                        Resources = new TestProjectResources(needs,
                            new TestResourceWait(TestResourceWaitState.Acquired, needs.Keys, false, [], 0, since, DateTimeOffset.UtcNow),
                            []),
                    };
                }

                callbacks.OnProjectCompleted?.Invoke(result);
                results.Add(result);
            }

            _ = _completed.TrySetResult();
            return new TestRunResult([.. results.SelectMany(r => r.Suites)], null, []) { Projects = results };
        }

        public Task DiscoverTestsAsync(
            IReadOnlyList<string> testProjectPaths, string? filter,
            Action<string, IReadOnlyList<TestResult>> onDiscovered, CancellationToken ct) => Task.CompletedTask;
    }
}
