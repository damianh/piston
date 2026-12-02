// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Protocol.Messages;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public class DashboardStatusTests
{
    private static readonly TestSuiteDto[] Suites =
    [
        Suite("Alpha.Tests", Test("A.One", TestStatusDto.Failed), Test("A.Two", TestStatusDto.Passed)),
        Suite("Beta.Tests",
            Test("B.One", TestStatusDto.Failed, "net8.0"),
            Test("B.One", TestStatusDto.Failed, "net10.0"),
            Test("B.Two", TestStatusDto.Skipped)),
        Suite("Gamma.Tests", Test("C.One", TestStatusDto.Passed)),
    ];

    [Fact]
    public void RunFailed_TargetsFailedTestsAndTheirProjects()
    {
        var command = RunTestsCommand.ForFailed(Suites);

        (command).ShouldNotBeNull();
        (command.ProjectIds).ShouldBe(["Alpha.Tests", "Beta.Tests"]);
        (command.Tests!).ShouldBe(["A.One", "B.One"]);
    }

    [Fact]
    public void RunFailed_NoFailures_ReturnsNull()
    {
        TestSuiteDto[] suites = [Suite("Gamma.Tests", Test("C.One", TestStatusDto.Passed))];

        (RunTestsCommand.ForFailed(suites)).ShouldBeNull();
    }

    [Fact]
    public void RunFailed_KeepsFailedProjectsWithDuplicateNamesDistinct()
    {
        TestSuiteDto[] suites =
        [
            Suite("Tests", Test("Shared.Test", TestStatusDto.Failed)) with { ProjectId = "One/Tests.csproj" },
            Suite("Tests", Test("Shared.Test", TestStatusDto.Failed)) with { ProjectId = "Two/Tests.csproj" },
        ];

        (RunTestsCommand.ForFailed(suites)!.ProjectIds).ShouldBe(["One/Tests.csproj", "Two/Tests.csproj"]);
    }

    [Fact]
    public void Title_LeadsWithStateThenSolution()
    {
        (DashboardStatus.Title(Snapshot(PistonPhaseDto.Watching, Suites), true)).ShouldBe("✖ 3 failed · Piston · Piston");
        (DashboardStatus.Title(Snapshot(PistonPhaseDto.Building, Suites), true)).ShouldBe("⟳ Building · Piston · Piston");
        (DashboardStatus.Title(Snapshot(PistonPhaseDto.AwaitingTrust, []), true)).ShouldBe("⚠ Trust required · Piston · Piston");
        (DashboardStatus.Title(Snapshot(PistonPhaseDto.Idle, Suites), false)).ShouldBe("Disconnected · Piston · Piston");
        (DashboardStatus.Title(null, true)).ShouldBe("Piston");
    }

    [Theory]
    [InlineData(PistonPhaseDto.Watching, true, "fail")]
    [InlineData(PistonPhaseDto.Testing, true, "busy")]
    [InlineData(PistonPhaseDto.Error, true, "fail")]
    [InlineData(PistonPhaseDto.Watching, false, "idle")]
    public void Icon_ReflectsPhaseAndResults(PistonPhaseDto phase, bool connected, string expected) =>
        (DashboardStatus.Icon(Snapshot(phase, Suites), connected)).ShouldBe(expected);

    [Fact]
    public void Icon_AllPassed_IsPass()
    {
        TestSuiteDto[] suites = [Suite("Gamma.Tests", Test("C.One", TestStatusDto.Passed))];

        (DashboardStatus.Icon(Snapshot(PistonPhaseDto.Watching, suites), true)).ShouldBe("pass");
    }

    [Fact]
    public void MissingCoverageDoesNotTurnPassingTestsIntoADashboardFailure()
    {
        TestSuiteDto[] suites = [Suite("Gamma.Tests", Test("C.One", TestStatusDto.Passed))];
        var snapshot = Snapshot(PistonPhaseDto.Watching, suites) with
        {
            CoverageEnabled = true,
            HasCoverageData = false,
            ProjectCoverage = [new ProjectCoverageDto("/repo/Gamma.Tests.csproj", "unavailable", "No collector.", "run-1")],
        };

        (DashboardStatus.Icon(snapshot, connected: true)).ShouldBe("pass");
        (DashboardStatus.Title(snapshot, connected: true)).ShouldBe("✔ 1 passed · Piston · Piston");
    }

    [Fact]
    public void Announcement_StartAndFinish()
    {
        var watching = Snapshot(PistonPhaseDto.Watching, Suites);
        var building = Snapshot(PistonPhaseDto.Building, Suites);
        var testing = Snapshot(PistonPhaseDto.Testing, Suites);

        (DashboardStatus.Announcement(watching, building)).ShouldBe("Run started.");
        (DashboardStatus.Announcement(building, testing)).ShouldBeNull();
        (DashboardStatus.Announcement(testing, watching)).ShouldBe("Run finished: 3 failed, 2 passed, 1 skipped.");
        (DashboardStatus.Announcement(building, Snapshot(PistonPhaseDto.Error, Suites))).ShouldBe("Run finished: the build failed.");
        (DashboardStatus.Announcement(watching, watching)).ShouldBeNull();
        (DashboardStatus.Announcement(null, watching)).ShouldBeNull();
    }

    private static TestResultDto Test(string fqn, TestStatusDto status, string? framework = null) =>
        new(fqn, fqn, status, 1, null, null, null, null, framework);

    private static TestSuiteDto Suite(string name, params TestResultDto[] tests) =>
        new(name, tests, DateTimeOffset.UnixEpoch, 0);

    private static StateSnapshotNotification Snapshot(PistonPhaseDto phase, IReadOnlyList<TestSuiteDto> suites) =>
        new(phase, suites, [], null, null, null, null, null, 0, 0, 0, null, "/repo/Piston.slnx",
            null, null, null, false, false, null, 0, 0, null);
}
