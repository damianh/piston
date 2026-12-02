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
        (runtimePath).ShouldNotBeNull();
        (File.Exists(runtimePath)).ShouldBeTrue();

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
            ((int)registerModule.Invoke(null, [mvidA.ToString("D"), 200, 4])!).ShouldBe(slotA);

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
            (payload.Modules.Count).ShouldBe(2);
            (payload.Modules[0].Mvid).ShouldBe(mvidA);
            (payload.Modules[1].Mvid).ShouldBe(mvidB);

            // Global module A points union unscoped (0), class (1), First (10,11), and Second (20,21,50..179).
            var modA = payload.Modules[0];
            (modA.Points[0]).ShouldBeTrue();
            (modA.Points[1]).ShouldBeTrue();
            (modA.Points[10]).ShouldBeTrue();
            (modA.Points[11]).ShouldBeTrue();
            (modA.Points[20]).ShouldBeTrue();
            (modA.Points[21]).ShouldBeTrue();
            (modA.Points[120]).ShouldBeTrue();
            (modA.Points[2]).ShouldBeFalse();
            (modA.Branches[0]).ShouldBeTrue();
            (modA.Branches[1]).ShouldBeFalse();
            (modA.Branches[2]).ShouldBeTrue();

            var classScope = (payload.Scopes).Where(s => s.Kind == CoverageScopeKind.Class && s.UnitKey == "Sample.WidgetTests").ShouldHaveSingleItem();
            var classModA = (classScope.Modules).Where(m => m.ModuleIndex == slotA).ShouldHaveSingleItem();
            (classModA.Points[1]).ShouldBeTrue();
            (classModA.Points[10]).ShouldBeFalse();
            // Helper called inside First stayed in First's Test scope, not Class scope.
            (classScope.Modules).Any(m => m.ModuleIndex == slotB).ShouldBeFalse();

            var firstScope = (payload.Scopes).Where(s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "Sample.WidgetTests.First").ShouldHaveSingleItem();
            var firstModA = (firstScope.Modules).Where(m => m.ModuleIndex == slotA).ShouldHaveSingleItem();
            (firstModA.Points[10]).ShouldBeTrue();
            (firstModA.Points[11]).ShouldBeTrue();
            (firstModA.Points[20]).ShouldBeFalse();
            (firstModA.Points[21]).ShouldBeFalse();
            (firstModA.Branches[0]).ShouldBeTrue();
            (firstModA.Branches[2]).ShouldBeFalse();
            var firstModB = (firstScope.Modules).Where(m => m.ModuleIndex == slotB).ShouldHaveSingleItem();
            (firstModB.Points[3]).ShouldBeTrue();

            var secondScope = (payload.Scopes).Where(s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "Sample.WidgetTests.Second").ShouldHaveSingleItem();
            var secondModA = (secondScope.Modules).Where(m => m.ModuleIndex == slotA).ShouldHaveSingleItem();
            (secondModA.Points[20]).ShouldBeTrue();
            (secondModA.Points[21]).ShouldBeTrue();
            (secondModA.Points[120]).ShouldBeTrue();
            (secondModA.Points[10]).ShouldBeFalse();
            (secondModA.Points[11]).ShouldBeFalse();
            (secondModA.Branches[2]).ShouldBeTrue();
            (secondModA.Branches[0]).ShouldBeFalse();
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
        _ = (() => CoveragePayloadReader.Read(stream)).ShouldThrowExactly<InvalidDataException>();
    }

    [Fact]
    public async Task WriteSnapshot_ConcurrentMutatorOnLiveScopeBuffers_ProducesValidBinaryPayload()
    {
        var runtimePath = CoveragePayloadReader.RuntimeAssemblyPath;
        (runtimePath).ShouldNotBeNull();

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
                    _ = (payload.Modules).ShouldHaveSingleItem();
                    (buffer.Position).ShouldBe(buffer.Length);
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
            var skippedRec = (ShadowCoverageBundle.BuildScopedRecordings(
                1, withSkipped, ImpactGranularity.Class, bundles, tempDir, startedUtc, new(), new HashSet<string>())).ShouldHaveSingleItem();
            (skippedRec.Merge).ShouldBeTrue();
            (skippedRec.TestResultKeys).ShouldBeNull();

            // 2. Crashed / incomplete project run => even matching test unit is incomplete.
            var crashed = new CoverageRunUnit("Tests.csproj", "run", [bundlePath], [passed.FullyQualifiedName], Merge: false)
            {
                ExecutedResults = [passed],
                KnownProjectResults = [passed],
                IsFiltered = false,
                ProjectRunComplete = false,
            };
            var crashedRec = (ShadowCoverageBundle.BuildScopedRecordings(
                1, crashed, ImpactGranularity.Test, bundles, tempDir, startedUtc, new(), new HashSet<string>())).ShouldHaveSingleItem();
            (crashedRec.Merge).ShouldBeTrue();
            (crashedRec.TestResultKeys).ShouldBeNull();

            // 3. Cold filtered run (empty KnownProjectResults) => incomplete.
            var coldFiltered = new CoverageRunUnit("Tests.csproj", "run", [bundlePath], [passed.FullyQualifiedName], Merge: true)
            {
                ExecutedResults = [passed],
                KnownProjectResults = [],
                IsFiltered = true,
                ProjectRunComplete = true,
            };
            var coldRec = (ShadowCoverageBundle.BuildScopedRecordings(
                1, coldFiltered, ImpactGranularity.Class, bundles, tempDir, startedUtc, new(), new HashSet<string>())).ShouldHaveSingleItem();
            (coldRec.Merge).ShouldBeTrue();
            (coldRec.TestResultKeys).ShouldBeNull();

            // 4. Clean complete run => Merge = false, TestResultKeys populated.
            var clean = new CoverageRunUnit("Tests.csproj", "run", [bundlePath], [passed.FullyQualifiedName], Merge: false)
            {
                ExecutedResults = [passed],
                KnownProjectResults = [passed],
                IsFiltered = false,
                ProjectRunComplete = true,
            };
            var cleanRec = (ShadowCoverageBundle.BuildScopedRecordings(
                1, clean, ImpactGranularity.Test, bundles, tempDir, startedUtc, new(), new HashSet<string>())).ShouldHaveSingleItem();
            (cleanRec.Merge).ShouldBeFalse();
            (cleanRec.TestResultKeys).ShouldBe([passed.ResultKey]);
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
            (testRecordings.Count).ShouldBe(2);
            (testRecordings).Any(r => r.UnitKey == "Tests.ExternalDerived.Inherited").ShouldBeFalse();

            // Both wrapped tests inherit the unscoped SharedInit hit (line 4).
            var recA = (testRecordings).Where(r => r.UnitKey == "Tests.Suite.WrappedA").ShouldHaveSingleItem();
            var spansA = (recA.Files).ShouldHaveSingleItem().Spans;
            (spansA).Any(s => s.Start <= 4 && s.End >= 4).ShouldBeTrue();
            (spansA).Any(s => s.Start <= 5 && s.End >= 5).ShouldBeTrue();

            var recZero = (testRecordings).Where(r => r.UnitKey == "Tests.Suite.WrappedZeroHits").ShouldHaveSingleItem();
            var spansZero = (recZero.Files).ShouldHaveSingleItem().Spans;
            (spansZero).Any(s => s.Start <= 4 && s.End >= 4).ShouldBeTrue();
            (spansZero).Any(s => s.Start <= 5 && s.End >= 5).ShouldBeFalse();

            // At class granularity, the class containing the unwrapped test is skipped while Tests.Suite is emitted.
            var classRecordings = ShadowCoverageBundle.BuildScopedRecordings(
                1, unit, ImpactGranularity.Class, bundles, tempDir, startedUtc, new(), new HashSet<string>());
            var suiteRec = (classRecordings).ShouldHaveSingleItem();
            (suiteRec.UnitKey).ShouldBe("Tests.Suite");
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
        (runtimePath).ShouldNotBeNull();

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
            var unscoped = (payload.Scopes).Where(s => s.Kind == CoverageScopeKind.Unscoped).ShouldHaveSingleItem();
            var unscopedMod = (unscoped.Modules).Where(m => m.ModuleIndex == slot).ShouldHaveSingleItem();
            (unscopedMod.Points[0]).ShouldBeTrue();
            (unscopedMod.Points[1]).ShouldBeFalse();

            var zeroScope = (payload.Scopes).Where(s => s.Kind == CoverageScopeKind.Test && s.UnitKey == "Tests.Suite.ZeroHits").ShouldHaveSingleItem();
            (zeroScope.Modules).ShouldBeEmpty();
        }
        finally
        {
            alc.Unload();
        }
    }
}
