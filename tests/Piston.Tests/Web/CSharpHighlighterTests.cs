// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class CSharpHighlighterTests
{
    private static string Render(params string[] lines) =>
        string.Join("\n", CSharpHighlighter.Highlight(lines).Select(tokens => string.Concat(tokens.Select(t => t.Kind switch
        {
            SourceTokenKind.Keyword => $"[k:{t.Text}]",
            SourceTokenKind.String => $"[s:{t.Text}]",
            SourceTokenKind.Comment => $"[c:{t.Text}]",
            SourceTokenKind.Number => $"[n:{t.Text}]",
            _ => t.Text,
        }))));

    [Fact]
    public void MarksKeywordsStringsNumbersAndComments() =>
        (Render("""var total = 42 + Count("a\"b"); // sum""")).ShouldBe("""[k:var] total = [n:42] + Count([s:"a\"b"]); [c:// sum]""");

    [Fact]
    public void LeavesKeywordsInsideIdentifiersAndEscapedNamesPlain() =>
        (Render("int @class = intValue + x2;")).ShouldBe("[k:int] @class = intValue + x2;");

    [Fact]
    public void HandlesVerbatimInterpolatedAndRawStrings() =>
        (Render("@\"C:\\x\"\"y\" + $\"{a}\" + \"\"\"raw \" text\"\"\" + '\\''")).ShouldBe("[s:@\"C:\\x\"\"y\"] + [s:$\"{a}\"] + [s:\"\"\"raw \" text\"\"\"] + [s:'\\'']");

    [Fact]
    public void CarriesABlockCommentAcrossLines() =>
        (Render("return /* one", "two */ null;")).ShouldBe("[k:return] [c:/* one]\n[c:two */] [k:null];");

    [Fact]
    public void CarriesARawStringAcrossLines() =>
        (Render("Write(\"\"\"", "  <a b=\"c\" /> // not a comment", "  \"\"\"); int x;")).ShouldBe("Write([s:\"\"\"]\n[s:  <a b=\"c\" /> // not a comment]\n[s:  \"\"\"]); [k:int] x;");

    [Fact]
    public void KeepsEveryCharacter()
    {
        const string line = "  if (x is not null && y > 0.5f) { s = $@\"{x}\"; } // done";

        (string.Concat(CSharpHighlighter.Highlight([line])[0].Select(t => t.Text))).ShouldBe(line);
    }

    [Theory]
    [InlineData(SourceTokenKind.Keyword, "text-red-300")]
    [InlineData(SourceTokenKind.String, "text-sky-400")]
    [InlineData(SourceTokenKind.Comment, "text-gray-500 italic")]
    [InlineData(SourceTokenKind.Number, "text-blue-400")]
    [InlineData(SourceTokenKind.Plain, "")]
    public void UsesTheSameThemeAwarePaletteForBothSourceViews(SourceTokenKind kind, string cssClass) =>
        (CSharpHighlighter.TokenClass(kind)).ShouldBe(cssClass);

    [Fact]
    public void PreservesLineAlignmentAndHtmlLikeSource()
    {
        string[] lines = ["/* comment", "", "end */", "var html = \"<script>&</script>\";", "", "return 42;"];

        var tokens = CSharpHighlighter.Highlight(lines);

        (tokens.Select(line => string.Concat(line.Select(token => token.Text)))).ShouldBe(lines);
        ((tokens[2]).ShouldHaveSingleItem().Kind).ShouldBe(SourceTokenKind.Comment);
        (tokens[3]).Any(token => token is { Kind: SourceTokenKind.String, Text: "\"<script>&</script>\"" }).ShouldBeTrue();
    }
}
