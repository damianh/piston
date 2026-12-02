// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Impact;

public sealed class SnapshotDiffTests
{
    private static string[] Lines(string text) => SnapshotDiff.SplitLines(text);

    [Fact]
    public void Compute_IdenticalContent_ReturnsNull() =>
        (SnapshotDiff.Compute(Lines("a\nb\nc"), Lines("a\nb\nc"))).ShouldBeNull();

    [Fact]
    public void Compute_ReplacedLine_ReportsItsRange()
    {
        var diff = SnapshotDiff.Compute(Lines("a\nb\nc\nd"), Lines("a\nB\nC\nd"))!.Value;

        (diff).ShouldBe(new SnapshotDiff(1, 2, 2));
        (diff.OldRange).ShouldBe(new LineSpan(2, 3));
    }

    [Fact]
    public void Compute_Insertion_TouchesTheLinesEitherSide()
    {
        var diff = SnapshotDiff.Compute(Lines("a\nb\nc"), Lines("a\nb\nx\ny\nc"))!.Value;

        (diff).ShouldBe(new SnapshotDiff(2, 0, 2));
        (diff.OldRange).ShouldBe(new LineSpan(2, 3));
    }

    [Fact]
    public void Compute_InsertionAtStart_StartsAtLineOne()
    {
        var diff = SnapshotDiff.Compute(Lines("a\nb"), Lines("x\na\nb"))!.Value;

        (diff.OldRange).ShouldBe(new LineSpan(1, 1));
    }

    [Fact]
    public void Compute_Deletion_ReportsDeletedLines()
    {
        var diff = SnapshotDiff.Compute(Lines("a\nb\nc\nd"), Lines("a\nd"))!.Value;

        (diff).ShouldBe(new SnapshotDiff(1, 2, 0));
        (diff.OldRange).ShouldBe(new LineSpan(2, 3));
    }

    [Fact]
    public void Compute_RepeatedLines_DoesNotOverlapPrefixAndSuffix()
    {
        var diff = SnapshotDiff.Compute(Lines("a\na"), Lines("a\na\na"))!.Value;

        (diff).ShouldBe(new SnapshotDiff(2, 0, 1));
    }

    [Fact]
    public void ComputeCodeRange_CommentsAndWhitespaceOnly_ReturnsNull()
    {
        const string original = "class C\n{\n    void M() { int x = 1; }\n}";
        const string edited = "class C\n{\n    // a comment\n\n    void M(){int x=1;}\n}";

        (SnapshotDiff.ComputeCodeRange(original, edited)).ShouldBeNull();
    }

    [Fact]
    public void ComputeCodeRange_CodeChange_ReturnsOldLineRange()
    {
        const string original = "class C\n{\n    void M() { int x = 1; }\n}";
        const string edited = "class C\n{\n    void M() { int x = 2; }\n}";

        (SnapshotDiff.ComputeCodeRange(original, edited)).ShouldBe(new LineSpan(3, 3));
    }

    [Fact]
    public void ComputeCodeRange_DirectiveChangesAreSignificant()
    {
        const string original = "#if DEBUG\nclass C {}\n#endif";
        const string edited = "#if RELEASE\nclass C {}\n#endif";

        (SnapshotDiff.ComputeCodeRange(original, edited) is not null).ShouldBeTrue();
    }

    [Fact]
    public void ComputeCodeRange_SkippedInvalidTokensRemainSignificant() =>
        _ = (SnapshotDiff.ComputeCodeRange("class C { int x = 1 2; }", "class C { int x = 1 3; }")).ShouldNotBeNull();

    [Fact]
    public void Remap_KeepsSpansBeforeAndShiftsSpansAfterTheChange()
    {
        var diff = new SnapshotDiff(Prefix: 10, OldCount: 2, NewCount: 5);

        var spans = diff.Remap([new(1, 5), new(20, 25)]);

        (spans).ShouldBe([new(1, 5), new(23, 28)]);
    }

    [Fact]
    public void Remap_SpanContainingTheChange_GrowsToCoverTheNewLines()
    {
        var diff = new SnapshotDiff(Prefix: 10, OldCount: 2, NewCount: 5);

        var spans = diff.Remap([new(8, 14)]);

        (spans).ShouldBe([new(8, 17)]);
    }

    [Fact]
    public void Remap_SpanStraddlingAnInsertion_CoversTheInsertedLines()
    {
        var diff = new SnapshotDiff(Prefix: 5, OldCount: 0, NewCount: 3);

        var spans = diff.Remap([new(3, 7)]);

        (spans).ShouldBe([new(3, 10)]);
    }

    [Fact]
    public void Remap_SpanWhollyDeleted_KeepsTheJoinLine()
    {
        var diff = new SnapshotDiff(Prefix: 4, OldCount: 3, NewCount: 0);

        var spans = diff.Remap([new(5, 7), new(10, 12)]);

        (spans).ShouldBe([new(5, 5), new(7, 9)]);
    }
}
