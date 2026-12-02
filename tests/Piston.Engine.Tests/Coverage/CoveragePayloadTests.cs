// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Reflection;
using System.Runtime.Loader;
using Piston.Engine.Coverage;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

public sealed class CoveragePayloadTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProbeRuntime_AttributesOverlappingAsyncTestsAndClassSetupAndRoundTripsBinary()
    {
        var runtimePath = CoveragePayloadReader.RuntimeAssemblyPath;
        Assert.NotNull(runtimePath);
        Assert.True(File.Exists(runtimePath));

        var alc = new AssemblyLoadContext("coverage-probe-test", isCollectible: true);
        try
        {
            var assembly = alc.LoadFromAssemblyPath(runtimePath);
            var probeType = assembly.GetType("Piston.CoverageRuntime.CoverageProbe", throwOnError: true)!;
            var registerModule = probeType.GetMethod("RegisterModule", BindingFlags.Public | BindingFlags.Static)!;
            var getPoints = probeType.GetMethod("GetPoints", BindingFlags.Public | BindingFlags.Static)!;
            var getBranches = probeType.GetMethod("GetBranches", BindingFlags.Public | BindingFlags.Static)!;
            var enterTest = probeType.GetMethod("EnterTest", BindingFlags.Public | BindingFlags.Static)!;
            var enterClass = probeType.GetMethod("EnterClass", BindingFlags.Public | BindingFlags.Static)!;
            var restore = probeType.GetMethod("Restore", BindingFlags.Public | BindingFlags.Static)!;
            var writeSnapshot = probeType.GetMethod("WriteSnapshot", BindingFlags.Public | BindingFlags.Static)!;

            var mvidA = Guid.NewGuid();
            var mvidB = Guid.NewGuid();
            // Module A has 200 points (forces packed bitset when many hit, sparse when few hit) and 4 branches.
            var slotA = (int)registerModule.Invoke(null, [mvidA.ToString("D"), 200, 4])!;
            var slotB = (int)registerModule.Invoke(null, [mvidB.ToString("D"), 8, 0])!;
            // Duplicate registration returns the same slot.
            Assert.Equal(slotA, (int)registerModule.Invoke(null, [mvidA.ToString("D"), 200, 4])!);

            // Unscoped module-init hit on point 0.
            var globalPtsA = (byte[])getPoints.Invoke(null, [slotA])!;
            globalPtsA[0] = 1;

            // Class constructor/setup hit on point 1.
            var priorClass = enterClass.Invoke(null, ["Sample.WidgetTests"]);
            try
            {
                var classPts = (byte[])getPoints.Invoke(null, [slotA])!;
                classPts[1] = 1;
            }
            finally
            {
                _ = restore.Invoke(null, [priorClass]);
            }

            // Two concurrent async tests overlapping across awaits.
            var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredCount = 0;

            async Task RunSimulatedTestAsync(string unitKey, int beforeAwaitPoint, int afterAwaitPoint, int branchIndex, bool callClassHelper, bool fillDense)
            {
                var prior = enterTest.Invoke(null, [unitKey]);
                try
                {
                    var ptsBefore = (byte[])getPoints.Invoke(null, [slotA])!;
                    ptsBefore[beforeAwaitPoint] = 1;
                    if (fillDense)
                    {
                        for (var i = 50; i < 180; i++)
                        {
                            ptsBefore[i] = 1;
                        }
                    }

                    if (Interlocked.Increment(ref enteredCount) == 2)
                    {
                        _ = bothEntered.TrySetResult();
                    }

                    await bothEntered.Task.WaitAsync(_ct);
                    await Task.Yield();

                    // Calling a test-class helper while inside a test scope must keep the test scope active.
                    if (callClassHelper)
                    {
                        var helperPrior = enterClass.Invoke(null, ["Sample.WidgetTests"]);
                        try
                        {
                            var helperPts = (byte[])getPoints.Invoke(null, [slotB])!;
                            helperPts[3] = 1;
                        }
                        finally
                        {
                            _ = restore.Invoke(null, [helperPrior]);
                        }
                    }

                    var ptsAfter = (byte[])getPoints.Invoke(null, [slotA])!;
                    ptsAfter[afterAwaitPoint] = 1;
                    var brsAfter = (byte[])getBranches.Invoke(null, [slotA])!;
                    brsAfter[branchIndex] = 1;
                }
                finally
                {
                    _ = restore.Invoke(null, [prior]);
                }
            }

            await Task.WhenAll(
                RunSimulatedTestAsync("Sample.WidgetTests.First", beforeAwaitPoint: 10, afterAwaitPoint: 11, branchIndex: 0, callClassHelper: true, fillDense: false),
                RunSimulatedTestAsync("Sample.WidgetTests.Second", beforeAwaitPoint: 20, afterAwaitPoint: 21, branchIndex: 2, callClassHelper: false, fillDense: true));

            using var buffer = new MemoryStream();
            _ = writeSnapshot.Invoke(null, [buffer]);
            buffer.Position = 0;

            var payload = CoveragePayloadReader.Read(buffer);
            Assert.Equal(2, payload.Modules.Count);
            Assert.Equal(mvidA, payload.Modules[0].Mvid);
            Assert.Equal(mvidB, payload.Modules[1].Mvid);

            // Global module A points union unscoped (0), class (1), First (10,11), and Second (20,21,50..179).
            var modA = payload.Modules[0];
            Assert.True(modA.Points[0]);
            Assert.True(modA.Points[1]);
            Assert.True(modA.Points[10]);
            Assert.True(modA.Points[11]);
            Assert.True(modA.Points[20]);
            Assert.True(modA.Points[21]);
            Assert.True(modA.Points[120]);
            Assert.False(modA.Points[2]);
            Assert.True(modA.Branches[0]);
            Assert.False(modA.Branches[1]);
            Assert.True(modA.Branches[2]);

            var classScope = Assert.Single(payload.Scopes, s => s.Kind == CoverageScopeKind.Class && s.UnitKey == "Sample.WidgetTests");
            var classModA = Assert.Single(classScope.Modules, m => m.ModuleIndex == slotA);
            Assert.True(classModA.Points[1]);
            Assert.False(classModA.Points[10]);
            // Helper called inside First stayed in First's Test scope, not Class scope.
            Assert.DoesNotContain(classScope.Modules, m => m.ModuleIndex == slotB);

            var firstScope = Assert.Single(payload.Scopes, s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "Sample.WidgetTests.First");
            var firstModA = Assert.Single(firstScope.Modules, m => m.ModuleIndex == slotA);
            Assert.True(firstModA.Points[10]);
            Assert.True(firstModA.Points[11]);
            Assert.False(firstModA.Points[20]);
            Assert.False(firstModA.Points[21]);
            Assert.True(firstModA.Branches[0]);
            Assert.False(firstModA.Branches[2]);
            var firstModB = Assert.Single(firstScope.Modules, m => m.ModuleIndex == slotB);
            Assert.True(firstModB.Points[3]);

            var secondScope = Assert.Single(payload.Scopes, s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "Sample.WidgetTests.Second");
            var secondModA = Assert.Single(secondScope.Modules, m => m.ModuleIndex == slotA);
            Assert.True(secondModA.Points[20]);
            Assert.True(secondModA.Points[21]);
            Assert.True(secondModA.Points[120]);
            Assert.False(secondModA.Points[10]);
            Assert.False(secondModA.Points[11]);
            Assert.True(secondModA.Branches[2]);
            Assert.False(secondModA.Branches[0]);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Read_InvalidHeader_ThrowsInvalidDataException()
    {
        using var stream = new MemoryStream([1, 2, 3, 4]);
        _ = Assert.Throws<InvalidDataException>(() => CoveragePayloadReader.Read(stream));
    }

    [Fact]
    public async Task WriteSnapshot_ConcurrentMutatorOnLiveScopeBuffers_ProducesValidBinaryPayload()
    {
        var runtimePath = CoveragePayloadReader.RuntimeAssemblyPath;
        Assert.NotNull(runtimePath);

        var alc = new AssemblyLoadContext("coverage-probe-race-test", isCollectible: true);
        try
        {
            var assembly = alc.LoadFromAssemblyPath(runtimePath);
            var probeType = assembly.GetType("Piston.CoverageRuntime.CoverageProbe", throwOnError: true)!;
            var registerModule = probeType.GetMethod("RegisterModule", BindingFlags.Public | BindingFlags.Static)!;
            var getPoints = probeType.GetMethod("GetPoints", BindingFlags.Public | BindingFlags.Static)!;
            var getBranches = probeType.GetMethod("GetBranches", BindingFlags.Public | BindingFlags.Static)!;
            var enterTest = probeType.GetMethod("EnterTest", BindingFlags.Public | BindingFlags.Static)!;
            var restore = probeType.GetMethod("Restore", BindingFlags.Public | BindingFlags.Static)!;
            var writeSnapshot = probeType.GetMethod("WriteSnapshot", BindingFlags.Public | BindingFlags.Static)!;

            var mvid = Guid.NewGuid();
            var slot = (int)registerModule.Invoke(null, [mvid.ToString("D"), 512, 128])!;

            byte[] livePoints;
            byte[] liveBranches;
            var prior = enterTest.Invoke(null, ["Race.Suite.LiveWriter"]);
            try
            {
                livePoints = (byte[])getPoints.Invoke(null, [slot])!;
                liveBranches = (byte[])getBranches.Invoke(null, [slot])!;
                livePoints[0] = 1;
            }
            finally
            {
                _ = restore.Invoke(null, [prior]);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var writerTask = Task.Run(() =>
            {
                var idx = 1;
                while (!cts.IsCancellationRequested)
                {
                    livePoints[idx % livePoints.Length] = 1;
                    liveBranches[idx % liveBranches.Length] = 1;
                    if (idx % livePoints.Length == 0)
                    {
                        Array.Clear(livePoints, 1, livePoints.Length - 1);
                        Array.Clear(liveBranches, 0, liveBranches.Length);
                    }

                    idx++;
                }
            }, _ct);

            try
            {
                for (var i = 0; i < 60; i++)
                {
                    using var buffer = new MemoryStream();
                    _ = writeSnapshot.Invoke(null, [buffer]);
                    buffer.Position = 0;
                    var payload = CoveragePayloadReader.Read(buffer);
                    _ = Assert.Single(payload.Modules);
                    Assert.Equal(buffer.Length, buffer.Position);
                }
            }
            finally
            {
                await cts.CancelAsync();
                await writerTask;
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void BuildScopedRecordings_SkippedCrashedOrColdFiltered_EmitsMergeOnlyWithNullResultKeys()
    {
        var tempDir = Directory.CreateTempSubdirectory("piston-scoped-rec-").FullName;
        try
        {
            var srcPath = Path.Combine(tempDir, "Code.cs");
            File.WriteAllText(srcPath, "namespace S;\npublic class C { public static int F() => 1; }\n");
            var startedUtc = DateTime.UtcNow.AddSeconds(5);

            var mvid = Guid.NewGuid();
            var manifest = new ModuleCoverageManifest(
                ModuleCoverageManifest.CurrentFormatVersion,
                mvid,
                "S",
                [srcPath],
                1,
                [new ManifestPointEntry(0, 0, [2])],
                []);
            var payload = new CoveragePayload(
                [new CoverageModuleHits(mvid, [true], [])],
                [new CoverageScopeHits(CoverageScopeKind.Test, "Tests.Suite.Passed", [new CoverageScopeModuleHits(0, [true], [])])]);

            const string bundlePath = "b.pistoncov-bundle.json";
            var bundles = new Dictionary<string, (IReadOnlyList<ModuleCoverageManifest>, IReadOnlyList<CoveragePayload>)>
            {
                [bundlePath] = ([manifest], [payload]),
            };

            var passed = new TestResult("Tests.Suite.Passed", "Passed", TestStatus.Passed, TimeSpan.FromMilliseconds(1), null, null, null, null);
            var skipped = new TestResult("Tests.Suite.Skipped", "Skipped", TestStatus.Skipped, TimeSpan.Zero, null, null, null, null);

            // 1. Skipped sibling in the same class => class unit is incomplete (Merge = true, TestResultKeys = null).
            var withSkipped = new CoverageRunUnit("Tests.csproj", "run", [bundlePath], [passed.FullyQualifiedName], Merge: false)
            {
                ExecutedResults = [passed, skipped],
                KnownProjectResults = [passed, skipped],
                IsFiltered = false,
                ProjectRunComplete = true,
            };
            var skippedRec = Assert.Single(ShadowCoverageBundle.BuildScopedRecordings(
                1, withSkipped, ImpactGranularity.Class, bundles, tempDir, startedUtc, new(), new HashSet<string>()));
            Assert.True(skippedRec.Merge);
            Assert.Null(skippedRec.TestResultKeys);

            // 2. Crashed / incomplete project run => even matching test unit is incomplete.
            var crashed = new CoverageRunUnit("Tests.csproj", "run", [bundlePath], [passed.FullyQualifiedName], Merge: false)
            {
                ExecutedResults = [passed],
                KnownProjectResults = [passed],
                IsFiltered = false,
                ProjectRunComplete = false,
            };
            var crashedRec = Assert.Single(ShadowCoverageBundle.BuildScopedRecordings(
                1, crashed, ImpactGranularity.Test, bundles, tempDir, startedUtc, new(), new HashSet<string>()));
            Assert.True(crashedRec.Merge);
            Assert.Null(crashedRec.TestResultKeys);

            // 3. Cold filtered run (empty KnownProjectResults) => incomplete.
            var coldFiltered = new CoverageRunUnit("Tests.csproj", "run", [bundlePath], [passed.FullyQualifiedName], Merge: true)
            {
                ExecutedResults = [passed],
                KnownProjectResults = [],
                IsFiltered = true,
                ProjectRunComplete = true,
            };
            var coldRec = Assert.Single(ShadowCoverageBundle.BuildScopedRecordings(
                1, coldFiltered, ImpactGranularity.Class, bundles, tempDir, startedUtc, new(), new HashSet<string>()));
            Assert.True(coldRec.Merge);
            Assert.Null(coldRec.TestResultKeys);

            // 4. Clean complete run => Merge = false, TestResultKeys populated.
            var clean = new CoverageRunUnit("Tests.csproj", "run", [bundlePath], [passed.FullyQualifiedName], Merge: false)
            {
                ExecutedResults = [passed],
                KnownProjectResults = [passed],
                IsFiltered = false,
                ProjectRunComplete = true,
            };
            var cleanRec = Assert.Single(ShadowCoverageBundle.BuildScopedRecordings(
                1, clean, ImpactGranularity.Test, bundles, tempDir, startedUtc, new(), new HashSet<string>()));
            Assert.False(cleanRec.Merge);
            Assert.Equal([passed.ResultKey], cleanRec.TestResultKeys);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildScopedRecordings_MergesUnscopedHitsAndSkipsUnwrappedTests()
    {
        var tempDir = Directory.CreateTempSubdirectory("piston-scoped-unscoped-").FullName;
        try
        {
            var srcPath = Path.Combine(tempDir, "FixtureAndOps.cs");
            File.WriteAllText(srcPath, "namespace S;\npublic class C\n{\n    public static int SharedInit() => 1;\n    public static int Work() => 2;\n}\n");
            var startedUtc = DateTime.UtcNow.AddSeconds(5);

            var mvid = Guid.NewGuid();
            var manifest = new ModuleCoverageManifest(
                ModuleCoverageManifest.CurrentFormatVersion,
                mvid,
                "S",
                [srcPath],
                2,
                [
                    new ManifestPointEntry(0, 0, [4]),
                    new ManifestPointEntry(0, 1, [5]),
                ],
                []);

            // Unscoped hit on SharedInit (line 4), wrapped test A hits Work (line 5), wrapped test B hits nothing,
            // and test C has no captured scope at all (e.g. inherited from an external assembly).
            var payload = new CoveragePayload(
                [new CoverageModuleHits(mvid, [true, true], [])],
                [
                    new CoverageScopeHits(CoverageScopeKind.Unscoped, string.Empty, [new CoverageScopeModuleHits(0, [true, false], [])]),
                    new CoverageScopeHits(CoverageScopeKind.Test, "Tests.Suite.WrappedA", [new CoverageScopeModuleHits(0, [false, true], [])]),
                    new CoverageScopeHits(CoverageScopeKind.Test, "Tests.Suite.WrappedZeroHits", []),
                ]);

            const string bundlePath = "b.pistoncov-bundle.json";
            var bundles = new Dictionary<string, (IReadOnlyList<ModuleCoverageManifest>, IReadOnlyList<CoveragePayload>)>
            {
                [bundlePath] = ([manifest], [payload]),
            };

            var wrappedA = new TestResult("Tests.Suite.WrappedA", "WrappedA", TestStatus.Passed, TimeSpan.FromMilliseconds(1), null, null, null, null);
            var wrappedZero = new TestResult("Tests.Suite.WrappedZeroHits", "WrappedZeroHits", TestStatus.Passed, TimeSpan.FromMilliseconds(1), null, null, null, null);
            var unwrapped = new TestResult("Tests.ExternalDerived.Inherited", "Inherited", TestStatus.Passed, TimeSpan.FromMilliseconds(1), null, null, null, null);

            var unit = new CoverageRunUnit("Tests.csproj", "run", [bundlePath],
                [wrappedA.FullyQualifiedName, wrappedZero.FullyQualifiedName, unwrapped.FullyQualifiedName], Merge: false)
            {
                ExecutedResults = [wrappedA, wrappedZero, unwrapped],
                KnownProjectResults = [wrappedA, wrappedZero, unwrapped],
                IsFiltered = false,
                ProjectRunComplete = true,
            };

            var testRecordings = ShadowCoverageBundle.BuildScopedRecordings(
                1, unit, ImpactGranularity.Test, bundles, tempDir, startedUtc, new(), new HashSet<string>());

            // Unwrapped test must NOT emit a finer recording (retains conservative run-level selection).
            Assert.Equal(2, testRecordings.Count);
            Assert.DoesNotContain(testRecordings, r => r.UnitKey == "Tests.ExternalDerived.Inherited");

            // Both wrapped tests inherit the unscoped SharedInit hit (line 4).
            var recA = Assert.Single(testRecordings, r => r.UnitKey == "Tests.Suite.WrappedA");
            var spansA = Assert.Single(recA.Files).Spans;
            Assert.Contains(spansA, s => s.Start <= 4 && s.End >= 4);
            Assert.Contains(spansA, s => s.Start <= 5 && s.End >= 5);

            var recZero = Assert.Single(testRecordings, r => r.UnitKey == "Tests.Suite.WrappedZeroHits");
            var spansZero = Assert.Single(recZero.Files).Spans;
            Assert.Contains(spansZero, s => s.Start <= 4 && s.End >= 4);
            Assert.DoesNotContain(spansZero, s => s.Start <= 5 && s.End >= 5);

            // At class granularity, the class containing the unwrapped test is skipped while Tests.Suite is emitted.
            var classRecordings = ShadowCoverageBundle.BuildScopedRecordings(
                1, unit, ImpactGranularity.Class, bundles, tempDir, startedUtc, new(), new HashSet<string>());
            var suiteRec = Assert.Single(classRecordings);
            Assert.Equal("Tests.Suite", suiteRec.UnitKey);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WriteSnapshot_EmitsUnscopedAndZeroHitEnteredScopes()
    {
        var runtimePath = CoveragePayloadReader.RuntimeAssemblyPath;
        Assert.NotNull(runtimePath);

        var alc = new AssemblyLoadContext("coverage-probe-unscoped-test", isCollectible: true);
        try
        {
            var assembly = alc.LoadFromAssemblyPath(runtimePath);
            var probeType = assembly.GetType("Piston.CoverageRuntime.CoverageProbe", throwOnError: true)!;
            var registerModule = probeType.GetMethod("RegisterModule", BindingFlags.Public | BindingFlags.Static)!;
            var getPoints = probeType.GetMethod("GetPoints", BindingFlags.Public | BindingFlags.Static)!;
            var enterTest = probeType.GetMethod("EnterTest", BindingFlags.Public | BindingFlags.Static)!;
            var restore = probeType.GetMethod("Restore", BindingFlags.Public | BindingFlags.Static)!;
            var writeSnapshot = probeType.GetMethod("WriteSnapshot", BindingFlags.Public | BindingFlags.Static)!;

            var mvid = Guid.NewGuid();
            var slot = (int)registerModule.Invoke(null, [mvid.ToString("D"), 4, 0])!;

            // Record an unscoped hit on point 0 (e.g. shared fixture) AND also hit point 0 inside a test.
            var globalPts = (byte[])getPoints.Invoke(null, [slot])!;
            globalPts[0] = 1;

            var priorOverlap = enterTest.Invoke(null, ["Tests.Suite.Overlapping"]);
            try
            {
                var pts = (byte[])getPoints.Invoke(null, [slot])!;
                pts[0] = 1;
                pts[1] = 1;
            }
            finally
            {
                _ = restore.Invoke(null, [priorOverlap]);
            }

            // Enter a test that touches no instrumented production points at all.
            var priorZero = enterTest.Invoke(null, ["Tests.Suite.ZeroHits"]);
            _ = restore.Invoke(null, [priorZero]);

            using var buffer = new MemoryStream();
            _ = writeSnapshot.Invoke(null, [buffer]);
            buffer.Position = 0;

            var payload = CoveragePayloadReader.Read(buffer);
            var unscoped = Assert.Single(payload.Scopes, s => s.Kind == CoverageScopeKind.Unscoped);
            var unscopedMod = Assert.Single(unscoped.Modules, m => m.ModuleIndex == slot);
            Assert.True(unscopedMod.Points[0]);
            Assert.False(unscopedMod.Points[1]);

            var zeroScope = Assert.Single(payload.Scopes, s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "Tests.Suite.ZeroHits");
            Assert.Empty(zeroScope.Modules);
        }
        finally
        {
            alc.Unload();
        }
    }
}
