// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Coverage;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Piston.Engine.Services;
using Piston.Engine.Tests.Coverage;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class OrchestratorCoverageTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public void RunImpactUnits_ReplacesOnlyProjectsWhoseTestsAllRanCleanly()
    {
        static ProjectTestResult Project(string path, string? error = null, bool crashed = false) => new(
            path,
            [new TestSuite("S", [Test($"{path}.T1"), Test($"{path}.T2"), Test($"{path}.T1")], DateTimeOffset.UtcNow, TimeSpan.Zero)],
            error,
            [$"{path}.xml"],
            crashed);

        var units = PistonOrchestrator.RunImpactUnits(
            [Project("A"), Project("B", error: "boom"), Project("C", crashed: true)], "/repo/s.slnx", [], [], filter: null);

        (units.Select(u => u.ProjectPath)).ShouldBe(["A", "B", "C"]);
        (units.Select(u => u.Merge)).ShouldBe([false, true, true]);
        foreach (var u in units)
{
    (u.UnitKey).ShouldBe("run");
};
        (units[0].TestFqns).ShouldBe(["A.T1", "A.T2"]);
        (units[0].ReportPaths).ShouldBe(["A.xml"]);
    }

    [Fact]
    public void RunImpactUnits_FilteredRunMerges_AndWithoutProjectsUsesTheSolution()
    {
        var filtered = PistonOrchestrator.RunImpactUnits(
            [
                new ProjectTestResult("A",
                    [new TestSuite("A", [Test("A.Test")], DateTimeOffset.UtcNow, TimeSpan.Zero)],
                    null, ["a.xml"], false),
                new ProjectTestResult("B", [], null, [], Crashed: true),
            ],
            "/repo/s.slnx", [], [], filter: "FullyQualifiedName=X");
        var solution = PistonOrchestrator.RunImpactUnits([], "/repo/s.slnx", ["r.xml"], ["T"], filter: null);

        foreach (var u in filtered)
{
    (u.Merge).ShouldBeTrue();
};
        (filtered.Select(u => u.MethodsComplete)).ShouldBe([true, false]);
        var unit = (solution).ShouldHaveSingleItem();
        (unit.ProjectPath).ShouldBe("/repo/s.slnx");
        (unit.ReportPaths).ShouldBe(["r.xml"]);
        (unit.TestFqns).ShouldBe(["T"]);
    }

    [Fact]
    public void RunImpactUnits_ExcludesSupersededAndCancelledProjects()
    {
        var units = PistonOrchestrator.RunImpactUnits(
            [
                new ProjectTestResult("A", [], null, [], false) { Superseded = true },
                new ProjectTestResult("C", [], null, [], false) { Cancelled = true },
                new ProjectTestResult("B", [new TestSuite("B", [Test("B.Test")], DateTimeOffset.UtcNow, TimeSpan.Zero)],
                    null, ["b.xml"], false),
            ], "/repo/s.slnx", [], [], filter: null);

        ((units).ShouldHaveSingleItem().ProjectPath).ShouldBe("B");
    }

    [Fact]
    public void RunImpactUnits_ColdFilteredRunHasEmptyKnownResults_AndIncompleteProjectIsFlagged()
    {
        var coldFiltered = PistonOrchestrator.RunImpactUnits(
            [new ProjectTestResult("A",
                [new TestSuite("A", [Test("A.Spec.One")], DateTimeOffset.UtcNow, TimeSpan.Zero)],
                null, ["a.json"], false)],
            "/repo/s.slnx", [], [], filter: "FullyQualifiedName~One", knownSuites: null);

        var coldUnit = (coldFiltered).ShouldHaveSingleItem();
        (coldUnit.IsFiltered).ShouldBeTrue();
        (coldUnit.KnownProjectResults).ShouldBeEmpty();
        (coldUnit.ProjectRunComplete).ShouldBeTrue();

        var incomplete = PistonOrchestrator.RunImpactUnits(
            [
                new ProjectTestResult("A",
                    [new TestSuite("A", [Test("A.Spec.One")], DateTimeOffset.UtcNow, TimeSpan.Zero)],
                    null, ["a.json"], Crashed: true),
                new ProjectTestResult("B",
                    [new TestSuite("B", [Test("B.Spec.One")], DateTimeOffset.UtcNow, TimeSpan.Zero)],
                    null, ["b.json"], Crashed: false) { CoverageIssue = "missing tfm" },
            ],
            "/repo/s.slnx", [], [], filter: null, knownSuites: null);

        foreach (var u in incomplete)
{
    (u.ProjectRunComplete).ShouldBeFalse();
};
    }

    private static TestResult Test(string fqn) => new(fqn, fqn, TestStatus.Passed, TimeSpan.Zero, null, null, null, null);

    [Fact]
    public async Task ChangedProjectClosureDoesNotPublishItsCoverage()
    {
        var root = Directory.CreateTempSubdirectory("piston-coverage-stale-project-").FullName;
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            var dirA = Directory.CreateDirectory(Path.Combine(root, "A.Tests")).FullName;
            var dirB = Directory.CreateDirectory(Path.Combine(root, "B.Tests")).FullName;
            var projectA = Path.Combine(dirA, "A.Tests.csproj");
            var projectB = Path.Combine(dirB, "B.Tests.csproj");
            File.WriteAllText(solution, "<Solution />");
            File.WriteAllText(projectA, "<Project />");
            File.WriteAllText(projectB, "<Project />");
            var scopeA = SourceInputScope.ForProjectClosure(solution, [projectA], []);
            var expandedA = SourceInputScope.ForProjectClosure(solution, [projectA, projectB], []);
            var scopeB = SourceInputScope.ForProjectClosure(solution, [projectB], []);
            var reportA = Path.Combine(Path.GetTempPath(), $"coverage-a-{Guid.NewGuid():N}.xml");
            var reportB = Path.Combine(Path.GetTempPath(), $"coverage-b-{Guid.NewGuid():N}.xml");
            var changed = false;
            var impact = new ProvenanceImpactAnalyzer([projectA, projectB])
            {
                ProjectClosureScope = project => (project == projectA ? (changed ? expandedA : scopeA) : scopeB, null),
            };
            var runner = new ProvenanceTestRunner
            {
                DuringRun = () => changed = true,
                CoverageReport = project => project == projectA ? reportA : reportB,
            };
            var processor = new RecordingCoverageProcessor();
            var state = new PistonState();
            using var store = new StubCoverageStore();
            await using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new ProvenanceBuildService(), runner, impact, state,
                store, processor, true);

            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);

            var run = (state.RecentRuns).ShouldHaveSingleItem();
            (run.Status).ShouldBe(TestRunStatus.Incomplete);
            ((run.Projects).Where(project => project.ProjectPath == projectA).ShouldHaveSingleItem().Status).ShouldBe(ProjectRunStatus.Superseded);
            (processor.Reports).ShouldBe([reportB]);
            (processor.Tests).ShouldBe(["B.Tests.Test1"]);
            (processor.Full).ShouldBeFalse();
            ((processor.Units).ShouldHaveSingleItem().ProjectPath).ShouldBe(projectB);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedProjectCoverageCanPublishAfterAnotherProjectChanges(bool changeContributorBeforeCommit)
    {
        var root = Directory.CreateTempSubdirectory("piston-coverage-partial-project-").FullName;
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            var dirA = Directory.CreateDirectory(Path.Combine(root, "A.Tests")).FullName;
            var dirB = Directory.CreateDirectory(Path.Combine(root, "B.Tests")).FullName;
            var projectA = Path.Combine(dirA, "A.Tests.csproj");
            var projectB = Path.Combine(dirB, "B.Tests.csproj");
            var sourceA = Path.Combine(dirA, "A.cs");
            var sourceB = Path.Combine(dirB, "B.cs");
            File.WriteAllText(solution, "<Solution />");
            File.WriteAllText(projectA, "<Project />");
            File.WriteAllText(projectB, "<Project />");
            File.WriteAllText(sourceA, "class A {}");
            File.WriteAllText(sourceB, "class B {}");
            var scopeA = SourceInputScope.ForProjectClosure(solution, [projectA], []);
            var scopeB = SourceInputScope.ForProjectClosure(solution, [projectB], []);
            var impact = new ProvenanceImpactAnalyzer([projectA, projectB])
            {
                ProjectClosureScope = project => (project == projectA ? scopeA : scopeB, null),
            };
            var runner = new ProvenanceTestRunner
            {
                DuringRun = () => File.WriteAllText(sourceA, "class A { int Changed; }"),
                CoverageReport = project => Path.Combine(root, Path.GetFileName(project) + ".xml"),
            };
            var processor = new PausingCoverageProcessor(sourceB)
            {
                BeforeCommit = changeContributorBeforeCommit
                    ? () => File.WriteAllText(sourceB, "class B { int Changed; }")
                    : null,
            };
            _ = processor.Release.TrySetResult();
            var state = new PistonState();
            using var store = new SqliteCoverageStore();
            await using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new ProvenanceBuildService(), runner, impact, state,
                store, processor, true);

            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);

            (processor.Committed.Task.IsCompleted).ShouldBeTrue();
            var run = (state.RecentRuns).ShouldHaveSingleItem();
            (run.Status).ShouldBe(TestRunStatus.Incomplete);
            ((run.Projects).Where(project => project.ProjectPath == projectA).ShouldHaveSingleItem().Status).ShouldBe(ProjectRunStatus.Superseded);
            var outcomeB = (run.Projects).Where(project => project.ProjectPath == projectB).ShouldHaveSingleItem();
            if (changeContributorBeforeCommit)
            {
                (outcomeB.Status).ShouldBe(ProjectRunStatus.Superseded);
                (store.GetReportFile(sourceB)).ShouldBeNull();
                (state.ProjectCoverage[projectB].Status).ShouldNotBe(CoverageCollectionStatus.Measured);
            }
            else
            {
                (outcomeB.Status).ShouldBe(ProjectRunStatus.Completed);
                (outcomeB.Freshness).ShouldBe(ResultFreshness.Current);
                (store.GetReportFile(sourceB)).ShouldNotBeNull();
                (state.ProjectCoverage[projectB].Status).ShouldBe(CoverageCollectionStatus.Measured);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EditDuringCoverageProcessingRejectsPublication()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"piston-{Guid.NewGuid():N}")).FullName;
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            var project = Path.Combine(root, "A.Tests.csproj");
            var file = Path.Combine(root, "Code.cs");
            File.WriteAllText(solution, "<Solution />");
            File.WriteAllText(project, "<Project />");
            File.WriteAllText(file, "class Code {}");
            var scope = SourceInputScope.ForProjectClosure(solution, [project], []);
            var impact = new ProvenanceImpactAnalyzer([project])
            {
                ProjectClosureScope = _ => (scope, null),
            };
            var report = Path.Combine(root, "coverage.xml");
            File.WriteAllText(report, "external report");
            var runner = new ProvenanceTestRunner { CoverageReport = _ => report };
            var processor = new PausingCoverageProcessor(file)
            {
                BeforeCommit = () => File.WriteAllText(file, "class Code { int Value; }"),
            };
            _ = processor.Release.TrySetResult();
            var state = new PistonState();
            using var store = new SqliteCoverageStore();
            await using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new ProvenanceBuildService(), runner, impact, state,
                store, processor, true);

            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);

            (processor.Committed.Task.IsCompleted).ShouldBeTrue();
            (Directory.Exists(root)).ShouldBeTrue();
            (File.Exists(report)).ShouldBeTrue();
            (store.HasCoverageData(file)).ShouldBeFalse();
            (store.GetReportFile(file)).ShouldBeNull();
            (store.GetUnits(project, ImpactGranularity.Run)).ShouldBeEmpty();
            var run = (state.RecentRuns).ShouldHaveSingleItem();
            (run.Status).ShouldBe(TestRunStatus.Incomplete);
            ((run.Projects).ShouldHaveSingleItem().Status).ShouldBe(ProjectRunStatus.Superseded);
            (state.ProjectCoverage[project].Status).ShouldNotBe(CoverageCollectionStatus.Measured);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ChangedProjectClosureDuringCoverageProcessingRejectsPublication()
    {
        var root = Directory.CreateTempSubdirectory("piston-coverage-closure-race-").FullName;
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            var projectDir = Directory.CreateDirectory(Path.Combine(root, "A.Tests")).FullName;
            var dependencyDir = Directory.CreateDirectory(Path.Combine(root, "Lib")).FullName;
            var project = Path.Combine(projectDir, "A.Tests.csproj");
            var dependency = Path.Combine(dependencyDir, "Lib.csproj");
            var file = Path.Combine(projectDir, "Code.cs");
            File.WriteAllText(solution, "<Solution />");
            File.WriteAllText(project, "<Project />");
            File.WriteAllText(dependency, "<Project />");
            File.WriteAllText(file, "class Code {}");
            var original = SourceInputScope.ForProjectClosure(solution, [project], []);
            var expanded = SourceInputScope.ForProjectClosure(solution, [project, dependency], []);
            var changed = false;
            var impact = new ProvenanceImpactAnalyzer([project])
            {
                ProjectClosureScope = _ => (changed ? expanded : original, null),
            };
            var runner = new ProvenanceTestRunner
            {
                CoverageReport = _ => Path.Combine(root, "coverage.xml"),
            };
            var processor = new PausingCoverageProcessor(file) { BeforeCommit = () => changed = true };
            _ = processor.Release.TrySetResult();
            var state = new PistonState();
            using var store = new SqliteCoverageStore();
            await using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new ProvenanceBuildService(), runner, impact, state,
                store, processor, true);

            await orchestrator.StartAsync(solution);
            await orchestrator.AwaitPipelinesDrainedAsync(_ct);

            (processor.Committed.Task.IsCompleted).ShouldBeTrue();
            var outcome = ((state.RecentRuns).ShouldHaveSingleItem().Projects).ShouldHaveSingleItem();
            (outcome.SourceBefore).ShouldNotBeNull();
            (outcome.SourceAfter).ShouldBeNull();
            (outcome.Status).ShouldBe(ProjectRunStatus.Superseded);
            (store.HasCoverageData(file)).ShouldBeFalse();
            (store.GetReportFile(file)).ShouldBeNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ClearResultsSerializesWithCommittedCoverageBeforeAvailabilityPublication()
    {
        var root = Directory.CreateTempSubdirectory("piston-coverage-clear-race-").FullName;
        try
        {
            using var store = new SqliteCoverageStore();
            await store.InitializeAsync(root);
            var file = Path.Combine(root, "Code.cs");
            var processor = new PausingCoverageProcessor(file);
            var state = new PistonState();
            using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new StubBuildService(),
                new StubTestRunnerService([], TimeSpan.Zero), new StubImpactAnalyzer([]),
                state, store, processor, true);

            var processing = orchestrator.ProcessCoverageAsync(store.CreateRunId(), [], ["Tests.Pass"]);
            await processor.Committed.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
            (store.HasCoverageData(file)).ShouldBeTrue();

            var clearingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clearing = Task.Run(() =>
            {
                clearingStarted.SetResult();
                orchestrator.ClearResults(root);
            }, _ct);
            try
            {
                await clearingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
                (await Task.WhenAny(clearing, Task.Delay(100, _ct))).ShouldNotBeSameAs(clearing);
            }
            finally
            {
                _ = processor.Release.TrySetResult();
                await Task.WhenAll(processing, clearing).WaitAsync(TimeSpan.FromSeconds(5), _ct);
            }

            (state.HasCoverageData).ShouldBeFalse();
            (store.HasCoverageData(file)).ShouldBeFalse();

            // A genuinely later completion may publish fresh coverage.
            _ = await orchestrator.ProcessCoverageAsync(store.CreateRunId(), [], ["Tests.Pass"]);
            (state.HasCoverageData).ShouldBeTrue();
            (store.HasCoverageData(file)).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StorageInitializationFailureIsVisibleButDoesNotPreventTestExecution()
    {
        var root = Directory.CreateTempSubdirectory("piston-coverage-init-error-").FullName;
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            var project = Path.Combine(root, "A.Tests.csproj");
            File.WriteAllText(solution, "<Solution />");
            File.WriteAllText(Path.Combine(root, "Code.cs"), "class Code {}");
            var state = new PistonState();
            var runner = new StubTestRunnerService([project], TimeSpan.Zero);
            using var store = new StubCoverageStore { InitializationError = new IOException("disk unavailable") };
            await using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new ProvenanceBuildService(), runner,
                new ProvenanceImpactAnalyzer([project]), state, store,
                new CoverageProcessor(new CoberturaParser()), coverageEnabled: true);

            await orchestrator.StartAsync(solution);
            await runner.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var run = await orchestrator.RequestRunAsync().WaitAsync(TimeSpan.FromSeconds(10), _ct);

            (run!.Status).ShouldBe(TestRunStatus.Completed);
            ((run.Tests).ShouldHaveSingleItem().Status).ShouldBe(TestStatus.Passed);
            (state.HasCoverageData).ShouldBeFalse();
            (state.CoverageError).Contains("Cannot initialize coverage storage", StringComparison.Ordinal).ShouldBeTrue();
            (state.CoverageError).Contains("disk unavailable", StringComparison.Ordinal).ShouldBeTrue();
            ((() => orchestrator.GetCoverageReport()).ShouldThrowExactly<InvalidOperationException>().Message).Contains("disk unavailable", StringComparison.Ordinal).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetFileCoverage_FlagsFilesEditedSinceMeasurementAsStale()
    {
        var root = Directory.CreateTempSubdirectory("piston-coverage-query-").FullName;
        try
        {
            var file = Path.Combine(root, "Code.cs");
            await File.WriteAllTextAsync(file, "class C {}", _ct);
            using var store = new SqliteCoverageStore();
            await store.InitializeAsync(root);
            await store.StoreReportAsync(store.CreateRunId(), [
                new CoverageReportFile(
                    new FileCoverage(file, [new LineCoverage(1, 2), new LineCoverage(2, 0)], "Lib"),
                    CoverageReportFile.ComputeContentHash(file)),
            ], isFullRun: true);
            using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new StubBuildService(),
                new StubTestRunnerService([], TimeSpan.Zero), new StubImpactAnalyzer([]),
                new PistonState(), store, new CoverageProcessor(new CoberturaParser()), true);

            var fresh = orchestrator.GetFileCoverage(file)!;
            (fresh.File.IsStale).ShouldBeFalse();
            (fresh.Lines).ShouldBe([new LineCoverage(1, 2), new LineCoverage(2, 0)]);
            var report = orchestrator.GetCoverageReport()!;
            ((report.LinesTotal, report.LinesCovered)).ShouldBe((2, 1));
            (orchestrator.GetFileCoverage(Path.Combine(root, "Other.cs"))).ShouldBeNull();

            await File.WriteAllTextAsync(file, "class C { int x; }", _ct);

            (orchestrator.GetFileCoverage(file)!.File.IsStale).ShouldBeTrue();
            ((orchestrator.GetCoverageReport()!.Files).ShouldHaveSingleItem().IsStale).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(".cs", false)]
    [InlineData(".cs", true)]
    [InlineData(".vb", false)]
    [InlineData(".vb", true)]
    public async Task GetFileCoverage_EncodedSourceStaysCurrentUntilDeleted(string extension, bool utf16)
    {
        var root = Directory.CreateTempSubdirectory("piston-coverage-encoding-").FullName;
        try
        {
            var file = Path.Combine(root, "Code" + extension);
            const string content = "Console.WriteLine(1);";
            var encoding = utf16 ? System.Text.Encoding.Unicode : new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            await File.WriteAllTextAsync(file, content, encoding, _ct);
            using var store = new SqliteCoverageStore();
            await store.InitializeAsync(root);
            await store.StoreReportAsync(store.CreateRunId(), [
                new CoverageReportFile(
                    new FileCoverage(file, [new LineCoverage(1, 2)], "Lib"),
                    ImpactContent.Hash(content), content),
            ], isFullRun: true);
            using var orchestrator = new PistonOrchestrator(
                new StubFileWatcherService(), new StubBuildService(),
                new StubTestRunnerService([], TimeSpan.Zero), new StubImpactAnalyzer([]),
                new PistonState(), store, new CoverageProcessor(new CoberturaParser()), true);

            (orchestrator.GetFileCoverage(file)!.File.IsStale).ShouldBeFalse();
            ((orchestrator.GetCoverageReport()!.Files).ShouldHaveSingleItem().IsStale).ShouldBeFalse();
            (orchestrator.GetFileCoverage(file)!.Lines).ShouldBe([new LineCoverage(1, 2)]);

            File.Delete(file);

            (store.GetReportFile(file)!.IsStale).ShouldBeTrue();
            ((store.GetReportFiles()).ShouldHaveSingleItem().IsStale).ShouldBeTrue();
            var deleted = orchestrator.GetFileCoverage(file)!;
            (deleted.File.IsStale).ShouldBeTrue();
            (deleted.Lines).ShouldBeEmpty();
            ((orchestrator.GetCoverageReport()!.Files).ShouldHaveSingleItem().IsStale).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingCoverageProcessor : ICoverageProcessor
    {
        public IReadOnlyList<string> Reports { get; private set; } = [];
        public IReadOnlyList<string> Tests { get; private set; } = [];
        public IReadOnlyList<CoverageRunUnit> Units { get; private set; } = [];
        public bool Full { get; private set; }

        public Task<CoverageProcessingResult> ProcessCoverageAsync(
            long runId, IReadOnlyList<string> paths, IReadOnlyList<string> testFqns, ICoverageStore store,
            bool isFullRun, string? sourceRoot, CoverageImpactOptions? impact, Func<Action, bool>? commit)
        {
            Reports = paths;
            Tests = testFqns;
            Units = impact?.Units ?? [];
            Full = isFullRun;
            return Task.FromResult(new CoverageProcessingResult(paths.ToDictionary(
                path => path, _ => new CoverageReportResult(1, null), StringComparer.Ordinal))
            {
                PublicationRejected = commit is not null && !commit(() => { }),
            });
        }

        public Task<CoverageProcessingResult> RecordImpactAsync(
            long runId, CoverageImpactOptions impact, IImpactMapStore store, string? sourceRoot, Func<Action, bool>? commit) =>
            throw new NotSupportedException();
    }

    private sealed class PausingCoverageProcessor(string file) : ICoverageProcessor
    {
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? BeforeCommit { get; init; }

        public async Task<CoverageProcessingResult> ProcessCoverageAsync(
            long runId, IReadOnlyList<string> paths, IReadOnlyList<string> testFqns, ICoverageStore store,
            bool isFullRun, string? sourceRoot, CoverageImpactOptions? impact, Func<Action, bool>? commit)
        {
            bool Commit(Action action)
            {
                BeforeCommit?.Invoke();
                if (commit is not null)
                {
                    return commit(action);
                }
                action();
                return true;
            }

            var stored = await store.StorePublicationAsync(new CoveragePublication(
                runId, [new CoverageReportFile(new FileCoverage(file, [new LineCoverage(1, 1)], "Lib"), null)],
                isFullRun, [],
                new Dictionary<string, IReadOnlyList<TestLineCoverage>>
                {
                    [testFqns[0]] = [new(file, 1, 1)],
                }), Commit);
            _ = Committed.TrySetResult();
            await Release.Task;
            return SuccessfulReports(paths) with { PublicationRejected = !stored };
        }

        public Task<CoverageProcessingResult> RecordImpactAsync(
            long runId, CoverageImpactOptions impact, IImpactMapStore store, string? sourceRoot, Func<Action, bool>? commit) =>
            Task.FromResult(SuccessfulReports(impact.Units.SelectMany(unit => unit.ReportPaths)));

        private static CoverageProcessingResult SuccessfulReports(IEnumerable<string> paths) =>
            new(paths.Distinct(StringComparer.Ordinal)
                .ToDictionary(path => path, _ => new CoverageReportResult(1, null), StringComparer.Ordinal));
    }
}
