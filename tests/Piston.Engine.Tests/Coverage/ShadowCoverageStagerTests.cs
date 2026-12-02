// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Coverage;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

public sealed class ShadowCoverageStagerTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private string _root = string.Empty;
    private bool _restored;

    public async ValueTask InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("piston-shadow-stager-").FullName;
        await File.WriteAllTextAsync(Path.Combine(_root, "global.json"), """
            {
              "test": {
                "runner": "Microsoft.Testing.Platform"
              }
            }
            """, _ct);

        var libDir = Directory.CreateDirectory(Path.Combine(_root, "src", "WidgetLib")).FullName;
        var testDir = Directory.CreateDirectory(Path.Combine(_root, "tests", "WidgetTests")).FullName;

        await File.WriteAllTextAsync(Path.Combine(libDir, "WidgetLib.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """, _ct);
        await File.WriteAllTextAsync(Path.Combine(libDir, "Widget.cs"), """
            namespace WidgetLib;

            public static class Widget
            {
                public static int Double(int x) => x > 0 ? x * 2 : 0;
                public static int Triple(int x) => x * 3;
            }
            """, _ct);

        await File.WriteAllTextAsync(Path.Combine(testDir, "WidgetTests.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
                <NoWarn>$(NoWarn);NU1507</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../../src/WidgetLib/WidgetLib.csproj" />
                <PackageReference Include="xunit.v3.core.mtp-v2" Version="4.0.3" />
                <PackageReference Include="xunit.v3.assert" Version="4.0.3" />
              </ItemGroup>
            </Project>
            """, _ct);
        await File.WriteAllTextAsync(Path.Combine(testDir, "WidgetSpec.cs"), """
            using System;
            using System.IO;
            using WidgetLib;
            using Xunit;

            namespace WidgetTests;

            public sealed class WidgetSpec
            {
                [Fact]
                public void PositiveDoubleAndRelativeDepthWork()
                {
                    // Verify relative .. traversal from AppContext.BaseDirectory still lands at repo root!
                    var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
                    Assert.True(File.Exists(Path.Combine(repoRoot, "global.json")));
                    Assert.Equal(10, Widget.Double(5));
                }

                [Fact]
                public void TripleWorksIndependently()
                {
                    Assert.Equal(12, Widget.Triple(4));
                }
            }
            """, _ct);

        var restore = await TestProcess.RunDotnetResultAsync("restore", Path.Combine(_root, "tests", "WidgetTests"));
        _restored = restore.ExitCode == 0;
        if (_restored)
        {
            _ = await TestProcess.RunDotnetAsync("build --configuration Debug --no-restore", Path.Combine(_root, "tests", "WidgetTests"));
        }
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
    public async Task StageAndExecuteMtpHost_CapturesPerTestHitsWithoutCoveragePackageAndPreservesRealBin()
    {
        Assert.SkipUnless(_restored, "MTP packages could not be restored.");

        var testProjectDir = Path.Combine(_root, "tests", "WidgetTests");
        var testCsproj = Path.Combine(testProjectDir, "WidgetTests.csproj");
        var realAppPath = Path.Combine(testProjectDir, "bin", "Debug", "net10.0", "WidgetTests.dll");
        var realLibPath = Path.Combine(testProjectDir, "bin", "Debug", "net10.0", "WidgetLib.dll");
        var originalLibMvid = AssemblyCoverageInstrumenter.TryReadMvid(realLibPath);

        var stager = new ShadowCoverageStager();
        var closureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "WidgetTests.dll", "WidgetLib.dll" };

        var runResult = await MtpTestProcessRunner.RunAsync(
            testCsproj,
            realAppPath,
            _root,
            filter: null,
            onProgress: null,
            _ct,
            coverage: MtpCoverage.Shadow,
            stageShadowTarget: path => stager.TryStage(path, _root, closureNames, [testProjectDir]));

        try
        {
            // Real bin/ DLL remains untouched on disk.
            Assert.Equal(originalLibMvid, AssemblyCoverageInstrumenter.TryReadMvid(realLibPath));
            Assert.Null(runResult.RunnerError);
            Assert.Null(runResult.CoverageIssue);
            var tests = runResult.Suites.SelectMany(s => s.Tests).ToList();
            Assert.Equal(2, tests.Count);
            Assert.All(tests, t => Assert.Equal(TestStatus.Passed, t.Status));

            var bundlePath = Assert.Single(runResult.CoverageReportPaths);
            Assert.True(ShadowCoverageBundle.IsBundlePath(bundlePath));
            var (files, payloads) = ShadowCoverageBundle.ParseAggregate(bundlePath);
            var file = Assert.Single(files);
            Assert.EndsWith("Widget.cs", file.FilePath, StringComparison.OrdinalIgnoreCase);

            Assert.NotEmpty(payloads);
            _ = Assert.Single(payloads.SelectMany(payload => payload.Modules).DistinctBy(module => module.Mvid));
            var testScopes = payloads.SelectMany(payload => payload.Scopes)
                .Where(scope => scope.Kind == CoverageScopeKind.Test)
                .Select(scope => scope.UnitKey)
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(
                ["WidgetTests.WidgetSpec.PositiveDoubleAndRelativeDepthWork", "WidgetTests.WidgetSpec.TripleWorksIndependently"],
                testScopes);
        }
        finally
        {
            RunnerTemporaryDirectories.CleanUp([runResult]);
        }
    }
}
