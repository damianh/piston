// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class ResourceWaitTextTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;

    private static TestResourceWaitDto Wait(string state, params TestResourceBlockerDto[] blockers) =>
        new(state, ["port:5432"], true, blockers, 0, T0, null, null);

    [Fact]
    public void ByProjectId_KeepsOnlyWaitingProjects()
    {
        var waits = new Dictionary<string, TestResourceWaitDto>
        {
            ["/w/tests/Db.Tests.csproj"] = Wait("Waiting"),
            ["/w/tests/Api.Tests.csproj"] = Wait("Acquired"),
        };

        (ResourceWaitText.ByProjectId(waits, null).Keys).ShouldBe(["Db.Tests"]);
        (ResourceWaitText.ByProjectId(waits, "/w/Piston.slnx").Keys).ShouldBe(["tests/Db.Tests.csproj"]);
        (ResourceWaitText.ByProjectId(null, "/w/Piston.slnx")).ShouldBeEmpty();
    }

    [Fact]
    public void WindowsPaths_UseTheSameSuiteNamesInTheBrowser()
    {
        const string project = @"C:\repo\tests\Db.Tests.csproj";
        var blocker = new TestResourceBlockerDto("port:5432", "Held", 42, @"C:\other", project, T0);
        var wait = Wait("Waiting", blocker);

        var waits = new Dictionary<string, TestResourceWaitDto> { [project] = wait };
        (ResourceWaitText.ByProjectId(waits, null).Keys).ShouldBe(["Db.Tests"]);
        (ResourceWaitText.ByProjectId(waits, @"C:\repo\Piston.slnx").Keys).ShouldBe(["tests/Db.Tests.csproj"]);
        (ResourceWaitText.Describe(project, wait, T0)).StartsWith("Db.Tests waiting ", StringComparison.Ordinal).ShouldBeTrue();
        (ResourceWaitText.Blocker(blocker)).Contains("held by Db.Tests in", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void SameNamedProjects_KeepSeparateWaitsKeyedByProjectId()
    {
        var waits = ResourceWaitText.ByProjectId(new Dictionary<string, TestResourceWaitDto>
        {
            ["/w/tests/One/Tests.csproj"] = Wait("Waiting"),
            ["/w/tests/Two/Tests.csproj"] = Wait("Acquired"),
        }, "/w/Piston.slnx");

        (waits.Keys).ShouldBe(["tests/One/Tests.csproj"]);
        (waits.ContainsKey("Tests")).ShouldBeFalse();
        (ResourceWaitText.Describe("tests/One/Tests.csproj", waits["tests/One/Tests.csproj"], T0)).StartsWith("Tests waiting ", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void SameNamedProjects_WithoutSolutionPath_CombineAllNeedsAndBlockers()
    {
        var first = Wait("Waiting", new TestResourceBlockerDto("port:5432", "Held", 42, "/other", "/other/A.Tests.csproj", T0));
        var second = Wait("Waiting", new TestResourceBlockerDto("port:6000", "Held", 43, "/other", "/other/B.Tests.csproj", T0))
            with
        { Keys = ["port:6000"], WaitingSince = T0.AddSeconds(1) };

        var waits = ResourceWaitText.ByProjectId(new Dictionary<string, TestResourceWaitDto>
        {
            ["/w/tests/A/Db.Tests.csproj"] = first,
            ["/w/tests/B/Db.Tests.csproj"] = second,
        }, null);

        var merged = (waits).ShouldHaveSingleItem().Value;
        (merged.Keys).ShouldBe(["port:5432", "port:6000"]);
        (merged.BlockedBy.Count).ShouldBe(2);
        (merged.WaitingSince).ShouldBe(T0);
    }

    [Fact]
    public void Describe_ListsNeedsAndBlockers()
    {
        var wait = Wait("Waiting",
            new("port:5432", "Held", 42, "/wt/other", "/wt/other/tests/Db.Tests.csproj", T0),
            new("resource:queue", "Queued", 7, null, null, T0));

        var lines = ResourceWaitText.Describe("/w/tests/Db.Tests.csproj", wait, T0.AddSeconds(5)).Split(Environment.NewLine);

        (lines[0]).StartsWith("Db.Tests waiting ", StringComparison.Ordinal).ShouldBeTrue();
        (lines[0]).EndsWith(" for exclusive test resources", StringComparison.Ordinal).ShouldBeTrue();
        (lines[1..]).ShouldBe([
                "Needs: port:5432",
                "Blocked: port:5432 held by Db.Tests in /wt/other (pid 42)",
                "Blocked: resource:queue queued ahead for a test project (pid 7)",
            ]);
    }
}
