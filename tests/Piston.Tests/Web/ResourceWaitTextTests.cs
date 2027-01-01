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

        Assert.Equal(["Db.Tests"], ResourceWaitText.ByProjectId(waits, null).Keys);
        Assert.Equal(["tests/Db.Tests.csproj"], ResourceWaitText.ByProjectId(waits, "/w/Piston.slnx").Keys);
        Assert.Empty(ResourceWaitText.ByProjectId(null, "/w/Piston.slnx"));
    }

    [Fact]
    public void WindowsPaths_UseTheSameSuiteNamesInTheBrowser()
    {
        const string project = @"C:\repo\tests\Db.Tests.csproj";
        var blocker = new TestResourceBlockerDto("port:5432", "Held", 42, @"C:\other", project, T0);
        var wait = Wait("Waiting", blocker);

        var waits = new Dictionary<string, TestResourceWaitDto> { [project] = wait };
        Assert.Equal(["Db.Tests"], ResourceWaitText.ByProjectId(waits, null).Keys);
        Assert.Equal(["tests/Db.Tests.csproj"], ResourceWaitText.ByProjectId(waits, @"C:\repo\Piston.slnx").Keys);
        Assert.StartsWith("Db.Tests waiting ", ResourceWaitText.Describe(project, wait, T0), StringComparison.Ordinal);
        Assert.Contains("held by Db.Tests in", ResourceWaitText.Blocker(blocker), StringComparison.Ordinal);
    }

    [Fact]
    public void BlockerWithProjectPathDistinguishesSameNamedProjectsInOneWorktree()
    {
        var blocker = new TestResourceBlockerDto("port:5432", "Held", 42, "/other", "/other/One/Tests.csproj", T0);
        var other = blocker with { Project = "/other/Two/Tests.csproj" };
        Assert.Contains("/other/One/Tests.csproj", ResourceWaitText.Blocker(blocker, includeProjectPath: true), StringComparison.Ordinal);
        Assert.Contains("/other/Two/Tests.csproj", ResourceWaitText.Blocker(other, includeProjectPath: true), StringComparison.Ordinal);
    }

    [Fact]
    public void SameNamedProjects_KeepSeparateWaitsKeyedByProjectId()
    {
        var waits = ResourceWaitText.ByProjectId(new Dictionary<string, TestResourceWaitDto>
        {
            ["/w/tests/One/Tests.csproj"] = Wait("Waiting"),
            ["/w/tests/Two/Tests.csproj"] = Wait("Acquired"),
        }, "/w/Piston.slnx");

        Assert.Equal(["tests/One/Tests.csproj"], waits.Keys);
        Assert.False(waits.ContainsKey("Tests"));
        Assert.StartsWith("Tests waiting ", ResourceWaitText.Describe("tests/One/Tests.csproj", waits["tests/One/Tests.csproj"], T0), StringComparison.Ordinal);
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

        var merged = Assert.Single(waits).Value;
        Assert.Equal(["port:5432", "port:6000"], merged.Keys);
        Assert.Equal(2, merged.BlockedBy.Count);
        Assert.Equal(T0, merged.WaitingSince);
    }

    [Fact]
    public void Describe_ListsNeedsAndBlockers()
    {
        var wait = Wait("Waiting",
            new("port:5432", "Held", 42, "/wt/other", "/wt/other/tests/Db.Tests.csproj", T0),
            new("resource:queue", "Queued", 7, null, null, T0));

        var lines = ResourceWaitText.Describe("/w/tests/Db.Tests.csproj", wait, T0.AddSeconds(5)).Split(Environment.NewLine);

        Assert.StartsWith("Db.Tests waiting ", lines[0], StringComparison.Ordinal);
        Assert.EndsWith(" for exclusive test resources", lines[0], StringComparison.Ordinal);
        Assert.Equal(
            [
                "Needs: port:5432",
                "Blocked: port:5432 held by Db.Tests in /wt/other (pid 42)",
                "Blocked: resource:queue queued ahead for a test project (pid 7)",
            ],
            lines[1..]);
    }
}
