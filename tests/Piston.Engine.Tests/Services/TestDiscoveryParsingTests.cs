// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestDiscoveryParsingTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public void ParseListTestsOutput_ReadsIndentedNamesAfterHeader()
    {
        string[] lines =
        [
            "  Determining projects to restore...",
            "Test run for /src/A.Tests/bin/Debug/net10.0/A.Tests.dll (.NETCoreApp,Version=v10.0)",
            "The following Tests are available:",
            "    A.Tests.FooTests.Adds",
            "    A.Tests.FooTests.Parses(input: \"a.b\", expected: 1)",
            "    A.Tests.FooTests.Adds",
            "Test run for /src/B.Tests/bin/Debug/net10.0/B.Tests.dll (.NETCoreApp,Version=v10.0)",
            "    Not.A.Test",
            "The following Tests are available:",
            "    B.Tests.BarTests.Works",
        ];

        var tests = TestProcessRunner.ParseListTestsOutput(lines);

        (tests.Select(t => t.FullyQualifiedName)).ShouldBe(["A.Tests.FooTests.Adds", "A.Tests.FooTests.Parses(input: \"a.b\", expected: 1)", "B.Tests.BarTests.Works"]);
        foreach (var t in tests)
{
    (t.Status).ShouldBe(TestStatus.NotRun);
};
        (tests[1].DisplayName).ShouldBe("Parses(input: \"a.b\", expected: 1)");
    }

    [Fact]
    public void ParseListTestsOutput_NoHeader_ReturnsEmpty() => (TestProcessRunner.ParseListTestsOutput(["Build FAILED.", "    error CS1002"])).ShouldBeEmpty();

    [Fact]
    public void MtpParseListTestsOutput_ReadsNamesUnderEachAssemblyHeader()
    {
        // Captured from `dotnet test --project X.csproj --no-build --list-tests` (SDK 10, xunit.v3 3.2.2).
        string[] lines =
        [
            "Discovering tests from /tmp/X/bin/Debug/net10.0/X.dll (net10.0|x64)",
            "",
            "Discovered 5 tests in assembly - /tmp/X/bin/Debug/net10.0/X.dll (net10.0|x64)",
            "  Probe.Deep.SampleTests.Passing",
            "  Probe.Deep.SampleTests.Theory(s: \"a.b\", n: 1)",
            "  custom display name",
            "  Probe.Deep.SampleTests+Nested.Inner",
            "",
            "Discovered 1 test in assembly - /tmp/X/bin/Debug/net9.0/X.dll (net9.0|x64)",
            "  Probe.Deep.SampleTests.Passing",
            "  Probe.Deep.SampleTests.OnlyOnNet9",
            "",
            "Discovered 6 tests.",
            "  Not.A.Test",
        ];

        var tests = MtpTestProcessRunner.ParseListTestsOutput(lines);

        (tests.Select(t => t.FullyQualifiedName)).ShouldBe([
                "Probe.Deep.SampleTests.Passing",
                "Probe.Deep.SampleTests.Theory(s: \"a.b\", n: 1)",
                "custom display name",
                "Probe.Deep.SampleTests+Nested.Inner",
                "Probe.Deep.SampleTests.OnlyOnNet9",
            ]);
        foreach (var t in tests)
{
    (t.Status).ShouldBe(TestStatus.NotRun);
};
        (tests[1].DisplayName).ShouldBe("Theory(s: \"a.b\", n: 1)");
    }

    [Fact]
    public void MtpParseListTestsOutput_FailedDiscovery_ReturnsEmpty() =>
        (MtpTestProcessRunner.ParseListTestsOutput(
            ["The following exception occurred when running the test module", "", "Discovered 0 tests."])).ShouldBeEmpty();

    [Fact]
    public void TestListParser_ReportsEachNewTestAsItsLineArrives()
    {
        var parser = new TestListParser(line => line == "The following Tests are available:");

        (parser.ProcessLine("Build succeeded.")).ShouldBeFalse();
        (parser.ProcessLine("The following Tests are available:")).ShouldBeFalse();
        (parser.ProcessLine("    A.B.One")).ShouldBeTrue();
        _ = (parser.Results).ShouldHaveSingleItem();
        (parser.ProcessLine("    A.B.One")).ShouldBeFalse();
        (parser.ProcessLine("   ")).ShouldBeFalse();
        (parser.ProcessLine("    A.B.Two")).ShouldBeTrue();
        (parser.ProcessLine("Done.")).ShouldBeFalse();
        (parser.ProcessLine("    Not.A.Test")).ShouldBeFalse();

        (parser.Results.Select(t => t.FullyQualifiedName)).ShouldBe(["A.B.One", "A.B.Two"]);
    }

    [Fact]
    public async Task TestListProcess_MissingDotnet_ReturnsEmpty()
    {
        var root = Directory.CreateTempSubdirectory("piston-discovery-no-dotnet-").FullName;
        var helper = typeof(ExecutionLeaseHolder.Program).Assembly.Location;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(
                Path.GetDirectoryName(helper)!,
                Path.GetFileNameWithoutExtension(helper) + (OperatingSystem.IsWindows() ? ".exe" : string.Empty)))
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add("discover");
        process.StartInfo.Environment["PATH"] = root;
        var started = false;
        try
        {
            _ = process.Start();
            started = true;
            var stdout = process.StandardOutput.ReadToEndAsync(_ct);
            var stderr = process.StandardError.ReadToEndAsync(_ct);
            await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(20), _ct);
            var output = await stdout;
            var error = await stderr;
            TestContext.Current.TestOutputHelper?.WriteLine(error);

            (process.ExitCode).ShouldBe(0);
            (output.Trim()).ShouldBe("0");
            (error).ShouldBeEmpty();
        }
        finally
        {
            if (started && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TestListProcess_DisablesMsBuildNodeReuse()
    {
        var root = Directory.CreateTempSubdirectory("piston-discovery-node-reuse-test-").FullName;
        try
        {
            var project = Path.Combine(root, "List.proj");
            await File.WriteAllTextAsync(project, """
                <Project>
                  <Target Name="Build" Condition="'$(MSBUILDDISABLENODEREUSE)' == '1'">
                    <Message Text="PISTON-HEADER" Importance="high" />
                    <Message Text="Sample.Test" Importance="high" />
                  </Target>
                </Project>
                """, _ct);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var tests = await TestListProcess.RunAsync(
                $"msbuild \"{project}\" -nologo -tl:off -v:m", root, project, "Test",
                new TestListParser(line => line.Trim() == "PISTON-HEADER"), null, cts.Token);

            (tests.Select(t => t.FullyQualifiedName)).ShouldBe(["Sample.Test"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Ns.Class.Method", "Method")]
    [InlineData("Method", "Method")]
    [InlineData("Ns.Class.Method(path: \"x.y\")", "Method(path: \"x.y\")")]
    public void DisplayNameOf_ReturnsLastSegmentIgnoringArguments(string fqn, string expected) => (TestProcessRunner.DisplayNameOf(fqn)).ShouldBe(expected);
}
