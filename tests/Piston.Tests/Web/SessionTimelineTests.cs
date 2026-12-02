// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class SessionTimelineTests
{
    private static readonly TestReference Broken = new("A.Tests", "A.Broken");

    private static SessionTimelineEntryDto Entry(
        long sequence,
        string? before,
        string? after = null,
        string[]? files = null,
        string status = "Completed",
        string freshness = "Current",
        TestReference[]? newlyFailing = null,
        TestReference[]? fixedTests = null,
        FailureClassificationDto[]? classifications = null,
        int unlistedNewlyFailing = 0,
        int unlistedFixed = 0,
        bool noEarlierResults = false)
    {
        var at = DateTimeOffset.UnixEpoch.AddMinutes(sequence);
        return new SessionTimelineEntryDto(
            $"r{sequence}", sequence, files is null ? "Forced" : "FileChange", status, null, "Full", true, false, freshness, null,
            at, before is null ? null : at, at.AddSeconds(5), before, after ?? before, false, files ?? [], files?.Length ?? 0,
            "Succeeded", 0, 1, newlyFailing?.Length ?? 0, 0,
            [.. (newlyFailing ?? []).Select(t => new TestOutcomeReferenceDto(t.Project, t.Key))], (newlyFailing?.Length ?? 0) + unlistedNewlyFailing,
            [.. (fixedTests ?? []).Select(t => new TestOutcomeReferenceDto(t.Project, t.Key))], (fixedTests?.Length ?? 0) + unlistedFixed,
            classifications ?? [], false, noEarlierResults);
    }

    [Fact]
    public void Build_InsertsAnEditBeforeEachRunThatTestedChangedSource()
    {
        var timeline = SessionTimeline.Build(
        [
            Entry(3, "bbb", files: ["/src/B.cs"]),
            Entry(1, "aaa"),
            Entry(2, "aaa"),
        ]);

        timeline.Items.Count.ShouldBe(4);
        timeline.Items[0].ShouldBeOfType<SessionTimelineRun>().Entry.RunId.ShouldBe("r1");
        timeline.Items[1].ShouldBeOfType<SessionTimelineRun>().Entry.RunId.ShouldBe("r2");
        var edit = timeline.Items[2].ShouldBeOfType<SessionTimelineEdit>();
        (edit.FromSource, edit.ToSource, edit.NextRunId).ShouldBe(("aaa", "bbb", "r3"));
        edit.Files.ShouldBe(["/src/B.cs"]);
        timeline.Items[3].ShouldBeOfType<SessionTimelineRun>().Number.ShouldBe(3);
    }

    [Fact]
    public void Build_CarriesFilesOfRunsSupersededBeforeTheyStartedToTheNextEdit()
    {
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa"),
            Entry(2, null, files: ["/src/A.cs"], status: "Cancelled", freshness: "Unknown"),
            Entry(3, "ccc", files: ["/src/B.cs", "/src/A.cs"]),
        ]);

        var edit = (timeline.Items.OfType<SessionTimelineEdit>()).ShouldHaveSingleItem();
        (edit.Files).ShouldBe(["/src/A.cs", "/src/B.cs"]);
        (edit.FileCount).ShouldBe(2);
        (edit.At).ShouldBe(DateTimeOffset.UnixEpoch.AddMinutes(2));
        (timeline.Runs.Single(r => r.Entry.RunId == "r2").Started).ShouldBeFalse();
    }

    [Fact]
    public void Build_MarksRunsWhoseSourceChangedWhileTheyRan()
    {
        var timeline = SessionTimeline.Build([Entry(1, "aaa", after: "bbb", freshness: "Stale"), Entry(2, "bbb", files: ["/src/A.cs"])]);

        (timeline.Runs.First().EditedDuringRun).ShouldBeTrue();
        (timeline.Runs.Last().EditedDuringRun).ShouldBeFalse();
        var edit = (timeline.Items.OfType<SessionTimelineEdit>()).ShouldHaveSingleItem();
        ((edit.FromSource, edit.ToSource)).ShouldBe(("aaa", "bbb"));
    }

    [Fact]
    public void TraceFailures_FindsTheRunAndEditThatStartedTheCurrentFailingStreak()
    {
        var newKind = new FailureClassificationDto("A.Tests", "A.Broken", "New", "Passed in run r3.");
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa", newlyFailing: [Broken]),
            Entry(2, "bbb", files: ["/src/Fix.cs"], fixedTests: [Broken]),
            Entry(3, "ccc", files: ["/src/Break.cs"]),
            Entry(4, "ccc", newlyFailing: [Broken], classifications: [newKind]),
            Entry(5, "ddd", files: ["/src/Other.cs"]),
        ]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Run);
        (trace.IntroducedBy!.Entry.RunId).ShouldBe("r4");
        (trace.Edit!.Files).ShouldBe(["/src/Break.cs"]);
        (trace.Edit.NextRunId).ShouldBe("r3");
        (trace.Classification).ShouldBe(newKind);
    }

    [Fact]
    public void Build_NumbersRunsFromTheSessionsStart_WhenEarlierRunsWereDropped()
    {
        var timeline = SessionTimeline.Build([Entry(501, "aaa"), Entry(502, "bbb", files: ["/src/A.cs"])], earlierRunsDropped: 500);

        (timeline.Runs.Select(r => r.Number)).ShouldBe([501L, 502L]);
    }

    [Fact]
    public void Build_NumbersRunsByRequest_HoweverTheyFinish()
    {
        // r2, a queued run, was cancelled and finished while r1 was still stopping.
        var whileR1Stops = SessionTimeline.Build([Entry(2, null, files: ["/src/A.cs"], status: "Cancelled", freshness: "Unknown")]);
        var afterR1 = SessionTimeline.Build([Entry(2, null, files: ["/src/A.cs"], status: "Cancelled", freshness: "Unknown"), Entry(1, "aaa")]);

        (whileR1Stops.Runs.Select(r => r.Number)).ShouldBe([2L]);
        (afterR1.Runs.Select(r => r.Number)).ShouldBe([1L, 2L]);
    }

    [Fact]
    public void TraceFailures_MatchesTestsByProjectId()
    {
        var reference = new TestOutcomeReferenceDto("A.Tests", "A.Broken") { ProjectId = "src/A/A.Tests.csproj" };
        var timeline = SessionTimeline.Build([Entry(1, "aaa"), Entry(2, "bbb", files: ["/src/A.cs"]) with { NewlyFailingTests = [reference], NewlyFailingCount = 1 }]);

        var traces = timeline.TraceFailures([new TestReference("src/A/A.Tests.csproj", "A.Broken"), new TestReference("A.Tests", "A.Broken")]);

        (traces[0].IntroducedBy?.Entry.RunId).ShouldBe("r2");
        (traces[1].IntroducedBy).ShouldBeNull();
    }

    [Fact]
    public void TraceFailures_ANewStreakDoesNotInheritAnEarlierStreaksClassification()
    {
        var preExisting = new FailureClassificationDto("A.Tests", "A.Broken", "PreExisting", "Also failed in 3 earlier run(s).");
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa", classifications: [preExisting]),
            Entry(2, "bbb", files: ["/src/Fix.cs"], fixedTests: [Broken]),
            Entry(3, "ccc", files: ["/src/Break.cs"], newlyFailing: [Broken]),
        ]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.IntroducedBy!.Entry.RunId).ShouldBe("r3");
        (trace.Classification).ShouldBeNull();
    }

    [Fact]
    public void TraceFailures_WhenTheIntroducingRunTestedTheStartingSource_ReportsUnchangedSource()
    {
        var timeline = SessionTimeline.Build([Entry(1, "aaa"), Entry(2, "aaa", newlyFailing: [Broken])]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.IntroducedBy!.Entry.RunId).ShouldBe("r2");
        (trace.Edit).ShouldBeNull();
        (trace.SourceUnchanged).ShouldBeTrue();
    }

    [Fact]
    public void TraceFailures_WhenTheIntroducingRunsSourceIsUnknown_DoesNotClaimUnchangedSource()
    {
        var timeline = SessionTimeline.Build([Entry(1, "aaa"), Entry(2, null, newlyFailing: [Broken])]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.IntroducedBy!.Entry.RunId).ShouldBe("r2");
        (trace.Edit).ShouldBeNull();
        (trace.SourceUnchanged).ShouldBeFalse();
    }

    [Fact]
    public void TraceFailures_WhenResultsWereClearedBeforeTheFailure_ReportsAnUnknownOrigin()
    {
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa", noEarlierResults: true),
            Entry(2, "bbb", files: ["/src/Break.cs"], noEarlierResults: true),
        ]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Unknown);
    }

    [Fact]
    public void TraceFailures_WhenResultsWereClearedAfterTheIntroduction_ReportsAnUnknownOrigin()
    {
        // Run 3 compared with nothing, so it could have newly failed the test again after an unrecorded skip.
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa", noEarlierResults: true),
            Entry(2, "bbb", files: ["/src/Break.cs"], newlyFailing: [Broken]),
            Entry(3, "bbb", noEarlierResults: true),
        ]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Unknown);
        (trace.IntroducedBy).ShouldBeNull();
    }

    [Fact]
    public void TraceFailures_WhenATruncatedNewlyFailingListFollowsTheIntroduction_ReportsAnUnknownOrigin()
    {
        // The test may have been skipped in run 3 (not a fix) and newly failed again, unlisted, in run 4.
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa"),
            Entry(2, "bbb", files: ["/src/Break.cs"], newlyFailing: [Broken]),
            Entry(3, "ccc", files: ["/src/Skip.cs"]),
            Entry(4, "ddd", files: ["/src/Again.cs"], unlistedNewlyFailing: 1),
        ]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Unknown);
        (trace.IntroducedBy).ShouldBeNull();
    }

    [Fact]
    public void TraceFailures_ForTheSessionsFirstResults_ReportsTheSessionStart()
    {
        var timeline = SessionTimeline.Build([Entry(1, "aaa", noEarlierResults: true), Entry(2, "bbb", files: ["/src/A.cs"])]);

        ((timeline.TraceFailures([Broken])).ShouldHaveSingleItem().Origin).ShouldBe(FailureOrigin.SessionStart);
    }

    [Fact]
    public void TraceFailures_WithoutANewFailureInTheSession_ReportsNoIntroducingRun()
    {
        var preExisting = new FailureClassificationDto("A.Tests", "A.Broken", "PreExisting", "Also failed in 3 earlier run(s).");
        var timeline = SessionTimeline.Build([Entry(1, "aaa", classifications: [preExisting]), Entry(2, "bbb", files: ["/src/A.cs"])]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.SessionStart);
        (trace.IntroducedBy).ShouldBeNull();
        (trace.Edit).ShouldBeNull();
        (trace.Classification).ShouldBe(preExisting);
    }

    [Fact]
    public void TraceFailures_WhenEarlierRunsWereDropped_ReportsAnUnknownOrigin()
    {
        var timeline = SessionTimeline.Build([Entry(501, "aaa"), Entry(502, "bbb", files: ["/src/A.cs"])], earlierRunsDropped: 500);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Unknown);
        (trace.IntroducedBy).ShouldBeNull();
    }

    [Fact]
    public void TraceFailures_WhenATruncatedListMayHoldTheIntroduction_ReportsAnUnknownOrigin()
    {
        var timeline = SessionTimeline.Build([Entry(1, "aaa"), Entry(2, "bbb", files: ["/src/A.cs"], unlistedNewlyFailing: 300)]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Unknown);
    }

    [Fact]
    public void TraceFailures_WhenTruncatedListsMayHoldALaterFixAndReintroduction_ReportsAnUnknownOrigin()
    {
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa"),
            Entry(2, "bbb", files: ["/src/Break.cs"], newlyFailing: [Broken]),
            Entry(3, "ccc", files: ["/src/MassFix.cs"], unlistedFixed: 300),
            Entry(4, "ddd", files: ["/src/MassBreak.cs"], unlistedNewlyFailing: 300),
        ]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Unknown);
        (trace.IntroducedBy).ShouldBeNull();
        (trace.Edit).ShouldBeNull();
    }

    [Fact]
    public void TraceFailures_WhenOnlyATruncatedFixedListFollows_KeepsTheIntroducingRun()
    {
        // The test is still failing, so an unlisted fix would need a later new failure, and none could be unlisted.
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa"),
            Entry(2, "bbb", files: ["/src/Break.cs"], newlyFailing: [Broken]),
            Entry(3, "ccc", files: ["/src/MassFix.cs"], unlistedFixed: 300),
            Entry(4, "ddd", files: ["/src/Other.cs"]),
        ]);

        var trace = (timeline.TraceFailures([Broken])).ShouldHaveSingleItem();

        (trace.Origin).ShouldBe(FailureOrigin.Run);
        (trace.IntroducedBy!.Entry.RunId).ShouldBe("r2");
    }

    [Fact]
    public void Related_HighlightsRunsThatChangedTheTestsOutcomeAndTheirEdits()
    {
        var timeline = SessionTimeline.Build(
        [
            Entry(1, "aaa"),
            Entry(2, "bbb", files: ["/src/Break.cs"], newlyFailing: [Broken]),
            Entry(3, "ccc", files: ["/src/Other.cs"]),
            Entry(4, "ddd", files: ["/src/Fix.cs"], fixedTests: [Broken]),
        ]);

        var (runs, edits) = timeline.Related(Broken);

        (runs.Order(StringComparer.Ordinal)).ShouldBe(["r2", "r4"]);
        (edits.Select(e => e.NextRunId).Order(StringComparer.Ordinal)).ShouldBe(["r2", "r4"]);
    }
}
