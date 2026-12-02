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

        var stamped = Assert.Single(run!.Projects, p => p.ProjectPath == Projects[0]);
        Assert.NotNull(stamped.SourceBefore);
        Assert.Equal(stamped.SourceBefore, stamped.SourceAfter);
        Assert.Equal(ResultFreshness.Current, stamped.Freshness);
        var unknown = Assert.Single(run.Projects, p => p.ProjectPath == Projects[1]);
        Assert.Null(unknown.SourceBefore);
        Assert.Equal(ResultFreshness.Unknown, unknown.Freshness);
    }

    [Theory]
    [InlineData(true, ProjectRunStatus.Superseded)]
    [InlineData(false, ProjectRunStatus.Cancelled)]
    public async Task InterruptedProjectMakesFullRunIncompleteAndPreservesPriorResults(bool superseded, ProjectRunStatus expected)
    {
        await StartAndWaitForStartupRunAsync();
        var oldA = Assert.Single(_state.TestSuites,
            suite => suite.ProjectId == TestProjectNames.ProjectId(_root, Projects[0]));
        _ = (superseded ? _runner.SupersededProjects : _runner.CancelledProjects).Add(Projects[0]);

        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(TestRunStatus.Incomplete, run!.Status);
        Assert.Equal(expected, Assert.Single(run.Projects, project => project.ProjectPath == Projects[0]).Status);
        Assert.Equal(ProjectRunStatus.Completed, Assert.Single(run.Projects, project => project.ProjectPath == Projects[1]).Status);
        Assert.Equal(oldA, Assert.Single(_state.TestSuites, suite => suite.ProjectId == oldA.ProjectId));
        Assert.Contains(run.Suites, suite => suite.ProjectId == TestProjectNames.ProjectId(_root, Projects[1]));
        Assert.DoesNotContain(run.Suites, suite => suite.ProjectId == oldA.ProjectId);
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

        var project = Assert.Single(run!.Projects, p => p.ProjectPath == Projects[0]);
        Assert.NotNull(project.SourceBefore);
        Assert.NotNull(project.SourceAfter);
        Assert.NotEqual(project.SourceBefore, project.SourceAfter);
        Assert.Equal(ResultFreshness.Stale, project.Freshness);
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

        var project = Assert.Single(run!.Projects, p => p.ProjectPath == Projects[0]);
        Assert.NotNull(project.SourceBefore);
        Assert.Null(project.SourceAfter);
        Assert.Equal(ResultFreshness.Unknown, project.Freshness);
    }

    [Fact]
    public async Task GraphScopeChangeDoesNotSupersedeUnstampedProjectsWithoutAnInputChange()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () => _impact.SourceScope = SourceInputScope.ForProjects(
            SolutionPath, [Path.Combine(_root, "A.Tests.csproj")], []);

        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.All(run.Projects, project => Assert.Equal(ProjectRunStatus.Completed, project.Status));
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

        Assert.NotNull(run!.SourceBefore);
        Assert.Null(run.SourceAfter);
        Assert.Equal(TestRunStatus.Incomplete, run.Status);
        Assert.All(run.Projects, outcome => Assert.Equal(ProjectRunStatus.Superseded, outcome.Status));
        Assert.Empty(run.Suites);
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
            Assert.NotNull(notified);
            Assert.Equal(TestRunStatus.Running, notified.Status);
            Assert.Null(notified.Context);
            Assert.Null(_state.LastRun);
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
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => _orchestrator.RequestRunAsync());
            Assert.Equal("Notification failed.", error.Message);
        }
        finally
        {
            _state.StateChanged -= FailNotification;
        }

        var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        Assert.Equal(TestRunStatus.Completed, run!.Status);
    }

    [Fact]
    public async Task RunContext_RecordsBuildAndMixedRunnerWorkingDirectories()
    {
        _ = _impact.MtpProjects.Add(Projects[1]);
        await StartAndWaitForStartupRunAsync();

        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(_root, run!.Context!.WorkingDirectory);
        Assert.Equal(TestProcessRunner.WorkingDirectoryFor(Projects[0]) ?? Environment.CurrentDirectory, run.Context.TestWorkingDirectories![Projects[0]]);
        Assert.Equal(_root, run.Context.TestWorkingDirectories[Projects[1]]);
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
            Assert.False(_state.LastRun?.Restored ?? false);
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

        Assert.Equal(TestRunStatus.Completed, _state.LastRun!.Status);
        Assert.DoesNotContain(_state.TestSuites, suite => suite.Restored);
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
            Assert.True(runRecordsLock.IsHeldByCurrentThread, "Snapshot capture must share ClearResults' run-record lock.");
            Assert.True(releaseCapture.Wait(TimeSpan.FromSeconds(10), _ct));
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

            Assert.NotSame(clear, await Task.WhenAny(clear, Task.Delay(TimeSpan.FromMilliseconds(200), _ct)));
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
        Assert.Empty(_state.TestSuites);
        Assert.Null(store.TryLoad());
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
            Assert.True(release.Wait(TimeSpan.FromSeconds(10), _ct));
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
            Assert.Contains(Directory.EnumerateFiles(Path.Combine(_root, ".piston", "artifacts"), "*", SearchOption.AllDirectories),
                file => File.ReadAllText(file) == "first");
            var clearing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            clear = Task.Run(() =>
            {
                clearing.SetResult();
                _orchestrator.ClearResults(_root);
            }, _ct);
            await clearing.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Assert.NotSame(clear, await Task.WhenAny(clear, Task.Delay(200, _ct)));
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

        Assert.Empty(_state.TestSuites);
        Assert.False(Directory.Exists(Path.Combine(_root, ".piston", "artifacts")));
        var run = _state.LastRun!;
        Assert.Equal(pauseDuringRetry ? TestStatus.Passed : TestStatus.Failed,
            Assert.Single(run.Tests, test => test.FullyQualifiedName == "A.Tests.Test1").Status);
        var attachments = run.Tests.SelectMany(test => test.Attachments).ToList();
        Assert.NotEmpty(attachments);
        Assert.Equal(attachments.Count, attachments.Select(attachment => attachment.Index).Distinct().Count());
        Assert.All(_state.RecentRuns.SelectMany(record => record.Tests).SelectMany(test => test.Attachments), attachment =>
        {
            Assert.False(attachment.Retained);
            Assert.Null(attachment.Path);
            Assert.Contains("cleared", attachment.NotRetainedReason, StringComparison.OrdinalIgnoreCase);
        });

        _runner.DuringRun = null;
        var later = await _orchestrator.RequestRunAsync();
        Assert.All(later!.Tests.SelectMany(test => test.Attachments), attachment =>
        {
            Assert.True(attachment.Retained);
            Assert.Equal(File.ReadAllText(attachment.OriginalPath!),
                File.ReadAllText(_orchestrator.ArtifactStore.Resolve(attachment)!));
        });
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

        Assert.Equal(TestRunStatus.BuildFailed, _state.LastRun!.Status);
        Assert.All(_state.TestSuites, suite => Assert.True(suite.Restored));
        Assert.Equal(0, _state.VerifiedSinceChangeCount);
        Assert.Null(_state.LastFileChangeTime);

        _build.Fail = false;
        var run = await _orchestrator.RunSelectedAsync(new TestSelection([TestProjectNames.ProjectId(_root, Projects[0])]));

        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.False(Assert.Single(_state.TestSuites, suite => suite.Name == "A.Tests").Restored);
        Assert.True(Assert.Single(_state.TestSuites, suite => suite.Name == "B.Tests").Restored);
        Assert.Equal(1, _state.VerifiedSinceChangeCount);
        Assert.Null(_state.LastFileChangeTime);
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

            Assert.True(_state.LastRun!.Restored);
            Assert.Equal(0, _state.LastRun.Sequence);
            Assert.Equal(ResultFreshness.Unknown, _state.LastRun.Freshness);
            Assert.False(_state.LastRun.IsCurrentFullResult);
            Assert.True(Assert.Single(_state.TestSuites).Restored);
            Assert.Equal("previous-run", _state.FindRun("previous-run")!.RunId);

            _ = releaseGraph.TrySetResult();
            await WaitForAsync(() => _state.LastRun is { RunId: not "previous-run", Status: TestRunStatus.Completed });

            Assert.False(_state.LastRun!.Restored);
            Assert.Equal(ResultFreshness.Current, _state.LastRun.Freshness);
            Assert.Equal(1, _state.LastRun.Sequence);
            Assert.Contains(_state.LastRun.FixedTests, result => result.Key == "A.Tests.Test1");
            Assert.DoesNotContain(_state.TestSuites, suite => suite.Restored);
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

        Assert.Equal(TestRunStatus.Cancelled, run!.Status);
        Assert.Equal(ResultFreshness.Stale, run.Freshness);
        Assert.Equal(SourceFingerprinter.Compute(_root), run.SourceAfter);
        Assert.Same(run, terminal);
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

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => _orchestrator.RequestRunAsync());

        Assert.Equal(TestRunStatus.Faulted, terminal!.Status);
        Assert.Equal(SourceFingerprinter.Compute(_root), terminal.SourceAfter);
        Assert.False(terminal.IsCurrentFullResult);
    }

    [Fact]
    public async Task ForcedFullRun_IsCompleteCurrentAndBoundToSourceFingerprint()
    {
        await StartAndWaitForStartupRunAsync();

        var run = await _orchestrator.RequestRunAsync();

        Assert.NotNull(run);
        Assert.Equal(TestRunTrigger.Forced, run.Trigger);
        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.Equal(TestRunScope.Full, run.Scope);
        Assert.False(run.IsFiltered);
        Assert.Equal(ResultFreshness.Current, run.Freshness);
        Assert.True(run.IsCurrentFullResult);
        Assert.Equal(SourceFingerprinter.Compute(_root), run.SourceBefore);
        Assert.Equal(run.SourceBefore, run.SourceAfter);
        Assert.Equal(Projects, run.Context!.TestProjects);
        Assert.Equal(["A.Tests.Test1", "B.Tests.Test1"], run.Tests.Select(t => t.FullyQualifiedName).Order());
        Assert.All(run.Suites, s => Assert.Equal(run.RunId, s.RunId));
        Assert.All(run.Projects, p => Assert.Equal(ProjectRunStatus.Completed, p.Status));
        Assert.Same(run, _state.LastRun);
        Assert.Null(_state.CurrentRun);
    }

    [Fact]
    public async Task SourceMutatedDuringTestExecution_IsStaleAndNotCurrent()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.DuringRun = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int x; }");

        var run = await _orchestrator.RequestRunAsync();

        Assert.NotNull(run);
        Assert.Equal(TestRunStatus.Incomplete, run.Status);
        Assert.Equal(ResultFreshness.Stale, run.Freshness);
        Assert.All(run.Projects, project => Assert.Equal(ProjectRunStatus.Superseded, project.Status));
        Assert.NotEqual(run.SourceBefore, run.SourceAfter);
        Assert.Equal(SourceFingerprinter.Compute(_root), run.SourceAfter);
        Assert.False(run.IsCurrentFullResult);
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
        Assert.Equal(ResultFreshness.Current, run.Freshness);
        Assert.Equal(SourceFingerprinter.Compute(scope), run.SourceBefore);
        Assert.Equal(run.SourceBefore, run.SourceAfter);
    }

    [Fact]
    public async Task ScopeNarrowedDuringRun_IsCurrentAndReportsTheNewScope()
    {
        await StartAndWaitForStartupRunAsync();
        var scope = CreateProjectScope();
        _runner.DuringRun = () => _impact.SourceScope = scope;

        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(ResultFreshness.Current, run!.Freshness);
        Assert.Equal(SourceFingerprinter.Compute(_root), run.SourceBefore);
        Assert.Equal(SourceFingerprinter.Compute(scope), run.SourceAfter);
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

        Assert.Equal(ResultFreshness.Stale, run!.Freshness);
        Assert.Equal(SourceFingerprinter.Compute(widened), run.SourceAfter);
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

        Assert.Equal(run!.SourceBefore, run.SourceAfter);
        Assert.Equal(ResultFreshness.Stale, run.Freshness);
        Assert.Equal("Source inputs changed during the run.", run.FreshnessReason);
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

        Assert.Equal(ResultFreshness.Current, run!.Freshness);
        Assert.Equal(SourceFingerprinter.Compute(refreshed), run.SourceBefore);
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

        Assert.NotNull(run);
        Assert.Equal(TestRunStatus.Cancelled, run.Status);
        Assert.Equal(ResultFreshness.Stale, run.Freshness);
        Assert.True(run.SourceChangeObserved);
        Assert.False(run.IsCurrentFullResult);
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

        Assert.Equal(TestRunStatus.Completed, selective.Status);
        Assert.Equal(TestRunScope.Selective, selective.Scope);
        Assert.False(selective.IsFullScope);
        Assert.False(selective.IsCurrentFullResult);
        Assert.Equal(["A.Tests.Test1"], selective.Tests.Select(t => t.FullyQualifiedName));

        // The aggregate still shows both projects, but each suite is attributed to the run that produced it.
        Assert.Equal(2, _state.TestSuites.Count);
        Assert.Contains(_state.TestSuites, s => s.RunId == full!.RunId);
        Assert.Contains(_state.TestSuites, s => s.RunId == selective.RunId);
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

        Assert.Empty(broken!.ChangedFiles);
        Assert.Equal([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }], broken.NewlyFailingTests);
        Assert.Empty(broken.FixedTests);
        Assert.Equal([code], fixedRun.ChangedFiles);
        Assert.Equal([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }], fixedRun.FixedTests);
        Assert.Empty(fixedRun.NewlyFailingTests);
    }

    [Fact]
    public async Task RunsWithoutEarlierResultsToCompare_AreMarked()
    {
        await StartAndWaitForStartupRunAsync();
        var compared = await _orchestrator.RequestRunAsync();

        _orchestrator.ClearResults(_root);
        _runner.FailingTest = "A.Tests.Test1";
        var afterClear = await _orchestrator.RequestRunAsync();

        Assert.True(_state.SessionTimeline[0].NoEarlierResults);
        Assert.False(compared!.NoEarlierResults);
        Assert.True(afterClear!.NoEarlierResults);
        Assert.Empty(afterClear.NewlyFailingTests);
        Assert.True(_state.SessionTimeline[^1].NoEarlierResults);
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
        Assert.Equal(3, timeline.Count);
        var (startup, broken, fixedEntry) = (timeline[0], timeline[1], timeline[2]);
        Assert.Equal(TestRunTrigger.Startup, startup.Trigger);
        Assert.Equal(TestRunTrigger.FileChange, broken.Trigger);
        Assert.Equal([code], broken.ChangedFiles);
        Assert.Equal(1, broken.ChangedFileCount);
        Assert.NotEqual(startup.SourceAfter, broken.SourceBefore);
        Assert.Equal([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }], broken.NewlyFailingTests);
        Assert.Equal(1, broken.Failed);
        Assert.Equal(BuildStatus.Succeeded, broken.BuildStatus);
        Assert.Equal(fixedRun!.RunId, fixedEntry.RunId);
        Assert.Equal([new("A.Tests", "A.Tests.Test1") { ProjectId = TestProjectNames.ProjectId(_root, Projects[0]) }], fixedEntry.FixedTests);
        Assert.Equal(broken.SourceAfter, fixedEntry.SourceBefore);
        Assert.False(fixedEntry.InRunHistory);
        Assert.True(timeline.Zip(timeline.Skip(1)).All(p => p.First.Sequence < p.Second.Sequence));
        Assert.Equal(3, _state.SessionTimelineRevision);
    }

    [Fact]
    public async Task StartupRun_RunsTestProjectsFoundOnlyOnceTheBuildRestoredTheirPackages()
    {
        // A fresh clone: xUnit v3 / TUnit projects are recognized through properties their packages set.
        _impact.TestProjects = [Projects[0]];
        _impact.TestProjectsAfterRestore = Projects;

        await StartAndWaitForStartupRunAsync();

        var run = _state.LastRun!;
        Assert.Equal(Projects, run.Context!.TestProjects);
        Assert.Equal(Projects, run.Context.TestWorkingDirectories!.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["A.Tests", "B.Tests"], _state.TestSuites.Select(s => s.Name).Order(StringComparer.Ordinal));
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
            Assert.Equal(legacyName, Assert.Single(history.GetTestHistory("Shared.Test")).ProjectId);

        try
        {
            await StartAndWaitForStartupRunAsync();

            var migrated = history.GetTestHistory("Shared.Test");
            if (ambiguous)
            {
                Assert.Empty(migrated);
            }
            else
            {
                Assert.Equal(TestProjectNames.ProjectId(_root, restoredProject), Assert.Single(migrated).ProjectId);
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

            Assert.Equal(original, File.ReadAllText(location.FilePath));
            Assert.Equal("A.Tests", Assert.Single(history.GetTestHistory("Shared.Test")).ProjectId);
            if (!buildFails)
            {
                Assert.Contains(messages, m => m.Contains("waiting for complete project discovery", StringComparison.Ordinal));
            }

            _impact.ProjectDiscoveryComplete = true;
            _build.Fail = false;
            _ = await _orchestrator.RequestRunAsync();
            Assert.Equal(TestProjectNames.ProjectId(_root, Projects[0]),
                Assert.Single(history.GetTestHistory("Shared.Test")).ProjectId);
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

        Assert.NotNull(run);
        // A filter that selects nothing in a project is not a failure, but the run is still ineligible.
        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.Equal(TestRunScope.Full, run.Scope);
        Assert.True(run.IsFiltered);
        Assert.False(run.IsFullScope);
        Assert.False(run.IsCurrentFullResult);
        Assert.Equal("FullyQualifiedName~A", run.Context!.EffectiveFilter);
        Assert.Equal("FullyQualifiedName~A", _runner.LastFilter);
    }

    [Fact]
    public async Task EachRequestGetsANewRunId_AndPriorRunsKeepTheirOwnResults()
    {
        await StartAndWaitForStartupRunAsync();
        var startup = _state.LastRun!;

        var first = await _orchestrator.RequestRunAsync();
        _runner.FailingTest = "B.Tests.Test1";
        var second = await _orchestrator.RequestRunAsync();

        Assert.Equal(3, new[] { startup.RunId, first!.RunId, second!.RunId }.Distinct().Count());
        Assert.True(second.Sequence > first.Sequence);
        Assert.Equal(first.EngineInstanceId, second.EngineInstanceId);
        Assert.All(first.Tests, t => Assert.Equal(TestStatus.Passed, t.Status));
        Assert.Contains(second.Tests, t => t is { FullyQualifiedName: "B.Tests.Test1", Status: TestStatus.Failed });
        Assert.Same(first, _state.FindRun(first.RunId));
        Assert.All(_state.TestSuites, s => Assert.Equal(second.RunId, s.RunId));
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

        Assert.NotNull(older);
        Assert.Equal(TestRunStatus.Completed, older.Status);
        Assert.Same(newer, _state.CurrentRun);
        Assert.Equal(PistonPhase.Testing, _state.Phase);
        Assert.Same(newerBuild, _state.LastBuild);
        Assert.Equal(17, _state.TotalBuildProjects);
        Assert.Same(older, _state.FindRun(older.RunId));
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

        Assert.NotNull(older);
        Assert.Contains(older.Tests, test => test.Status == TestStatus.Failed);
        Assert.Same(newer, _state.CurrentRun);
        Assert.Equal(PistonPhase.Building, _state.Phase);
        Assert.Same(previousSuites, _state.TestSuites);
        Assert.Same(older, _state.FindRun(older.RunId));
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

        Assert.NotNull(older);
        Assert.Same(newer, _state.LastRun);
        Assert.Equal(newer!.RunId, _state.RecentRuns[0].RunId);
        Assert.Equal(older.RunId, _state.RecentRuns[1].RunId);
    }

    [Fact]
    public async Task FailureAfterAPassOnEditedSource_IsClassifiedNew_AndOnUnchangedSource_Flaky()
    {
        // History lives outside the checkout, as it does in production; its lock file would otherwise block fingerprinting.
        var historyDirectory = _root + "-history";
        using var history = RunHistoryStore.Open(historyDirectory, SolutionPath);
        _orchestrator.RunHistory = history;
        await StartAndWaitForStartupRunAsync();
        Assert.Empty(_state.LastRun!.FailureClassifications);

        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int X; }");
        _runner.FailingTest = "B.Tests.Test1";
        var broken = await _orchestrator.RequestRunAsync();
        _runner.FailingTest = null;
        _ = await _orchestrator.RequestRunAsync();
        _runner.FailingTest = "B.Tests.Test1";
        var flaky = await _orchestrator.RequestRunAsync();

        var classification = Assert.Single(broken!.FailureClassifications);
        Assert.Equal(new FailureClassification("B.Tests", "B.Tests.Test1", FailureKind.New, classification.Evidence)
        {
            ProjectId = TestProjectNames.ProjectId(_root, Projects[1]),
        }, classification);
        Assert.Equal(FailureKind.Flaky, Assert.Single(flaky!.FailureClassifications).Kind);
        Assert.Equal(4, history.GetRuns().Count);
        Assert.All(_state.SessionTimeline, e => Assert.True(e.InRunHistory));
        Assert.Equal(FailureKind.New, Assert.Single(_state.SessionTimeline.Single(e => e.RunId == broken.RunId).FailureClassifications).Kind);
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

        Assert.Equal(TestRunStatus.Incomplete, run!.Status);
        Assert.Contains("B.Tests", run.StatusReason);
        Assert.Contains("diagnostics.log", run.StatusReason, StringComparison.Ordinal);
        Assert.Contains(run.Projects, p => p.NoTestsReason is not null);
        Assert.False(run.IsCurrentFullResult);
    }

    [Fact]
    public async Task TimedOutProject_MarksRunIncompleteWithTheSlowTest()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.TimedOutProjects[Projects[1]] = new TestTimeout("B.Tests.Slow", TimeSpan.FromSeconds(30));

        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(TestRunStatus.Incomplete, run!.Status);
        Assert.Contains("B.Tests: timed out (B.Tests.Slow ran longer than the test timeout of 30 s)", run.StatusReason, StringComparison.Ordinal);
        var outcome = Assert.Single(run.Projects, p => p.Status == ProjectRunStatus.TimedOut);
        Assert.Equal("B.Tests.Slow", outcome.TimedOut?.Test);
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

        Assert.Equal(["A.Tests.Slow"], run!.PossiblyHangingTests);
        Assert.Equal("A.Tests.Slow", seen?.Name);
        Assert.Null(_state.LongestRunningTest);
    }

    [Fact]
    public async Task CrashedProject_MarksRunIncomplete()
    {
        await StartAndWaitForStartupRunAsync();
        _ = _runner.CrashedProjects.Add(Projects[0]);

        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(TestRunStatus.Incomplete, run!.Status);
        Assert.Contains(run.Projects, p => p.Status == ProjectRunStatus.Crashed);
        Assert.False(run.IsCurrentFullResult);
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

        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.Equal(["One/Tests.csproj", "Two/Tests.csproj"], run.Suites.Select(s => s.ProjectId));
        Assert.All(run.Tests, test => Assert.Equal("Tests.Test1", test.ResultKey));
        Assert.Empty(run.DuplicateTestIds);
        Assert.True(run.IsCurrentFullResult);

        _runner.DuplicateFirstTest = true;
        var duplicated = await _orchestrator.RequestRunAsync();

        Assert.Equal(["Tests.Test1"], duplicated!.DuplicateTestIds);
        Assert.False(duplicated.IsCurrentFullResult);
    }

    [Fact]
    public async Task DuplicateTestIdentities_AreReportedAndNotCurrentFullResult()
    {
        await StartAndWaitForStartupRunAsync();
        _runner.DuplicateFirstTest = true;

        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(TestRunStatus.Completed, run!.Status);
        Assert.Equal(["A.Tests.Test1"], run.DuplicateTestIds);
        Assert.False(run.IsCurrentFullResult);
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

        Assert.Equal(TestRunStatus.BuildFailed, run!.Status);
        Assert.Equal(BuildStatus.Failed, run.Build!.Status);
        Assert.Equal(["CS0001: boom"], run.Build.Errors);
        Assert.Equal(ResultFreshness.Current, run.Freshness);
        Assert.Empty(run.Tests);
        Assert.False(run.IsCurrentFullResult);
        Assert.Same(run, terminal);
        Assert.Equal(SourceFingerprinter.Compute(_root), run.SourceAfter);
        Assert.DoesNotContain(snapshots, snapshot =>
            snapshot.Phase == PistonPhase.Error && snapshot.CurrentRun?.RunId == run.RunId);
        Assert.Contains(snapshots, snapshot =>
            snapshot.Phase == PistonPhase.Error && snapshot.CurrentRun is null && snapshot.LastRun?.RunId == run.RunId);
    }

    [Fact]
    public async Task OlderRecentRunsDropExecutionLogs_WhileLatestAggregateKeepsItsLog()
    {
        _runner.AttachExecutionLog = true;
        await StartAndWaitForStartupRunAsync();
        var older = _state.LastRun!;
        Assert.NotNull(older.Suites.First(s => s.Name == "A.Tests").ExecutionLog);

        var newer = await _orchestrator.RequestRunAsync();

        Assert.NotNull(newer!.Suites.First(s => s.Name == "A.Tests").ExecutionLog);
        Assert.Null(_state.FindRun(older.RunId)!.Suites.First(s => s.Name == "A.Tests").ExecutionLog);
        var aggregate = _state.TestSuites.First(s => s.Name == "A.Tests");
        Assert.NotNull(aggregate.ExecutionLog);
        Assert.Equal(newer.RunId, aggregate.RunId);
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

        Assert.NotEqual(failed!.RunId, succeeded!.RunId);
        Assert.Equal(BuildStatus.Succeeded, _state.LastBuild!.Status);
        Assert.Empty(succeeded.Build!.Errors);
        Assert.Equal(["CS0001: boom"], _state.FindRun(failed.RunId)!.Build!.Errors);
    }

    [Fact]
    public async Task BuildFailureWithSourceMutationIsStale()
    {
        await StartAndWaitForStartupRunAsync();
        _build.Fail = true;
        _build.DuringBuild = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Changed { }");
        var run = await _orchestrator.RequestRunAsync();

        Assert.Equal(TestRunStatus.BuildFailed, run!.Status);
        Assert.Equal(ResultFreshness.Stale, run.Freshness);
        Assert.NotEqual(run.SourceBefore, run.SourceAfter);
        Assert.Equal(["CS0001: boom"], run.Build!.Errors);
    }
}
