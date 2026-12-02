// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Piston.Engine.Coverage;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

public sealed class AssemblyCoverageInstrumenterTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-il-instrumenter-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    [Fact]
    public async Task InstrumentOrGetCached_RewritesComplexCSharpAndCapturesPerTestLineAndBranchHits()
    {
        var runtimePath = CoveragePayloadReader.RuntimeAssemblyPath!;
        Assert.NotNull(runtimePath);

        var srcDir = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        var testDir = Directory.CreateDirectory(Path.Combine(_root, "tests")).FullName;
        var buildDir = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "cache")).FullName;

        var libSourcePath = Path.Combine(srcDir, "Calculator.cs");
        const string libSource = """
            using System;
            using System.Collections.Generic;
            using System.Diagnostics.CodeAnalysis;
            using System.Linq;
            using System.Threading.Tasks;

            namespace SampleLib;

            public static class Calculator
            {
                public static int SetupPing() => 7;

                public static async Task<int> EvaluateAsync(int x, double ratio)
                {
                    await Task.Yield();
                    if (ratio >= 0.5)
                    {
                        return x * 2;
                    }

                    return x + 1;
                }

                public static string ClassifySwitch(int code)
                {
                    switch (code)
                    {
                        case 0:
                            return "zero";
                        case 1:
                            return "one";
                        case 2:
                            return "two";
                        default:
                            return "other";
                    }
                }

                public static int SafeTryCatchFinally(bool shouldThrow)
                {
                    var result = 0;
                    try
                    {
                        if (shouldThrow)
                        {
                            throw new InvalidOperationException("boom");
                        }

                        result = 10;
                    }
                    catch (InvalidOperationException)
                    {
                        result = 20;
                    }
                    finally
                    {
                        result += 1;
                    }

                    return result;
                }

                public static string ConstrainedFormat<T>(T value) where T : notnull =>
                    value.ToString()!;

                public static int MultiLineAndUnusedLambda(int seed)
                {
                    var sum = AddThree(
                        seed,
                        seed + 1,
                        seed + 2);
                    var empty = Array.Empty<int>().Select(item =>
                        item * 100).ToArray();
                    return sum + empty.Length;
                }

                private static int AddThree(int a, int b, int c) => a + b + c;

                [ExcludeFromCodeCoverage]
                public static async Task<int> ExcludedAsync()
                {
                    await Task.Yield();
                    return 999;
                }
            }
            """;
        File.WriteAllText(libSourcePath, libSource);

        var testSourcePath = Path.Combine(testDir, "CalculatorTests.cs");
        const string testSource = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using SampleLib;
            using Xunit;

            namespace SampleTests;

            public abstract class TestBase
            {
                protected int BaseValue { get; }

                protected TestBase()
                {
                    BaseValue = Calculator.SetupPing();
                }
            }

            public sealed class DerivedCalculatorTests : TestBase
            {
                private static int _arrived;
                private static readonly TaskCompletionSource BothReady =
                    new(TaskCreationOptions.RunContinuationsAsynchronously);

                private static async Task BarrierAsync()
                {
                    if (Interlocked.Increment(ref _arrived) == 2)
                    {
                        _ = BothReady.TrySetResult();
                    }

                    await BothReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                [Fact]
                public async Task NanComparisonAndSwitchTest()
                {
                    await BarrierAsync();
                    // NaN >= 0.5 must be false (preserving IEEE-754 unordered semantics).
                    var eval = await Calculator.EvaluateAsync(5, double.NaN);
                    var label = Calculator.ClassifySwitch(1);
                    var formatted = Calculator.ConstrainedFormat(42);
                    _ = await Calculator.ExcludedAsync();
                    if (eval != 6 || label != "one" || formatted != "42" || BaseValue != 7)
                    {
                        throw new Exception($"Unexpected result: {eval}, {label}, {formatted}, {BaseValue}");
                    }
                }

                [Fact]
                public async Task ExceptionAndMultiLineTest()
                {
                    await BarrierAsync();
                    var handled = Calculator.SafeTryCatchFinally(shouldThrow: true);
                    var multi = Calculator.MultiLineAndUnusedLambda(10);
                    if (handled != 21 || multi != 33)
                    {
                        throw new Exception($"Unexpected result: {handled}, {multi}");
                    }
                }
            }
            """;
        File.WriteAllText(testSourcePath, testSource);

        var libDll = Path.Combine(buildDir, "SampleLib.dll");
        var libPdb = Path.Combine(buildDir, "SampleLib.pdb");
        CompileWithPortablePdb("SampleLib", [(libSourcePath, libSource)], [], libDll, libPdb);

        var testDll = Path.Combine(buildDir, "SampleTests.dll");
        var testPdb = Path.Combine(buildDir, "SampleTests.pdb");
        CompileWithPortablePdb("SampleTests", [(testSourcePath, testSource)], [libDll, typeof(FactAttribute).Assembly.Location], testDll, testPdb);

        var libResult = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
            libDll, cacheDir, runtimePath, [buildDir], _root, includeAllWatchedSources: false, [testDir]);
        Assert.Equal(AssemblyInstrumentationOutcome.Instrumented, libResult.Outcome);
        Assert.NotNull(libResult.Manifest);
        Assert.NotNull(libResult.InstrumentedAssemblyPath);

        // Second call hits MVID cache directly and returns identical paths/manifest.
        var cachedLibResult = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
            libDll, cacheDir, runtimePath, [buildDir], _root, includeAllWatchedSources: false, [testDir]);
        Assert.Equal(libResult.InstrumentedAssemblyPath, cachedLibResult.InstrumentedAssemblyPath);
        Assert.Equal(libResult.Manifest!.Points.Count, cachedLibResult.Manifest!.Points.Count);

        var testResult = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
            testDll, cacheDir, runtimePath, [buildDir, Path.GetDirectoryName(typeof(FactAttribute).Assembly.Location)!], _root,
            includeAllWatchedSources: false, [testDir]);
        Assert.Equal(AssemblyInstrumentationOutcome.Instrumented, testResult.Outcome);
        Assert.Equal(2, testResult.Manifest!.WrappedTestMethodCount);
        Assert.True(testResult.Manifest.WrappedLifecycleMethodCount >= 1);
        Assert.Empty(testResult.Manifest.Points);

        // Execute the instrumented assemblies inside an isolated collectible AssemblyLoadContext.
        var alc = new AssemblyLoadContext("instrumented-exec", isCollectible: true);
        CoveragePayload payload;
        try
        {
            var loadedRuntime = alc.LoadFromAssemblyPath(runtimePath);
            var loadedLib = alc.LoadFromAssemblyPath(libResult.InstrumentedAssemblyPath!);
            _ = loadedLib;
            var loadedTests = alc.LoadFromAssemblyPath(testResult.InstrumentedAssemblyPath!);

            var testClassType = loadedTests.GetType("SampleTests.DerivedCalculatorTests", throwOnError: true)!;
            var instance1 = Activator.CreateInstance(testClassType)!;
            var instance2 = Activator.CreateInstance(testClassType)!;
            var test1 = (Task)testClassType.GetMethod("NanComparisonAndSwitchTest")!.Invoke(instance1, null)!;
            var test2 = (Task)testClassType.GetMethod("ExceptionAndMultiLineTest")!.Invoke(instance2, null)!;
            await Task.WhenAll(test1, test2).WaitAsync(_ct);

            var probeType = loadedRuntime.GetType("Piston.CoverageRuntime.CoverageProbe", throwOnError: true)!;
            var writeSnapshot = probeType.GetMethod("WriteSnapshot", BindingFlags.Public | BindingFlags.Static)!;
            using var ms = new MemoryStream();
            _ = writeSnapshot.Invoke(null, [ms]);
            ms.Position = 0;
            payload = CoveragePayloadReader.Read(ms);
        }
        finally
        {
            alc.Unload();
        }

        var manifest = libResult.Manifest!;
        var moduleHits = Assert.Single(payload.Modules, m => m.Mvid == manifest.OriginalMvid);

        // ExcludedAsync lines must NOT appear anywhere in the manifest!
        var excludedLine = FindLineNumber(libSource, "return 999;");
        Assert.DoesNotContain(manifest.Points, p => p.Lines.Contains(excludedLine));

        // Multi-line call continuation line IS covered, while unexecuted inner lambda line is NOT hit!
        var multiContinuationLine = FindLineNumber(libSource, "seed + 2);");
        var unexecutedLambdaLine = FindLineNumber(libSource, "item * 100).ToArray();");
        Assert.Contains(manifest.Points, p => p.Lines.Contains(multiContinuationLine));
        Assert.True(IsLineHit(manifest, moduleHits.Points, multiContinuationLine));
        Assert.Contains(manifest.Points, p => p.Lines.Contains(unexecutedLambdaLine));
        Assert.False(IsLineHit(manifest, moduleHits.Points, unexecutedLambdaLine));

        // Base constructor SetupPing() attributed to DerivedCalculatorTests class scope (via this.GetType()).
        var classScope = Assert.Single(payload.Scopes,
            s => s.Kind == CoverageScopeKind.Class && s.UnitKey == "SampleTests.DerivedCalculatorTests");
        var setupPingLine = FindLineNumber(libSource, "public static int SetupPing() => 7;");
        Assert.True(IsLineHit(manifest, classScope.Modules[0].Points, setupPingLine));

        // Per-test isolation across concurrent async tests:
        var nanTestScope = Assert.Single(payload.Scopes,
            s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "SampleTests.DerivedCalculatorTests.NanComparisonAndSwitchTest");
        var excTestScope = Assert.Single(payload.Scopes,
            s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "SampleTests.DerivedCalculatorTests.ExceptionAndMultiLineTest");

        var evalFallbackLine = FindLineNumber(libSource, "return x + 1;");
        var catchLine = FindLineNumber(libSource, "result = 20;");
        Assert.True(IsLineHit(manifest, nanTestScope.Modules[0].Points, evalFallbackLine));
        Assert.False(IsLineHit(manifest, excTestScope.Modules[0].Points, evalFallbackLine));
        Assert.True(IsLineHit(manifest, excTestScope.Modules[0].Points, catchLine));
        Assert.False(IsLineHit(manifest, nanTestScope.Modules[0].Points, catchLine));

        // Switch & conditional branches: EvaluateAsync had 1 of 2 branches taken, ClassifySwitch had 1 of 3 arms taken.
        var ifLine = FindLineNumber(libSource, "if (ratio >= 0.5)");
        var ifBranches = manifest.Branches.Select((b, idx) => (b, idx)).Where(x => x.b.Line == ifLine).ToList();
        Assert.Equal(2, ifBranches.Count);
        Assert.Equal(1, ifBranches.Count(x => nanTestScope.Modules[0].Branches[x.idx]));

        var switchLine = FindLineNumber(libSource, "switch (code)");
        var switchBranches = manifest.Branches.Select((b, idx) => (b, idx)).Where(x => x.b.Line == switchLine).ToList();
        Assert.Equal(4, switchBranches.Count);
        Assert.Equal(1, switchBranches.Count(x => nanTestScope.Modules[0].Branches[x.idx]));
    }

    [Fact]
    public void InstrumentOrGetCached_NetFrameworkAssembly_ReturnsUnsupportedForCollectorFallback()
    {
        var netFxDll = Path.Combine(_root, "LegacyNetFx.dll");
        EmitNetFrameworkStubAssembly(netFxDll);

        var result = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
            netFxDll,
            Path.Combine(_root, "cache"),
            CoveragePayloadReader.RuntimeAssemblyPath!,
            [_root],
            _root,
            includeAllWatchedSources: true);

        Assert.Equal(AssemblyInstrumentationOutcome.Unsupported, result.Outcome);
        Assert.Contains(".NET Framework", result.UnsupportedReason, StringComparison.Ordinal);
    }

    [Fact]
    public void InstrumentOrGetCached_SameMvidDifferentIncludeAllWatchedSourcesWithExcludedDirs_DoesNotCollide()
    {
        var testDir = Directory.CreateDirectory(Path.Combine(_root, "tests", "SingleProj")).FullName;
        var outDir = Directory.CreateDirectory(Path.Combine(_root, "out-policy")).FullName;
        var cacheDir = Path.Combine(_root, "cache-policy");
        var helperPath = Path.Combine(testDir, "Helper.cs");
        var helperSource = """
            namespace SingleProj;
            public static class Helper
            {
                public static int Add(int a, int b) => a + b;
            }
            """;
        File.WriteAllText(helperPath, helperSource);

        var dllPath = Path.Combine(outDir, "SingleProj.dll");
        var pdbPath = Path.Combine(outDir, "SingleProj.pdb");
        CompileWithPortablePdb("SingleProj", [(helperPath, helperSource)], [], dllPath, pdbPath);

        var filtered = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
            dllPath, cacheDir, CoveragePayloadReader.RuntimeAssemblyPath!, [outDir], _root,
            includeAllWatchedSources: false, excludedSourceDirectories: [testDir]);
        var includeAll = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
            dllPath, cacheDir, CoveragePayloadReader.RuntimeAssemblyPath!, [outDir], _root,
            includeAllWatchedSources: true, excludedSourceDirectories: [testDir]);

        Assert.Equal(AssemblyInstrumentationOutcome.Unchanged, filtered.Outcome);
        Assert.Equal(AssemblyInstrumentationOutcome.Instrumented, includeAll.Outcome);
        Assert.NotNull(includeAll.Manifest);
        Assert.NotEmpty(includeAll.Manifest.Points);
    }

    [Fact]
    public void InstrumentOrGetCached_ConcurrentCallsForSameMvid_AllSucceedWithoutRace()
    {
        var srcDir = Directory.CreateDirectory(Path.Combine(_root, "src-concurrent")).FullName;
        var outDir = Directory.CreateDirectory(Path.Combine(_root, "out-concurrent")).FullName;
        var cacheDir = Path.Combine(_root, "cache-concurrent");
        var sourcePath = Path.Combine(srcDir, "MathLib.cs");
        var source = """
            namespace MathLib;
            public static class Ops
            {
                public static int Clamp(int value) => value < 0 ? 0 : value;
            }
            """;
        File.WriteAllText(sourcePath, source);

        var dllPath = Path.Combine(outDir, "MathLib.dll");
        var pdbPath = Path.Combine(outDir, "MathLib.pdb");
        CompileWithPortablePdb("MathLib", [(sourcePath, source)], [], dllPath, pdbPath);

        var results = new AssemblyInstrumentationResult[8];
        _ = Parallel.For(0, results.Length, i =>
        {
            results[i] = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
                dllPath, cacheDir, CoveragePayloadReader.RuntimeAssemblyPath!, [outDir], _root,
                includeAllWatchedSources: true);
        });

        Assert.All(results, r =>
        {
            Assert.Equal(AssemblyInstrumentationOutcome.Instrumented, r.Outcome);
            Assert.NotNull(r.InstrumentedAssemblyPath);
            Assert.True(File.Exists(r.InstrumentedAssemblyPath));
            Assert.NotNull(r.InstrumentedPdbPath);
            Assert.True(File.Exists(r.InstrumentedPdbPath));
        });
    }

    [Fact]
    public void ShadowStager_EmbeddedPortablePdb_CopiesGeneratedPdbIntoShadowDirectory()
    {
        var srcDir = Directory.CreateDirectory(Path.Combine(_root, "src-embedded")).FullName;
        var outDir = Directory.CreateDirectory(Path.Combine(_root, "bin-embedded", "Debug", "net10.0")).FullName;
        var cacheDir = Path.Combine(_root, "cache-embedded");
        var sourcePath = Path.Combine(srcDir, "EmbeddedLib.cs");
        var source = """
            namespace EmbeddedLib;
            public static class Calc
            {
                public static int Inc(int x) => x + 1;
            }
            """;
        File.WriteAllText(sourcePath, source);

        var dllPath = Path.Combine(outDir, "EmbeddedLib.dll");
        var ct = TestContext.Current.CancellationToken;
        var trees = new[] { CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default, path: sourcePath, encoding: System.Text.Encoding.UTF8, cancellationToken: ct) };
        var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll")
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToList();
        var compilation = CSharpCompilation.Create(
            "EmbeddedLib", trees, trusted,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));
        using (var peStream = File.Create(dllPath))
        {
            var emitResult = compilation.Emit(
                peStream,
                options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded),
                cancellationToken: ct);
            Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));
        }

        Assert.False(File.Exists(Path.ChangeExtension(dllPath, ".pdb")));

        var stager = new ShadowCoverageStager();
        var staged = stager.TryStage(
            dllPath, _root,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EmbeddedLib.dll" },
            testProjectDirectories: [],
            cacheDirectory: cacheDir);

        try
        {
            Assert.True(staged.IsSupported, staged.UnsupportedReason);
            Assert.NotNull(staged.ShadowTargetAssemblyPath);
            var shadowPdbPath = Path.ChangeExtension(staged.ShadowTargetAssemblyPath, ".pdb");
            Assert.True(File.Exists(shadowPdbPath), $"Expected shadow PDB at '{shadowPdbPath}' for embedded-PDB assembly.");
        }
        finally
        {
            staged.SlotLease?.Dispose();
        }
    }

    [Fact]
    public void InstrumentOrGetCached_NUnitLifecycleAndMetadataAttributes_AreNotClassifiedAsTests()
    {
        var srcDir = Directory.CreateDirectory(Path.Combine(_root, "src-nunit")).FullName;
        var outDir = Directory.CreateDirectory(Path.Combine(_root, "out-nunit")).FullName;
        var cacheDir = Path.Combine(_root, "cache-nunit");
        var sourcePath = Path.Combine(srcDir, "NUnitLike.cs");
        var source = """
            using System;
            namespace NUnit.Framework
            {
                public abstract class NUnitAttribute : Attribute { }
                public class TestAttribute : NUnitAttribute { }
                public class SetUpAttribute : NUnitAttribute { }
                public class TearDownAttribute : NUnitAttribute { }
                public class OneTimeSetUpAttribute : NUnitAttribute { }
                public class CategoryAttribute : NUnitAttribute { }
            }

            namespace SampleNUnitTests
            {
                public sealed class CustomTestAttribute : NUnit.Framework.TestAttribute { }

                public sealed class WidgetSpec<T>
                {
                    private readonly string _value = $"{DateTime.UtcNow}";

                    public WidgetSpec() : this(0) { _ = _value.Length; }

                    private WidgetSpec(int offset) { _ = _value.Length + offset; }

                    [NUnit.Framework.OneTimeSetUp]
                    public void OneTimeInit() { }

                    [NUnit.Framework.SetUp]
                    public void Setup() { }

                    [NUnit.Framework.TearDown]
                    public void Teardown() { }

                    [NUnit.Framework.Category]
                    public void HelperWithCategory() { }

                    [NUnit.Framework.Test]
                    public void DirectTest() { }

                    [CustomTest]
                    public void DerivedTest() { }
                }
            }
            """;
        File.WriteAllText(sourcePath, source);

        var dllPath = Path.Combine(outDir, "SampleNUnitTests.dll");
        var pdbPath = Path.Combine(outDir, "SampleNUnitTests.pdb");
        CompileWithPortablePdb("SampleNUnitTests", [(sourcePath, source)], [], dllPath, pdbPath);

        var result = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
            dllPath, cacheDir, CoveragePayloadReader.RuntimeAssemblyPath!, [outDir], _root,
            includeAllWatchedSources: true);

        Assert.Equal(AssemblyInstrumentationOutcome.Instrumented, result.Outcome);
        Assert.NotNull(result.InstrumentedAssemblyPath);

        using var module = Mono.Cecil.ModuleDefinition.ReadModule(result.InstrumentedAssemblyPath);
        var specType = module.GetType("SampleNUnitTests.WidgetSpec`1");
        Assert.NotNull(specType);

        static IReadOnlyList<string> ProbeCalls(Mono.Cecil.MethodDefinition method) =>
            [.. method.Body.Instructions
                .Where(i => i.Operand is Mono.Cecil.MethodReference mr && mr.DeclaringType.Name == "CoverageProbe")
                .Select(i => ((Mono.Cecil.MethodReference)i.Operand).Name)];

        // Lifecycle hooks must enter Class scope, never Test scope.
        Assert.Contains("EnterInstanceClass", ProbeCalls(specType.Methods.Single(m => m.Name == "OneTimeInit")));
        Assert.DoesNotContain("EnterInstanceTest", ProbeCalls(specType.Methods.Single(m => m.Name == "OneTimeInit")));
        Assert.Contains("EnterInstanceClass", ProbeCalls(specType.Methods.Single(m => m.Name == "Setup")));
        Assert.DoesNotContain("EnterInstanceTest", ProbeCalls(specType.Methods.Single(m => m.Name == "Setup")));
        Assert.Contains("EnterInstanceClass", ProbeCalls(specType.Methods.Single(m => m.Name == "Teardown")));
        Assert.DoesNotContain("EnterInstanceTest", ProbeCalls(specType.Methods.Single(m => m.Name == "Teardown")));

        foreach (var constructor in specType.Methods.Where(method => method.IsConstructor && !method.IsStatic))
        {
            var chainedType = constructor.HasParameters ? "System.Object" : specType.FullName;
            var chainedCall = constructor.Body.Instructions.Single(instruction =>
                instruction.OpCode == Mono.Cecil.Cil.OpCodes.Call
                && instruction.Operand is Mono.Cecil.MethodReference { Name: ".ctor" } calledConstructor
                && calledConstructor.DeclaringType.GetElementType().FullName == chainedType);
            var instructions = constructor.Body.Instructions;
            var enterClass = instructions.Single(instruction =>
                instruction.Operand is Mono.Cecil.MethodReference { Name: "EnterInstanceClass" } probe
                && probe.DeclaringType.Name == "CoverageProbe");
            var constructorScope = Assert.Single(constructor.Body.ExceptionHandlers).TryStart;
            Assert.True(instructions.IndexOf(chainedCall) < instructions.IndexOf(enterClass));
            Assert.True(instructions.IndexOf(enterClass) < instructions.IndexOf(constructorScope));
        }

        // Metadata-only NUnitAttribute subclass on a helper method must not enter a test scope.
        Assert.DoesNotContain("EnterInstanceTest", ProbeCalls(specType.Methods.Single(m => m.Name == "HelperWithCategory")));
        Assert.DoesNotContain("EnterTest", ProbeCalls(specType.Methods.Single(m => m.Name == "HelperWithCategory")));

        // Real NUnit [Test] and derived [CustomTest] must enter Test scope.
        Assert.Contains("EnterInstanceTest", ProbeCalls(specType.Methods.Single(m => m.Name == "DirectTest")));
        Assert.Contains("EnterInstanceTest", ProbeCalls(specType.Methods.Single(m => m.Name == "DerivedTest")));
    }

    private static bool IsLineHit(ModuleCoverageManifest manifest, bool[] pointHits, int line) =>
        manifest.Points
            .Select((entry, index) => (entry, index))
            .Any(item => pointHits[item.index] && item.entry.Lines.Contains(line));

    private static int FindLineNumber(string source, string snippet)
    {
        var lines = source.Split('\n');
        var idx = Array.FindIndex(lines, line => line.Contains(snippet, StringComparison.Ordinal));
        Assert.True(idx >= 0, $"Snippet not found: {snippet}");
        return idx + 1;
    }

    private static void CompileWithPortablePdb(
        string assemblyName,
        IReadOnlyList<(string Path, string Source)> sources,
        IReadOnlyList<string> extraReferences,
        string dllPath,
        string pdbPath)
    {
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(
            s.Source,
            CSharpParseOptions.Default,
            path: s.Path,
            encoding: System.Text.Encoding.UTF8)).ToList();

        var trustedAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is
                "System.Runtime.dll" or "System.Private.CoreLib.dll" or "System.Console.dll"
                or "System.Linq.dll" or "System.Collections.dll" or "System.Threading.dll"
                or "System.Threading.Tasks.dll" or "netstandard.dll")
            .Select(path => MetadataReference.CreateFromFile(path))
            .Cast<MetadataReference>()
            .Concat(extraReferences.Select(path => MetadataReference.CreateFromFile(path)))
            .ToList();

        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            trustedAssemblies,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));

        using var peStream = File.Create(dllPath);
        using var pdbStream = File.Create(pdbPath);
        var emitResult = compilation.Emit(
            peStream,
            pdbStream,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));
    }

    private static void EmitNetFrameworkStubAssembly(string outputPath)
    {
        var metadata = new MetadataBuilder();
        _ = metadata.AddModule(
            0,
            metadata.GetOrAddString("LegacyNetFx.dll"),
            metadata.GetOrAddGuid(Guid.NewGuid()),
            default,
            default);
        var asmHandle = metadata.AddAssembly(
            metadata.GetOrAddString("LegacyNetFx"),
            new Version(1, 0, 0, 0),
            default,
            default,
            0,
            AssemblyHashAlgorithm.None);
        var mscorlibRef = metadata.AddAssemblyReference(
            metadata.GetOrAddString("mscorlib"),
            new Version(4, 0, 0, 0),
            default,
            default,
            default,
            default);
        var tfmAttrType = metadata.AddTypeReference(
            mscorlibRef,
            metadata.GetOrAddString("System.Runtime.Versioning"),
            metadata.GetOrAddString("TargetFrameworkAttribute"));
        var ctorSig = new BlobBuilder();
        new BlobEncoder(ctorSig)
            .MethodSignature(isInstanceMethod: true)
            .Parameters(1, returnType => returnType.Void(), parameters => parameters.AddParameter().Type().String());
        var tfmCtor = metadata.AddMemberReference(
            tfmAttrType,
            metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(ctorSig));
        var attrVal = new BlobBuilder();
        attrVal.WriteUInt16(0x0001);
        attrVal.WriteSerializedString(".NETFramework,Version=v4.7.2");
        attrVal.WriteUInt16(0);
        _ = metadata.AddCustomAttribute(asmHandle, tfmCtor, metadata.GetOrAddBlob(attrVal));
        _ = metadata.AddTypeDefinition(
            default,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));

        var peHeader = new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll);
        var peBuilder = new ManagedPEBuilder(peHeader, new MetadataRootBuilder(metadata), new BlobBuilder());
        var peBlob = new BlobBuilder();
        _ = peBuilder.Serialize(peBlob);
        using var fs = File.Create(outputPath);
        peBlob.WriteContentTo(fs);
    }
}
