// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class MtpStdoutParserTests
{
    // ── Single passed test ─────────────────────────────────────────────────────

    [Fact]
    public void SinglePassed_ReturnsPassedResult()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (7ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.FullyQualifiedName).ShouldBe("Ns.Class.Method");
        (result.Status).ShouldBe(TestStatus.Passed);
        (result.Duration).ShouldBe(TimeSpan.FromMilliseconds(7));
    }

    // ── Single failed test ─────────────────────────────────────────────────────

    [Fact]
    public void SingleFailed_ReturnsFailedResult()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("failed Ns.Class.FailingTest (12ms)");
        _ = sut.ProcessLine("  from C:\\path\\to.dll (net10.0|x64)");
        _ = sut.ProcessLine("  Expected true but got false");
        _ = sut.ProcessLine("  at Ns.Class.FailingTest() in Tests.cs:line 42");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.FullyQualifiedName).ShouldBe("Ns.Class.FailingTest");
        (result.Status).ShouldBe(TestStatus.Failed);
        (result.Duration).ShouldBe(TimeSpan.FromMilliseconds(12));
        (result.Source).ShouldBe("C:\\path\\to.dll");
        (result.ErrorMessage).ShouldContain("Expected true");
        (result.StackTrace).ShouldContain("at Ns.Class.FailingTest");
    }

    // ── Skipped test ───────────────────────────────────────────────────────────

    [Fact]
    public void SingleSkipped_ReturnsSkippedResult()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("skipped Ns.Class.SkippedTest (0ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.Status).ShouldBe(TestStatus.Skipped);
    }

    // ── Duration variants ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("7ms", 7.0)]
    [InlineData("150ms", 150.0)]
    [InlineData("1.2s", 1200.0)]
    [InlineData("< 1ms", 0.5)]
    public void ParseDuration_VariousFormats(string input, double expectedMs)
    {
        var duration = MtpStdoutParser.ParseDuration(input);
        (duration.TotalMilliseconds).ShouldBe(expectedMs, 0.05);
    }

    // ── Source line ────────────────────────────────────────────────────────────

    [Fact]
    public void SourceLine_PopulatesSource()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (5ms)");
        _ = sut.ProcessLine("  from C:\\repos\\project\\tests\\Tests.dll (net10.0|x64)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.Source).ShouldBe("C:\\repos\\project\\tests\\Tests.dll");
    }

    [Fact]
    public void NoSourceLine_SourceIsNull()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (5ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.Source).ShouldBeNull();
    }

    // ── Multiple tests in sequence ─────────────────────────────────────────────

    [Fact]
    public void MultipleTests_EachReturnsSeperately()
    {
        var sut = new MtpStdoutParser();
        var results = new List<MtpParsedResult>();

        void Feed(string line) { if (sut.ProcessLine(line) is { } r) { results.Add(r); } }

        Feed("passed Ns.Class.Test1 (1ms)");
        Feed("  from a.dll (net10.0|x64)");
        Feed("passed Ns.Class.Test2 (2ms)");
        Feed("  from a.dll (net10.0|x64)");
        Feed("failed Ns.Class.Test3 (3ms)");

        if (sut.Flush() is { } last)
        {
            results.Add(last);
        }

        (results.Count).ShouldBe(3);
        (results[0].FullyQualifiedName).ShouldBe("Ns.Class.Test1");
        (results[1].FullyQualifiedName).ShouldBe("Ns.Class.Test2");
        (results[2].FullyQualifiedName).ShouldBe("Ns.Class.Test3");
    }

    // ── Second test returned when third header seen ────────────────────────────

    [Fact]
    public void ProcessLine_ReturnsPreviousResult_WhenNewHeaderSeen()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.First (1ms)");
        var result = sut.ProcessLine("passed Ns.Class.Second (2ms)");

        (result).ShouldNotBeNull();
        (result.FullyQualifiedName).ShouldBe("Ns.Class.First");
    }

    // ── Flush returns null when nothing pending ────────────────────────────────

    [Fact]
    public void Flush_WhenNothingPending_ReturnsNull()
    {
        var sut = new MtpStdoutParser();
        (sut.Flush()).ShouldBeNull();
    }

    // ── Empty / blank lines ignored ────────────────────────────────────────────

    [Fact]
    public void BlankLines_AreIgnored()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("");
        _ = sut.ProcessLine("   ");
        _ = sut.ProcessLine("passed Ns.Class.Method (7ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.FullyQualifiedName).ShouldBe("Ns.Class.Method");
    }

    // ── Multi-line stack trace ─────────────────────────────────────────────────

    [Fact]
    public void FailedTest_MultiLineStackTrace_AllLinesCollected()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("failed Ns.Class.ComplexFail (30ms)");
        _ = sut.ProcessLine("  from tests.dll (net10.0|x64)");
        _ = sut.ProcessLine("  Assert.Equal() failure: expected 1 but got 2");
        _ = sut.ProcessLine("  at Ns.Class.ComplexFail() in Tests.cs:line 10");
        _ = sut.ProcessLine("  at Ns.Base.RunTest() in Base.cs:line 5");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.ErrorMessage).ShouldContain("Assert.Equal()");
        (result.StackTrace).ShouldContain("at Ns.Class.ComplexFail");
        (result.StackTrace).ShouldContain("at Ns.Base.RunTest");
    }

    // ── Test name with parentheses ─────────────────────────────────────────────

    [Fact]
    public void TestNameWithParens_ParsedCorrectly()
    {
        // Parametrised test names often include parentheses
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method(42, \"hello\") (7ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        // FQN should include everything except the trailing duration-in-parens
        (result.FullyQualifiedName).ShouldStartsWith("Ns.Class.Method");
        (result.Status).ShouldBe(TestStatus.Passed);
    }

    // ── Passed test has no error info ─────────────────────────────────────────

    [Fact]
    public void PassedTest_ErrorAndStackAreNull()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (7ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.ErrorMessage).ShouldBeNull();
        (result.StackTrace).ShouldBeNull();
    }

    // ── Captured output ───────────────────────────────────────────────────────

    [Fact]
    public void PassedTest_StandardAndErrorOutput_Captured()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (7ms)");
        _ = sut.ProcessLine("  from tests.dll (net10.0|x64)");
        _ = sut.ProcessLine("  Standard output");
        _ = sut.ProcessLine("    first line");
        _ = sut.ProcessLine("    ");
        _ = sut.ProcessLine("      indented line");
        _ = sut.ProcessLine("  Error output");
        _ = sut.ProcessLine("    to stderr");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.Output).ShouldBe(string.Join(Environment.NewLine, "first line", "", "  indented line"));
        (result.ErrorOutput).ShouldBe("to stderr");
        (result.ErrorMessage).ShouldBeNull();
    }

    [Fact]
    public void FailedTest_OutputKeptSeparateFromErrorInfo()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("failed Ns.Class.Fails (12ms)");
        _ = sut.ProcessLine("  Expected true but got false");
        _ = sut.ProcessLine("  at Ns.Class.Fails() in Tests.cs:line 42");
        _ = sut.ProcessLine("  Standard output");
        _ = sut.ProcessLine("    at the start of output");
        _ = sut.ProcessLine("    passed Fake.Name (1ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.ErrorMessage).ShouldBe("Expected true but got false");
        (result.StackTrace).ShouldBe("at Ns.Class.Fails() in Tests.cs:line 42");
        (result.Output).ShouldBe(string.Join(Environment.NewLine, "at the start of output", "passed Fake.Name (1ms)"));
    }

    [Fact]
    public void Output_EndsAtNextTestHeader()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.First (1ms)");
        _ = sut.ProcessLine("  Standard output");
        _ = sut.ProcessLine("    from first");
        var first = sut.ProcessLine("passed Ns.Class.Second (1ms)");
        var second = sut.Flush();

        (first?.Output).ShouldBe("from first");
        (second).ShouldNotBeNull();
        (second.Output).ShouldBeNull();
    }

    [Fact]
    public void Output_EndsAtLessIndentedLine()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (1ms)");
        _ = sut.ProcessLine("  Standard output");
        _ = sut.ProcessLine("    captured");
        _ = sut.ProcessLine("Test run summary: Passed!");
        var result = sut.Flush();

        (result?.Output).ShouldBe("captured");
    }

    [Fact]
    public void ArtifactSummary_FlushesLastTestAndAssociatesItsAttachment()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Captures (1ms)");
        var completed = sut.ProcessLine("  1 file artifacts produced:");
        _ = sut.ProcessLine("- For test 'Ns.Class.Captures': /tmp/report with spaces.txt");

        (completed?.FullyQualifiedName).ShouldBe("Ns.Class.Captures");
        var attachment = (sut.Attachments).ShouldHaveSingleItem();
        (attachment.TestName).ShouldBe("Ns.Class.Captures");
        (attachment.Path).ShouldBe("/tmp/report with spaces.txt");
    }

    [Theory]
    [InlineData("  Standard output")]
    [InlineData("  Error output")]
    public void CapturedOutput_ArtifactLikeLinesRemainInTheirOutputStream(string heading)
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Captures (1ms)");
        _ = sut.ProcessLine(heading);
        _ = sut.ProcessLine("    - For test 'Ns.Class.Captures': /tmp/not-an-artifact.txt");
        (sut.ProcessLine("    In process file artifacts produced:")).ShouldBeNull();
        _ = sut.ProcessLine("    still captured");
        var completed = sut.ProcessLine("  In process file artifacts produced:");
        _ = sut.ProcessLine("    - For test 'Ns.Class.Captures': /tmp/real-artifact.txt");

        (completed).ShouldNotBeNull();
        var expected = string.Join(Environment.NewLine,
            "- For test 'Ns.Class.Captures': /tmp/not-an-artifact.txt",
            "In process file artifacts produced:",
            "still captured");
        (heading == "  Standard output" ? completed.Output : completed.ErrorOutput).ShouldBe(expected);
        ((sut.Attachments).ShouldHaveSingleItem().Path).ShouldBe("/tmp/real-artifact.txt");
    }

    [Fact]
    public void DotnetTestDetailedTranscript_ParsesErrorsAndOutput()
    {
        // Captured from `dotnet test --output Detailed` (.NET 10 SDK, xunit.v3 3.2.2 with CaptureConsole).
        string[] lines =
        [
            "Running tests from /tmp/p/bin/Debug/net10.0/MtpOut.dll (net10.0|x64)",
            "failed MtpOut.T.Fails (11ms)",
            "  System.InvalidOperationException : boom",
            "  from /tmp/p/bin/Debug/net10.0/MtpOut.dll (net10.0|x64)",
            "  Xunit.MicrosoftTestingPlatform.XunitException: System.InvalidOperationException : boom",
            "    at MtpOut.T.Fails() in /tmp/p/Tests.cs:6",
            "    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)",
            "  Standard output",
            "    before failing",
            "    ",
            "  Error output",
            "    stderr detail",
            "passed MtpOut.T.Passes (0ms)",
            "  from /tmp/p/bin/Debug/net10.0/MtpOut.dll (net10.0|x64)",
            "  Standard output",
            "    helper line",
            "    console line",
            "    ",
            "  Error output",
            "/tmp/p/bin/Debug/net10.0/MtpOut.dll (net10.0|x64) failed with 1 error(s) (267ms)",
            "Exit code: 2",
            "  Standard output: xUnit.net v3 Microsoft.Testing.Platform v1 Runner v3.2.2+728c1dce01 (64-bit .NET 10.0.13)",
            "  ",
            "",
            "Test run summary: Failed!",
            "  total: 2",
        ];

        var sut = new MtpStdoutParser();
        var results = lines.Select(sut.ProcessLine).ToList();
        results.Add(sut.Flush());
        var parsed = results.OfType<MtpParsedResult>().ToList();

        (parsed.Count).ShouldBe(2);
        var failed = parsed[0];
        (failed.FullyQualifiedName).ShouldBe("MtpOut.T.Fails");
        (failed.ErrorMessage).ShouldContain("boom");
        (failed.StackTrace).ShouldContain("at MtpOut.T.Fails()");
        (failed.Output).ShouldBe("before failing");
        (failed.ErrorOutput).ShouldBe("stderr detail");

        var passed = parsed[1];
        (passed.FullyQualifiedName).ShouldBe("MtpOut.T.Passes");
        (passed.Output).ShouldBe(string.Join(Environment.NewLine, "helper line", "console line"));
        (passed.ErrorOutput).ShouldBeNull();
    }

    [Fact]
    public void LargeOutputAndFailureDetails_AreBoundedWithVisibleMarkers()
    {
        var limit = RetentionLimits.MaxTestTextLength;
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("failed Ns.Class.Noisy (1ms)");
        _ = sut.ProcessLine($"  {new string('e', limit)}");
        _ = sut.ProcessLine($"  {new string('f', limit)}");
        _ = sut.ProcessLine("  Standard output");
        _ = sut.ProcessLine($"    {new string('a', limit)}");
        _ = sut.ProcessLine($"    {new string('z', limit)}");

        var result = sut.Flush()!;

        (result.ErrorMessage!.Length).ShouldBeInRange(1, limit);
        (result.ErrorMessage).StartsWith(new string('e', 100), StringComparison.Ordinal).ShouldBeTrue();
        (result.ErrorMessage).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
        (result.Output!.Length).ShouldBeInRange(1, limit);
        (result.Output).StartsWith(new string('a', 100), StringComparison.Ordinal).ShouldBeTrue();
        (result.Output).EndsWith(new string('z', 100), StringComparison.Ordinal).ShouldBeTrue();
        (result.Output).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void ShortOutput_DoesNotAllocateFullRetentionBuffer()
    {
        var sut = new MtpStdoutParser();
        static void Feed(MtpStdoutParser parser)
        {
            _ = parser.ProcessLine("passed Ns.Class.Method (1ms)");
            _ = parser.ProcessLine("  Standard output");
            _ = parser.ProcessLine("    x");
        }

        Feed(sut);
        _ = sut.Flush();
        const int iterations = 100;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            Feed(sut);
            (sut.Flush()!.Output).ShouldBe("x");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        (allocated).ShouldBeInRange(0, iterations * 16 * 1024);
    }

    [Fact]
    public void BoundedTextBuffer_DoesNotRetainTrailingWhitespaceAsErrorText()
    {
        var buffer = new BoundedTextBuffer(16);
        buffer.AppendLine("error");
        buffer.AppendLine(new string(' ', 10_000));

        (buffer.GetHeadValue()).ShouldBe("error");
    }

    // ── Target framework ───────────────────────────────────────────────────────

    [Fact]
    public void SourceLine_CapturesTargetFramework_AndQualifiesTheKey()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (3ms)");
        _ = sut.ProcessLine("  from /src/Multi/bin/Debug/net8.0/Multi.dll (net8.0|x64)");
        var first = sut.ProcessLine("passed Ns.Class.Method (2ms)");
        _ = sut.ProcessLine("  from /src/Multi/bin/Debug/net10.0/Multi.dll (net10.0|x64)");
        var second = sut.Flush();

        (first).ShouldNotBeNull();
        (second).ShouldNotBeNull();
        (first.TargetFramework).ShouldBe("net8.0");
        (first.Key).ShouldBe("Ns.Class.Method [net8.0]");
        (second.TargetFramework).ShouldBe("net10.0");
        (second.Key).ShouldBe("Ns.Class.Method [net10.0]");
    }

    [Fact]
    public void NoSourceLine_LeavesTargetFrameworkUnknown()
    {
        var sut = new MtpStdoutParser();
        _ = sut.ProcessLine("passed Ns.Class.Method (3ms)");
        var result = sut.Flush();

        (result).ShouldNotBeNull();
        (result.TargetFramework).ShouldBeNull();
        (result.Key).ShouldBe("Ns.Class.Method");
    }
}
