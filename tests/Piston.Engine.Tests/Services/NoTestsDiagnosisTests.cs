// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class NoTestsDiagnosisTests
{
    [Fact]
    public void MtpProjectThatIsNotAnExe_NamesTheOutputType()
    {
        var reason = NoTestsDiagnosis.Diagnose(Facts("Library", isMtp: true, "xunit.v3"), log: null);

        (reason).Contains("<OutputType>Exe</OutputType>", StringComparison.Ordinal).ShouldBeTrue();
        (reason).Contains("'Library'", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void VSTestProjectWithoutTestSdk_AsksForIt()
    {
        var reason = NoTestsDiagnosis.Diagnose(Facts("Library", isMtp: false, "xunit", "xunit.runner.visualstudio"), log: null);

        (reason).Contains("Microsoft.NET.Test.Sdk", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Theory]
    [InlineData("xunit", "xunit.runner.visualstudio")]
    [InlineData("NUnit", "NUnit3TestAdapter")]
    [InlineData("MSTest.TestFramework", "MSTest.TestAdapter")]
    public void VSTestProjectWithoutAdapter_NamesTheAdapter(string framework, string adapter)
    {
        var reason = NoTestsDiagnosis.Diagnose(Facts("Library", isMtp: false, framework, "Microsoft.NET.Test.Sdk"), log: null);

        (reason).Contains(adapter, StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void ProjectWithoutFramework_SaysSo()
    {
        var reason = NoTestsDiagnosis.Diagnose(Facts("Library", isMtp: false, "Microsoft.NET.Test.Sdk"), log: null);

        (reason).Contains("no known test framework", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void WellFormedProject_FallsBackToTheLog()
    {
        var facts = Facts("Exe", isMtp: true, "xunit.v3");
        var log = new ExecutionLog("/repo/T.csproj") { ExitCode = 8 };

        (NoTestsDiagnosis.Diagnose(facts, log)).Contains("exit code 8", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void VSTestNoTestAvailable_PointsAtTestAttributes()
    {
        var log = new ExecutionLog("/repo/T.csproj");
        log.Append("VSTestRunner:stdout", "No test is available in /repo/bin/T.dll. Make sure that test discoverer & executors are registered");

        var reason = NoTestsDiagnosis.Diagnose(Facts("Library", isMtp: false, "xunit", "xunit.runner.visualstudio", "Microsoft.NET.Test.Sdk"), log);

        (reason).Contains("public", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void UnknownCause_NamesTheExitCodeOrTheLog()
    {
        (NoTestsDiagnosis.Diagnose(null, new ExecutionLog("/repo/T.csproj") { ExitCode = 3 })).Contains("code 3", StringComparison.Ordinal).ShouldBeTrue();
        (NoTestsDiagnosis.Diagnose(null, null)).Contains("diagnostics.log", StringComparison.Ordinal).ShouldBeTrue();
    }

    private static TestProjectFacts Facts(string outputType, bool isMtp, params string[] packages) =>
        new(outputType, isMtp, packages.ToHashSet(StringComparer.OrdinalIgnoreCase));
}
