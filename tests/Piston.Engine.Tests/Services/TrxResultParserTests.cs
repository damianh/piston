// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TrxResultParserTests
{
    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", name);

    [Fact]
    public void Parse_LargeTextFields_AreTruncatedAtTheRetentionLimit()
    {
        var limit = RetentionLimits.MaxTestTextLength;
        var largeText = new string('x', limit * 2);
        var trx = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="t1" testName="Tests.Noisy" outcome="Failed" duration="00:00:00.001">
                  <Output>
                    <StdOut>{largeText}</StdOut>
                    <ErrorInfo><Message>{largeText}</Message><StackTrace>{largeText}</StackTrace></ErrorInfo>
                  </Output>
                </UnitTestResult>
              </Results>
              <TestDefinitions><UnitTest id="t1"><TestMethod className="Tests" name="Noisy" /></UnitTest></TestDefinitions>
            </TestRun>
            """;
        var path = Path.Combine(Path.GetTempPath(), $"piston-trx-{Guid.NewGuid():N}.trx");
        File.WriteAllText(path, trx);
        try
        {
            var result = (new TrxResultParser().Parse(path)[0].Tests).ShouldHaveSingleItem();
            (result.Output!.Length).ShouldBeInRange(1, limit);
            (result.Output).StartsWith(new string('x', 100), StringComparison.Ordinal).ShouldBeTrue();
            (result.Output).EndsWith(new string('x', 100), StringComparison.Ordinal).ShouldBeTrue();
            (result.Output).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
            (result.ErrorMessage!.Length).ShouldBeInRange(1, limit);
            (result.ErrorMessage).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
            (result.StackTrace!.Length).ShouldBeInRange(1, limit);
            (result.StackTrace).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Parse_MixedResults_ReturnsSingleSuite()
    {
        var sut = new TrxResultParser();

        var suites = sut.Parse(FixturePath("sample-mixed.trx"));

        _ = (suites).ShouldHaveSingleItem();
    }

    [Fact]
    public void Parse_MixedResults_CorrectTestCounts()
    {
        var sut = new TrxResultParser();

        var suite = sut.Parse(FixturePath("sample-mixed.trx"))[0];

        (suite.Tests.Count).ShouldBe(3);
        _ = (suite.Tests).Where(t => t.Status == TestStatus.Passed).ShouldHaveSingleItem();
        _ = (suite.Tests).Where(t => t.Status == TestStatus.Failed).ShouldHaveSingleItem();
        _ = (suite.Tests).Where(t => t.Status == TestStatus.Skipped).ShouldHaveSingleItem();
    }

    [Fact]
    public void Parse_MixedResults_PassedTest_HasCorrectFields()
    {
        var sut = new TrxResultParser();

        var suite = sut.Parse(FixturePath("sample-mixed.trx"))[0];
        var passed = suite.Tests.Single(t => t.Status == TestStatus.Passed);

        (passed.DisplayName).ShouldBe("AddNumbers_ReturnsCorrectSum");
        (passed.FullyQualifiedName).ShouldBe("MyProject.Tests.MathTests.AddNumbers_ReturnsCorrectSum");
        (passed.Duration).ShouldBe(TimeSpan.FromMilliseconds(23));
        (passed.Output).ShouldBe("Adding 2 + 3");
        (passed.ErrorMessage).ShouldBeNull();
        (passed.StackTrace).ShouldBeNull();
    }

    [Fact]
    public void Parse_MixedResults_FailedTest_HasErrorInfo()
    {
        var sut = new TrxResultParser();

        var suite = sut.Parse(FixturePath("sample-mixed.trx"))[0];
        var failed = suite.Tests.Single(t => t.Status == TestStatus.Failed);

        (failed.DisplayName).ShouldBe("Subtract_ThrowsOnNegative");
        (failed.ErrorMessage).ShouldNotBeNull();
        (failed.ErrorMessage).ShouldContain("Assert.Equal() Failure");
        (failed.StackTrace).ShouldNotBeNull();
        (failed.StackTrace).ShouldContain("MathTests.cs:line 42");
    }

    [Fact]
    public void Parse_MixedResults_SuiteDuration_IsComputedFromTimes()
    {
        var sut = new TrxResultParser();

        var suite = sut.Parse(FixturePath("sample-mixed.trx"))[0];

        // start=10:00:00.200, finish=10:00:01.000 => 800ms
        (suite.TotalDuration).ShouldBe(TimeSpan.FromMilliseconds(800));
    }

    [Fact]
    public void Parse_AllPassed_CorrectCounts()
    {
        var sut = new TrxResultParser();

        var suite = sut.Parse(FixturePath("sample-all-passed.trx"))[0];

        (suite.Tests.Count).ShouldBe(2);
        foreach (var t in suite.Tests)
{
    (t.Status).ShouldBe(TestStatus.Passed);
};
    }

    [Fact]
    public void Parse_AllPassed_FullyQualifiedNames_IncludeClassName()
    {
        var sut = new TrxResultParser();

        var suite = sut.Parse(FixturePath("sample-all-passed.trx"))[0];

        foreach (var t in suite.Tests)
{
    (t.FullyQualifiedName).ShouldStartsWith("MyProject.Tests.SuiteA.");
};
    }

    [Fact]
    public void Parse_QualifiedTestName_DoesNotDoubleClassName()
    {
        // xUnit writes testName as "Namespace.Class.Method" and className as "Namespace.Class".
        const string trx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="t1" testName="Shop.Tests.PriceTests.Boundary(amount: 1)" outcome="Passed" duration="00:00:00.001" />
              </Results>
              <TestDefinitions>
                <UnitTest id="t1"><TestMethod className="Shop.Tests.PriceTests" name="Boundary" /></UnitTest>
              </TestDefinitions>
            </TestRun>
            """;
        var path = Path.Combine(Path.GetTempPath(), $"piston-trx-{Guid.NewGuid():N}.trx");
        File.WriteAllText(path, trx);
        try
        {
            var test = (new TrxResultParser().Parse(path)[0].Tests).ShouldHaveSingleItem();
            (test.FullyQualifiedName).ShouldBe("Shop.Tests.PriceTests.Boundary(amount: 1)");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Parse_KeepsTheMethodOfATestWithACustomDisplayName()
    {
        const string trx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="t1" testName="nice name" outcome="Passed" duration="00:00:00.001" />
              </Results>
              <TestDefinitions>
                <UnitTest id="t1"><TestMethod className="Shop.Tests.PriceTests" name="Boundary" /></UnitTest>
              </TestDefinitions>
            </TestRun>
            """;
        var path = Path.Combine(Path.GetTempPath(), $"piston-trx-{Guid.NewGuid():N}.trx");
        File.WriteAllText(path, trx);
        try
        {
            var test = (new TrxResultParser().Parse(path)[0].Tests).ShouldHaveSingleItem();
            (test.FullyQualifiedName).ShouldBe("Shop.Tests.PriceTests.nice name");
            (test.Method).ShouldBe("Shop.Tests.PriceTests.Boundary");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Parse_SeparatesStdOutStdErrAndDebugTrace()
    {
        const string trx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="t1" testName="Shop.Tests.PriceTests.Logs" outcome="Passed" duration="00:00:00.001">
                  <Output>
                    <StdOut>to stdout</StdOut>
                    <StdErr>to stderr</StdErr>
                    <DebugTrace>to trace</DebugTrace>
                  </Output>
                </UnitTestResult>
                <UnitTestResult testId="t2" testName="Shop.Tests.PriceTests.ErrOnly" outcome="Passed" duration="00:00:00.001">
                  <Output>
                    <StdOut>   </StdOut>
                    <StdErr>only stderr</StdErr>
                  </Output>
                </UnitTestResult>
              </Results>
              <TestDefinitions>
                <UnitTest id="t1"><TestMethod className="Shop.Tests.PriceTests" name="Logs" /></UnitTest>
                <UnitTest id="t2"><TestMethod className="Shop.Tests.PriceTests" name="ErrOnly" /></UnitTest>
              </TestDefinitions>
            </TestRun>
            """;
        var path = Path.Combine(Path.GetTempPath(), $"piston-trx-{Guid.NewGuid():N}.trx");
        File.WriteAllText(path, trx);
        try
        {
            var tests = new TrxResultParser().Parse(path)[0].Tests;
            var logs = tests.Single(t => t.FullyQualifiedName.EndsWith(".Logs", StringComparison.Ordinal));
            (logs.Output).ShouldBe(string.Join(Environment.NewLine, "to stdout", "to trace"));
            (logs.ErrorOutput).ShouldBe("to stderr");

            var errorOnly = tests.Single(t => t.FullyQualifiedName.EndsWith(".ErrOnly", StringComparison.Ordinal));
            (errorOnly.Output).ShouldBeNull();
            (errorOnly.ErrorOutput).ShouldBe("only stderr");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Parse_ResolvesResultFilesRelativeToTheTrxFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"piston-trx-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(directory);
        var trxPath = Path.Combine(directory, "results.trx");
        const string trx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="t1" testName="Tests.Captures" outcome="Passed" duration="00:00:00.001">
                  <ResultFiles><ResultFile path="attachment.txt" /></ResultFiles>
                </UnitTestResult>
              </Results>
              <TestDefinitions><UnitTest id="t1"><TestMethod className="Tests" name="Captures" /></UnitTest></TestDefinitions>
            </TestRun>
            """;
        File.WriteAllText(trxPath, trx);
        File.WriteAllText(Path.Combine(directory, "attachment.txt"), "artifact");
        try
        {
            var attachment = (new TrxResultParser().Parse(trxPath)[0].Tests[0].Attachments).ShouldHaveSingleItem();

            (attachment.Path).ShouldBe(Path.Combine(directory, "attachment.txt"));
            (attachment.DisplayName).ShouldBe("attachment.txt");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Parse_ResolvesResultFilesUsingTheLoggerDeploymentLayout()
    {
        var directory = Directory.CreateTempSubdirectory("piston-trx-").FullName;
        try
        {
            const string executionId = "01234567-89ab-cdef-0123-456789abcdef";
            var deploymentDirectory = Path.Combine(directory, "run", "In", executionId, "machine");
            _ = Directory.CreateDirectory(deploymentDirectory);
            var source = Path.Combine(deploymentDirectory, "report.txt");
            File.WriteAllText(source, "test artifact");
            var trxPath = Path.Combine(directory, "results.trx");
            File.WriteAllText(trxPath, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <TestSettings><Deployment runDeploymentRoot="run" /></TestSettings>
                  <Results>
                    <UnitTestResult testId="t1" testName="Tests.Captures" outcome="Passed"
                                    relativeResultsDirectory="{executionId}">
                      <ResultFiles><ResultFile path="machine/report.txt" /></ResultFiles>
                    </UnitTestResult>
                  </Results>
                </TestRun>
                """);

            var suites = new TrxResultParser().Parse(trxPath);
            var attachment = (suites[0].Tests[0].Attachments).ShouldHaveSingleItem();

            (attachment.Path).ShouldBe(source);
            var store = new TestArtifactStore(directory);
            var retained = store.Retain("0123456789abcdef0123456789abcdef", suites);
            var copied = (retained[0].Tests[0].Attachments).ShouldHaveSingleItem();
            (copied.Retained).ShouldBeTrue();
            Directory.Delete(Path.Combine(directory, "run"), recursive: true);
            (File.ReadAllText(store.Resolve(copied)!)).ShouldBe("test artifact");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
