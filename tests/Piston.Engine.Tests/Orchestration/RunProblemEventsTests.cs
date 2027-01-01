// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Orchestration;
using Xunit;

namespace Piston.Engine.Tests.Orchestration;

public sealed class RunProblemEventsTests
{
    private static TestRunRecord Run(TestRunStatus status) => new()
    {
        RunId = "r1",
        EngineInstanceId = "e",
        Sequence = 1,
        Trigger = TestRunTrigger.FileChange,
        Status = status,
        RequestedAt = DateTimeOffset.UnixEpoch,
        StartedAt = DateTimeOffset.UnixEpoch,
        CompletedAt = DateTimeOffset.UnixEpoch.AddMinutes(13),
    };

    [Fact]
    public void From_CleanRun_HasNoEvents()
    {
        var run = Run(TestRunStatus.Completed) with { Projects = [new("/p/A.Tests.csproj", ProjectRunStatus.Completed, 3)] };

        Assert.Empty(RunProblemEvents.From(run));
    }

    [Fact]
    public void From_IncompleteRun_ReportsEachProblemWithRunDuration()
    {
        var run = Run(TestRunStatus.Incomplete) with
        {
            StatusReason = "A.Tests: Superseded",
            Projects =
            [
                new("/p/A.Tests.csproj", ProjectRunStatus.Superseded, 0),
                new("/p/B.Tests.csproj", ProjectRunStatus.TimedOut, 1, TimedOut: new TestTimeout("B.Slow", TimeSpan.FromMinutes(5))),
                new("/p/E.Tests.csproj", ProjectRunStatus.TimedOut, 1, TimedOut: new TestTimeout("E.Long", null, Stopped: true)),
                new("/p/C.Tests.csproj", ProjectRunStatus.Completed, 0, NoTestsReason: "no test framework"),
                new("/p/D.Tests.csproj", ProjectRunStatus.Completed, 4),
            ],
            PossiblyHangingTests = ["B.Slow"],
            RunnerError = "boom",
        };

        var events = RunProblemEvents.From(run);

        Assert.Equal(
            ["run-incomplete", "project-superseded", "project-timed-out", "project-stopped", "no-tests", "possibly-hanging-test", "runner-error"],
            events.Select(e => e.Kind));
        Assert.All(events, e => Assert.Equal(("r1", TimeSpan.FromMinutes(13)), (e.RunId!, e.Duration!.Value)));
        var timedOut = events.Single(e => e.Kind == "project-timed-out");
        Assert.Equal(("/p/B.Tests.csproj", "B.Slow"), (timedOut.Project, timedOut.Test));
    }

    [Fact]
    public void From_UserCancelledRun_IsNotAProblem()
    {
        var run = Run(TestRunStatus.Cancelled) with
        {
            CancelledByUser = true,
            Projects = [new("/p/A.Tests.csproj", ProjectRunStatus.Cancelled, 0)],
        };

        Assert.Empty(RunProblemEvents.From(run));
    }
}
