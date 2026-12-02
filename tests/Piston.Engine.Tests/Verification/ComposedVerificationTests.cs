// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Verification;
using Xunit;

namespace Piston.Engine.Tests.Verification;

public sealed class ComposedVerificationTests
{
    private static readonly string ProjectA = Path.GetFullPath("A.Tests.csproj");
    private static readonly string ProjectB = Path.GetFullPath("B.Tests.csproj");
    private static readonly SourceFingerprint Source = new("source", "current", 1);
    private static readonly SourceFingerprint ClosureA = new("closure", "a", 1);
    private static readonly SourceFingerprint ClosureB = new("closure", "b", 1);

    private static TestRunRecord Run(string project, string id, SourceFingerprint closure, TestStatus status = TestStatus.Passed) =>
        new()
        {
            RunId = id,
            EngineInstanceId = "engine",
            Sequence = 1,
            Trigger = TestRunTrigger.Targeted,
            Status = TestRunStatus.Completed,
            Scope = TestRunScope.Selective,
            Freshness = ResultFreshness.Current,
            RequestedAt = DateTimeOffset.UtcNow,
            StartedAt = DateTimeOffset.UtcNow,
            SourceBefore = Source,
            SourceAfter = Source,
            InputCoverageVerified = true,
            Build = new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.Zero),
            Context = new TestRunContext("solution", [project], null, null, null, null, false, "Debug", null, "rt", "os", "."),
            Projects =
            [
                new TestRunProjectOutcome(project, ProjectRunStatus.Completed, 1)
                {
                    ProjectId = id,
                    SourceBefore = closure,
                    SourceAfter = closure,
                    Freshness = ResultFreshness.Current,
                },
            ],
            Suites =
            [
                new TestSuite(id, [new TestResult(id + ".Test", "Test", status, TimeSpan.Zero, null, null, null, null)],
                    DateTimeOffset.UtcNow, TimeSpan.Zero) { ProjectId = id },
            ],
        };

    private static Dictionary<string, SourceFingerprint> Current() => new()
    {
        [ProjectA] = ClosureA,
        [ProjectB] = ClosureB,
    };

    [Fact]
    public void Compose_CombinesCurrentUnfilteredProjectResults()
    {
        var a = Run(ProjectA, "a", ClosureA);
        var b = Run(ProjectB, "b", ClosureB, TestStatus.Failed);

        var evidence = VerificationPolicy.Compose(Current(), [b, a]);

        (evidence).ShouldNotBeNull();
        (evidence.Select(e => e.Run.RunId)).ShouldBe(["a", "b"]);
        ((evidence[1].Suites).ShouldHaveSingleItem().Tests[0].Status).ShouldBe(TestStatus.Failed);
    }

    [Fact]
    public void Compose_RequiresIndependentProofForProjectsFromChangedRuns()
    {
        var a = Run(ProjectA, "a", ClosureA) with
        {
            Freshness = ResultFreshness.Stale,
            SourceAfter = new SourceFingerprint("source", "changed", 1),
            SourceChangeObserved = true,
        };
        var b = Run(ProjectB, "b", ClosureB);

        (VerificationPolicy.Compose(Current(), [b, a])).ShouldBeNull();
        (VerificationPolicy.Compose(Current(), [b, a], (_, _) => true)).ShouldNotBeNull();
        (VerificationPolicy.Compose(Current(), [b, a], (_, outcome) => outcome.ProjectPath != ProjectA)).ShouldBeNull();
    }

    [Fact]
    public void Compose_DoesNotUseOlderPassingEvidenceAfterNewerFilteredRun()
    {
        var old = Run(ProjectA, "old", ClosureA);
        var newer = Run(ProjectA, "new", ClosureA) with
        {
            Context = old.Context! with { EffectiveFilter = "Category=Fast" },
        };

        (VerificationPolicy.Compose(Current(), [newer, old, Run(ProjectB, "b", ClosureB)])).ShouldBeNull();
    }

    [Fact]
    public void Decide_DoesNotHideNewerSelectiveEvidenceBehindAFullPass()
    {
        var full = Run(ProjectA, "full", ClosureA) with { Scope = TestRunScope.Full };
        var newer = Run(ProjectA, "new", ClosureA, TestStatus.Failed) with
        {
            Context = full.Context! with { EffectiveFilter = "Category=Fast" },
        };

        var decision = VerificationPolicy.Decide(Source, null, [newer, full], null, false, [ProjectA]);

        (decision.Action).ShouldBe(VerificationAction.RequestForced);
    }

    [Fact]
    public void Compose_RejectsMissingProjectAndChangedClosure()
    {
        var a = Run(ProjectA, "a", ClosureA);
        var b = Run(ProjectB, "b", ClosureB);
        (VerificationPolicy.Compose(Current(), [a])).ShouldBeNull();
        var changed = Current();
        changed[ProjectA] = new SourceFingerprint("closure", "changed", 1);
        (VerificationPolicy.Compose(changed, [b, a])).ShouldBeNull();
        (VerificationPolicy.Compose(new Dictionary<string, SourceFingerprint>(), [a, b])).ShouldBeNull();
    }

    [Theory]
    [InlineData(ProjectRunStatus.Cancelled)]
    [InlineData(ProjectRunStatus.Superseded)]
    public void Compose_UsesCompletedProjectsFromInterruptedRunsButNotTheInterruptedProject(ProjectRunStatus status)
    {
        var a = Run(ProjectA, "a", ClosureA);
        var b = Run(ProjectB, "b", ClosureB);
        var interrupted = a with
        {
            Status = TestRunStatus.Incomplete,
            Context = a.Context! with { TestProjects = [ProjectA, ProjectB] },
            Projects = [a.Projects[0], b.Projects[0] with { Status = status, TestCount = 0 }],
        };

        (VerificationPolicy.Compose(new Dictionary<string, SourceFingerprint> { [ProjectA] = ClosureA }, [interrupted])).ShouldNotBeNull();
        (VerificationPolicy.Compose(Current(), [interrupted, b])).ShouldBeNull();
        (VerificationPolicy.Compose(Current(), [b, interrupted])).ShouldNotBeNull();
        (VerificationPolicy.HasCurrentFullBuild(Source, [interrupted])).ShouldBeTrue();
    }

    [Fact]
    public void FullBuildEvidence_RequiresCurrentSuccessfulSolutionBuildAndNoNewerUncertainBuild()
    {
        var full = Run(ProjectA, "full", ClosureA);
        var selected = Run(ProjectA, "selected", ClosureA) with
        {
            Context = full.Context! with { BuildTargets = [ProjectA] },
        };
        (VerificationPolicy.HasCurrentFullBuild(Source, [selected, full])).ShouldBeTrue();
        (VerificationPolicy.HasCurrentFullBuild(Source, [selected])).ShouldBeFalse();
        (VerificationPolicy.HasCurrentFullBuild(new SourceFingerprint("source", "changed", 1), [full])).ShouldBeFalse();
        (VerificationPolicy.HasCurrentFullBuild(Source,
            [selected with { Build = new BuildResult(BuildStatus.Failed, [], [], TimeSpan.Zero) }, full])).ShouldBeFalse();
        (VerificationPolicy.HasCurrentFullBuild(Source,
            [selected with { InputCoverageVerified = false }, full])).ShouldBeFalse();
    }

    [Fact]
    public void FullBuildEvidence_SurvivesCurrentFilteredRunThatSkippedBuilding()
    {
        var full = Run(ProjectA, "full", ClosureA);
        var filtered = Run(ProjectA, "filtered", ClosureA) with
        {
            InputCoverageVerified = false,
            Build = new BuildResult(BuildStatus.Skipped, [], [], TimeSpan.Zero),
            Context = full.Context! with { EffectiveFilter = "Category=Fast" },
        };

        (VerificationPolicy.HasCurrentFullBuild(Source, [filtered, full])).ShouldBeTrue();
        (VerificationPolicy.HasCurrentFullBuild(Source, [filtered])).ShouldBeFalse();
        (VerificationPolicy.HasCurrentFullBuild(Source,
            [filtered with { Build = new BuildResult(BuildStatus.Succeeded, [], [], TimeSpan.Zero) }, full])).ShouldBeFalse();
        (VerificationPolicy.HasCurrentFullBuild(Source, [filtered with { SourceChangeObserved = true }, full])).ShouldBeFalse();
    }

    public static TheoryData<TestRunRecord> AmbiguousEvidence
    {
        get
        {
            var run = Run(ProjectA, "a", ClosureA);
            var project = run.Projects[0];
            var suite = run.Suites[0];
            var test = suite.Tests[0];
            return new()
            {
                run with { Status = TestRunStatus.Incomplete },
                run with { Scope = null },
                run with { InputCoverageVerified = false },
                run with { Freshness = ResultFreshness.Stale },
                run with { SourceBefore = null },
                run with { SourceChangeObserved = true },
                run with { RunnerError = "runner failed" },
                run with { DuplicateTestIds = ["duplicate"] },
                run with { Projects = [project with { Status = ProjectRunStatus.Crashed }] },
                run with { Projects = [project with { Status = ProjectRunStatus.Cancelled }] },
                run with { Projects = [project with { Status = ProjectRunStatus.Superseded }] },
                run with { Projects = [project with { TestCount = 0 }] },
                run with { Projects = [project with { TestCount = 2 }] },
                run with { Projects = [project with { SourceAfter = null }] },
                run with { Projects = [project, project] },
                run with { Suites = [suite with { ProjectId = null }] },
                run with { Suites = [suite with { DiscoveryOnly = true }] },
                run with { Suites = [suite with { Tests = [test with { Status = TestStatus.Running }] }] },
                run with { Projects = [project with { TestCount = 2 }], Suites = [suite with { Tests = [test, test] }] },
                run with { Context = run.Context! with { TestProjects = null } },
            };
        }
    }

    [Theory]
    [MemberData(nameof(AmbiguousEvidence))]
    public void Compose_RejectsAmbiguousProjectEvidence(TestRunRecord run) =>
        (VerificationPolicy.Compose(Current(), [run, Run(ProjectB, "b", ClosureB)])).ShouldBeNull();
}
