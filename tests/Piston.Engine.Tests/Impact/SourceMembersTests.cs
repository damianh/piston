// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Impact;

public sealed class SourceMembersTests
{
    [Fact]
    public void Parse_WhitespaceAndCommentsDoNotChangeMemberBodyIdentity()
    {
        const string original = "namespace A.B { class C { int M(int value) { return value + 1; } } }";
        const string reformatted = """
            namespace A.B
            {
                class C
                {
                    // retained evidence
                    int M ( int value )
                    {
                        return value+1;
                    }
                }
            }
            """;

        var oldMember = (SourceMembers.Parse(original).Members).ShouldHaveSingleItem();
        var newMember = (SourceMembers.Parse(reformatted).Members).ShouldHaveSingleItem();

        (newMember.Key).ShouldBe(oldMember.Key);
        (newMember.BodyHash).ShouldBe(oldMember.BodyHash);
        (newMember.TextHash).ShouldNotBe(oldMember.TextHash);
    }

    [Fact]
    public void Parse_InsertingAnotherMethodAbovePreservesExistingMemberIdentityAndBody()
    {
        const string original = """
            class C
            {
                void M() { Run(); }
            }
            """;
        const string inserted = """
            class C
            {
                void Added() { }
                void M() { Run(); }
            }
            """;

        var oldMember = SourceMembers.Parse(original).Members.Single(member => member.Key.StartsWith("C.M`", StringComparison.Ordinal));
        var newMember = SourceMembers.Parse(inserted).Members.Single(member => member.Key == oldMember.Key);

        (newMember.BodyHash).ShouldBe(oldMember.BodyHash);
        (newMember.Lines.Start > oldMember.Lines.Start).ShouldBeTrue();
    }

    [Fact]
    public void Parse_MethodRenameChangesIdentity()
    {
        var original = (SourceMembers.Parse("class C { void M() { Run(); } }").Members).ShouldHaveSingleItem();
        var renamed = (SourceMembers.Parse("class C { void Renamed() { Run(); } }").Members).ShouldHaveSingleItem();

        (renamed.Key).ShouldNotBe(original.Key);
    }

    [Fact]
    public void Parse_MovingMethodBetweenPartialClassPartsPreservesItsIdentity()
    {
        var first = (SourceMembers.Parse("namespace A { partial class C { void M() { Run(); } } }").Members).ShouldHaveSingleItem();
        var second = (SourceMembers.Parse("""
            namespace A
            {
                // another file's partial declaration
                partial class C
                {
                    void M() { Run(); }
                }
            }
            """).Members).ShouldHaveSingleItem();

        (second.Key).ShouldBe(first.Key);
        (second.BodyHash).ShouldBe(first.BodyHash);
    }

    [Fact]
    public void Parse_ReorderingEventInitializersChangesResidualIdentity()
    {
        const string original = """
            class C
            {
                event Action A = Create("A");
                event Action B = Create("B");
            }
            """;
        const string reordered = """
            class C
            {
                event Action B = Create("B");
                event Action A = Create("A");
            }
            """;

        var oldMembers = SourceMembers.Parse(original);
        var newMembers = SourceMembers.Parse(reordered);

        (oldMembers.HasSameCode(newMembers)).ShouldBeFalse();
        (newMembers.ResidualHash).ShouldNotBe(oldMembers.ResidualHash);
    }

    [Fact]
    public void RemapUnchangedSpans_MovedMethodsDoNotIncludeAnUnexecutedMethodBetweenThem()
    {
        const string original = "class C\n{\nvoid A() { }\nvoid B() { }\nvoid Cc() { }\n}";
        const string reordered = "class C\n{\nvoid A() { }\nvoid Cc() { }\nvoid B() { }\n}";

        var mapped = SourceMembers.Parse(original).RemapUnchangedSpans(SourceMembers.Parse(reordered), [new(3, 4)]);

        (mapped).ShouldBe([new LineSpan(3, 3), new LineSpan(5, 5)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MapCoverageLinesTo_SplitOrJoinedLinesAreNotReusable(bool reverse)
    {
        const string singleLine = "class C\n{\nint M(bool value) { if (value) return 1; return 2; }\n}";
        const string multipleLines = "class C\n{\nint M(bool value)\n{\nif (value) return 1;\nreturn 2;\n}\n}";
        var oldMembers = SourceMembers.Parse(reverse ? multipleLines : singleLine);
        var currentMembers = SourceMembers.Parse(reverse ? singleLine : multipleLines);

        (oldMembers.HasSameCode(currentMembers)).ShouldBeTrue();
        (oldMembers.MapCoverageLinesTo(currentMembers)).ShouldBeEmpty();
    }

}
