// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Verification;
using Xunit;

namespace Piston.Engine.Tests.Integration;

public sealed class SingleRunShadowCoverageTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private string _root = string.Empty;
    private string _solutionPath = string.Empty;
    private string _mathOpsPath = string.Empty;
    private bool _restored;

    public async ValueTask InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("piston-single-run-shadow-").FullName;
        _solutionPath = Path.Combine(_root, "Sample.slnx");
        await File.WriteAllTextAsync(Path.Combine(_root, "global.json"), """
            {
              "test": {
                "runner": "Microsoft.Testing.Platform"
              }
            }
            """, _ct);

        var libDir = Directory.CreateDirectory(Path.Combine(_root, "src", "MathLib")).FullName;
        var testDir = Directory.CreateDirectory(Path.Combine(_root, "tests", "MathTests")).FullName;

        await File.WriteAllTextAsync(Path.Combine(libDir, "MathLib.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """, _ct);

        _mathOpsPath = Path.Combine(libDir, "MathOps.cs");
        await File.WriteAllTextAsync(_mathOpsPath, """
            namespace MathLib;

            public static class MathOps
            {
                public static int AddOrClamp(int a, int b)
                {
                    if (a < 0)
                    {
                        return 0;
                    }

                    return a + b;
                }

                public static int Multiply(int a, int b)
                {
                    return a * b;
                }
            }
            """, _ct);

        // Intentionally omits Microsoft.Testing.Extensions.CodeCoverage and coverlet.collector!
        await File.WriteAllTextAsync(Path.Combine(testDir, "MathTests.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
                <NoWarn>$(NoWarn);NU1507</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../../src/MathLib/MathLib.csproj" />
                <PackageReference Include="xunit.v3.core.mtp-v2" Version="4.0.3" />
                <PackageReference Include="xunit.v3.assert" Version="4.0.3" />
              </ItemGroup>
            </Project>
            """, _ct);

        await File.WriteAllTextAsync(Path.Combine(testDir, "MathOpsTests.cs"), """
            using MathLib;
            using Xunit;

            namespace MathTests;

            public sealed class MathOpsTests
            {
                [Fact]
                public void AddPositiveTest() => Assert.Equal(7, MathOps.AddOrClamp(3, 4));

                [Fact]
                public void MultiplyTest() => Assert.Equal(12, MathOps.Multiply(3, 4));
            }
            """, _ct);

        await File.WriteAllTextAsync(_solutionPath, """
            <Solution>
              <Project Path="src/MathLib/MathLib.csproj" />
              <Project Path="tests/MathTests/MathTests.csproj" />
            </Solution>
            """, _ct);

        var restore = await TestProcess.RunDotnetResultAsync("restore", _root);
        _restored = restore.ExitCode == 0;
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task SingleNormalRun_CollectsAggregateLineBranchCoverageAndPerTestImpactWithZeroBackfill()
    {
        Assert.SkipUnless(_restored, "MTP packages could not be restored.");

        var coordDir = Directory.CreateDirectory(Path.Combine(_root, ".coord")).FullName;
        var historyDir = Directory.CreateDirectory(Path.Combine(_root, ".history")).FullName;
        await using var engine = new PistonEngine(new PistonOptions
        {
            SolutionPath = _solutionPath,
            CoverageEnabled = true,
            ExecutionCoordinationDirectory = coordDir,
            HistoryDirectory = historyDir,
        });

        await engine.StartAsync(_solutionPath);
        var verification = await engine.VerifyAsync(TimeSpan.FromSeconds(120), _ct);

        (verification.Verdict).ShouldBe(VerificationVerdict.Passed);
        // Only the single startup run occurred — no idle backfill passes!
        _ = (engine.State.RecentRuns).ShouldHaveSingleItem();
        (engine.State.ImpactBackfill).ShouldBeNull();

        var fileCoverage = engine.GetFileCoverage(_mathOpsPath);
        (fileCoverage).ShouldNotBeNull();
        (fileCoverage.File.IsStale).ShouldBeFalse();
        (fileCoverage.File.LinesCovered > 0).ShouldBeTrue();
        (fileCoverage.File.BranchesTotal).ShouldBe(2);
        (fileCoverage.File.BranchesCovered).ShouldBe(1);

        var covering = engine.GetCoveringTests(_mathOpsPath);
        (covering).ShouldNotBeNull();
        foreach (var c in covering)
{
    (c.Granularity).ShouldBe("test");
};
        (covering).Any(c => c.TestFqn == "MathTests.MathOpsTests.AddPositiveTest").ShouldBeTrue();
        (covering).Any(c => c.TestFqn == "MathTests.MathOpsTests.MultiplyTest").ShouldBeTrue();

        // Modify ONLY Multiply(int a, int b) and verify Tier 3 selects ONLY MultiplyTest at Test granularity!
        var updatedSource = (await File.ReadAllTextAsync(_mathOpsPath, _ct))
            .Replace("return a * b;", "return a * b + 0;", StringComparison.Ordinal);
        await File.WriteAllTextAsync(_mathOpsPath, updatedSource, _ct);

        var plan = engine.PlanAffected([_mathOpsPath]);
        (plan.AffectedTestFqns).ShouldNotBeNull();
        var selectedTest = (plan.AffectedTestFqns).ShouldHaveSingleItem();
        (selectedTest).ShouldBe("MathTests.MathOpsTests.MultiplyTest");
        var reason = (plan.SelectionReasons![selectedTest]).ShouldHaveSingleItem();
        (reason.Granularity).ShouldBe("test");
    }

    [Fact]
    public async Task VsTestShadowRun_CollectsCoverageAndPerTestImpactWithoutCoverletPackage()
    {
        var vsRoot = Directory.CreateTempSubdirectory("piston-vstest-shadow-").FullName;
        try
        {
            var slnPath = Path.Combine(vsRoot, "VsSample.slnx");
            var libDir = Directory.CreateDirectory(Path.Combine(vsRoot, "src", "Greeter")).FullName;
            var testDir = Directory.CreateDirectory(Path.Combine(vsRoot, "tests", "GreeterTests")).FullName;
            var greeterPath = Path.Combine(libDir, "Greeter.cs");

            await File.WriteAllTextAsync(Path.Combine(libDir, "Greeter.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """, _ct);

            await File.WriteAllTextAsync(greeterPath, """
                namespace GreeterLib;

                public static class Greeter
                {
                    public static string Hello(string name) => string.IsNullOrEmpty(name) ? "Hi" : $"Hello {name}";
                    public static string Bye(string name) => $"Bye {name}";
                }
                """, _ct);

            // Classic VSTest project (Microsoft.NET.Test.Sdk + MSTest, NO coverlet.collector!)
            // Also sets <RunSettingsFilePath> so we verify shadow dotnet vstest forwards --Settings:.
            await File.WriteAllTextAsync(Path.Combine(testDir, "custom.runsettings"), """
                <?xml version="1.0" encoding="utf-8"?>
                <RunSettings>
                  <RunConfiguration>
                    <EnvironmentVariables>
                      <PISTON_VSTEST_GREETING>Ada</PISTON_VSTEST_GREETING>
                    </EnvironmentVariables>
                  </RunConfiguration>
                </RunSettings>
                """, _ct);

            await File.WriteAllTextAsync(Path.Combine(testDir, "GreeterTests.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsTestProject>true</IsTestProject>
                    <RunSettingsFilePath>custom.runsettings</RunSettingsFilePath>
                    <NoWarn>$(NoWarn);NU1507</NoWarn>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../../src/Greeter/Greeter.csproj" />
                    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.13.0" />
                    <PackageReference Include="MSTest.TestAdapter" Version="3.8.2" />
                    <PackageReference Include="MSTest.TestFramework" Version="3.8.2" />
                  </ItemGroup>
                </Project>
                """, _ct);

            await File.WriteAllTextAsync(Path.Combine(testDir, "GreeterSpec.cs"), """
                using System;
                using GreeterLib;
                using Microsoft.VisualStudio.TestTools.UnitTesting;

                namespace GreeterTests;

                [TestClass]
                public sealed class GreeterSpec
                {
                    [TestMethod]
                    public void HelloWorks()
                    {
                        var name = Environment.GetEnvironmentVariable("PISTON_VSTEST_GREETING");
                        Assert.AreEqual("Ada", name);
                        Assert.AreEqual("Hello Ada", Greeter.Hello(name!));
                    }

                    [TestMethod]
                    public void ByeWorks() => Assert.AreEqual("Bye Ada", Greeter.Bye("Ada"));
                }
                """, _ct);

            await File.WriteAllTextAsync(slnPath, """
                <Solution>
                  <Project Path="src/Greeter/Greeter.csproj" />
                  <Project Path="tests/GreeterTests/GreeterTests.csproj" />
                </Solution>
                """, _ct);

            var restore = await TestProcess.RunDotnetResultAsync("restore", vsRoot);
            Assert.SkipUnless(restore.ExitCode == 0, "VSTest fixture packages could not be restored.");

            var coordDir = Directory.CreateDirectory(Path.Combine(vsRoot, ".coord")).FullName;
            var historyDir = Directory.CreateDirectory(Path.Combine(vsRoot, ".history")).FullName;
            await using var engine = new PistonEngine(new PistonOptions
            {
                SolutionPath = slnPath,
                CoverageEnabled = true,
                ExecutionCoordinationDirectory = coordDir,
                HistoryDirectory = historyDir,
            });

            await engine.StartAsync(slnPath);
            var verification = await engine.VerifyAsync(TimeSpan.FromSeconds(120), _ct);

            (verification.Verdict).ShouldBe(VerificationVerdict.Passed);
            _ = (engine.State.RecentRuns).ShouldHaveSingleItem();

            var cov = engine.GetFileCoverage(greeterPath);
            (cov).ShouldNotBeNull();
            (cov.File.BranchesTotal).ShouldBe(2);
            (cov.File.BranchesCovered).ShouldBe(1);

            var updated = (await File.ReadAllTextAsync(greeterPath, _ct))
                .Replace("Bye {name}", "Goodbye {name}", StringComparison.Ordinal);
            await File.WriteAllTextAsync(greeterPath, updated, _ct);

            var plan = engine.PlanAffected([greeterPath]);
            (plan.AffectedTestFqns).ShouldNotBeNull();
            var selected = (plan.AffectedTestFqns).ShouldHaveSingleItem();
            (selected).ShouldBe("GreeterTests.GreeterSpec.ByeWorks");
            ((plan.SelectionReasons![selected]).ShouldHaveSingleItem().Granularity).ShouldBe("test");
        }
        finally
        {
            if (Directory.Exists(vsRoot))
            {
                try { Directory.Delete(vsRoot, recursive: true); } catch { /* best effort */ }
            }
        }
    }
}
