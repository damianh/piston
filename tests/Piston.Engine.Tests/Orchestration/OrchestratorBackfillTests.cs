// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Coverage;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorBackfillTests : IDisposable
{
    private const string Project = "/src/A.Tests/A.Tests.csproj";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-backfill-").FullName;
    private readonly PistonState _state = new();
    private readonly SqliteCoverageStore _store = new();
    private readonly ClassRunner _runner = new();
    private readonly RecordingProcessor _processor = new();
    private readonly ProvenanceImpactAnalyzer _analyzer = new([Project]);
    private readonly PistonOrchestrator _orchestrator;

    public OrchestratorBackfillTests()
    {
        File.WriteAllText(Path.Combine(_root, "App.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { }");
        _orchestrator = new PistonOrchestrator(
            new StubFileWatcherService(), new ProvenanceBuildService(), _runner, _analyzer,
            _state, _store, _processor, coverageEnabled: true)
        {
            BackfillGranularity = ImpactGranularity.Class,
            BackfillDelay = TimeSpan.Zero,
        };
    }

    public void Dispose()
    {
        _orchestrator.Dispose();
        _store.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private async Task StartAsync()
    {
        var previousBackfill = _orchestrator.BackfillTask;
        await _orchestrator.StartAsync(Path.Combine(_root, "App.slnx"));
        await WaitForAsync(() => _state.LastRun is { Trigger: TestRunTrigger.Startup } run
            && _state.ProjectCoverage.TryGetValue(Project, out var coverage) && coverage.RunId == run.RunId
            && !_state.IsPublishingResults);
        if (_orchestrator.BackfillGranularity is not null && _state.CoverageError is null)
        {
            await WaitForAsync(() => !ReferenceEquals(previousBackfill, _orchestrator.BackfillTask));
        }
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met.");
            }

            await Task.Delay(10, _ct);
        }
    }

    [Fact]
    public async Task CompletedRunPublishesResultsCoverageAndPhaseTogether()
    {
        _orchestrator.BackfillGranularity = null;
        var snapshots = new ConcurrentQueue<EngineSnapshot>();
        _state.StateChanged += () => snapshots.Enqueue(_state.Snapshot);

        await StartAsync();
        await _orchestrator.AwaitPipelinesDrainedAsync(_ct);

        var run = _state.LastRun!;
        var terminal = snapshots.Where(snapshot => snapshot.LastRun?.RunId == run.RunId).ToArray();
        (terminal).ShouldNotBeEmpty();
        foreach (var snapshot in terminal)
{
    {
            (snapshot.CurrentRun).ShouldBeNull();
            (snapshot.Phase).ShouldBe(PistonPhase.Watching);
            (snapshot.ProjectCoverage[Project].RunId).ShouldBe(run.RunId);
            (snapshot.TestSuites).ShouldNotBeEmpty();
            foreach (var suite in snapshot.TestSuites)
{
    (suite.RunId).ShouldBe(run.RunId);
};
        }
};
    }

    [Fact]
    public async Task AddingUnknownProjectsPreservesConcurrentCoveragePublication()
    {
        const string other = "/src/B.Tests/B.Tests.csproj";
        _state.ProjectCoverage = new Dictionary<string, ProjectCoverageStatus>
        {
            [Project] = new(Project, CoverageCollectionStatus.Unknown, "Before", null),
        };
        var writerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var projectsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() => _state.UpdateSnapshot(snapshot =>
        {
            _ = writerEntered.TrySetResult();
            if (!releaseWriter.Task.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("Coverage writer was not released.");
            }

            var coverage = new Dictionary<string, ProjectCoverageStatus>(snapshot.ProjectCoverage)
            {
                [Project] = new(Project, CoverageCollectionStatus.Measured, null, "run"),
            };
            return snapshot with { ProjectCoverage = coverage };
        }), _ct);
        Task? add = null;
        try
        {
            await writerEntered.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            add = Task.Run(() => _orchestrator.AddUnknownCoverageProjects(new SignallingProjects(other, projectsRead)), _ct);
            await projectsRead.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
        }
        finally
        {
            _ = releaseWriter.TrySetResult();
        }

        await Task.WhenAll(writer, add!).WaitAsync(TimeSpan.FromSeconds(30), _ct);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[other].Status).ShouldBe(CoverageCollectionStatus.Unknown);
    }

    [Fact]
    public async Task WhenIdle_MeasuresEachClassAloneAndRecordsClassUnits()
    {
        await StartAsync();
        await WaitForAsync(() => _processor.Recorded.Count == 2);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_runner.Filters.Where(f => f is not null)).ShouldBe([@"FullyQualifiedName~A.Tests.Bar.", @"FullyQualifiedName~A.Tests.Foo."]);
        foreach (var r in _processor.Recorded)
{
    (r.Granularity).ShouldBe(ImpactGranularity.Class);
};
        var units = _processor.Recorded.SelectMany(r => r.Units).ToList();
        (units.Select(u => u.UnitKey)).ShouldBe(["A.Tests.Bar", "A.Tests.Foo"]);
        foreach (var u in units)
{
    (u.Merge).ShouldBeFalse();
};
        (units[1].TestFqns).ShouldBe(["A.Tests.Foo.One", "A.Tests.Foo.Two"]);
        (_state.ImpactBackfill).ShouldBeNull();

        // Measured units are current, so the next idle period measures nothing.
        _ = await _orchestrator.RequestRunAsync();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (_processor.Recorded.Count).ShouldBe(2);
    }

    [Fact]
    public async Task EditDuringImpactRecordingDoesNotPublishBackfill()
    {
        _processor.BeforeImpactCommit = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int Value; }");
        await StartAsync();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_processor.ImpactCommitAttempted).ShouldBeTrue();
        (_processor.Recorded).ShouldBeEmpty();
        (_store.GetUnits(Project, ImpactGranularity.Class)).ShouldBeEmpty();
    }

    [Fact]
    public async Task UserCancelledMappingDoesNotAbortOtherUnitsOrMarkTheUnitAsFailed()
    {
        _runner.CancelFirstFiltered = true;
        var temporary = Directory.CreateTempSubdirectory("piston-cancelled-mapping-").FullName;
        _runner.CancelledTemporaryDirectory = temporary;
        try
        {
            await StartAsync();
            await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

            (Directory.Exists(temporary)).ShouldBeFalse();
            (_processor.Recorded.SelectMany(record => record.Units).Select(unit => unit.UnitKey)).ShouldBe(["A.Tests.Foo"]);

            _ = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
            await _orchestrator.AwaitPipelinesDrainedAsync(_ct);
            await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (_processor.Recorded.SelectMany(record => record.Units)).Any(unit => unit.UnitKey == "A.Tests.Bar").ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(temporary))
            {
                Directory.Delete(temporary, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FrameworkChangeInvalidatesFineUnitsBeforeBackfillCanRemeasureThem()
    {
        _runner.TargetFramework = "net8.0";
        await StartAsync();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        var originalUnits = _store.GetUnits(Project, ImpactGranularity.Class);
        (originalUnits.Count).ShouldBe(2);
        foreach (var unit in originalUnits)
{
    foreach (var key in unit.TestResultKeys!)
{
    (key).EndsWith(" [net8.0]", StringComparison.Ordinal).ShouldBeTrue();
};
};

        _analyzer.TargetFrameworkCount = 2;
        _runner.MultiTargetTests = true;
        _runner.MultiTargetForegroundReports = true;
        _runner.BlockFiltered = true;
        var unitsDuringCoverageProcessing = -1;
        _processor.OnProcess = () => unitsDuringCoverageProcessing = _store.GetUnits(Project, ImpactGranularity.Class).Count;
        var previousBackfill = _orchestrator.BackfillTask;

        var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await WaitForAsync(() => !ReferenceEquals(previousBackfill, _orchestrator.BackfillTask));
        await _runner.FilteredStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (unitsDuringCoverageProcessing).ShouldBe(0);
        (_store.GetUnits(Project, ImpactGranularity.Class)).ShouldBeEmpty();
        (_processor.Recorded.Count).ShouldBe(2);
    }

    [Fact]
    public async Task SkippedTestInvalidatesItsClassBeforeCoveragePublication()
    {
        await StartAsync();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (_store.GetUnits(Project, ImpactGranularity.Class).Count).ShouldBe(2);

        _runner.SkippedTest = "A.Tests.Foo.Two";
        _orchestrator.BackfillDelay = TimeSpan.FromMinutes(1);
        var unitsDuringCoverageProcessing = Array.Empty<string>();
        _processor.OnProcess = () => unitsDuringCoverageProcessing = _store.GetUnits(Project, ImpactGranularity.Class)
            .Select(unit => unit.UnitKey).ToArray();

        var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        ((run.Tests).Where(test => test.FullyQualifiedName == _runner.SkippedTest).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Skipped);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (unitsDuringCoverageProcessing).ShouldBe(["A.Tests.Bar"]);
        (_store.GetUnits(Project, ImpactGranularity.Class).Select(unit => unit.UnitKey)).ShouldBe(["A.Tests.Bar"]);
    }

    [Fact]
    public async Task ANewRunCancelsTheBackfill()
    {
        _runner.BlockFiltered = true;
        await StartAsync();
        await _runner.FilteredStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (_state.ImpactBackfill).ShouldNotBeNull();

        var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (run!.Status).ShouldBe(TestRunStatus.Completed);
        (_runner.FilteredCancelled).ShouldBeTrue();
        (_processor.Recorded).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackfillResourceWait_IsPublishedAndCleared_OnAcquisitionOrCancellation(bool cancel)
    {
        _runner.ReportResourceWaits = true;
        _runner.BlockFiltered = cancel;
        var observed = new ConcurrentQueue<(ProjectRunStatus? Status, bool Waiting)>();
        _state.StateChanged += () =>
        {
            if (_state.ImpactBackfill is not null)
            {
                observed.Enqueue((
                    _state.ProjectStatuses.TryGetValue(Project, out var status) ? status : null,
                    _state.ProjectResourceWaits.ContainsKey(Project)));
            }
        };
        await StartAsync();
        if (cancel)
        {
            await _runner.FilteredStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (_state.ProjectResourceWaits.ContainsKey(Project)).ShouldBeTrue();
            _orchestrator.BackfillGranularity = null;
            _ = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (_runner.FilteredCancelled).ShouldBeTrue();
        }
        else
        {
            await WaitForAsync(() => _processor.Recorded.Count == 2);
        }

        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (observed).ShouldContain((ProjectRunStatus.WaitingForResources, true));
        if (!cancel)
        {
            (observed).ShouldContain((ProjectRunStatus.Pending, false));
            (observed).ShouldContain((ProjectRunStatus.Running, false));
        }
        (_state.ProjectResourceWaits).ShouldBeEmpty();
        (_state.ProjectStatuses[Project]).ShouldBe(ProjectRunStatus.Completed);
    }

    [Fact]
    public async Task IsOffWithoutAGranularity()
    {
        _orchestrator.BackfillGranularity = null;
        await StartAsync();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        foreach (var f in _runner.Filters)
{
    (f).ShouldBeNull();
};
    }

    [Theory]
    [InlineData("test", 3)]
    [InlineData("class", 2)]
    [InlineData("off", 0)]
    public async Task MissingCollectorSuppressesBackfillUntilAValidUnfilteredRun(
        string mode, int expectedUnits)
    {
        ImpactGranularity? granularity = mode switch
        {
            "test" => ImpactGranularity.Test,
            "class" => ImpactGranularity.Class,
            "off" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        _orchestrator.BackfillGranularity = granularity;
        _runner.ProduceCoverageReports = false;
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        var unavailable = _state.ProjectCoverage[Project];
        (unavailable.Status).ShouldBe(CoverageCollectionStatus.Unavailable);
        (unavailable.Message).ShouldBe("Collector missing.");
        (unavailable.RunId).ShouldBe(_state.LastRun!.RunId);
        (_state.LastRun.Status).ShouldBe(TestRunStatus.Completed);
        (_state.LastRun.Tests.Count()).ShouldBe(3);
        foreach (var test in _state.LastRun.Tests)
{
    (test.Status).ShouldBe(TestStatus.Passed);
};
        (_processor.Recorded).ShouldBeEmpty();
        foreach (var filter in _runner.Filters)
{
    (filter).ShouldBeNull();
};

        _runner.ProduceCoverageReports = true;
        var recovered = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (recovered!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[Project].RunId).ShouldBe(recovered.RunId);
        (_processor.Recorded.Count).ShouldBe(expectedUnits);
        if (granularity is not null)
        {
            foreach (var record in _processor.Recorded)
{
    (record.Granularity).ShouldBe(granularity);
};
        }

        var filters = _runner.Filters.OfType<string>().Order(StringComparer.Ordinal);
        (filters).ShouldBe(granularity switch
        {
            ImpactGranularity.Test =>
            [
                "FullyQualifiedName=A.Tests.Bar.One",
                "FullyQualifiedName=A.Tests.Foo.One",
                "FullyQualifiedName=A.Tests.Foo.Two",
            ],
            ImpactGranularity.Class =>
            [
                "FullyQualifiedName~A.Tests.Bar.",
                "FullyQualifiedName~A.Tests.Foo.",
            ],
            _ => Array.Empty<string>(),
        });
    }

    [Fact]
    public async Task InvalidReportFailsMeasurementWithoutFailingTestsAndRecoversOnNextFullRun()
    {
        _processor.ReportError = "Invalid coverage XML.";
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.LastRun!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.LastRun.Tests.Count()).ShouldBe(3);
        foreach (var test in _state.LastRun.Tests)
{
    (test.Status).ShouldBe(TestStatus.Passed);
};
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Failed);
        (_state.ProjectCoverage[Project].Message).ShouldBe("Invalid coverage XML.");
        (_processor.Recorded).ShouldBeEmpty();

        _processor.ReportError = null;
        var recovered = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[Project].RunId).ShouldBe(recovered!.RunId);
        (_processor.Recorded.Count).ShouldBe(2);
    }

    [Fact]
    public async Task PartialMultiTargetReportsSuppressBackfillAndCannotReplaceFullEvidence()
    {
        const string issue = "The test run produced 1 coverage report(s) for 2 target frameworks.";
        _runner.ReportIssue = issue;
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.LastRun!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Partial);
        (_state.ProjectCoverage[Project].Message).ShouldBe(issue);
        ((_processor.Processed).ShouldHaveSingleItem().IsFull).ShouldBeFalse();
        (_processor.Recorded).ShouldBeEmpty();
        foreach (var filter in _runner.Filters)
{
    (filter).ShouldBeNull();
};

        _runner.ReportIssue = null;
        var recovered = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (recovered!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_processor.Processed.Last().IsFull).ShouldBeTrue();
        (_processor.Recorded.Count).ShouldBe(2);
    }

    [Theory]
    [InlineData(2, "The test run produced 1 coverage report(s) for 2 target frameworks.")]
    [InlineData(0, "The number of target frameworks could not be verified.")]
    public async Task MissingFrameworkResultsCannotMakeOneReportACompleteMeasurement(
        int frameworkCount, string expectedIssue)
    {
        _analyzer.TargetFrameworkCount = frameworkCount;
        _runner.TargetFramework = "net8.0";
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.LastRun!.Status).ShouldBe(TestRunStatus.Completed);
        foreach (var test in _state.LastRun.Tests)
{
    {
            (test.Status).ShouldBe(TestStatus.Passed);
            (test.TargetFramework).ShouldBe("net8.0");
        }
};
        (_state.LastRun.Tests.Count()).ShouldBe(3);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Partial);
        (_state.ProjectCoverage[Project].Message).ShouldBe(expectedIssue);
        ((_processor.Processed).ShouldHaveSingleItem().IsFull).ShouldBeFalse();
        ((_processor.Processed[0].Impact!.Units).ShouldHaveSingleItem().Merge).ShouldBeTrue();
        (_processor.Recorded).ShouldBeEmpty();
        foreach (var filter in _runner.Filters)
{
    (filter).ShouldBeNull();
};
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackfillRejectsReportedPartialCoverageAndFrameworkReportShortfalls(bool shortfall)
    {
        _analyzer.TargetFrameworkCount = shortfall ? 2 : 1;
        _runner.MultiTargetForegroundReports = shortfall;
        _runner.FilteredReportIssue = shortfall ? null : "Only part of the coverage was collected.";
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        ((_processor.Processed).ShouldHaveSingleItem().IsFull).ShouldBeTrue();
        (_runner.Filters.Count(filter => filter is not null)).ShouldBe(2);
        (_processor.Recorded).ShouldBeEmpty();
        (_store.GetUnits(Project, ImpactGranularity.Class)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SkippedTestsRemainInRunCoverageButAreNotIndividuallyMeasuredByBackfill()
    {
        _orchestrator.BackfillGranularity = ImpactGranularity.Test;
        _runner.SkippedTest = "A.Tests.Foo.Two";
        _runner.FailedTest = "A.Tests.Bar.One";
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        var statuses = _state.LastRun!.Tests.ToDictionary(test => test.FullyQualifiedName, test => test.Status);
        (statuses["A.Tests.Foo.Two"]).ShouldBe(TestStatus.Skipped);
        (statuses["A.Tests.Bar.One"]).ShouldBe(TestStatus.Failed);
        (statuses["A.Tests.Foo.One"]).ShouldBe(TestStatus.Passed);
        var processed = (_processor.Processed).ShouldHaveSingleItem();
        (processed.Tests.Order(StringComparer.Ordinal)).ShouldBe(["A.Tests.Bar.One", "A.Tests.Foo.One", "A.Tests.Foo.Two"]);
        ((processed.Impact!.Units).ShouldHaveSingleItem().TestFqns.Order(StringComparer.Ordinal)).ShouldBe(["A.Tests.Bar.One", "A.Tests.Foo.One", "A.Tests.Foo.Two"]);
        foreach (var record in _processor.Recorded)
{
    (record.Granularity).ShouldBe(ImpactGranularity.Test);
};
        (_processor.Recorded.SelectMany(record => record.Units).Select(unit => unit.UnitKey).Order(StringComparer.Ordinal)).ShouldBe(["A.Tests.Bar.One", "A.Tests.Foo.One"]);
        (_runner.Filters).ShouldContain("FullyQualifiedName=A.Tests.Foo.Two");
        (_store.GetUnits(Project, ImpactGranularity.Test)).Any(unit => unit.UnitKey == "A.Tests.Foo.Two").ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackfillDoesNotCreditATestWhenOneTargetFrameworkSkippedOrOmittedIt(bool skipped)
    {
        _orchestrator.BackfillGranularity = ImpactGranularity.Test;
        _analyzer.TargetFrameworkCount = 2;
        _runner.MultiTargetTests = true;
        _runner.MultiTargetForegroundReports = true;
        _runner.MultiTargetFilteredReports = true;
        _runner.FilteredSkippedFramework = skipped ? "net9.0" : null;
        _runner.FilteredMissingFramework = skipped ? null : "net9.0";

        await StartAsync();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.LastRun!.Tests.Count()).ShouldBe(6);
        foreach (var test in _state.LastRun.Tests)
{
    (test.Status).ShouldBe(TestStatus.Passed);
};
        (_runner.Filters.Count(filter => filter is not null)).ShouldBe(3);
        (_processor.Recorded).ShouldBeEmpty();
        (_store.GetUnits(Project, ImpactGranularity.Test)).ShouldBeEmpty();
    }

    [Fact]
    public async Task BackfillPublishesImpactUpdatesAsResultsUpdates()
    {
        var publishing = new List<bool>();
        _processor.OnRecord = () => publishing.Add(_state.IsPublishingResults);

        await StartAsync();
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (publishing).ShouldBe([true, true]);
        (_state.IsPublishingResults).ShouldBeFalse();
    }

    [Fact]
    public async Task CoverageStorageFailureRemainsVisibleUntilEngineRestart()
    {
        _processor.ProcessingFailure = "database locked";
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.LastRun!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.LastRun.Tests.Count()).ShouldBe(3);
        foreach (var test in _state.LastRun.Tests)
{
    (test.Status).ShouldBe(TestStatus.Passed);
};
        (_state.CoverageError).Contains("database locked", StringComparison.Ordinal).ShouldBeTrue();
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Failed);
        (_processor.Recorded).ShouldBeEmpty();
        ((() => _orchestrator.GetCoverageReport()).ShouldThrowExactly<InvalidOperationException>().Message).Contains("database locked", StringComparison.Ordinal).ShouldBeTrue();

        _orchestrator.ClearResults(_root);
        (_state.CoverageError).Contains("database locked", StringComparison.Ordinal).ShouldBeTrue();
        (_state.ProjectCoverage).ShouldBeEmpty();

        _processor.ProcessingFailure = null;
        var next = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        await _orchestrator.BackfillTask.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (next!.Status).ShouldBe(TestRunStatus.Completed);
        (_state.CoverageError).Contains("database locked", StringComparison.Ordinal).ShouldBeTrue();
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Failed);
        (_state.ProjectCoverage[Project].RunId).ShouldBe(next.RunId);
        _ = (_processor.Processed).ShouldHaveSingleItem();
        (_processor.Recorded).ShouldBeEmpty();
    }

    [Fact]
    public async Task FilteredRunCannotEstablishCompleteCoverageUntilAnUnfilteredRun()
    {
        _orchestrator.BackfillGranularity = null;
        _state.TestFilter = "FullyQualifiedName~A.Tests.Foo.";
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));

        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Partial);
        (_state.ProjectCoverage[Project].Message).Contains("unfiltered", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
        (_state.LastRun!.Tests.Select(test => test.FullyQualifiedName)).ShouldBe(["A.Tests.Foo.One", "A.Tests.Foo.Two"]);

        _state.TestFilter = null;
        var full = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[Project].RunId).ShouldBe(full!.RunId);
        _state.TestFilter = "FullyQualifiedName~A.Tests.Foo.";
        var filtered = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[Project].RunId).ShouldBe(filtered!.RunId);
    }

    [Fact]
    public async Task SourceChangeDuringRunMakesCoverageUnknownUntilFreshMeasurement()
    {
        _orchestrator.BackfillGranularity = null;
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        _runner.OnForegroundRun = () => File.WriteAllText(Path.Combine(_root, "Code.cs"), "class Code { int Value; }");

        var stale = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (stale!.Freshness).ShouldBe(ResultFreshness.Stale);
        (stale.Status).ShouldBe(TestRunStatus.Incomplete);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Unknown);
        (_state.ProjectCoverage[Project].Message).Contains("superseded", StringComparison.Ordinal).ShouldBeTrue();
        _runner.OnForegroundRun = null;
        var fresh = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
        (fresh!.Freshness).ShouldBe(ResultFreshness.Current);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[Project].RunId).ShouldBe(fresh.RunId);
    }

    [Fact]
    public async Task StartupRunInTheProjectScope_MeasuresCoverage()
    {
        _orchestrator.BackfillGranularity = null;
        _analyzer.SourceScope = SourceInputScope.ForProjects(Path.Combine(_root, "App.slnx"), [CreateProject()], []);

        await StartAsync();

        (_state.LastRun!.Freshness).ShouldBe(ResultFreshness.Current);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
    }

    [Fact]
    public async Task ScopeNarrowedFromTheDirectoryDuringRun_MeasuresCoverage()
    {
        _orchestrator.BackfillGranularity = null;
        await StartAsync();
        var narrowed = SourceInputScope.ForProjects(Path.Combine(_root, "App.slnx"), [CreateProject()], []);
        _runner.OnForegroundRun = () => _analyzer.SourceScope = narrowed;

        var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (run!.Freshness).ShouldBe(ResultFreshness.Current);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);
        (_state.ProjectCoverage[Project].RunId).ShouldBe(run.RunId);
    }

    [Fact]
    public async Task ScopeWidenedByAnInputDeletedBeforeTheScan_SkipsCoverage()
    {
        _orchestrator.BackfillGranularity = null;
        var project = CreateProject();
        _analyzer.SourceScope = SourceInputScope.ForProjects(Path.Combine(_root, "App.slnx"), [project], []);
        await StartAsync();
        var processed = _processor.Processed.Count;
        var shared = Path.Combine(_root, "Shared", "Shared.props");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
        File.WriteAllText(shared, "<Project />");
        var widened = SourceInputScope.ForProjects(Path.Combine(_root, "App.slnx"), [project], [shared]);
        _runner.OnForegroundRun = () =>
        {
            _analyzer.SourceScope = widened;
            File.Delete(shared);
        };

        var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

        (run.SourceAfter).ShouldBe(run!.SourceBefore);
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Partial);
        (_state.ProjectCoverage[Project].Message).Contains("could not be verified", StringComparison.Ordinal).ShouldBeTrue();
        (_processor.Processed.Count).ShouldBe(processed);
    }

    private string CreateProject()
    {
        var project = Path.Combine(_root, "A", "A.csproj");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        return project;
    }

    [Fact]
    public async Task ClearResultsForgetsProjectMeasurementState()
    {
        _orchestrator.BackfillGranularity = null;
        await StartAsync();
        await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
        (_state.ProjectCoverage[Project].Status).ShouldBe(CoverageCollectionStatus.Measured);

        _orchestrator.ClearResults(_root);

        (_state.ProjectCoverage).ShouldBeEmpty();
        (_state.HasCoverageData).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResultsDirectoryIsRemovedAfterAttachmentsAreRetained(bool hasReport)
    {
        var results = Directory.CreateTempSubdirectory("piston-").FullName;
        try
        {
            var attachmentPath = Path.Combine(results, "attachment.txt");
            File.WriteAllText(attachmentPath, "retained test attachment");
            var reportPath = Path.Combine(results, "coverage.cobertura.xml");
            if (hasReport)
            {
                File.WriteAllText(reportPath, "fake report consumed by the fake processor");
            }

            var sawReportDuringProcessing = false;
            _orchestrator.BackfillGranularity = null;
            _orchestrator.ArtifactStore = new TestArtifactStore(_root);
            await StartAsync();
            await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));

            _runner.ProduceCoverageReports = hasReport;
            _runner.ReportPath = reportPath;
            _runner.TemporaryDirectory = results;
            _runner.AttachmentPath = attachmentPath;
            _processor.OnProcess = () => sawReportDuringProcessing = File.Exists(reportPath);
            var run = await _orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

            (sawReportDuringProcessing).ShouldBe(hasReport);
            (Directory.Exists(results)).ShouldBeFalse();
            var attachment = (run!.Tests.SelectMany(test => test.Attachments)).ShouldHaveSingleItem();
            (attachment.Retained).ShouldBeTrue();
            (File.ReadAllText(_orchestrator.ArtifactStore.Resolve(attachment)!)).ShouldBe("retained test attachment");
            (_state.ProjectCoverage[Project].Status).ShouldBe(hasReport ? CoverageCollectionStatus.Measured : CoverageCollectionStatus.Unavailable);
        }
        finally
        {
            if (Directory.Exists(results))
            {
                Directory.Delete(results, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ResultsDirectoryIsRemovedWhenRunnerThrowsAfterReportingAProject()
    {
        var results = Directory.CreateTempSubdirectory("piston-").FullName;
        try
        {
            var report = Path.Combine(results, "coverage.cobertura.xml");
            File.WriteAllText(report, "report");
            _orchestrator.BackfillGranularity = null;
            await StartAsync();
            await WaitForAsync(() => _state.ProjectCoverage.ContainsKey(Project));
            _runner.ReportPath = report;
            _runner.TemporaryDirectory = results;
            _runner.ThrowAfterProjectCompleted = true;

            var error = await (() => _orchestrator.RequestRunAsync()).ShouldThrowExactlyAsync<IOException>();

            (error.Message).Contains("runner failed", StringComparison.Ordinal).ShouldBeTrue();
            (Directory.Exists(results)).ShouldBeFalse();
            (_state.LastRun!.Status).ShouldBe(TestRunStatus.Faulted);
        }
        finally
        {
            if (Directory.Exists(results))
            {
                Directory.Delete(results, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ARunPublishesItsCoverageAndResultsAsOneResultsUpdate()
    {
        _orchestrator.BackfillGranularity = null;
        var observed = new List<(bool Publishing, int Suites, long Version)>();
        _processor.OnProcess = () => observed.Add((_state.IsPublishingResults, _state.TestSuites.Count, _state.ResultsVersion));

        await StartAsync();

        var duringProcessing = (observed).ShouldHaveSingleItem();
        (duringProcessing.Publishing).ShouldBeTrue();
        (duringProcessing.Suites).ShouldBe(0);
        (_state.IsPublishingResults).ShouldBeFalse();
        (_state.ResultsVersion).ShouldBe(duringProcessing.Version + 1);
        (_state.TestSuites).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task GetCoveringTests_MarksEvidenceRecordedAgainstOtherContentAsNotCurrent()
    {
        await _store.InitializeAsync(_root);
        var code = Path.Combine(_root, "Code.cs");
        await _store.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Run, "run", _store.CreateRunId(), ["A.Tests.Bar.One", "A.Tests.Foo.One"],
            [new ImpactFile(code, [new LineSpan(1, 2)], "class Code\n{ int Value = 1; }")], Merge: false));
        await _store.RecordImpactAsync(new ImpactRecording(
            Project, ImpactGranularity.Class, "A.Tests.Foo", _store.CreateRunId(), ["A.Tests.Foo.One"],
            [new ImpactFile(code, [new LineSpan(1, 1)], "class Code { }")], Merge: false));

        var tests = _orchestrator.GetCoveringTests(code)!;

        (tests.Select(t => t.TestFqn)).ShouldBe(["A.Tests.Bar.One", "A.Tests.Foo.One"]);
        ((tests[0].Granularity, tests[0].IsCurrent)).ShouldBe(("run", false));
        ((tests[1].Granularity, tests[1].IsCurrent)).ShouldBe(("class", true));
        (tests[1].ExecutedLines).ShouldBe([new CoveredLineRange(1, 1)]);
        (_orchestrator.GetCoveringTests(Path.Combine(_root, "Other.cs"))!).ShouldBeEmpty();
    }

    private sealed class ClassRunner : ITestRunnerService
    {
        private static readonly string[] Tests = ["A.Tests.Foo.One", "A.Tests.Foo.Two", "A.Tests.Bar.One"];

        public List<string?> Filters { get; } = [];
        public bool BlockFiltered { get; set; }
        public bool CancelFirstFiltered { get; set; }
        public string? CancelledTemporaryDirectory { get; set; }
        public bool ReportResourceWaits { get; set; }
        public bool ProduceCoverageReports { get; set; } = true;
        public string? ReportPath { get; set; }
        public string? ReportIssue { get; set; }
        public string? FilteredReportIssue { get; set; }
        public bool MultiTargetForegroundReports { get; set; }
        public bool MultiTargetFilteredReports { get; set; }
        public bool MultiTargetTests { get; set; }
        public string? FilteredSkippedFramework { get; set; }
        public string? FilteredMissingFramework { get; set; }
        public bool ThrowAfterProjectCompleted { get; set; }
        public string? SkippedTest { get; set; }
        public string? FailedTest { get; set; }
        public string? TargetFramework { get; set; }
        public string? TemporaryDirectory { get; set; }
        public string? AttachmentPath { get; set; }
        public Action? OnForegroundRun { get; set; }
        public TaskCompletionSource FilteredStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FilteredCancelled { get; private set; }

        public Task<TestRunResult> RunTestsAsync(string solutionPath, string? filter, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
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
            lock (Filters)
            {
                Filters.Add(filter);
            }

            if (filter is not null && CancelFirstFiltered)
            {
                CancelFirstFiltered = false;
                var partial = new ProjectTestResult(Project, [], null, [], Crashed: false)
                {
                    TemporaryDirectories = CancelledTemporaryDirectory is { } directory ? [directory] : [],
                };
                throw new ScheduledMapCoverageCancelledException(partial);
            }

            if (filter is not null && ReportResourceWaits)
            {
                callbacks.OnProjectWaiting?.Invoke(Project, new TestResourceWait(
                    TestResourceWaitState.Waiting, ["port:5432"], false,
                    [new TestResourceBlocker("port:5432", TestResourceBlockerKind.Held, 42, "/other", "/other/A.Tests.csproj", DateTimeOffset.UtcNow)],
                    0, DateTimeOffset.UtcNow, null));
            }

            if (filter is not null && BlockFiltered)
            {
                _ = FilteredStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    FilteredCancelled = true;
                    throw;
                }
            }

            callbacks.OnProjectResourcesAcquired?.Invoke(Project);
            callbacks.OnProjectStarted?.Invoke(Project);
            if (filter is null)
            {
                OnForegroundRun?.Invoke();
            }

            var exact = filter?.StartsWith("FullyQualifiedName=", StringComparison.Ordinal) == true;
            var prefix = filter?.Replace("FullyQualifiedName~", "", StringComparison.Ordinal)
                .Replace("FullyQualifiedName=", "", StringComparison.Ordinal);
            string?[] frameworks = MultiTargetTests ? ["net8.0", "net9.0"] : [TargetFramework];
            var suite = new TestSuite("A.Tests",
                [.. Tests.Where(t => prefix is null || (exact
                    ? string.Equals(t, prefix, StringComparison.Ordinal)
                    : t.StartsWith(prefix, StringComparison.Ordinal)))
                    .SelectMany(t => frameworks
                        .Where(framework => filter is null || FilteredMissingFramework is null || framework != FilteredMissingFramework)
                        .Select(framework => new TestResult(t, t,
                            t == SkippedTest || (filter is not null && framework is not null && framework == FilteredSkippedFramework)
                                ? TestStatus.Skipped : t == FailedTest ? TestStatus.Failed : TestStatus.Passed,
                            TimeSpan.Zero, null, null, null, null)
                    {
                        TargetFramework = framework,
                        Attachments = t == "A.Tests.Foo.One" && AttachmentPath is not null
                            ? [new TestAttachment(AttachmentPath)] : [],
                    }))],
                DateTimeOffset.UtcNow, TimeSpan.Zero);
            string[] reports = collectCoverage && ProduceCoverageReports
                ? [ReportPath ?? $"/nowhere/{Guid.NewGuid():N}.cobertura.xml"] : [];
            if (reports.Length > 0 && (filter is null ? MultiTargetForegroundReports : MultiTargetFilteredReports))
            {
                reports = [reports[0], $"/nowhere/{Guid.NewGuid():N}.cobertura.xml"];
            }
            var project = new ProjectTestResult(Project, [suite], null, reports, Crashed: false)
            {
                CoverageIssue = (filter is null ? ReportIssue : FilteredReportIssue ?? ReportIssue)
                    ?? (collectCoverage && !ProduceCoverageReports ? "Collector missing." : null),
                TemporaryDirectories = TemporaryDirectory is null ? [] : [TemporaryDirectory],
            };
            callbacks.OnProjectCompleted?.Invoke(project);
            if (ThrowAfterProjectCompleted)
            {
                throw new IOException("runner failed after reporting a project");
            }

            return new TestRunResult([suite], null, reports) { Projects = [project] };
        }

        public Task DiscoverTestsAsync(
            string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter,
            Action<string, IReadOnlyList<TestSuite>> onDiscovered, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class SignallingProjects(string project, TaskCompletionSource observed) : IReadOnlyList<string>
    {
        public int Count => 1;
        public string this[int index] => index == 0 ? project : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<string> GetEnumerator()
        {
            _ = observed.TrySetResult();
            yield return project;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class RecordingProcessor : ICoverageProcessor
    {
        public List<CoverageImpactOptions> Recorded { get; } = [];
        public List<(IReadOnlyList<string> Tests, CoverageImpactOptions? Impact, bool IsFull)> Processed { get; } = [];

        public Action? OnProcess { get; set; }
        public Action? OnRecord { get; set; }
        public Action? BeforeImpactCommit { get; set; }
        public bool ImpactCommitAttempted { get; private set; }
        public string? ReportError { get; set; }
        public string? ProcessingFailure { get; set; }

        public Task<CoverageProcessingResult> ProcessCoverageAsync(
            long runId, IReadOnlyList<string> coberturaXmlPaths, IReadOnlyList<string> testFqns, ICoverageStore store,
            bool isFullRun, string? sourceRoot, CoverageImpactOptions? impact, Func<Action, bool>? commit)
        {
            OnProcess?.Invoke();
            Processed.Add((testFqns, impact, isFullRun));
            if (ProcessingFailure is { } failure)
            {
                throw new IOException(failure);
            }

            return Task.FromResult(Reports(coberturaXmlPaths) with
            {
                PublicationRejected = commit is not null && !commit(() => { }),
            });
        }

        public async Task<CoverageProcessingResult> RecordImpactAsync(
            long runId, CoverageImpactOptions impact, IImpactMapStore store, string? sourceRoot, Func<Action, bool>? commit)
        {
            OnRecord?.Invoke();
            var recordings = impact.Units.Select(unit => new ImpactRecording(
                unit.ProjectPath, impact.Granularity, unit.UnitKey, runId, unit.TestFqns, [], unit.Merge)
            {
                TestResultKeys = unit.TestResultKeys,
            }).ToArray();
            bool Commit(Action action)
            {
                ImpactCommitAttempted = true;
                BeforeImpactCommit?.Invoke();
                if (commit is not null)
                {
                    return commit(action);
                }
                action();
                return true;
            }

            var stored = await store.StoreImpactAsync(recordings, Commit);
            if (stored)
            {
                lock (Recorded)
                {
                    Recorded.Add(impact);
                }
            }

            return Reports(impact.Units.SelectMany(unit => unit.ReportPaths)) with { PublicationRejected = !stored };
        }

        private CoverageProcessingResult Reports(IEnumerable<string> paths) =>
            new(paths.Distinct(StringComparer.Ordinal)
                .ToDictionary(path => path, _ => ReportError is null
                    ? new CoverageReportResult(1, null)
                    : new CoverageReportResult(0, ReportError), StringComparer.Ordinal));
    }
}
