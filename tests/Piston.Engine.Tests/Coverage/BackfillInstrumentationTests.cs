// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Runtime.InteropServices;
using Piston.Engine.Coverage;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

public sealed class BackfillInstrumentationTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-backfill-inst-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Classify_MtpOnWindowsWithoutStaticOverride_IsDynamic()
    {
        var (projectPath, outputDir, appPath) = CreateMtpOutput("app", hasCoverageExtension: true);
        var analyzer = new StubAnalyzer(projectPath, isMtp: true, appPath, [outputDir]);

        var isolation = BackfillInstrumentation.Classify(projectPath, analyzer, isWindows: true);

        Assert.Equal(BackfillIsolationMode.Dynamic, isolation.Mode);
        Assert.Equal([outputDir], isolation.OutputDirectories);
    }

    [Theory]
    [InlineData("""{"CodeCoverage":{"EnableStaticNativeInstrumentation":true}}""", "Static")]
    [InlineData("""{"CodeCoverage":{"EnableDynamicNativeInstrumentation":false}}""", "Static")]
    [InlineData("""{"CodeCoverage":{"EnableDynamicManagedInstrumentation":false}}""", "Static")]
    [InlineData("""{"CodeCoverage":{"EnableDynamicManagedInstrumentation":true,"EnableStaticNativeInstrumentation":false}}""", "Dynamic")]
    [InlineData("""{ not valid json""", "Static")]
    public void Classify_MtpOnWindows_HonorsTestConfigOverrides(string json, string expectedName)
    {
        var expected = Enum.Parse<BackfillIsolationMode>(expectedName);
        var (projectPath, outputDir, appPath) = CreateMtpOutput(Guid.NewGuid().ToString("N"), hasCoverageExtension: true);
        File.WriteAllText(Path.Combine(outputDir, "App.testconfig.json"), json);
        var analyzer = new StubAnalyzer(projectPath, isMtp: true, appPath, [outputDir]);

        var isolation = BackfillInstrumentation.Classify(projectPath, analyzer, isWindows: true);

        Assert.Equal(expected, isolation.Mode);
    }

    [Fact]
    public void Classify_NonWindowsOrNonMtpOrMissingOutput_ClassifiesConservatively()
    {
        var (projectPath, outputDir, appPath) = CreateMtpOutput("out", hasCoverageExtension: true);
        var mtpAnalyzer = new StubAnalyzer(projectPath, isMtp: true, appPath, [outputDir]);
        var vstestAnalyzer = new StubAnalyzer(projectPath, isMtp: false, null, [outputDir]);
        var unknownAnalyzer = new StubAnalyzer(projectPath, isMtp: true, null, []);

        Assert.Equal(BackfillIsolationMode.Static,
            BackfillInstrumentation.Classify(projectPath, mtpAnalyzer, isWindows: false).Mode);
        Assert.Equal(BackfillIsolationMode.Static,
            BackfillInstrumentation.Classify(projectPath, vstestAnalyzer, isWindows: true).Mode);
        Assert.Equal(BackfillIsolationMode.Unknown,
            BackfillInstrumentation.Classify(projectPath, unknownAnalyzer, isWindows: true).Mode);
    }

    [Fact]
    public void Plan_MixedDynamicStaticAndUnknownProjects_UsesPartialIsolation()
    {
        var dynDir = Directory.CreateDirectory(Path.Combine(_root, "dyn")).FullName;
        var statDir = Directory.CreateDirectory(Path.Combine(_root, "stat")).FullName;
        File.WriteAllText(Path.Combine(statDir, "Stat.dll"), "stat");

        var plan = BackfillInstrumentation.Plan(
            ["Dyn.csproj", "Stat.csproj", "Unk.csproj"],
            project => project switch
            {
                "Dyn.csproj" => new BackfillProjectIsolation(BackfillIsolationMode.Dynamic, [dynDir]),
                "Stat.csproj" => new BackfillProjectIsolation(BackfillIsolationMode.Static, [statDir]),
                _ => new BackfillProjectIsolation(BackfillIsolationMode.Unknown, []),
            },
            requestedConcurrency: 4,
            _ct);

        Assert.True(plan.HasUnknownProjects);
        var dyn = plan.Projects["Dyn.csproj"];
        Assert.True(dyn.AllowConcurrentProjectExecution);
        Assert.Null(dyn.OutputGroup);
        Assert.Equal(ResourceMode.Shared, dyn.UnknownOutputBarrier);

        var stat = plan.Projects["Stat.csproj"];
        Assert.False(stat.AllowConcurrentProjectExecution);
        Assert.NotNull(stat.OutputGroup);
        Assert.Equal(ResourceMode.Shared, stat.UnknownOutputBarrier);

        var unk = plan.Projects["Unk.csproj"];
        Assert.False(unk.AllowConcurrentProjectExecution);
        Assert.Equal(string.Empty, unk.OutputGroup);
        Assert.Equal(ResourceMode.Exclusive, unk.UnknownOutputBarrier);
    }

    [Fact]
    public void Plan_HardLinkedStaticProjectsIsolateExclusivelyWithoutBlockingDynamicProjects()
    {
        var dynDir = Directory.CreateDirectory(Path.Combine(_root, "dyn")).FullName;
        var statA = Directory.CreateDirectory(Path.Combine(_root, "statA")).FullName;
        var statB = Directory.CreateDirectory(Path.Combine(_root, "statB")).FullName;
        var target = Path.Combine(statA, "Shared.dll");
        File.WriteAllText(target, "binary");
        CoverageOutputIsolationTests.CreateHardLinkForTest(Path.Combine(statB, "Shared.dll"), target);

        var plan = BackfillInstrumentation.Plan(
            ["Dyn.csproj", "StatA.csproj", "StatB.csproj"],
            project => project switch
            {
                "Dyn.csproj" => new BackfillProjectIsolation(BackfillIsolationMode.Dynamic, [dynDir]),
                "StatA.csproj" => new BackfillProjectIsolation(BackfillIsolationMode.Static, [statA]),
                _ => new BackfillProjectIsolation(BackfillIsolationMode.Static, [statB]),
            },
            requestedConcurrency: 4,
            _ct);

        Assert.True(plan.HasUnknownProjects);
        Assert.True(plan.Projects["Dyn.csproj"].AllowConcurrentProjectExecution);
        Assert.Null(plan.Projects["Dyn.csproj"].OutputGroup);
        Assert.Equal(ResourceMode.Shared, plan.Projects["Dyn.csproj"].UnknownOutputBarrier);
        Assert.Equal(ResourceMode.Exclusive, plan.Projects["StatA.csproj"].UnknownOutputBarrier);
        Assert.Equal(ResourceMode.Exclusive, plan.Projects["StatB.csproj"].UnknownOutputBarrier);
    }

    [Fact]
    public void Plan_DynamicOutputWithSymbolicLinkIntoStaticOutput_SerializesDynamicProject()
    {
        var statDir = Directory.CreateDirectory(Path.Combine(_root, "stat-target")).FullName;
        var dynDir = Directory.CreateDirectory(Path.Combine(_root, "dyn-with-link")).FullName;
        File.WriteAllText(Path.Combine(statDir, "Stat.dll"), "stat");
        try
        {
            _ = Directory.CreateSymbolicLink(Path.Combine(dynDir, "linked"), statDir);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            Assert.Skip("Creating symbolic links is not permitted on this Windows machine.");
        }

        var plan = BackfillInstrumentation.Plan(
            ["Dyn.csproj", "Stat.csproj"],
            project => project == "Dyn.csproj"
                ? new BackfillProjectIsolation(BackfillIsolationMode.Dynamic, [dynDir])
                : new BackfillProjectIsolation(BackfillIsolationMode.Static, [statDir]),
            requestedConcurrency: 4,
            _ct);

        Assert.True(plan.HasUnknownProjects);
        Assert.False(plan.Projects["Dyn.csproj"].AllowConcurrentProjectExecution);
        Assert.Equal(ResourceMode.Exclusive, plan.Projects["Dyn.csproj"].UnknownOutputBarrier);
    }

    [Fact]
    public void Plan_UninspectableDynamicOutputAlongsideStatic_SerializesDynamicProject()
    {
        var statDir = Directory.CreateDirectory(Path.Combine(_root, "stat-only")).FullName;
        var missingDynDir = Path.Combine(_root, "missing-dyn");
        File.WriteAllText(Path.Combine(statDir, "Stat.dll"), "stat");

        var plan = BackfillInstrumentation.Plan(
            ["Dyn.csproj", "Stat.csproj"],
            project => project == "Dyn.csproj"
                ? new BackfillProjectIsolation(BackfillIsolationMode.Dynamic, [missingDynDir])
                : new BackfillProjectIsolation(BackfillIsolationMode.Static, [statDir]),
            requestedConcurrency: 4,
            _ct);

        Assert.True(plan.HasUnknownProjects);
        Assert.False(plan.Projects["Dyn.csproj"].AllowConcurrentProjectExecution);
        Assert.Equal(ResourceMode.Exclusive, plan.Projects["Dyn.csproj"].UnknownOutputBarrier);
    }

    [Fact]
    public void Plan_StaticAndDynamicSharingWindowsPathAlias_SerializesBothProjects()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Volume GUID path aliases apply on Windows.");
        var dir = Directory.CreateDirectory(Path.Combine(_root, "shared-alias")).FullName;
        File.WriteAllText(Path.Combine(dir, "Shared.dll"), "shared");
        var alias = TryGetVolumeGuidAlias(dir);
        Assert.SkipUnless(
            alias is not null && !string.Equals(alias, dir, StringComparison.OrdinalIgnoreCase),
            "Volume GUID path alias is unavailable for the temporary directory.");

        var plan = BackfillInstrumentation.Plan(
            ["Dyn.csproj", "Stat.csproj"],
            project => project == "Dyn.csproj"
                ? new BackfillProjectIsolation(BackfillIsolationMode.Dynamic, [alias!])
                : new BackfillProjectIsolation(BackfillIsolationMode.Static, [dir]),
            requestedConcurrency: 4,
            _ct);

        Assert.True(plan.HasUnknownProjects);
        Assert.False(plan.Projects["Dyn.csproj"].AllowConcurrentProjectExecution);
        Assert.Equal(ResourceMode.Exclusive, plan.Projects["Dyn.csproj"].UnknownOutputBarrier);
        Assert.False(plan.Projects["Stat.csproj"].AllowConcurrentProjectExecution);
        Assert.Equal(ResourceMode.Exclusive, plan.Projects["Stat.csproj"].UnknownOutputBarrier);
    }

    private static string? TryGetVolumeGuidAlias(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return null;
        }

        var buffer = new char[128];
        if (!GetVolumeNameForVolumeMountPoint(root, buffer, (uint)buffer.Length))
        {
            return null;
        }

        var nullIndex = Array.IndexOf(buffer, '\0');
        var volume = nullIndex >= 0 ? new string(buffer, 0, nullIndex) : new string(buffer);
        return string.IsNullOrEmpty(volume) ? null : volume + path[root.Length..];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(
        string lpszVolumeMountPoint, [Out] char[] lpszVolumeName, uint cchBufferLength);

    private (string ProjectPath, string OutputDir, string AppPath) CreateMtpOutput(string name, bool hasCoverageExtension)
    {
        var outputDir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        var projectPath = Path.Combine(_root, $"{name}.Tests.csproj");
        var appPath = Path.Combine(outputDir, $"{name}.Tests.dll");
        File.WriteAllText(appPath, "");
        if (hasCoverageExtension)
        {
            File.WriteAllText(Path.Combine(outputDir, "Microsoft.Testing.Extensions.CodeCoverage.dll"), "");
        }

        return (projectPath, outputDir, appPath);
    }

    private sealed class StubAnalyzer(
        string projectPath,
        bool isMtp,
        string? mtpOutputPath,
        IReadOnlyList<string> outputDirs) : IImpactAnalyzer
    {
        public Task InitializeAsync(string solutionPath, CancellationToken ct) => Task.CompletedTask;
        public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) =>
            new([projectPath], [projectPath], false, false);
        public ImpactAnalysisResult AnalyzeFullRun() => new([projectPath], [projectPath], false, true);
        public void InvalidateGraph() { }
        public IReadOnlyList<string> GetAllTestProjectPaths() => [projectPath];
        public bool IsMtpProject(string path) => isMtp && path == projectPath;
        public string? GetMtpOutputPath(string path) => path == projectPath ? mtpOutputPath : null;
        public IReadOnlyList<string> GetOutputDirectories(string path) => path == projectPath ? outputDirs : [];
    }
}
