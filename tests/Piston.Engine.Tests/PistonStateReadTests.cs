// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Xunit;

namespace Piston.Engine.Tests;

public sealed class PistonStateReadTests
{
    [Fact]
    public void UpdatePublishesRelatedValuesAsOneSnapshot()
    {
        var state = new PistonState();
        var before = state.Snapshot;
        var notifications = 0;
        state.StateChanged += () => notifications++;

        state.Update(snapshot => snapshot with
        {
            TotalTestProjects = 4,
            CompletedTestProjects = 2,
        });

        (before.TotalTestProjects).ShouldBe(0);
        (before.CompletedTestProjects).ShouldBe(0);
        var after = state.Snapshot;
        (after.TotalTestProjects).ShouldBe(4);
        (after.CompletedTestProjects).ShouldBe(2);
        (after.Version).ShouldBe(before.Version + 1);
        (notifications).ShouldBe(1);
    }

    [Fact]
    public void ConcurrentUpdatesDoNotLoseChanges()
    {
        var state = new PistonState();
        _ = Parallel.For(0, 1000, _ =>
            state.Update(snapshot => snapshot with { CompletedTests = snapshot.CompletedTests + 1 }));

        (state.Snapshot.CompletedTests).ShouldBe(1000);
        (state.Snapshot.Version).ShouldBe(1000);
    }

    [Fact]
    public void ReadRemainsCurrentUntilResultsChange()
    {
        var state = new PistonState();
        var read = state.CaptureResultsRead();

        (read.Available).ShouldBeTrue();
        (read.IsCurrent).ShouldBeTrue();
        state.BeginResultsUpdate();
        (read.IsCurrent).ShouldBeFalse();
        state.EndResultsUpdate();
        (read.IsCurrent).ShouldBeFalse();
        (state.CaptureResultsRead().IsCurrent).ShouldBeTrue();
    }

    [Fact]
    public void ReadStartedDuringPublicationNeverBecomesCurrent()
    {
        var state = new PistonState();
        state.BeginResultsUpdate();
        var read = state.CaptureResultsRead();

        (read.Available).ShouldBeFalse();
        state.EndResultsUpdate();
        (read.IsCurrent).ShouldBeFalse();
    }

    [Fact]
    public void NestedPublicationsRemainUnavailableUntilBothFinish()
    {
        var state = new PistonState();
        state.BeginResultsUpdate();
        state.BeginResultsUpdate();
        state.EndResultsUpdate();

        (state.CaptureResultsRead().Available).ShouldBeFalse();
        state.EndResultsUpdate();
        (state.CaptureResultsRead().IsCurrent).ShouldBeTrue();
    }

    [Fact]
    public void PublicationReadAcceptsOnlyItsOwnUninterruptedUpdate()
    {
        var state = new PistonState();
        (default(PistonState.ResultsRead).IsCurrent).ShouldBeFalse();
        var read = state.BeginResultsUpdateRead();
        (read.IsCurrent).ShouldBeTrue();

        state.BeginResultsUpdate();
        state.EndResultsUpdate();
        (read.IsCurrent).ShouldBeFalse();
        state.EndResultsUpdate();

        state.BeginResultsUpdate();
        var overlapping = state.BeginResultsUpdateRead();
        (overlapping.Available).ShouldBeFalse();
        state.EndResultsUpdate();
        state.EndResultsUpdate();
    }
}
