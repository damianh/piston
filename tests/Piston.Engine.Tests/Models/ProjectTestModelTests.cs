// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.Models;

public sealed class ProjectTestModelTests
{
    [Fact]
    public void ProjectTestRequest_ConstructsCorrectly()
    {
        var request = new ProjectTestRequest("path/to/Project.csproj", "MyFilter", true);

        (request.ProjectPath).ShouldBe("path/to/Project.csproj");
        (request.Filter).ShouldBe("MyFilter");
        (request.CollectCoverage).ShouldBeTrue();
    }

    [Fact]
    public void ProjectTestRequest_NullFilter_IsAllowed()
    {
        var request = new ProjectTestRequest("path/to/Project.csproj", null, false);

        (request.Filter).ShouldBeNull();
        (request.CollectCoverage).ShouldBeFalse();
    }

    [Fact]
    public void ProjectTestResult_NotCrashed_HasCorrectDefaults()
    {
        var result = new ProjectTestResult("path/to/Project.csproj", [], null, [], Crashed: false);

        (result.ProjectPath).ShouldBe("path/to/Project.csproj");
        (result.Suites).ShouldBeEmpty();
        (result.RunnerError).ShouldBeNull();
        (result.CoverageReportPaths).ShouldBeEmpty();
        (result.Crashed).ShouldBeFalse();
    }

    [Fact]
    public void ProjectTestResult_Crashed_FlagIsTrue()
    {
        var result = new ProjectTestResult("path/to/Project.csproj", [], "Something exploded", [], Crashed: true);

        (result.Crashed).ShouldBeTrue();
        (result.RunnerError).ShouldBe("Something exploded");
    }

    [Fact]
    public void ProjectTestResult_RecordEquality_WorksCorrectly()
    {
        var a = new ProjectTestResult("proj.csproj", [], null, [], Crashed: false);
        var b = new ProjectTestResult("proj.csproj", [], null, [], Crashed: false);

        (b).ShouldBe(a);
    }

    [Fact]
    public void ProjectTestResult_WithSuites_ContainsSuites()
    {
        var suites = new List<TestSuite>
        {
            new("MySuite", [], DateTimeOffset.UtcNow, TimeSpan.Zero)
        };

        var result = new ProjectTestResult("proj.csproj", suites, null, [], Crashed: false);

        _ = (result.Suites).ShouldHaveSingleItem();
        (result.Suites[0].Name).ShouldBe("MySuite");
    }
}
