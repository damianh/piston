// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using Piston.Engine.Execution;
using Piston.Engine.History;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

/// <summary>
/// Deterministic tests for run-bound result provenance: run IDs, scope, filters, completion
/// state, duplicate identities and source-fingerprint freshness.
/// </summary>
public sealed class OrchestratorRunProvenanceTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private static readonly string[] Projects = ["/src/A.Tests/A.Tests.csproj", "/src/B.Tests/B.Tests.csproj"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-provenance-{Guid.NewGuid():N}");
    private readonly PistonState _state = new();
    private readonly StubFileWatcherService _watcher = new();
    private readonly ProvenanceBuildService _build = new();
    private readonly ProvenanceTestRunner _runner = new();
    private readonly ProvenanceImpactAnalyzer _impact = new(Projects);
    private readonly PistonOrchestrator _orchestrator;

    public OrchestratorRunProvenanceTests()
    {
        _ = Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "App.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { }");
        _orchestrator = new PistonOrchestrator(_watcher, _build, _runner, _impact, _state);
    }

    private string SolutionPath => Path.Combine(_root, "App.slnx");

    public void Dispose()
    {
        _orchestrator.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private async Task StartAndWaitForStartupRunAsync()
    {
        await _orchestrator.StartAsync(SolutionPath);
        await WaitForAsync(() => _state.LastRun is { Trigger: TestRunTrigger.Startup });
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met.");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task ProjectOutcomesRecordVerifiedClosureFingerprints()
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var projectFile = Path.Combine(projectDir, "A.Tests.csproj");
        var source = Path.Combine(projectDir, "Test.cs");
        File.WriteAllText(projectFile, "<Project />");
        File.WriteAllText(source, "class Test { }");
        var scope = SourceInputScope.ForProjectClosure(SolutionPath, [projectFile], []);
        _impact.ProjectClosureScope = project => project == Projects[0]
            ? (scope, null)
            : (null, "Unknown project inputs.");
        await StartAndWaitForStartupRunAsync();

        var run = await _orchestrator.RequestRunAsync();

        var stamped = (run!.Projects).Where(p => p.ProjectPath == Projects[0]).ShouldHaveSingleItem();
        (stamped.SourceBefore).ShouldNotBeNull();
        (stamped.SourceAfter).ShouldBe(stamped.SourceBefore);
        (stamped.Freshness).ShouldBe(ResultFreshness.Current);
        var unknown = (run.Projects).Where(p => p.ProjectPath == Projects[1]).ShouldHaveSingleItem();
        (unknown.SourceBefore).ShouldBeNull();
        (unknown.Freshness).ShouldBe(ResultFreshness.Unknown);
    }

    [Theory]
    [InlineData(true, ProjectRunStatus.Superseded)]
    [InlineData(false, ProjectRunStatus.Cancelled)]
    public async Task InterruptedProjectMakesFullRunIncompleteAndPreservesPriorResults(bool superseded, ProjectRunStatus expected)
    {
        await StartAndWaitForStartupRunAsync();
        var oldA = (_state.TestSuites).Where(suite => suite.ProjectId == TestProjectNames.ProjectId(_root, Projects[0])).ShouldHaveSingleItem();
        _ = (superseded ? _runner.SupersededProjects : _runner.CancelledProjects).Add(Projects[0]);

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Incomplete);
        ((run.Projects).Where(project => project.ProjectPath == Projects[0]).ShouldHaveSingleItem().Status).ShouldBe(expected);
        ((run.Projects).Where(project => project.ProjectPath == Projects[1]).ShouldHaveSingleItem().Status).ShouldBe(ProjectRunStatus.Completed);
        ((_state.TestSuites).Where(suite => suite.ProjectId == oldA.ProjectId).ShouldHaveSingleItem()).ShouldBe(oldA);
        (run.Suites).Any(suite => suite.ProjectId == TestProjectNames.ProjectId(_root, Projects[1])).ShouldBeTrue();
        (run.Suites).Any(suite => suite.ProjectId == oldA.ProjectId).ShouldBeFalse();
    }

    [Fact]
    public async Task ProjectOutcomesDoNotReportChangedClosureAsCurrent()
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var projectFile = Path.Combine(projectDir, "A.Tests.csproj");
        var source = Path.Combine(projectDir, "Test.cs");
        File.WriteAllText(projectFile, "<Project />");
        File.WriteAllText(source, "class Test { }");
        var scope = SourceInputScope.ForProjectClosure(SolutionPath, [projectFile], []);
        _impact.ProjectClosureScope = project => project == Projects[0]
            ? (scope, null)
            : (null, "Unknown project inputs.");
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () => File.WriteAllText(source, "class Changed { }");

        var run = await _orchestrator.RequestRunAsync();

        var project = (run!.Projects).Where(p => p.ProjectPath == Projects[0]).ShouldHaveSingleItem();
        (project.SourceBefore).ShouldNotBeNull();
        (project.SourceAfter).ShouldNotBeNull();
        (project.SourceAfter).ShouldNotBe(project.SourceBefore);
        (project.Freshness).ShouldBe(ResultFreshness.Stale);
    }

    [Fact]
    public async Task ProjectOutcomeIsUnknownWhenItsInputScopeChanges()
    {
        var firstDir = Directory.CreateDirectory(Path.Combine(_root, "A.Tests")).FullName;
        var secondDir = Directory.CreateDirectory(Path.Combine(_root, "Dependency")).FullName;
        var firstProject = Path.Combine(firstDir, "A.Tests.csproj");
        var secondProject = Path.Combine(secondDir, "Dependency.csproj");
        File.WriteAllText(firstProject, "<Project />");
        File.WriteAllText(secondProject, "<Project />");
        var initial = SourceInputScope.ForProjectClosure(SolutionPath, [firstProject], []);
        var changed = SourceInputScope.ForProjectClosure(SolutionPath, [firstProject, secondProject], []);
        _impact.ProjectClosureScope = project => project == Projects[0]
            ? (initial, null)
            : (null, "Unknown project inputs.");
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () => _impact.ProjectClosureScope = project => project == Projects[0]
            ? (changed, null)
            : (null, "Unknown project inputs.");

        var run = await _orchestrator.RequestRunAsync();

        var project = (run!.Projects).Where(p => p.ProjectPath == Projects[0]).ShouldHaveSingleItem();
        (project.SourceBefore).ShouldNotBeNull();
        (project.SourceAfter).ShouldBeNull();
        (project.Freshness).ShouldBe(ResultFreshness.Unknown);
    }

    [Fact]
    public async Task GraphScopeChangeDoesNotSupersedeUnstampedProjectsWithoutAnInputChange()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () => _impact.SourceScope = SourceInputScope.ForProjects(
            SolutionPath, [Path.Combine(_root, "A.Tests.csproj")], []);

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        foreach (var project in run.Projects)
{
    (project.Status).ShouldBe(ProjectRunStatus.Completed);
};
    }

    [Fact]
    public async Task UnreadableCapturedInputsSupersedeUnstampedProjects()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "Inputs")).FullName;
        var project = Path.Combine(directory, "Inputs.csproj");
        File.WriteAllText(project, "<Project />");
        _impact.SourceScope = SourceInputScope.ForProjects(SolutionPath, [project], []);
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () => Directory.Delete(directory, recursive: true);

        var run = await _orchestrator.RequestRunAsync();

        (run!.SourceBefore).ShouldNotBeNull();
        (run.SourceAfter).ShouldBeNull();
        (run.Status).ShouldBe(TestRunStatus.Incomplete);
        foreach (var outcome in run.Projects)
{
    (outcome.Status).ShouldBe(ProjectRunStatus.Superseded);
};
        (run.Suites).ShouldBeEmpty();
    }

    [Fact]
    public async Task ActiveRunPublication_NotifiesBeforeGraphInitializationCompletes()
    {
        var releaseGraph = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _impact.Initialization = releaseGraph.Task;
        TestRunRecord? notified = null;
        _state.StateChanged += () => notified = _state.CurrentRun;
        try
        {
            await _orchestrator.StartAsync(SolutionPath);
            (notified).ShouldNotBeNull();
            (notified.Status).ShouldBe(TestRunStatus.Running);
            (notified.Context).ShouldBeNull();
            (_state.LastRun).ShouldBeNull();
        }
        finally
        {
            _ = releaseGraph.TrySetResult();
            await WaitForAsync(() => _state.LastRun is not null);
        }
    }

    [Fact]
    public async Task FailedActiveRunNotificationDoesNotBlockLaterRuns()
    {
        await StartAndWaitForStartupRunAsync();
        void FailNotification() => throw new InvalidOperationException("Notification failed.");
        _state.StateChanged += FailNotification;
        try
        {
            var error = await (() => _orchestrator.RequestRunAsync()).ShouldThrowExactlyAsync<InvalidOperationException>();
            (error.Message).ShouldBe("Notification failed.");
        }
        finally
        {
            _state.StateChanged -= FailNotification;
        }

        var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (run!.Status).ShouldBe(TestRunStatus.Completed);
    }

    [Fact]
    public async Task RunContext_RecordsBuildAndMixedRunnerWorkingDirectories()
    {
        _ = _impact.MtpProjects.Add(Projects[1]);
        await StartAndWaitForStartupRunAsync();

        var run = await _orchestrator.RequestRunAsync();

        (run!.Context!.WorkingDirectory).ShouldBe(_root);
        (run.Context.TestWorkingDirectories![Projects[0]]).ShouldBe(TestProcessRunner.WorkingDirectoryFor(Projects[0]) ?? Environment.CurrentDirectory);
        (run.Context.TestWorkingDirectories[Projects[1]]).ShouldBe(_root);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("blocker")]
    [InlineData("empty-solution")]
    [InlineData("empty-project")]
    [InlineData("invalid-solution")]
    [InlineData("invalid-project")]
    public async Task Structurally_invalid_saved_results_do_not_reach_startup_notifications(string corruption)
    {
        var savedSuite = new TestSuite("A.Tests",
            [new TestResult("A.Tests.Test1", "Test1", TestStatus.Passed, TimeSpan.Zero, null, null, null, null)],
            DateTimeOffset.UtcNow, TimeSpan.Zero);
        var savedRun = new TestRunRecord
        {
            RunId = "saved-run",
            EngineInstanceId = "saved-engine",
            Sequence = 1,
            Trigger = TestRunTrigger.Startup,
            RequestedAt = DateTimeOffset.UtcNow,
            Context = new TestRunContext(
                SolutionPath, [Projects[0]], null, null, null, null, false,
                "Debug", null, ".NET", "OS", _root),
            Suites = [savedSuite],
            Projects =
            [
                new(Projects[0], ProjectRunStatus.Completed, 1)
                {
                    Resources = new(TestResourceNeeds.None(Projects[0]),
                        new TestResourceWait(TestResourceWaitState.Acquired, [], false,
                            [new("database", TestResourceBlockerKind.Held, 1, null, null, DateTimeOffset.UtcNow)],
                            0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), []),
                },
            ],
        };
        using (var writer = new SavedResultsStore(SolutionPath, _ => { }))
        {
            writer.Schedule(new SavedResultsSnapshot(
                DateTimeOffset.UtcNow, null, null, null, null, [savedSuite], savedRun));
        }

        var filePath = Path.Combine(_root, ".piston", "App.results.json");
        var json = JsonNode.Parse(File.ReadAllText(filePath))!;
        if (corruption == "blocker")
        {
            json["LastRun"]!["Projects"]![0]!["Resources"]!["Wait"]!["BlockedBy"]![0] = null;
        }
        else if (corruption == "test")
        {
            json["TestSuites"]![0]!["Tests"]![0] = null;
        }
        else if (corruption.EndsWith("solution", StringComparison.Ordinal))
        {
            json["LastRun"]!["Context"]!["SolutionPath"] = corruption == "empty-solution" ? "" : "\0";
        }
        else
        {
            json["LastRun"]!["Context"]!["TestProjects"]![0] = corruption == "empty-project" ? "" : "\0";
        }
        File.WriteAllText(filePath, json.ToJsonString());
        using var store = new SavedResultsStore(SolutionPath, _ => { });
        _orchestrator.ResultsStore = store;
        _state.StateChanged += () =>
        {
            (_state.LastRun?.Restored ?? false).ShouldBeFalse();
            foreach (var result in _state.TestSuites.SelectMany(s => s.Tests))
            {
                _ = result.FullyQualifiedName.Length;
            }
            foreach (var project in _state.LastRun?.Projects ?? [])
            {
                foreach (var blocker in project.Resources?.Wait?.BlockedBy ?? [])
                {
                    _ = blocker.Resource.Length;
                }
            }
        };

        await StartAndWaitForStartupRunAsync();

        (_state.LastRun!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.TestSuites).Any(suite => suite.Restored).ShouldBeFalse();
    }

    [Fact]
    public async Task ClearResults_waits_for_snapshot_capture_and_discards_the_pending_save()
    {
        await StartAndWaitForStartupRunAsync();
        using var store = new SavedResultsStore(SolutionPath, _ => { })
        {
            SaveDelay = Timeout.InfiniteTimeSpan,
        };
        _orchestrator.ResultsStore = store;
        var capturing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCapture = new ManualResetEventSlim();
        var runRecordsLock = (Lock)typeof(PistonOrchestrator)
            .GetField("_runRecordsLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(_orchestrator)!;
        _state.TestSuites = new SnapshotCaptureSuites(_state.TestSuites, () =>
        {
            capturing.SetResult();
            (runRecordsLock.IsHeldByCurrentThread).ShouldBeTrue("Snapshot capture must share ClearResults' run-record lock.");
            (releaseCapture.Wait(TimeSpan.FromSeconds(10), _ct)).ShouldBeTrue();
        });
        _build.Fail = true;
        var completion = Task.Run(() => _orchestrator.RequestRunAsync(), _ct);
        Task? clear = null;
        try
        {
            await capturing.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var clearing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            clear = Task.Run(() =>
            {
                clearing.SetResult();
                _orchestrator.ClearResults(_root);
            }, _ct);
            await clearing.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);

            (await Task.WhenAny(clear, Task.Delay(TimeSpan.FromMilliseconds(200), _ct))).ShouldNotBeSameAs(clear);
        }
        finally
        {
            releaseCapture.Set();
            _ = await completion.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            if (clear is not null)
            {
                await clear.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            }
        }

        store.Dispose();
        (_state.TestSuites).ShouldBeEmpty();
        (store.TryLoad()).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearResults_serializes_with_artifact_retention_and_retry_publication(bool pauseDuringRetry)
    {
        await StartAndWaitForStartupRunAsync();
        _orchestrator.ArtifactStore = new TestArtifactStore(_root);
        _orchestrator.RetryFailedTests = pauseDuringRetry ? 1 : 0;
        _runner.FailingTest = "A.Tests.Test1";
        _runner.FailuresRemaining = 1;
        var firstDirectory = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var secondDirectory = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var first = Path.Combine(firstDirectory, "report.txt");
        var second = Path.Combine(secondDirectory, "report.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var pauseCount = 0;
        void Pause()
        {
            if (Interlocked.Increment(ref pauseCount) != 1)
            {
                return;
            }

            paused.SetResult();
            (release.Wait(TimeSpan.FromSeconds(10), _ct)).ShouldBeTrue();
        }

        _runner.Attachments = _ => new PausingAttachments(
            [new TestAttachment(first), new TestAttachment(second)], pauseDuringRetry ? null : Pause);
        if (pauseDuringRetry)
        {
            _runner.DuringRun = () =>
            {
                if (_runner.LastFilter is not null)
                {
                    Pause();
                }
            };
        }

        var completion = Task.Run(() => _orchestrator.RequestRunAsync(), _ct);
        Task? clear = null;
        try
        {
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (Directory.EnumerateFiles(Path.Combine(_root, ".piston", "artifacts"), "*", SearchOption.AllDirectories)).Any(file => File.ReadAllText(file) == "first").ShouldBeTrue();
            var clearing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            clear = Task.Run(() =>
            {
                clearing.SetResult();
                _orchestrator.ClearResults(_root);
            }, _ct);
            await clearing.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (await Task.WhenAny(clear, Task.Delay(200, _ct))).ShouldNotBeSameAs(clear);
        }
        finally
        {
            _runner.Attachments = _ => [new TestAttachment(first), new TestAttachment(second)];
            release.Set();
            _ = await completion.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            if (clear is not null)
            {
                await clear.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            }
        }

        (_state.TestSuites).ShouldBeEmpty();
        (Directory.Exists(Path.Combine(_root, ".piston", "artifacts"))).ShouldBeFalse();
        var run = _state.LastRun!;
        ((run.Tests).Where(test => test.FullyQualifiedName == "A.Tests.Test1").ShouldHaveSingleItem().Status).ShouldBe(pauseDuringRetry ? TestStatus.Passed : TestStatus.Failed);
        var attachments = run.Tests.SelectMany(test => test.Attachments).ToList();
        (attachments).ShouldNotBeEmpty();
        (attachments.Select(attachment => attachment.Index).Distinct().Count()).ShouldBe(attachments.Count);
        foreach (var attachment in _state.RecentRuns.SelectMany(record => record.Tests).SelectMany(test => test.Attachments))
{
    {
            (attachment.Retained).ShouldBeFalse();
            (attachment.Path).ShouldBeNull();
            (attachment.NotRetainedReason).Contains("cleared", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
        }
};

        _runner.DuringRun = null;
        var later = await _orchestrator.RequestRunAsync();
        foreach (var attachment in later!.Tests.SelectMany(test => test.Attachments))
{
    {
            (attachment.Retained).ShouldBeTrue();
            (File.ReadAllText(_orchestrator.ArtifactStore.Resolve(attachment)!)).ShouldBe(File.ReadAllText(attachment.OriginalPath!));
        }
};
    }

    private sealed class PausingAttachments(IReadOnlyList<TestAttachment> attachments, Action? pause) : IReadOnlyList<TestAttachment>
    {
        public int Count => attachments.Count;
        public TestAttachment this[int index] => attachments[index];
        public IEnumerator<TestAttachment> GetEnumerator()
        {
            yield return attachments[0];
            pause?.Invoke();
            yield return attachments[1];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class SnapshotCaptureSuites(IReadOnlyList<TestSuite> suites, Action onEnumerate) : IReadOnlyList<TestSuite>
    {
        public int Count => suites.Count;
        public TestSuite this[int index] => suites[index];

        public IEnumerator<TestSuite> GetEnumerator()
        {
            onEnumerate();
            return suites.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task Selective_run_after_failed_startup_does_not_count_restored_tests_as_verified()
    {
        using (var writer = new SavedResultsStore(SolutionPath, _ => { }))
        {
            var suites = Projects.Select(project =>
            {
                var name = Path.GetFileNameWithoutExtension(project);
                return new TestSuite(name,
                    [new TestResult($"{name}.Test1", "Test1", TestStatus.Passed, TimeSpan.Zero, null, null, null, null)],
                    DateTimeOffset.UtcNow, TimeSpan.Zero)
                {
                    ProjectId = TestProjectNames.ProjectId(_root, project),
                };
            }).ToList();
            writer.Schedule(new SavedResultsSnapshot(
                DateTimeOffset.UtcNow, null, null, null, null, suites, null));
        }

        using var store = new SavedResultsStore(SolutionPath, _ => { });
        _orchestrator.ResultsStore = store;
        _build.Fail = true;
        await StartAndWaitForStartupRunAsync();

        (_state.LastRun!.Status).ShouldBe(TestRunStatus.BuildFailed);
        foreach (var suite in _state.TestSuites)
{
    (suite.Restored).ShouldBeTrue();
};
        (_state.VerifiedSinceChangeCount).ShouldBe(0);
        (_state.LastFileChangeTime).ShouldBeNull();

        _build.Fail = false;
        var run = await _orchestrator.RunSelectedAsync(new TestSelection([TestProjectNames.ProjectId(_root, Projects[0])]));

        (run.Status).ShouldBe(TestRunStatus.Completed);
        ((_state.TestSuites).Where(suite => suite.Name == "A.Tests").ShouldHaveSingleItem().Restored).ShouldBeFalse();
        ((_state.TestSuites).Where(suite => suite.Name == "B.Tests").ShouldHaveSingleItem().Restored).ShouldBeTrue();
        (_state.VerifiedSinceChangeCount).ShouldBe(1);
        (_state.LastFileChangeTime).ShouldBeNull();
    }

    [Fact]
    public async Task Restored_results_are_unknown_until_startup_run_replaces_them()
    {
        var savedStore = new SavedResultsStore(SolutionPath, _ => { });
        savedStore.Schedule(new SavedResultsSnapshot(
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(2),
            new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.FromMilliseconds(1)),
            [new TestSuite("A.Tests",
                [new TestResult("A.Tests.Test1", "Test1", TestStatus.Failed, TimeSpan.FromMilliseconds(2), null, "failed before restart", null, null)],
                DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(2))
            {
                ProjectId = TestProjectNames.ProjectId(_root, Projects[0]),
            }],
            new TestRunRecord
            {
                RunId = "previous-run",
                EngineInstanceId = "previous-engine",
                Sequence = 7,
                Trigger = TestRunTrigger.Startup,
                Status = TestRunStatus.Completed,
                Freshness = ResultFreshness.Current,
                RequestedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Suites = [new TestSuite("A.Tests",
                    [new TestResult("A.Tests.Test1", "Test1", TestStatus.Failed, TimeSpan.FromMilliseconds(2), null, "failed before restart", null, null)],
                    DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(2))
                {
                    ProjectId = TestProjectNames.ProjectId(_root, Projects[0]),
                }],
            }));
        savedStore.Dispose();

        using var store = new SavedResultsStore(SolutionPath, _ => { });
        _orchestrator.ResultsStore = store;
        var releaseGraph = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _impact.Initialization = releaseGraph.Task;
        try
        {
            await _orchestrator.StartAsync(SolutionPath);

            (_state.LastRun!.Restored).ShouldBeTrue();
            (_state.LastRun.Sequence).ShouldBe(0);
            (_state.LastRun.Freshness).ShouldBe(ResultFreshness.Unknown);
            (_state.LastRun.IsCurrentFullResult).ShouldBeFalse();
            ((_state.TestSuites).ShouldHaveSingleItem().Restored).ShouldBeTrue();
            (_state.FindRun("previous-run")!.RunId).ShouldBe("previous-run");

            _ = releaseGraph.TrySetResult();
            await WaitForAsync(() => _state.LastRun is { RunId: not "previous-run", Status: TestRunStatus.Completed });

            (_state.LastRun!.Restored).ShouldBeFalse();
            (_state.LastRun.Freshness).ShouldBe(ResultFreshness.Current);
            (_state.LastRun.Sequence).ShouldBe(1);
            (_state.LastRun.FixedTests).Any(result => result.Key == "A.Tests.Test1").ShouldBeTrue();
            (_state.TestSuites).Any(suite => suite.Restored).ShouldBeFalse();
        }
        finally
        {
            _ = releaseGraph.TrySetResult();
        }
    }

    [Fact]
    public async Task CancelledRun_CapturesPostRunFingerprintAndNotifiesTerminalState()
    {
        await StartAndWaitForStartupRunAsync();
        TestRunRecord? terminal = null;
        _state.StateChanged += () =>
        {
            if (_state.CurrentRun is null)
            {
                terminal = _state.LastRun;
            }
        };
        _runner.DuringRun = () =>
        {
            File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Changed { }");
            throw new OperationCanceledException();
        };

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Cancelled);
        (run.Freshness).ShouldBe(ResultFreshness.Stale);
        (run.SourceAfter).ShouldBe(SourceFingerprinter.Compute(_root));
        (terminal).ShouldBeSameAs(run);
    }

    [Fact]
    public async Task FaultedRun_CapturesPostRunFingerprintAndNotifiesTerminalState()
    {
        await StartAndWaitForStartupRunAsync();
        TestRunRecord? terminal = null;
        _state.StateChanged += () =>
        {
            if (_state.CurrentRun is null)
            {
                terminal = _state.LastRun;
            }
        };
        _runner.DuringRun = () => throw new InvalidOperationException("runner fault");

        _ = await (() => _orchestrator.RequestRunAsync()).ShouldThrowExactlyAsync<InvalidOperationException>();

        (terminal!.Status).ShouldBe(TestRunStatus.Faulted);
        (terminal.SourceAfter).ShouldBe(SourceFingerprinter.Compute(_root));
        (terminal.IsCurrentFullResult).ShouldBeFalse();
    }

    [Fact]
    public async Task ForcedFullRun_IsCompleteCurrentAndBoundToSourceFingerprint()
    {
        await StartAndWaitForStartupRunAsync();

        var run = await _orchestrator.RequestRunAsync();

        (run).ShouldNotBeNull();
        (run.Trigger).ShouldBe(TestRunTrigger.Forced);
        (run.Status).ShouldBe(TestRunStatus.Completed);
        (run.Scope).ShouldBe(TestRunScope.Full);
        (run.IsFiltered).ShouldBeFalse();
        (run.Freshness).ShouldBe(ResultFreshness.Current);
        (run.IsCurrentFullResult).ShouldBeTrue();
        (run.SourceBefore).ShouldBe(SourceFingerprinter.Compute(_root));
        (run.SourceAfter).ShouldBe(run.SourceBefore);
        (run.Context!.TestProjects).ShouldBe(Projects);
        (run.Tests.Select(t => t.FullyQualifiedName).Order()).ShouldBe(["A.Tests.Test1", "B.Tests.Test1"]);
        foreach (var s in run.Suites)
{
    (s.RunId).ShouldBe(run.RunId);
};
        foreach (var p in run.Projects)
{
    (p.Status).ShouldBe(ProjectRunStatus.Completed);
};
        (_state.LastRun).ShouldBeSameAs(run);
        (_state.CurrentRun).ShouldBeNull();
    }

    [Fact]
    public async Task SourceMutatedDuringTestExecution_IsStaleAndNotCurrent()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int x; }");

        var run = await _orchestrator.RequestRunAsync();

        (run).ShouldNotBeNull();
        (run.Status).ShouldBe(TestRunStatus.Incomplete);
        (run.Freshness).ShouldBe(ResultFreshness.Stale);
        foreach (var project in run.Projects)
{
    (project.Status).ShouldBe(ProjectRunStatus.Superseded);
};
        (run.SourceAfter).ShouldNotBe(run.SourceBefore);
        (run.SourceAfter).ShouldBe(SourceFingerprinter.Compute(_root));
        (run.IsCurrentFullResult).ShouldBeFalse();
    }

    [Fact]
    public async Task StartupRun_FingerprintsTheScopeOfTheGraphItWaitsFor()
    {
        var scope = CreateProjectScope();
        var releaseGraph = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _impact.Initialization = releaseGraph.Task;

        await _orchestrator.StartAsync(SolutionPath);
        _impact.SourceScope = scope;
        releaseGraph.SetResult();
        await WaitForAsync(() => _state.LastRun is { Trigger: TestRunTrigger.Startup });

        var run = _state.LastRun!;
        (run.Freshness).ShouldBe(ResultFreshness.Current);
        (run.SourceBefore).ShouldBe(SourceFingerprinter.Compute(scope));
        (run.SourceAfter).ShouldBe(run.SourceBefore);
    }

    [Fact]
    public async Task ScopeNarrowedDuringRun_IsCurrentAndReportsTheNewScope()
    {
        await StartAndWaitForStartupRunAsync();
        var scope = CreateProjectScope();
        _runner.DuringRun = () => _impact.SourceScope = scope;

        var run = await _orchestrator.RequestRunAsync();

        (run!.Freshness).ShouldBe(ResultFreshness.Current);
        (run.SourceBefore).ShouldBe(SourceFingerprinter.Compute(_root));
        (run.SourceAfter).ShouldBe(SourceFingerprinter.Compute(scope));
    }

    [Fact]
    public async Task ScopeWidenedDuringRun_IsStale()
    {
        var scope = CreateProjectScope();
        _impact.SourceScope = scope;
        await StartAndWaitForStartupRunAsync();
        var shared = Path.Combine(_root, "Shared", "Shared.props");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
        File.WriteAllText(shared, "<Project />");
        var widened = SourceInputScope.ForProjects(SolutionPath, [Path.Combine(_root, "A", "A.csproj")], [shared]);
        _runner.DuringRun = () => _impact.SourceScope = widened;

        var run = await _orchestrator.RequestRunAsync();

        (run!.Freshness).ShouldBe(ResultFreshness.Stale);
        (run.SourceAfter).ShouldBe(SourceFingerprinter.Compute(widened));
    }

    [Fact]
    public async Task ScopeWidenedDuringRun_ByAnInputDeletedBeforeTheScan_IsStale()
    {
        var scope = CreateProjectScope();
        _impact.SourceScope = scope;
        await StartAndWaitForStartupRunAsync();
        var shared = Path.Combine(_root, "Shared", "Shared.props");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
        File.WriteAllText(shared, "<Project />");
        var widened = SourceInputScope.ForProjects(SolutionPath, [Path.Combine(_root, "A", "A.csproj")], [shared]);
        _runner.DuringRun = () =>
        {
            _impact.SourceScope = widened;
            File.Delete(shared);
        };

        var run = await _orchestrator.RequestRunAsync();

        (run.SourceAfter).ShouldBe(run!.SourceBefore);
        (run.Freshness).ShouldBe(ResultFreshness.Stale);
        (run.FreshnessReason).ShouldBe("Source inputs changed during the run.");
    }

    [Fact]
    public async Task ScopeChangedByAnEditBeforeTheRun_IsCurrent()
    {
        var project = Path.Combine(_root, "A", "A.csproj");
        _ = CreateProjectScope();
        var globbed = Path.Combine(_root, "A", "Gone.cs");
        File.WriteAllText(globbed, "class Gone { }");
        _impact.SourceScope = SourceInputScope.ForProjects(SolutionPath, [project], [globbed]);
        await StartAndWaitForStartupRunAsync();
        File.Delete(globbed);
        var refreshed = SourceInputScope.ForProjects(SolutionPath, [project], []);
        _impact.OnAnalyzeFullRun = () => _impact.SourceScope = refreshed;

        var run = await _orchestrator.RequestRunAsync();

        (run!.Freshness).ShouldBe(ResultFreshness.Current);
        (run.SourceBefore).ShouldBe(SourceFingerprinter.Compute(refreshed));
    }

    private SourceInputScope CreateProjectScope()
    {
        var project = Path.Combine(_root, "A", "A.csproj");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        return SourceInputScope.ForProjects(SolutionPath, [project], []);
    }

    [Fact]
    public async Task WatcherChangeDuringRun_CancelsAndMarksStaleEvenIfContentIsRestored()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            _watcher.TriggerChange(new FileChangeBatch(
                [new FileChangeEvent(Path.Combine(_root, "Code.cs"), WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        };

        var run = await _orchestrator.RequestRunAsync();

        (run).ShouldNotBeNull();
        (run.Status).ShouldBe(TestRunStatus.Cancelled);
        (run.Freshness).ShouldBe(ResultFreshness.Stale);
        (run.SourceChangeObserved).ShouldBeTrue();
        (run.IsCurrentFullResult).ShouldBeFalse();
    }

    [Fact]
    public async Task SelectiveRun_CannotSatisfyFullScope_AndDoesNotReplaceRunProvenance()
    {
        await StartAndWaitForStartupRunAsync();
        var full = await _orchestrator.RequestRunAsync();

        _watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(Path.Combine(_root, "Code.cs"), WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        await WaitForAsync(() => _state.LastRun is { Trigger: TestRunTrigger.FileChange });
        var selective = _state.LastRun!;

        (selective.Status).ShouldBe(TestRunStatus.Completed);
        (selective.Scope).ShouldBe(TestRunScope.Selective);
        (selective.IsFullScope).ShouldBeFalse();
        (selective.IsCurrentFullResult).ShouldBeFalse();
        (selective.Tests.Select(t => t.FullyQualifiedName)).ShouldBe(["A.Tests.Test1"]);

        // The aggregate still shows both projects, but each suite is attributed to the run that produced it.
        (_state.TestSuites.Count).ShouldBe(2);
        (_state.TestSuites).Any(s => s.RunId == full!.RunId).ShouldBeTrue();
        (_state.TestSuites).Any(s => s.RunId == selective.RunId).ShouldBeTrue();
    }

    [Fact]
    public async Task Runs_RecordTheirTriggeringFilesAndTheTestsTheyFixedOrBroke()
    {
        await StartAndWaitForStartupRunAsync();
        var code = Path.Combine(_root, "Code.cs");

        _runner.FailingTest = "A.Tests.Test1";
        var broken = await _orchestrator.RequestRunAsync();
        _runner.FailingTest = null;
        _watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(code, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow),
             new FileChangeEvent(code, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        await WaitForAsync(() => _state.LastRun is { Trigger: TestRunTrigger.FileChange });
        var fixedRun = _state.LastRun!;

        (broken!.ChangedFiles).ShouldBeEmpty();
        (broken.NewlyFailingTests).ShouldBe([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }]);
        (broken.FixedTests).ShouldBeEmpty();
        (fixedRun.ChangedFiles).ShouldBe([code]);
        (fixedRun.FixedTests).ShouldBe([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }]);
        (fixedRun.NewlyFailingTests).ShouldBeEmpty();
    }

    [Fact]
    public async Task RunsWithoutEarlierResultsToCompare_AreMarked()
    {
        await StartAndWaitForStartupRunAsync();
        var compared = await _orchestrator.RequestRunAsync();

        _orchestrator.ClearResults(_root);
        _runner.FailingTest = "A.Tests.Test1";
        var afterClear = await _orchestrator.RequestRunAsync();

        (_state.SessionTimeline[0].NoEarlierResults).ShouldBeTrue();
        (compared!.NoEarlierResults).ShouldBeFalse();
        (afterClear!.NoEarlierResults).ShouldBeTrue();
        (afterClear.NewlyFailingTests).ShouldBeEmpty();
        (_state.SessionTimeline[^1].NoEarlierResults).ShouldBeTrue();
    }

    [Fact]
    public async Task SessionTimeline_KeepsEveryTerminalRunWithItsEditsAndOutcomeChanges()
    {
        await StartAndWaitForStartupRunAsync();
        var code = Path.Combine(_root, "Code.cs");

        File.WriteAllText(code, "class Code { int X; }");
        _runner.FailingTest = "A.Tests.Test1";
        _watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(code, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        await WaitForAsync(() => _state.LastRun is { Trigger: TestRunTrigger.FileChange });
        _runner.FailingTest = null;
        var fixedRun = await _orchestrator.RequestRunAsync();

        var timeline = _state.SessionTimeline;
        (timeline.Count).ShouldBe(3);
        var (startup, broken, fixedEntry) = (timeline[0], timeline[1], timeline[2]);
        (startup.Trigger).ShouldBe(TestRunTrigger.Startup);
        (broken.Trigger).ShouldBe(TestRunTrigger.FileChange);
        (broken.ChangedFiles).ShouldBe([code]);
        (broken.ChangedFileCount).ShouldBe(1);
        (broken.SourceBefore).ShouldNotBe(startup.SourceAfter);
        (broken.NewlyFailingTests).ShouldBe([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }]);
        (broken.Failed).ShouldBe(1);
        (broken.BuildStatus).ShouldBe(BuildStatus.Succeeded);
        (fixedEntry.RunId).ShouldBe(fixedRun!.RunId);
        (fixedEntry.FixedTests).ShouldBe([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }]);
        (fixedEntry.SourceBefore).ShouldBe(broken.SourceAfter);
        (fixedEntry.InRunHistory).ShouldBeFalse();
        (timeline.Zip(timeline.Skip(1)).All(p => p.First.Sequence < p.Second.Sequence)).ShouldBeTrue();
        (_state.SessionTimelineRevision).ShouldBe(3);
    }

    [Fact]
    public async Task StartupRun_RunsTestProjectsFoundOnlyOnceTheBuildRestoredTheirPackages()
    {
        // A fresh clone: xUnit v3 / TUnit projects are recognized through properties their packages set.
        _impact.TestProjects = [Projects[0]];
        _impact.TestProjectsAfterRestore = Projects;

        await StartAndWaitForStartupRunAsync();

        var run = _state.LastRun!;
        (run.Context!.TestProjects).ShouldBe(Projects);
        (run.Context.TestWorkingDirectories!.Keys.Order(StringComparer.Ordinal)).ShouldBe(Projects);
        (_state.TestSuites.Select(s => s.Name).Order(StringComparer.Ordinal)).ShouldBe(["A.Tests", "B.Tests"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupHistoryMigrationWaitsForTheCompletePostRestoreGraph(bool ambiguous)
    {
        var restoredProject = ambiguous ? "/src/Other/A.Tests.csproj" : Projects[1];
        var legacyName = Path.GetFileNameWithoutExtension(restoredProject);
        var historyDirectory = _root + "-history";
        WriteLegacyHistory(historyDirectory, legacyName);
        using var history = RunHistoryStore.Open(historyDirectory, SolutionPath);
        _orchestrator.RunHistory = history;
        _impact.TestProjects = [Projects[0]];
        _impact.TestProjectsAfterRestore = [Projects[0], restoredProject];
        _build.DuringBuild = () =>
            ((history.GetTestHistory("Shared.Test")).ShouldHaveSingleItem().ProjectId).ShouldBe(legacyName);

        try
        {
            await StartAndWaitForStartupRunAsync();

            var migrated = history.GetTestHistory("Shared.Test");
            if (ambiguous)
            {
                (migrated).ShouldBeEmpty();
            }
            else
            {
                ((migrated).ShouldHaveSingleItem().ProjectId).ShouldBe(TestProjectNames.ProjectId(_root, restoredProject));
            }
        }
        finally
        {
            _orchestrator.RunHistory = null;
            history.Dispose();
            Directory.Delete(historyDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteGraphOrFailedBuildLeavesLegacyHistoryUnchanged(bool buildFails)
    {
        var historyDirectory = _root + "-history";
        WriteLegacyHistory(historyDirectory, "A.Tests");
        var location = HistoryLocation.Resolve(historyDirectory, SolutionPath);
        var original = File.ReadAllText(location.FilePath);
        var messages = new List<string>();
        using var history = RunHistoryStore.Open(historyDirectory, SolutionPath, messages.Add);
        _orchestrator.RunHistory = history;
        _impact.ProjectDiscoveryComplete = false;
        _build.Fail = buildFails;

        try
        {
            await StartAndWaitForStartupRunAsync();
            history.Save();

            (File.ReadAllText(location.FilePath)).ShouldBe(original);
            ((history.GetTestHistory("Shared.Test")).ShouldHaveSingleItem().ProjectId).ShouldBe("A.Tests");
            if (!buildFails)
            {
                (messages).Any(m => m.Contains("waiting for complete project discovery", StringComparison.Ordinal)).ShouldBeTrue();
            }

            _impact.ProjectDiscoveryComplete = true;
            _build.Fail = false;
            _ = await _orchestrator.RequestRunAsync();
            ((history.GetTestHistory("Shared.Test")).ShouldHaveSingleItem().ProjectId).ShouldBe(TestProjectNames.ProjectId(_root, Projects[0]));
        }
        finally
        {
            _orchestrator.RunHistory = null;
            history.Dispose();
            Directory.Delete(historyDirectory, recursive: true);
        }
    }

    private void WriteLegacyHistory(string directory, string project)
    {
        var location = HistoryLocation.Resolve(directory, SolutionPath);
        _ = Directory.CreateDirectory(location.Directory);
        File.WriteAllText(location.FilePath, JsonSerializer.Serialize(new
        {
            Version = 1,
            Names = new[] { project, "Shared.Test" },
            Tests = new[]
            {
                new
                {
                    Project = 0,
                    Test = 1,
                    Runs = new[] { new { RunId = "legacy-run", At = DateTimeOffset.UtcNow, Status = "P", DurationMs = 1 } },
                },
            },
            Runs = Array.Empty<object>(),
        }));
    }

    [Fact]
    public async Task UserFilter_MarksFullRunAsFilteredAndNotFullScope()
    {
        await StartAndWaitForStartupRunAsync();
        _state.TestFilter = "FullyQualifiedName~A";
        _ = _runner.ProjectsWithoutResults.Add(Projects[1]);

        var run = await _orchestrator.RequestRunAsync();

        (run).ShouldNotBeNull();
        // A filter that selects nothing in a project is not a failure, but the run is still ineligible.
        (run.Status).ShouldBe(TestRunStatus.Completed);
        (run.Scope).ShouldBe(TestRunScope.Full);
        (run.IsFiltered).ShouldBeTrue();
        (run.IsFullScope).ShouldBeFalse();
        (run.IsCurrentFullResult).ShouldBeFalse();
        (run.Context!.EffectiveFilter).ShouldBe("FullyQualifiedName~A");
        (_runner.LastFilter).ShouldBe("FullyQualifiedName~A");
    }

    [Fact]
    public async Task EachRequestGetsANewRunId_AndPriorRunsKeepTheirOwnResults()
    {
        await StartAndWaitForStartupRunAsync();
        var startup = _state.LastRun!;

        var first = await _orchestrator.RequestRunAsync();
        _runner.FailingTest = "B.Tests.Test1";
        var second = await _orchestrator.RequestRunAsync();

        (new[] { startup.RunId, first!.RunId, second!.RunId }.Distinct().Count()).ShouldBe(3);
        (second.Sequence > first.Sequence).ShouldBeTrue();
        (second.EngineInstanceId).ShouldBe(first.EngineInstanceId);
        foreach (var t in first.Tests)
{
    (t.Status).ShouldBe(TestStatus.Passed);
};
        (second.Tests).Any(t => t is { FullyQualifiedName: "B.Tests.Test1", Status: TestStatus.Failed }).ShouldBeTrue();
        (_state.FindRun(first.RunId)).ShouldBeSameAs(first);
        foreach (var s in _state.TestSuites)
{
    (s.RunId).ShouldBe(second.RunId);
};
    }

    [Fact]
    public async Task SupersededRunCannotPublishBuildOrReplaceNewerActiveRun()
    {
        await StartAndWaitForStartupRunAsync();
        var newerBuild = new BuildResult(BuildStatus.Failed, ["newer build"], [], TimeSpan.FromSeconds(2));
        TestRunRecord? newer = null;
        _build.DuringBuild = () =>
        {
            var current = _state.CurrentRun!;
            newer = current with { RunId = "newer", Sequence = current.Sequence + 1 };
            _state.Update(snapshot => snapshot with
            {
                CurrentRun = newer,
                Phase = PistonPhase.Testing,
                LastBuild = newerBuild,
                TotalBuildProjects = 17,
            });
        };

        var older = await _orchestrator.RequestRunAsync();

        (older).ShouldNotBeNull();
        (older.Status).ShouldBe(TestRunStatus.Completed);
        (_state.CurrentRun).ShouldBeSameAs(newer);
        (_state.Phase).ShouldBe(PistonPhase.Testing);
        (_state.LastBuild).ShouldBeSameAs(newerBuild);
        (_state.TotalBuildProjects).ShouldBe(17);
        (_state.FindRun(older.RunId)).ShouldBeSameAs(older);
    }

    [Fact]
    public async Task SupersededRunCannotPublishFinalTestResultsOverNewerOwner()
    {
        await StartAndWaitForStartupRunAsync();
        var previousSuites = _state.TestSuites;
        _runner.FailingTest = "B.Tests.Test1";
        TestRunRecord? newer = null;
        _runner.DuringRun = () =>
        {
            var current = _state.CurrentRun!;
            newer = current with { RunId = "newer", Sequence = current.Sequence + 1 };
            _state.Update(snapshot => snapshot with { CurrentRun = newer, Phase = PistonPhase.Building });
        };

        var older = await _orchestrator.RequestRunAsync();

        (older).ShouldNotBeNull();
        (older.Tests).Any(test => test.Status == TestStatus.Failed).ShouldBeTrue();
        (_state.CurrentRun).ShouldBeSameAs(newer);
        (_state.Phase).ShouldBe(PistonPhase.Building);
        (_state.TestSuites).ShouldBeSameAs(previousSuites);
        (_state.FindRun(older.RunId)).ShouldBeSameAs(older);
    }

    [Fact]
    public async Task OlderCompletionDoesNotMoveAheadOfNewerResults()
    {
        await StartAndWaitForStartupRunAsync();
        TestRunRecord? newer = null;
        _runner.DuringRun = () =>
        {
            var current = _state.CurrentRun!;
            newer = current with
            {
                RunId = "newer",
                Sequence = current.Sequence + 1,
                Status = TestRunStatus.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
            };
            _state.Update(snapshot => snapshot with
            {
                CurrentRun = null,
                LastRun = newer,
                RecentRuns = [newer, .. snapshot.RecentRuns],
            });
        };

        var older = await _orchestrator.RequestRunAsync();

        (older).ShouldNotBeNull();
        (_state.LastRun).ShouldBeSameAs(newer);
        (_state.RecentRuns[0].RunId).ShouldBe(newer!.RunId);
        (_state.RecentRuns[1].RunId).ShouldBe(older.RunId);
    }

    [Fact]
    public async Task FailureAfterAPassOnEditedSource_IsClassifiedNew_AndOnUnchangedSource_Flaky()
    {
        // History lives outside the checkout, as it does in production; its lock file would otherwise block fingerprinting.
        var historyDirectory = _root + "-history";
        using var history = RunHistoryStore.Open(historyDirectory, SolutionPath);
        _orchestrator.RunHistory = history;
        await StartAndWaitForStartupRunAsync();
        (_state.LastRun!.FailureClassifications).ShouldBeEmpty();

        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int X; }");
        _runner.FailingTest = "B.Tests.Test1";
        var broken = await _orchestrator.RequestRunAsync();
        _runner.FailingTest = null;
        _ = await _orchestrator.RequestRunAsync();
        _runner.FailingTest = "B.Tests.Test1";
        var flaky = await _orchestrator.RequestRunAsync();

        var classification = (broken!.FailureClassifications).ShouldHaveSingleItem();
        (classification).ShouldBe(new FailureClassification("B.Tests", "B.Tests.Test1", FailureKind.New, classification.Evidence)
        {
            ProjectId = TestProjectNames.ProjectId(_root, Projects[1]),
        });
        ((flaky!.FailureClassifications).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.Flaky);
        (history.GetRuns().Count).ShouldBe(4);
        foreach (var e in _state.SessionTimeline)
{
    (e.InRunHistory).ShouldBeTrue();
};
        ((_state.SessionTimeline.Single(e => e.RunId == broken.RunId).FailureClassifications).ShouldHaveSingleItem().Kind).ShouldBe(FailureKind.New);
        _orchestrator.RunHistory = null;
        history.Dispose();
        Directory.Delete(historyDirectory, recursive: true);
    }

    [Fact]
    public async Task ProjectWithoutResults_MarksRunIncomplete()
    {
        await StartAndWaitForStartupRunAsync();
        _ = _runner.ProjectsWithoutResults.Add(Projects[1]);

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Incomplete);
        (run.StatusReason).ShouldContain("B.Tests");
        (run.StatusReason).Contains("diagnostics.log", StringComparison.Ordinal).ShouldBeTrue();
        (run.Projects).Any(p => p.NoTestsReason is not null).ShouldBeTrue();
        (run.IsCurrentFullResult).ShouldBeFalse();
    }

    [Fact]
    public async Task TimedOutProject_MarksRunIncompleteWithTheSlowTest()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.TimedOutProjects[Projects[1]] = new TestTimeout("B.Tests.Slow", TimeSpan.FromSeconds(30));

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Incomplete);
        (run.StatusReason).Contains("B.Tests: timed out (B.Tests.Slow ran longer than the test timeout of 30 s)", StringComparison.Ordinal).ShouldBeTrue();
        var outcome = (run.Projects).Where(p => p.Status == ProjectRunStatus.TimedOut).ShouldHaveSingleItem();
        (outcome.TimedOut?.Test).ShouldBe("B.Tests.Slow");
    }

    [Fact]
    public async Task TestRunningPastTheHangThreshold_IsReportedAsPossiblyHanging()
    {
        await StartAndWaitForStartupRunAsync();
        _orchestrator.HangThreshold = TimeSpan.FromMilliseconds(50);
        _orchestrator.RunningTestCheckInterval = TimeSpan.FromMilliseconds(10);
        _runner.RunningTest = "A.Tests.Slow";
        _runner.HoldRunning = TimeSpan.FromMilliseconds(400);
        RunningTest? seen = null;
        _state.StateChanged += () => seen = _state.LongestRunningTest is { PossiblyHanging: true } hanging ? hanging : seen;

        var run = await _orchestrator.RequestRunAsync();

        (run!.PossiblyHangingTests).ShouldBe(["A.Tests.Slow"]);
        (seen?.Name).ShouldBe("A.Tests.Slow");
        (_state.LongestRunningTest).ShouldBeNull();
    }

    [Fact]
    public async Task CrashedProject_MarksRunIncomplete()
    {
        await StartAndWaitForStartupRunAsync();
        _ = _runner.CrashedProjects.Add(Projects[0]);

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Incomplete);
        (run.Projects).Any(p => p.Status == ProjectRunStatus.Crashed).ShouldBeTrue();
        (run.IsCurrentFullResult).ShouldBeFalse();
    }

    [Fact]
    public async Task IdenticalTestsInDifferentProjects_AreNotDuplicateIdentities()
    {
        _impact.TestProjects =
        [
            Path.Combine(_root, "One", "Tests.csproj"),
            Path.Combine(_root, "Two", "Tests.csproj"),
        ];
        await StartAndWaitForStartupRunAsync();

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (run.Suites.Select(s => s.ProjectId)).ShouldBe(["One/Tests.csproj", "Two/Tests.csproj"]);
        foreach (var test in run.Tests)
{
    (test.ResultKey).ShouldBe("Tests.Test1");
};
        (run.DuplicateTestIds).ShouldBeEmpty();
        (run.IsCurrentFullResult).ShouldBeTrue();

        _runner.DuplicateFirstTest = true;
        var duplicated = await _orchestrator.RequestRunAsync();

        (duplicated!.DuplicateTestIds).ShouldBe(["Tests.Test1"]);
        (duplicated.IsCurrentFullResult).ShouldBeFalse();
    }

    [Fact]
    public async Task DuplicateTestIdentities_AreReportedAndNotCurrentFullResult()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.DuplicateFirstTest = true;

        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (run.DuplicateTestIds).ShouldBe(["A.Tests.Test1"]);
        (run.IsCurrentFullResult).ShouldBeFalse();
    }

    [Fact]
    public async Task BuildFailure_IsTerminalWithoutTests()
    {
        await StartAndWaitForStartupRunAsync();
        _build.Fail = true;
        TestRunRecord? terminal = null;
        var snapshots = new System.Collections.Concurrent.ConcurrentQueue<EngineSnapshot>();
        _state.StateChanged += () =>
        {
            var snapshot = _state.Snapshot;
            snapshots.Enqueue(snapshot);
            if (snapshot.CurrentRun is null)
            {
                terminal = snapshot.LastRun;
            }
        };

        var run = await _orchestrator.RequestRunAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);

        (run!.Status).ShouldBe(TestRunStatus.BuildFailed);
        (run.Build!.Status).ShouldBe(BuildStatus.Failed);
        (run.Build.Errors).ShouldBe(["CS0001: boom"]);
        (run.Freshness).ShouldBe(ResultFreshness.Current);
        (run.Tests).ShouldBeEmpty();
        (run.IsCurrentFullResult).ShouldBeFalse();
        (terminal).ShouldBeSameAs(run);
        (run.SourceAfter).ShouldBe(SourceFingerprinter.Compute(_root));
        (snapshots).Any(snapshot =>
            snapshot.Phase == PistonPhase.Error && snapshot.CurrentRun?.RunId == run.RunId).ShouldBeFalse();
        (snapshots).Any(snapshot =>
            snapshot.Phase == PistonPhase.Error && snapshot.CurrentRun is null && snapshot.LastRun?.RunId == run.RunId).ShouldBeTrue();
    }

    [Fact]
    public async Task OlderRecentRunsDropExecutionLogs_WhileLatestAggregateKeepsItsLog()
    {
        _runner.AttachExecutionLog = true;
        await StartAndWaitForStartupRunAsync();
        var older = _state.LastRun!;
        (older.Suites.First(s => s.Name == "A.Tests").ExecutionLog).ShouldNotBeNull();

        var newer = await _orchestrator.RequestRunAsync();

        (newer!.Suites.First(s => s.Name == "A.Tests").ExecutionLog).ShouldNotBeNull();
        (_state.FindRun(older.RunId)!.Suites.First(s => s.Name == "A.Tests").ExecutionLog).ShouldBeNull();
        var aggregate = _state.TestSuites.First(s => s.Name == "A.Tests");
        (aggregate.ExecutionLog).ShouldNotBeNull();
        (aggregate.RunId).ShouldBe(newer.RunId);
    }

    [Fact]
    public async Task BuildDiagnosticsStayWithTheirRunAfterLaterBuilds()
    {
        await StartAndWaitForStartupRunAsync();
        _build.Fail = true;
        var failed = await _orchestrator.RequestRunAsync();
        _build.Errors.Clear();
        _build.Fail = false;
        var succeeded = await _orchestrator.RequestRunAsync();

        (succeeded!.RunId).ShouldNotBe(failed!.RunId);
        (_state.LastBuild!.Status).ShouldBe(BuildStatus.Succeeded);
        (succeeded.Build!.Errors).ShouldBeEmpty();
        (_state.FindRun(failed.RunId)!.Build!.Errors).ShouldBe(["CS0001: boom"]);
    }

    [Fact]
    public async Task BuildFailureWithSourceMutationIsStale()
    {
        await StartAndWaitForStartupRunAsync();
        _build.Fail = true;
        _build.DuringBuild = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Changed { }");
        var run = await _orchestrator.RequestRunAsync();

        (run!.Status).ShouldBe(TestRunStatus.BuildFailed);
        (run.Freshness).ShouldBe(ResultFreshness.Stale);
        (run.SourceAfter).ShouldNotBe(run.SourceBefore);
        (run.Build!.Errors).ShouldBe(["CS0001: boom"]);
    }
}
