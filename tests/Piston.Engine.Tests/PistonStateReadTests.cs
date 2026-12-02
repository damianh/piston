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

        Assert.Equal(0, before.TotalTestProjects);
        Assert.Equal(0, before.CompletedTestProjects);
        var after = state.Snapshot;
        Assert.Equal(4, after.TotalTestProjects);
        Assert.Equal(2, after.CompletedTestProjects);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void ConcurrentUpdatesDoNotLoseChanges()
    {
        var state = new PistonState();
        _ = Parallel.For(0, 1000, _ =>
            state.Update(snapshot => snapshot with { CompletedTests = snapshot.CompletedTests + 1 }));

        Assert.Equal(1000, state.Snapshot.CompletedTests);
        Assert.Equal(1000, state.Snapshot.Version);
    }

    [Fact]
    public void ReadRemainsCurrentUntilResultsChange()
    {
        var state = new PistonState();
        var read = state.CaptureResultsRead();

        Assert.True(read.Available);
        Assert.True(read.IsCurrent);
        state.BeginResultsUpdate();
        Assert.False(read.IsCurrent);
        state.EndResultsUpdate();
        Assert.False(read.IsCurrent);
        Assert.True(state.CaptureResultsRead().IsCurrent);
    }

    [Fact]
    public void ReadStartedDuringPublicationNeverBecomesCurrent()
    {
        var state = new PistonState();
        state.BeginResultsUpdate();
        var read = state.CaptureResultsRead();

        Assert.False(read.Available);
        state.EndResultsUpdate();
        Assert.False(read.IsCurrent);
    }

    [Fact]
    public void NestedPublicationsRemainUnavailableUntilBothFinish()
    {
        var state = new PistonState();
        state.BeginResultsUpdate();
        state.BeginResultsUpdate();
        state.EndResultsUpdate();

        Assert.False(state.CaptureResultsRead().Available);
        state.EndResultsUpdate();
        Assert.True(state.CaptureResultsRead().IsCurrent);
    }

    [Fact]
    public void PublicationReadAcceptsOnlyItsOwnUninterruptedUpdate()
    {
        var state = new PistonState();
        Assert.False(default(PistonState.ResultsRead).IsCurrent);
        var read = state.BeginResultsUpdateRead();
        Assert.True(read.IsCurrent);

        state.BeginResultsUpdate();
        state.EndResultsUpdate();
        Assert.False(read.IsCurrent);
        state.EndResultsUpdate();

        state.BeginResultsUpdate();
        var overlapping = state.BeginResultsUpdateRead();
        Assert.False(overlapping.Available);
        state.EndResultsUpdate();
        state.EndResultsUpdate();
    }
}
