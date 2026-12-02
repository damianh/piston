// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class BuildOutputCollectorTests
{
    [Fact]
    public void CodedError_IsRecognized()
    {
        var collector = new BuildOutputCollector();
        collector.AddOutputLine("  /w/A.cs(3,5): error CS0103: The name 'x' does not exist [/w/A.csproj]");
        collector.AddOutputLine("Build FAILED.");

        var result = collector.ToResult(1, TimeSpan.FromSeconds(1));

        (result.Status).ShouldBe(BuildStatus.Failed);
        (result.Errors).ShouldBe(["/w/A.cs(3,5): error CS0103: The name 'x' does not exist [/w/A.csproj]"]);
    }

    [Fact]
    public void CodelessError_IsRecognized()
    {
        var collector = new BuildOutputCollector();
        collector.AddOutputLine("/w/A.csproj : error : Something went wrong.");

        var result = collector.ToResult(1, TimeSpan.Zero);

        (result.Status).ShouldBe(BuildStatus.Failed);
        (result.Errors).ShouldBe(["/w/A.csproj : error : Something went wrong."]);
    }

    [Fact]
    public void CodedAndCodelessWarnings_AreRecognized()
    {
        var collector = new BuildOutputCollector();
        collector.AddOutputLine("/w/A.cs(1,1): warning CS0168: unused");
        collector.AddOutputLine("/w/A.csproj : warning : codeless");

        var result = collector.ToResult(0, TimeSpan.Zero);

        (result.Status).ShouldBe(BuildStatus.Succeeded);
        (result.Errors).ShouldBeEmpty();
        (result.Warnings.Count).ShouldBe(2);
    }

    [Fact]
    public void NonZeroExitWithoutErrorLines_SynthesizesErrorWithExitCodeAndTail()
    {
        var collector = new BuildOutputCollector(maxTailLines: 3);
        foreach (var line in new[] { "line 1", "line 2", "line 3", "The process cannot access the file because it is being used.", "Build FAILED." })
        {
            collector.AddOutputLine(line);
        }

        var result = collector.ToResult(137, TimeSpan.Zero);

        (result.Status).ShouldBe(BuildStatus.Failed);
        var error = (result.Errors).ShouldHaveSingleItem();
        (error).ShouldContain("exited with code 137");
        (error).ShouldContain("Last 3 line(s) of output:");
        (error).ShouldEndsWith("line 3\nThe process cannot access the file because it is being used.\nBuild FAILED.");
        (error).ShouldNotContain("line 2");
        (error.Length).ShouldBeInRange(1, RetentionLimits.MaxBuildDiagnosticLength);
    }

    [Fact]
    public void NonZeroExitWithVerboseOutput_PreservesTerminalFailureWithinDiagnosticLimit()
    {
        var collector = new BuildOutputCollector();
        for (var i = 0; i < BuildOutputCollector.DefaultMaxTailLines - 1; i++)
        {
            collector.AddOutputLine($"Progress {i}: {new string('x', 400)}");
        }
        collector.AddOutputLine("Terminal failure: could not write the output file.");

        var error = (collector.ToResult(137, TimeSpan.Zero).Errors).ShouldHaveSingleItem();

        (error.Length).ShouldBeInRange(1, RetentionLimits.MaxBuildDiagnosticLength);
        (error).StartsWith("dotnet build exited with code 137", StringComparison.Ordinal).ShouldBeTrue();
        (error).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
        (error).EndsWith("Terminal failure: could not write the output file.", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void NonZeroExitWithoutOutput_SynthesizesErrorWithExitCode()
    {
        var result = new BuildOutputCollector().ToResult(1, TimeSpan.Zero);

        var error = (result.Errors).ShouldHaveSingleItem();
        (error).ShouldContain("exited with code 1");
        (error).ShouldContain("No output was captured.");
    }

    [Fact]
    public void TailLines_AreBoundedInLength()
    {
        var collector = new BuildOutputCollector();
        collector.AddOutputLine(new string('x', BuildOutputCollector.MaxTailLineLength * 3));

        var error = (collector.ToResult(1, TimeSpan.Zero).Errors).ShouldHaveSingleItem();

        (error).ShouldNotContain(new string('x', BuildOutputCollector.MaxTailLineLength + 1));
        (error).ShouldEndsWith("…");
    }

    [Fact]
    public void Diagnostics_AreBoundedInCountAndLength()
    {
        var collector = new BuildOutputCollector();
        collector.AddOutputLine($"/w/A.csproj : error : {new string('x', RetentionLimits.MaxBuildDiagnosticLength * 2)}");
        for (var i = 0; i <= RetentionLimits.MaxBuildDiagnostics; i++)
        {
            collector.AddOutputLine($"/w/A.csproj : error : error {i}");
            collector.AddOutputLine($"/w/A.csproj : warning : warning {i}");
        }

        var result = collector.ToResult(1, TimeSpan.Zero);

        (result.Errors.Count).ShouldBe(RetentionLimits.MaxBuildDiagnostics);
        (result.OmittedErrors).ShouldBe(2);
        (result.Warnings.Count).ShouldBe(RetentionLimits.MaxBuildDiagnostics);
        (result.OmittedWarnings).ShouldBe(1);
        foreach (var e in result.Errors)
{
    (e.Length).ShouldBeInRange(1, RetentionLimits.MaxBuildDiagnosticLength);
};
        (result.Errors[0]).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void ExitZeroWithoutErrors_Succeeds()
    {
        var collector = new BuildOutputCollector();
        collector.AddOutputLine("Build succeeded.");
        collector.AddOutputLine("    0 Error(s)");

        var result = collector.ToResult(0, TimeSpan.FromMilliseconds(5));

        (result.Status).ShouldBe(BuildStatus.Succeeded);
        (result.Errors).ShouldBeEmpty();
        (result.Duration).ShouldBe(TimeSpan.FromMilliseconds(5));
    }

    [Fact]
    public void StandardErrorLines_AreErrors()
    {
        var collector = new BuildOutputCollector();
        collector.AddErrorLine("Unhandled exception: boom");
        collector.AddErrorLine("   ");

        var result = collector.ToResult(1, TimeSpan.Zero);

        (result.Errors).ShouldBe(["Unhandled exception: boom"]);
    }

    [Fact]
    public void CancelledResult_IsFailedWithoutSynthesizedError()
    {
        var collector = new BuildOutputCollector();
        collector.AddOutputLine("Restoring...");

        var result = collector.ToCancelledResult(TimeSpan.Zero);

        (result.Status).ShouldBe(BuildStatus.Failed);
        (result.Errors).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("  Piston.Engine -> /w/src/Piston.Engine/bin/Debug/net10.0/Piston.Engine.dll", "Piston.Engine")]
    [InlineData("My-Lib.Core -> C:\\w\\bin\\My-Lib.Core.dll", "My-Lib.Core")]
    [InlineData("  My App.Tests -> /w/bin/My App.Tests.dll", "My App.Tests")]
    public void BuiltProjectLines_YieldProjectName(string line, string expected)
    {
        (BuildOutputCollector.TryParseBuiltProject(line, out var name)).ShouldBeTrue();
        (name).ShouldBe(expected);
    }

    [Theory]
    [InlineData("  Piston.Web (Blazor output) -> /w/src/Piston.Web/bin/Debug/net10.0/wwwroot")]
    [InlineData("  My App (Blazor output) -> /w/src/My App/bin/Debug/net10.0/wwwroot")]
    [InlineData("  /w/A.cs(3,5): error CS0103: x -> y [/w/A.csproj]")]
    [InlineData("  CSC : warning CS1234: a -> b")]
    [InlineData("  MSBUILD : error MSB1009: a -> b")]
    [InlineData("  Determining projects to restore...")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherLines_AreNotBuiltProjects(string? line) =>
        (BuildOutputCollector.TryParseBuiltProject(line, out _)).ShouldBeFalse();
}
