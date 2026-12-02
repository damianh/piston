// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Piston.Engine.Verification;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorVerifyTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly string[] Projects = ["/src/A.Tests/A.Tests.csproj", "/src/B.Tests/B.Tests.csproj"];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-verify-{Guid.NewGuid():N}");
    private readonly PistonState _state = new();
    private readonly StubFileWatcherService _watcher = new();
    private readonly ProvenanceBuildService _build = new();
    private readonly ProvenanceTestRunner _runner = new();
    private readonly ProvenanceImpactAnalyzer _impact = new(Projects);
    private readonly PistonOrchestrator _orchestrator;

    public OrchestratorVerifyTests()
    {
        _ = Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "App.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { }");
        _orchestrator = new PistonOrchestrator(_watcher, _build, _runner, _impact, _state);
    }

    public void Dispose()
    {
        _orchestrator.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private async Task StartAsync()
    {
        await _orchestrator.StartAsync(Path.Combine(_root, "App.slnx"));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_state.LastRun is not { Trigger: TestRunTrigger.Startup })
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue("Startup run did not finish.");
            await Task.Delay(10);
        }
    }

    private void ConfigureProjectScopes()
    {
        var scopes = new Dictionary<string, SourceInputScope>();
        var projectFiles = new List<string>();
        for (var i = 0; i < Projects.Length; i++)
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, $"project-{i}")).FullName;
            File.WriteAllText(Path.Combine(directory, "Test.cs"), "class Test { }");
            var projectFile = Path.Combine(directory, "Tests.csproj");
            projectFiles.Add(projectFile);
            scopes[Projects[i]] = SourceInputScope.ForProjectClosure(
                Path.Combine(_root, "App.slnx"), [projectFile], []);
        }

        _impact.ProjectClosureScope = project => (scopes[project], null);
        _impact.SourceScope = SourceInputScope.ForProjects(
            Path.Combine(_root, "App.slnx"), projectFiles, [Path.Combine(_root, "Code.cs")]);
    }

    [Fact]
    public async Task NotStarted_IsFaulted()
    {
        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);
        (result.Verdict).ShouldBe(VerificationVerdict.Faulted);
    }

    [Fact]
    public async Task SecondVerifyWithoutEdits_ReusesSameRun()
    {
        await StartAsync();

        var first = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);
        var second = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (first.Verdict).ShouldBe(VerificationVerdict.Passed);
        (first.Source).ShouldBe(VerificationSource.Reused); // the startup run already qualifies
        (second.Source).ShouldBe(VerificationSource.Reused);
        (second.Run!.RunId).ShouldBe(first.Run!.RunId);
        (second.Run.RunId).ShouldBe(_state.LastRun!.RunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerificationKeepsActiveStartupExplicitUntilItsLastWaiterLeaves(bool cancelAll)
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
                _ = release.Task.Wait(Timeout);
            }
        };
        await using var orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        scheduler.Changed += OnQueueChanged;
        try
        {
            await orchestrator.StartAsync(solution);
            await entered.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(_ct);
            startupItem = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Plan
                && item.Origin.Trigger == "Startup" && item.Origin.RunId is null).ShouldHaveSingleItem().Id;
            var startupRun = state.CurrentRun!.RunId;
            var first = orchestrator.VerifyAsync(Timeout, firstCancellation.Token);
            var second = cancelAll ? null : orchestrator.VerifyAsync(Timeout, _ct);
            await attached.Task.WaitAsync(Timeout, _ct);

            orchestrator.Pause();
            await scheduler.SettledAsync().WaitAsync(_ct);
            firstCancellation.Cancel();
            _ = await (() => first).ShouldThrowAsync<OperationCanceledException>();
            await scheduler.SettledAsync().WaitAsync(_ct);
            if (!cancelAll)
            {
                (scheduler.Snapshot.Items).Any(item => item.Id == startupItem && item.State == WorkState.Running).ShouldBeTrue();
            }

            _ = release.TrySetResult();
            if (cancelAll)
            {
                await held.Task.WaitAsync(Timeout, _ct);
                orchestrator.Resume();
                await orchestrator.AwaitPipelinesDrainedAsync(_ct).WaitAsync(Timeout, _ct);
                (state.RecentRuns).Any(run => run.RunId == startupRun && run.Status == TestRunStatus.Cancelled).ShouldBeTrue();
                (state.RecentRuns).Any(run => run.Trigger == TestRunTrigger.Startup
                    && run.RunId != startupRun && run.Status == TestRunStatus.Completed).ShouldBeTrue();
                (calls).ShouldBe(2);
            }
            else
            {
                var result = await second!.WaitAsync(Timeout, _ct);
                (result.Verdict).ShouldBe(VerificationVerdict.Passed);
                (result.Source).ShouldBe(VerificationSource.AwaitedActive);
                (result.Run!.RunId).ShouldBe(startupRun);
                (state.IsPaused).ShouldBeTrue();
                (calls).ShouldBe(1);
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
            if (startupItem is not { } id || snapshot.Items.FirstOrDefault(item => item.Id == id) is not { } item)
            {
                return;
            }

            if (item.Events.Count(e => e.Text == "Attached verification request.") >= (cancelAll ? 1 : 2))
            {
                _ = attached.TrySetResult();
            }
            if (item.State == WorkState.Held)
            {
                _ = held.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task VerifyDoesNotReuseResultsAfterAnUnprocessedChangeWithIdenticalContents()
    {
        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var startup = _state.LastRun!;
        _orchestrator.Pause();
        var changed = false;
        _impact.VerificationCoverage = () =>
        {
            if (!changed)
            {
                changed = true;
                var file = Path.Combine(_root, "Code.cs");
                _watcher.TriggerChange(new FileChangeBatch(
                    [new FileChangeEvent(file, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
            }
            return null;
        };

        var result = await _orchestrator.VerifyAsync(Timeout, _ct);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Run!.RunId).ShouldNotBe(startup.RunId);
    }

    [Theory]
    [InlineData(false, VerificationVerdict.Passed)]
    [InlineData(true, VerificationVerdict.TestsFailed)]
    public async Task Verify_ComposesCurrentProjectsFromDifferentRuns(bool failUnchangedProject, VerificationVerdict verdict)
    {
        ConfigureProjectScopes();
        _runner.FailingTest = failUnchangedProject ? "B.Tests.Test1" : null;
        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var startup = _state.LastRun!;
        _runner.FailingTest = null;

        var changedFile = Path.Combine(_root, "project-0", "Test.cs");
        _watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(changedFile, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_state.LastRun is not { Trigger: TestRunTrigger.FileChange })
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue("Selective run did not finish.");
            await Task.Delay(10, _ct);
        }

        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var selective = _state.LastRun!;
        (selective.InputCoverageVerified).ShouldBeTrue();
        (selective.Scope).ShouldBe(TestRunScope.Selective);

        var result = await _orchestrator.VerifyAsync(Timeout, _ct);

        (result.Verdict).ShouldBe(verdict);
        (result.Source).ShouldBe(VerificationSource.Composed);
        (result.Run).ShouldBeNull();
        ((result.ComposedProjects).Where(p => p.ProjectPath == Projects[0]).ShouldHaveSingleItem().Run.RunId).ShouldBe(selective.RunId);
        ((result.ComposedProjects).Where(p => p.ProjectPath == Projects[1]).ShouldHaveSingleItem().Run.RunId).ShouldBe(startup.RunId);
        (_state.LastRun!.RunId).ShouldBe(selective.RunId);
    }

    [Fact]
    public async Task Verify_DoesNotComposeWhenAnUnrelatedProjectCouldHaveStoppedBuilding()
    {
        ConfigureProjectScopes();
        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var startup = _state.LastRun!;
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class UnrelatedProjectMayBeBroken { }");
        _build.Fail = true;

        var result = await _orchestrator.VerifyAsync(Timeout, _ct);

        (result.Verdict).ShouldBe(VerificationVerdict.BuildFailed);
        (result.Source).ShouldBe(VerificationSource.Forced);
        (result.Run!.RunId).ShouldNotBe(startup.RunId);
        (result.Run.Context!.BuildTargets).ShouldBeNull();
        (result.Run.Build!.Errors).ShouldContain("CS0001: boom");
        (result.ComposedProjects).ShouldBeEmpty();
    }

    [Fact]
    public async Task Verify_BuildsSolutionAndRunsOnlyProjectsWithStaleEvidence()
    {
        ConfigureProjectScopes();
        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var startup = _state.LastRun!;
        File.WriteAllText(Path.Combine(_root, "project-0", "Test.cs"), "class Changed { }");

        var result = await _orchestrator.VerifyAsync(Timeout, _ct);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Source).ShouldBe(VerificationSource.Composed);
        var rerun = (result.ComposedProjects).Where(p => p.ProjectPath == Projects[0]).ShouldHaveSingleItem().Run;
        (rerun.RunId).ShouldNotBe(startup.RunId);
        (rerun.Context!.BuildTargets).ShouldBeNull();
        (rerun.Context.TestProjects).ShouldBe([Projects[0]]);
        ((result.ComposedProjects).Where(p => p.ProjectPath == Projects[1]).ShouldHaveSingleItem().Run.RunId).ShouldBe(startup.RunId);
        (_runner.Calls[^1].Targets).ShouldBe([Projects[0]]);
    }

    [Fact]
    public async Task Verify_DoesNotReuseProjectAfterAnObservedChangeWithIdenticalContents()
    {
        ConfigureProjectScopes();
        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var startup = _state.LastRun!;
        var file = Path.Combine(_root, "project-1", "Test.cs");
        _watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(file, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_state.LastRun is not { Trigger: TestRunTrigger.FileChange })
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue("Selective run did not finish.");
            await Task.Delay(10, _ct);
        }

        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var result = await _orchestrator.VerifyAsync(Timeout, _ct);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Source).ShouldBe(VerificationSource.Composed);
        ((result.ComposedProjects).Where(p => p.ProjectPath == Projects[1]).ShouldHaveSingleItem().Run.RunId).ShouldNotBe(startup.RunId);
        (_runner.Calls[^1].Targets).ShouldBe([Projects[1]]);
    }

    [Fact]
    public async Task Verify_ReusesUnaffectedProjectFromRunInterruptedByAnObservedChange()
    {
        ConfigureProjectScopes();
        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        _runner.DuringRun = () =>
        {
            _runner.DuringRun = null;
            _orchestrator.Pause();
            var file = Path.Combine(_root, "project-0", "Test.cs");
            _watcher.TriggerChange(new FileChangeBatch(
                [new FileChangeEvent(file, WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        };

        var interrupted = await _orchestrator.RequestRunAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        (interrupted!.Freshness).ShouldBe(ResultFreshness.Stale);
        ((interrupted.Projects).Where(p => p.ProjectPath == Projects[0]).ShouldHaveSingleItem().Freshness).ShouldBe(ResultFreshness.Stale);
        ((interrupted.Projects).Where(p => p.ProjectPath == Projects[1]).ShouldHaveSingleItem().Freshness).ShouldBe(ResultFreshness.Current);
        _orchestrator.Resume();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_state.LastRun is not { Trigger: TestRunTrigger.FileChange })
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue("Selective run did not finish.");
            await Task.Delay(10, _ct);
        }

        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        var result = await _orchestrator.VerifyAsync(Timeout, _ct);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Source).ShouldBe(VerificationSource.Composed);
        ((result.ComposedProjects).Where(p => p.ProjectPath == Projects[1]).ShouldHaveSingleItem().Run.RunId).ShouldBe(interrupted.RunId);
        (_runner.Calls[^1].Targets!).ShouldNotContain(Projects[1]);
    }

    [Fact]
    public async Task Verify_QueuesMissingProjectDemandInTheBulkLane()
    {
        ConfigureProjectScopes();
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
        File.WriteAllText(Path.Combine(_root, "project-0", "Test.cs"), "class Changed { }");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.DuringRun = () =>
        {
            _ = entered.TrySetResult();
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };

        var verify = Task.Run(() => orchestrator.VerifyAsync(Timeout, _ct), _ct);
        try
        {
            await entered.Task.WaitAsync(Timeout, _ct);
            (scheduler.Snapshot.Items).Any(item =>
                item.Kind == WorkKind.Plan && item.Project == Projects[0]
                && item.Lane == WorkLane.Bulk && item.State == WorkState.Running
                && item.Origin.Trigger == "Verify").ShouldBeTrue();
        }
        finally
        {
            _ = release.TrySetResult();
        }

        var result = await verify;
        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Source).ShouldBe(VerificationSource.Composed);
    }

    [Theory]
    [InlineData(false, VerificationVerdict.TestsFailed)]
    [InlineData(true, VerificationVerdict.Incomplete)]
    public async Task Verify_ReportsFailureOrIncompleteFromRequiredProject(bool noResults, VerificationVerdict verdict)
    {
        ConfigureProjectScopes();
        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
        File.WriteAllText(Path.Combine(_root, "project-0", "Test.cs"), "class Changed { }");
        if (noResults)
        {
            _ = _runner.ProjectsWithoutResults.Add(Projects[0]);
        }
        else
        {
            _runner.FailingTest = "A.Tests.Test1";
        }

        var result = await _orchestrator.VerifyAsync(Timeout, _ct);

        (result.Verdict).ShouldBe(verdict);
        (_runner.Calls[^1].Targets).ShouldBe([Projects[0]]);
        if (noResults)
        {
            (result.Source).ShouldBe(VerificationSource.Forced);
            (result.Run!.Status).ShouldBe(TestRunStatus.Incomplete);
        }
        else
        {
            (result.Source).ShouldBe(VerificationSource.Composed);
            (result.ComposedProjects.SelectMany(p => p.Suites).SelectMany(s => s.Tests)).Any(test => test.Status == TestStatus.Failed).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ExternalBuildInputs_NeverReuseOrStartVerificationRun()
    {
        await StartAsync();
        var startup = _state.LastRun!;
        _impact.VerificationCoverage = () => "External import is outside the source fingerprint.";

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.NotFullScope);
        (result.Attempts).ShouldBe(0);
        (result.Run).ShouldBeNull();
        (_state.LastRun).ShouldBeSameAs(startup);
    }

    [Fact]
    public async Task ExternalInputRemovedWithoutFingerprintChange_DoesNotReuseStartupRun()
    {
        // The startup run built while an external input (e.g. an ancestor .editorconfig) existed.
        _impact.VerificationCoverage = () => "Ancestor .editorconfig is outside the source fingerprint.";
        await StartAsync();
        var startup = _state.LastRun!;
        (startup.InputCoverageVerified).ShouldBeFalse();

        // The external input is deleted: the fingerprint is unchanged but coverage now succeeds.
        _impact.VerificationCoverage = () => null;
        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Source).ShouldBe(VerificationSource.Forced);
        (result.Run!.RunId).ShouldNotBe(startup.RunId);
        (result.Run.SourceAfter).ShouldBe(startup.SourceAfter);
        (result.Run.InputCoverageVerified).ShouldBeTrue();
    }

    [Fact]
    public async Task EditBetweenReuseDecisionAndReturn_RechecksFingerprint()
    {
        await StartAsync();
        var startup = _state.LastRun!;
        var checks = 0;
        _impact.VerificationCoverage = () =>
        {
            if (checks++ == 0)
            {
                File.WriteAllText(Path.Combine(_root, "Code.cs"), "class EditedDuringReuse { }");
            }
            return null;
        };

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Run!.RunId).ShouldNotBe(startup.RunId);
        (result.Attempts).ShouldBe(2);
        (result.SourceFingerprint).ShouldBe(SourceFingerprinter.Compute(_root));
    }

    [Fact]
    public async Task AfterEdit_RequestsForcedRunBoundToEditedSource()
    {
        await StartAsync();
        var startup = _state.LastRun!;
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Source).ShouldBe(VerificationSource.Forced);
        (result.Run!.RunId).ShouldNotBe(startup.RunId);
        (result.SourceFingerprint).ShouldBe(SourceFingerprinter.Compute(_root));
        (result.Run.SourceAfter).ShouldBe(result.SourceFingerprint);
    }

    [Fact]
    public async Task SourceEditDuringCoverageEvaluation_RetriesBeforeAcceptingRun()
    {
        await StartAsync();
        var projectPath = Path.Combine(_root, "App.csproj");
        File.WriteAllText(projectPath, "<Project />");
        var coverageChecks = 0;
        _impact.VerificationCoverage = () =>
        {
            if (Interlocked.Increment(ref coverageChecks) == 1)
            {
                File.WriteAllText(projectPath,
                    """<Project><ItemGroup><ProjectReference Include="../External/External.csproj" /></ItemGroup></Project>""");
                return null;
            }

            return "A newly added ProjectReference is outside the source fingerprint.";
        };

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.NotFullScope);
        (result.Attempts).ShouldBe(1);
        (result.Run).ShouldBeNull();
        // Verification re-evaluates once; the watcher-triggered full run may also capture its own coverage.
        (coverageChecks >= 2).ShouldBeTrue($"coverage checks: {coverageChecks}");
    }

    [Fact]
    public async Task FailingTest_IsTestsFailed()
    {
        await StartAsync();
        _runner.FailingTest = "A.Tests.Test1";
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.TestsFailed);
        (result.Run!.IsCurrentFullResult).ShouldBeTrue();
    }

    [Fact]
    public async Task BuildFailure_IsBuildFailedWithRunDiagnostics_AndIsReused()
    {
        await StartAsync();
        _build.Fail = true;
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Broken {");

        var first = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);
        var second = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (first.Verdict).ShouldBe(VerificationVerdict.BuildFailed);
        (first.Run!.Build!.Errors).ShouldContain("CS0001: boom");
        (second.Source).ShouldBe(VerificationSource.Reused);
        (second.Run!.RunId).ShouldBe(first.Run.RunId);
    }

    [Fact]
    public async Task EditDuringRun_RetriesUntilResultIsCurrent()
    {
        await StartAsync();
        var edits = 0;
        _runner.DuringRun = () =>
        {
            if (edits++ == 0)
            {
                File.WriteAllText(Path.Combine(_root, "Code.cs"), "class DuringRun { }");
            }
        };
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Attempts).ShouldBe(2);
        (result.Run!.SourceAfter).ShouldBe(SourceFingerprinter.Compute(_root));
    }

    [Fact]
    public async Task ContinuousEdits_GiveUpWithoutPassing()
    {
        await StartAsync();
        _orchestrator.MaxVerificationAttempts = 2;
        var edits = 0;
        _runner.DuringRun = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), $"class C{edits++} {{ }}");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.Stale);
        (result.Attempts).ShouldBe(2);
        (result.Reason).ShouldContain("Gave up");
    }

    [Fact]
    public async Task ContinuousEdits_DefaultBoundIsTwoRetries()
    {
        await StartAsync();
        var edits = 0;
        _runner.DuringRun = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), $"class C{edits++} {{ }}");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.Stale);
        (result.Attempts).ShouldBe(3);
    }

    [Fact]
    public async Task CancelledOnEveryAttempt_ExhaustsAsStaleNotCancelled()
    {
        await StartAsync();
        _runner.DuringRun = () => throw new OperationCanceledException();
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.Stale);
        (result.Attempts).ShouldBe(3);
        (result.Reason).ShouldContain("Gave up");
        (result.Run!.Status).ShouldBe(TestRunStatus.Cancelled);
    }

    [Fact]
    public async Task SupersededForcedRun_IsRetried()
    {
        await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        _runner.DuringRun = () =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                // Simulates the agent's own edit being raised by the watcher mid-run: the watcher
                // trigger supersedes (cancels) the forced run.
                _watcher.TriggerChange(new FileChangeBatch(
                    [new FileChangeEvent(Path.Combine(_root, "Code.cs"), WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
                _ = release.Task.Wait(TimeSpan.FromSeconds(5));
                throw new OperationCanceledException();
            }
        };
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        var verify = Task.Run(() => _orchestrator.VerifyAsync(Timeout, CancellationToken.None));
        release.SetResult();
        var result = await verify;

        (result.Verdict).ShouldBe(VerificationVerdict.Passed);
        (result.Attempts >= 2).ShouldBeTrue();
        (result.Run!.IsCurrentFullResult).ShouldBeTrue();
    }

    [Fact]
    public async Task UserFilter_IsNotFullScope()
    {
        await StartAsync();
        _state.TestFilter = "Category=Fast";

        var result = await _orchestrator.VerifyAsync(Timeout, CancellationToken.None);

        (result.Verdict).ShouldBe(VerificationVerdict.NotFullScope);
        (result.Run).ShouldBeNull();
    }

    [Fact]
    public async Task Timeout_ReturnsTimedOutAndRunContinues()
    {
        await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.DuringRun = () => release.Task.Wait(TimeSpan.FromSeconds(10));
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Edited { }");

        // The stub runner blocks synchronously, so keep it off the test thread.
        var result = await Task.Run(() => _orchestrator.VerifyAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None));
        release.SetResult();

        (result.Verdict).ShouldBe(VerificationVerdict.TimedOut);
        (result.Run).ShouldNotBeNull();
    }

    [Fact]
    public async Task ActiveForcedRun_IsAwaitedNotDuplicated()
    {
        await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        _runner.DuringRun = () =>
        {
            _ = Interlocked.Increment(ref runs);
            _ = release.Task.Wait(TimeSpan.FromSeconds(10));
        };

        var forced = Task.Run(_orchestrator.RequestRunAsync);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref runs) == 0)
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue();
            await Task.Delay(10, _ct);
        }

        var verify = Task.Run(() => _orchestrator.VerifyAsync(Timeout, CancellationToken.None));
        await Task.Delay(50, _ct);
        release.SetResult();
        var run = await forced;
        var result = await verify;

        (result.Source).ShouldBe(VerificationSource.AwaitedActive);
        (result.Run!.RunId).ShouldBe(run!.RunId);
        (runs).ShouldBe(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task VerifyQueuesBehindAnActiveSelectiveRunWithoutCancellingIt(bool cancelVerification, bool runNext)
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
                _ = release.Task.Wait(Timeout);
            }
        };
        scheduler.Changed += OnQueueChanged;
        var change = Task.Run(() => watcher.TriggerChange(new FileChangeBatch(
            [new FileChangeEvent(Path.Combine(_root, "Code.cs"), WatcherChangeTypes.Changed, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow)), _ct);
        try
        {
            await entered.Task.WaitAsync(Timeout, _ct);
            var selectiveId = (state.CurrentRun).ShouldBeOfType<TestRunRecord>().RunId;
            var verify = Task.Run(() => orchestrator.VerifyAsync(Timeout, _ct), _ct);
            try
            {
                var id = await queued.Task.WaitAsync(Timeout, _ct);
                (state.CurrentRun?.RunId).ShouldBe(selectiveId);
                if (cancelVerification)
                {
                    (await scheduler.TryCancelAsync(id, "Cancelled by user.", WorkCancellationOrigin.User)).ShouldBeTrue();
                    var cancelled = await verify.WaitAsync(Timeout, _ct);
                    (cancelled.Verdict).ShouldBe(VerificationVerdict.Cancelled);
                    (state.CurrentRun?.RunId).ShouldBe(selectiveId);
                }
                else if (runNext)
                {
                    (await scheduler.TryRunNextAsync(id)).ShouldBeTrue();
                }
            }
            finally
            {
                _ = release.TrySetResult();
            }

            var result = await verify.WaitAsync(Timeout, _ct);
            (result.Verdict).ShouldBe(cancelVerification ? VerificationVerdict.Cancelled : VerificationVerdict.Passed);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);
            var selective = (state.RecentRuns).Where(run => run.RunId == selectiveId).ShouldHaveSingleItem();
            (selective.Status).ShouldBe(TestRunStatus.Completed);
            (calls).ShouldBe(cancelVerification ? 1 : 2);
            if (runNext)
            {
                await scheduler.SettledAsync().WaitAsync(_ct);
                (scheduler.Snapshot.Items).Any(item => item.Kind == WorkKind.Plan
                    && item.Origin.RunId == result.Run!.RunId && item.Lane == WorkLane.Interactive).ShouldBeTrue();
            }
        }
        finally
        {
            _ = release.TrySetResult();
            scheduler.Changed -= OnQueueChanged;
            await change.WaitAsync(Timeout, _ct);
        }

        void OnQueueChanged(QueueSnapshot snapshot)
        {
            if (snapshot.Items.FirstOrDefault(item => item.Kind == WorkKind.Plan && item.Origin.Trigger == "Verify"
                && item.Lane == WorkLane.Bulk && item.State == WorkState.WaitingForResource) is { } item)
            {
                _ = queued.TrySetResult(item.Id);
            }
        }
    }

    [Theory]
    [InlineData(WorkCancellationOrigin.User, VerificationVerdict.Cancelled, 2)]
    [InlineData(WorkCancellationOrigin.Internal, VerificationVerdict.Passed, 3)]
    public async Task CancellingScheduledBuildDuringVerifyRespectsCancellationOrigin(
        WorkCancellationOrigin origin, VerificationVerdict expectedVerdict, int expectedBuildCalls)
    {
        await using var scheduler = new EngineScheduler();
        var solution = Path.Combine(_root, "App.slnx");
        var workspace = new InPlaceWorkspace(new WorkspaceId(_root), _root, solution, _root, 0);
        var state = new PistonState();
        var watcher = new StubFileWatcherService();
        var innerBuild = new GatedSecondBuildService();
        var scheduledBuild = new ScheduledBuildService(innerBuild, scheduler, workspace);
        var runner = new ProvenanceTestRunner();
        await using var orchestrator = new PistonOrchestrator(
            watcher, scheduledBuild, runner, _impact, state,
            null, null, false, NullActivityEventSink.Instance, scheduler, workspace);
        await orchestrator.StartAsync(solution);
        await orchestrator.AwaitPipelinesDrainedAsync(_ct);

        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int X => 42; }");
        var verify = Task.Run(() => orchestrator.VerifyAsync(Timeout, _ct), _ct);
        try
        {
            await innerBuild.SecondStarted.Task.WaitAsync(Timeout, _ct);
            await scheduler.SettledAsync().WaitAsync(Timeout, _ct);
            var buildItem = (scheduler.Snapshot.Items).Where(item => item.Kind == WorkKind.Build && item.State == WorkState.Running).ShouldHaveSingleItem();

            var reason = origin == WorkCancellationOrigin.User ? "Cancelled by user." : "Superseded by newer input.";
            (await scheduler.TryCancelAsync(buildItem.Id, reason, origin)).ShouldBeTrue();
            var result = await verify.WaitAsync(Timeout, _ct);

            (result.Verdict).ShouldBe(expectedVerdict);
            (innerBuild.Calls).ShouldBe(expectedBuildCalls);
            if (origin == WorkCancellationOrigin.User)
            {
                (result.Attempts).ShouldBe(1);
                (result.Run?.CancelledByUser).ShouldBeTrue();
            }
        }
        finally
        {
            _ = innerBuild.ReleaseSecond.TrySetResult();
        }
    }

    private sealed class GatedSecondBuildService : IBuildService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
            BuildAsync(solutionPath, null, null, ct);

        public Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct) =>
            BuildAsync(solutionPath, projectPaths, null, ct);

        public async Task<BuildResult> BuildAsync(
            string solutionPath, IReadOnlyList<string>? projectPaths, Action<string>? onProjectBuilt, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 2)
            {
                _ = SecondStarted.TrySetResult();
                await ReleaseSecond.Task.WaitAsync(ct);
            }

            return new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.FromMilliseconds(1));
        }
    }
}
