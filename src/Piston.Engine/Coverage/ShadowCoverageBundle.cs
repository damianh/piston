// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Coverage;

/// <summary>
/// Self-contained coverage report descriptor written in a test run's temporary results directory,
/// pairing static <see cref="ModuleCoverageManifest"/>s with the runtime <c>.pistoncov</c> binary files
/// flushed by the test host (and any instrumented child processes it spawned).
/// </summary>
internal sealed record ShadowCoverageBundle(
    int FormatVersion,
    IReadOnlyList<string> PayloadPaths,
    IReadOnlyList<ModuleCoverageManifest> Manifests)
{
    public const int CurrentFormatVersion = 1;
    public const string FileExtension = ".pistoncov-bundle.json";
    public const string DefaultFileName = "coverage" + FileExtension;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
    };

    public static bool IsBundlePath(string path) =>
        path.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Collects emitted <c>.pistoncov</c> files under <paramref name="resultsDirectory"/> and writes a bundle descriptor.
    /// Returns <see langword="null"/> when tests executed (`ranAnyTests` is true) yet no payload file was flushed.
    /// </summary>
    public static string? WriteInDirectory(
        string resultsDirectory,
        IReadOnlyList<ModuleCoverageManifest> manifests,
        bool ranAnyTests)
    {
        var payloadFiles = Directory.Exists(resultsDirectory)
            ? Directory.GetFiles(resultsDirectory, "*" + CoveragePayloadReader.FileExtension, SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray()
            : [];

        if (payloadFiles.Length == 0 && ranAnyTests)
        {
            return null;
        }

        var bundle = new ShadowCoverageBundle(CurrentFormatVersion, payloadFiles, manifests);
        var bundlePath = Path.Combine(resultsDirectory, DefaultFileName);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(bundle, SerializerOptions);
        File.WriteAllBytes(bundlePath, bytes);
        return bundlePath;
    }

    public static ShadowCoverageBundle Load(string bundlePath)
    {
        var bytes = File.ReadAllBytes(bundlePath);
        var bundle = JsonSerializer.Deserialize<ShadowCoverageBundle>(bytes, SerializerOptions)
            ?? throw new InvalidDataException($"Shadow coverage bundle '{bundlePath}' is empty.");
        if (bundle.FormatVersion != CurrentFormatVersion)
        {
            throw new InvalidDataException($"Unsupported shadow coverage bundle version: {bundle.FormatVersion}.");
        }

        return bundle;
    }

    /// <summary>Builds aggregate <see cref="FileCoverage"/> entries from the bundle's manifests and hit payloads.</summary>
    public static (IReadOnlyList<FileCoverage> Files, IReadOnlyList<CoveragePayload> Payloads) ParseAggregate(string bundlePath)
    {
        var bundle = Load(bundlePath);
        var payloads = new List<CoveragePayload>(bundle.PayloadPaths.Count);
        foreach (var payloadPath in bundle.PayloadPaths)
        {
            payloads.Add(CoveragePayloadReader.ReadFile(payloadPath));
        }

        return (BuildAggregateFiles(bundle.Manifests, payloads), payloads);
    }

    internal static IReadOnlyList<FileCoverage> BuildAggregateFiles(
        IReadOnlyList<ModuleCoverageManifest> manifests,
        IReadOnlyList<CoveragePayload> payloads)
    {
        var globalByMvid = new Dictionary<Guid, (bool[] Points, bool[] Branches)>();
        foreach (var payload in payloads)
        {
            foreach (var mod in payload.Modules)
            {
                if (!globalByMvid.TryGetValue(mod.Mvid, out var merged))
                {
                    globalByMvid[mod.Mvid] = ((bool[])mod.Points.Clone(), (bool[])mod.Branches.Clone());
                }
                else
                {
                    OrInto(merged.Points, mod.Points);
                    OrInto(merged.Branches, mod.Branches);
                }
            }
        }

        var linesByFile = new Dictionary<string, Dictionary<int, (int Hits, int BranchesCovered, int BranchesTotal)>>(PathComparer);
        var moduleByFile = new Dictionary<string, string>(PathComparer);
        var spansByFile = new Dictionary<string, List<LineSpan>>(PathComparer);

        foreach (var manifest in manifests)
        {
            _ = globalByMvid.TryGetValue(manifest.OriginalMvid, out var hits);
            var pointHits = hits.Points;
            var branchHits = hits.Branches;

            var executedMethods = new HashSet<int>();
            for (var p = 0; p < manifest.Points.Count; p++)
            {
                if (pointHits is not null && p < pointHits.Length && pointHits[p])
                {
                    _ = executedMethods.Add(manifest.Points[p].MethodIndex);
                }
            }

            for (var b = 0; b < manifest.Branches.Count; b++)
            {
                if (branchHits is not null && b < branchHits.Length && branchHits[b])
                {
                    _ = executedMethods.Add(manifest.Branches[b].MethodIndex);
                }
            }

            // Aggregate per-(file, line) branch counts inside this manifest first.
            var manifestBranches = new Dictionary<(int FileIndex, int Line), (int Covered, int Total)>();
            for (var b = 0; b < manifest.Branches.Count; b++)
            {
                var entry = manifest.Branches[b];
                var key = (entry.FileIndex, entry.Line);
                var covered = branchHits is not null && b < branchHits.Length && branchHits[b] ? 1 : 0;
                manifestBranches[key] = manifestBranches.TryGetValue(key, out var prev)
                    ? (prev.Covered + covered, prev.Total + 1)
                    : (covered, 1);
            }

            // Aggregate per-(file, line) hit counts inside this manifest.
            var manifestLines = new Dictionary<(int FileIndex, int Line), int>();
            for (var p = 0; p < manifest.Points.Count; p++)
            {
                var pt = manifest.Points[p];
                var isHit = pointHits is not null && p < pointHits.Length && pointHits[p];
                var methodRan = executedMethods.Contains(pt.MethodIndex);
                var filePath = manifest.Files[pt.FileIndex];
                _ = moduleByFile.TryAdd(filePath, manifest.ModuleName);

                if (methodRan)
                {
                    if (!spansByFile.TryGetValue(filePath, out var spans))
                    {
                        spansByFile[filePath] = spans = [];
                    }

                    foreach (var line in pt.Lines)
                    {
                        spans.Add(new LineSpan(line, line));
                    }
                }

                foreach (var line in pt.Lines)
                {
                    var key = (pt.FileIndex, line);
                    var hitIncrement = isHit ? 1 : 0;
                    manifestLines[key] = manifestLines.TryGetValue(key, out var oldHits)
                        ? Math.Max(oldHits, hitIncrement)
                        : hitIncrement;
                }
            }

            foreach (var (key, _) in manifestBranches)
            {
                _ = manifestLines.TryAdd(key, 0);
            }

            foreach (var ((fileIdx, lineNumber), hitVal) in manifestLines)
            {
                var filePath = manifest.Files[fileIdx];
                if (!linesByFile.TryGetValue(filePath, out var fileMap))
                {
                    linesByFile[filePath] = fileMap = [];
                }

                var (brCovered, brTotal) = manifestBranches.GetValueOrDefault((fileIdx, lineNumber));
                fileMap[lineNumber] = fileMap.TryGetValue(lineNumber, out var existing)
                    ? (existing.Hits + hitVal, Math.Max(existing.BranchesCovered, brCovered), Math.Max(existing.BranchesTotal, brTotal))
                    : (hitVal, brCovered, brTotal);
            }
        }

        var result = new List<FileCoverage>(linesByFile.Count);
        foreach (var (filePath, lineMap) in linesByFile)
        {
            var orderedLines = lineMap
                .OrderBy(kv => kv.Key)
                .Select(kv => new LineCoverage(kv.Key, kv.Value.Hits, kv.Value.BranchesCovered, kv.Value.BranchesTotal))
                .ToList();
            result.Add(new FileCoverage(filePath, orderedLines, moduleByFile.GetValueOrDefault(filePath))
            {
                ExecutedSpans = spansByFile.TryGetValue(filePath, out var spans)
                    ? LineSpan.Normalize(spans)
                    : [],
            });
        }

        return result;
    }

    /// <summary>
    /// Builds finer <see cref="ImpactGranularity.Test"/> or <see cref="ImpactGranularity.Class"/> recordings
    /// from the shadow bundles collected during a normal test run.
    /// </summary>
    internal static IReadOnlyList<ImpactRecording> BuildScopedRecordings(
        long runId,
        CoverageRunUnit runUnit,
        ImpactGranularity granularity,
        IReadOnlyDictionary<string, (IReadOnlyList<ModuleCoverageManifest> Manifests, IReadOnlyList<CoveragePayload> Payloads)> bundlesByPath,
        string? sourceRoot,
        DateTime startedUtc,
        Dictionary<string, string?> contentCache,
        ISet<string> unverifiedReports)
    {
        if (granularity is not (ImpactGranularity.Class or ImpactGranularity.Test))
        {
            return [];
        }

        var bundleEntries = runUnit.ReportPaths
            .Where(bundlesByPath.ContainsKey)
            .Select(path => (Path: path, Data: bundlesByPath[path]))
            .ToList();
        if (bundleEntries.Count == 0)
        {
            return [];
        }

        // Deduplicate manifests by MVID across target frameworks of the same project.
        var manifestsByMvid = new Dictionary<Guid, ModuleCoverageManifest>();
        var unscopedHits = new Dictionary<Guid, (bool[] Points, bool[] Branches)>();
        var classScopes = new Dictionary<string, Dictionary<Guid, (bool[] Points, bool[] Branches)>>(StringComparer.Ordinal);
        var testScopes = new Dictionary<string, Dictionary<Guid, (bool[] Points, bool[] Branches)>>(StringComparer.Ordinal);

        foreach (var (_, (manifests, payloads)) in bundleEntries)
        {
            foreach (var manifest in manifests)
            {
                _ = manifestsByMvid.TryAdd(manifest.OriginalMvid, manifest);
            }

            foreach (var payload in payloads)
            {
                foreach (var scope in payload.Scopes)
                {
                    Dictionary<Guid, (bool[] Points, bool[] Branches)> byMvid;
                    if (scope.Kind == CoverageScopeKind.Unscoped)
                    {
                        byMvid = unscopedHits;
                    }
                    else
                    {
                        var targetDict = scope.Kind == CoverageScopeKind.Class ? classScopes : testScopes;
                        if (!targetDict.TryGetValue(scope.UnitKey, out byMvid!))
                        {
                            targetDict[scope.UnitKey] = byMvid = [];
                        }
                    }

                    foreach (var modHits in scope.Modules)
                    {
                        var mvid = payload.Modules[modHits.ModuleIndex].Mvid;
                        if (!byMvid.TryGetValue(mvid, out var existing))
                        {
                            byMvid[mvid] = ((bool[])modHits.Points.Clone(), (bool[])modHits.Branches.Clone());
                        }
                        else
                        {
                            OrInto(existing.Points, modHits.Points);
                            OrInto(existing.Branches, modHits.Branches);
                        }
                    }
                }
            }
        }

        if (manifestsByMvid.Count == 0)
        {
            return [];
        }

        var executedTests = runUnit.ExecutedResults
            .Where(t => t.Status is TestStatus.Passed or TestStatus.Failed)
            .ToList();
        if (executedTests.Count == 0)
        {
            return [];
        }

        var executedGroups = executedTests
            .Select(test => (Key: ImpactBackfill.UnitKey(test, granularity), Test: test))
            .Where(item => item.Key is not null && !item.Key.Contains('"', StringComparison.Ordinal))
            .GroupBy(item => item.Key!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var allExecutedByUnitKey = runUnit.ExecutedResults
            .Select(test => (Key: ImpactBackfill.UnitKey(test, granularity), Test: test))
            .Where(item => item.Key is not null)
            .GroupBy(item => item.Key!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Test).ToList(), StringComparer.Ordinal);

        var knownSource = runUnit.KnownProjectResults.Count > 0 || runUnit.IsFiltered
            ? runUnit.KnownProjectResults
            : runUnit.ExecutedResults;
        var knownByUnitKey = knownSource
            .Select(test => (Key: ImpactBackfill.UnitKey(test, granularity), Test: test))
            .Where(item => item.Key is not null)
            .GroupBy(item => item.Key!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Test).ToList(), StringComparer.Ordinal);

        var recordings = new List<ImpactRecording>(executedGroups.Count);
        foreach (var group in executedGroups)
        {
            var unitKey = group.Key;
            var groupTests = group.Select(x => x.Test).ToList();

            // Skip finer recordings when any executed test in the unit has no captured test scope
            // (for example, an inherited test from an uninstrumented external assembly or an unrecognized
            // framework attribute), so conservative run-level selection continues to cover it.
            var unitModuleHits = new Dictionary<Guid, (bool[] Points, bool[] Branches)>();
            if (granularity == ImpactGranularity.Test)
            {
                if (!testScopes.TryGetValue(unitKey, out var tHits))
                {
                    continue;
                }

                MergeScopeModules(unitModuleHits, tHits);

                var dot = unitKey.LastIndexOf('.');
                if (dot > 0 && classScopes.TryGetValue(unitKey[..dot], out var cHits))
                {
                    MergeScopeModules(unitModuleHits, cHits);
                }
            }
            else
            {
                var methodKeys = new HashSet<string>(StringComparer.Ordinal);
                var allCaptured = true;
                foreach (var test in groupTests)
                {
                    var methodKey = ImpactBackfill.UnitKey(test, ImpactGranularity.Test);
                    if (methodKey is null || !testScopes.ContainsKey(methodKey))
                    {
                        allCaptured = false;
                        break;
                    }

                    _ = methodKeys.Add(methodKey);
                }

                if (!allCaptured || methodKeys.Count == 0)
                {
                    continue;
                }

                if (classScopes.TryGetValue(unitKey, out var cHits))
                {
                    MergeScopeModules(unitModuleHits, cHits);
                }

                foreach (var methodKey in methodKeys)
                {
                    MergeScopeModules(unitModuleHits, testScopes[methodKey]);
                }
            }

            // Include unscoped hits (shared fixtures, static constructors, module initializers, assembly
            // hooks) so edits to shared initialization code still select every finer unit in the project.
            if (unscopedHits.Count > 0)
            {
                MergeScopeModules(unitModuleHits, unscopedHits);
            }

            var spansByFile = new Dictionary<string, List<LineSpan>>(PathComparer);
            var branchesByFile = new Dictionary<string, List<BranchLine>>(PathComparer);

            foreach (var (mvid, (pointHits, branchHits)) in unitModuleHits)
            {
                if (!manifestsByMvid.TryGetValue(mvid, out var manifest))
                {
                    continue;
                }

                var executedMethods = new HashSet<int>();
                for (var p = 0; p < manifest.Points.Count && p < pointHits.Length; p++)
                {
                    if (pointHits[p])
                    {
                        _ = executedMethods.Add(manifest.Points[p].MethodIndex);
                    }
                }

                for (var b = 0; b < manifest.Branches.Count && b < branchHits.Length; b++)
                {
                    if (branchHits[b])
                    {
                        _ = executedMethods.Add(manifest.Branches[b].MethodIndex);
                    }
                }

                if (executedMethods.Count == 0)
                {
                    continue;
                }

                for (var p = 0; p < manifest.Points.Count; p++)
                {
                    var pt = manifest.Points[p];
                    if (!executedMethods.Contains(pt.MethodIndex))
                    {
                        continue;
                    }

                    var filePath = manifest.Files[pt.FileIndex];
                    if (sourceRoot is not null && !SourceFingerprinter.CoversPath(sourceRoot, filePath))
                    {
                        continue;
                    }

                    if (!spansByFile.TryGetValue(filePath, out var spans))
                    {
                        spansByFile[filePath] = spans = [];
                    }

                    foreach (var line in pt.Lines)
                    {
                        spans.Add(new LineSpan(line, line));
                    }
                }

                var lineBranches = new Dictionary<(int FileIndex, int Line), (int Covered, int Total)>();
                for (var b = 0; b < manifest.Branches.Count; b++)
                {
                    var br = manifest.Branches[b];
                    if (!executedMethods.Contains(br.MethodIndex))
                    {
                        continue;
                    }

                    var filePath = manifest.Files[br.FileIndex];
                    if (sourceRoot is not null && !SourceFingerprinter.CoversPath(sourceRoot, filePath))
                    {
                        continue;
                    }

                    var key = (br.FileIndex, br.Line);
                    var cov = b < branchHits.Length && branchHits[b] ? 1 : 0;
                    lineBranches[key] = lineBranches.TryGetValue(key, out var prev)
                        ? (prev.Covered + cov, prev.Total + 1)
                        : (cov, 1);
                }

                foreach (var ((fileIdx, lineNumber), (cov, tot)) in lineBranches)
                {
                    var filePath = manifest.Files[fileIdx];
                    if (!branchesByFile.TryGetValue(filePath, out var brList))
                    {
                        branchesByFile[filePath] = brList = [];
                    }

                    brList.Add(new BranchLine(lineNumber, cov, tot));
                }
            }

            var impactFiles = new List<ImpactFile>();
            var sourceUnverified = false;
            foreach (var path in spansByFile.Keys.Concat(branchesByFile.Keys).Distinct(PathComparer))
            {
                if (!contentCache.TryGetValue(path, out var content))
                {
                    contentCache[path] = content = IsModifiedSince(path, startedUtc) ? null : ImpactContent.TryRead(path);
                    if (content is not null && IsModifiedSince(path, startedUtc))
                    {
                        contentCache[path] = content = null;
                    }
                }

                if (content is null)
                {
                    sourceUnverified = true;
                    break;
                }

                var contentHash = ImpactContent.Hash(content);
                _ = SourceMembers.ParseCached(contentHash, content);
                impactFiles.Add(new ImpactFile(
                    path,
                    LineSpan.Normalize(spansByFile.GetValueOrDefault(path) ?? []),
                    content,
                    branchesByFile.TryGetValue(path, out var brs) ? BranchLine.Merge(brs) : [])
                {
                    ContentHash = contentHash,
                });
            }

            if (sourceUnverified)
            {
                foreach (var (bundlePath, _) in bundleEntries)
                {
                    _ = unverifiedReports.Add(bundlePath);
                }

                continue;
            }

            var executedResultKeys = groupTests.Select(t => t.ResultKey).ToHashSet(StringComparer.Ordinal);
            var allObservedInUnitRan = allExecutedByUnitKey.TryGetValue(unitKey, out var observedUnitTests)
                && observedUnitTests.All(t => t.Status is TestStatus.Passed or TestStatus.Failed);
            var unitComplete = runUnit.ProjectRunComplete
                && allObservedInUnitRan
                && knownByUnitKey.TryGetValue(unitKey, out var knownTests)
                && knownTests.Count > 0
                && knownTests.All(k => executedResultKeys.Contains(k.ResultKey));

            var testFqns = groupTests.Select(t => t.FullyQualifiedName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var resultKeys = unitComplete
                ? groupTests.Select(t => t.ResultKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
                : null;

            recordings.Add(new ImpactRecording(
                runUnit.ProjectPath,
                granularity,
                unitKey,
                runId,
                testFqns,
                impactFiles,
                Merge: !unitComplete,
                MethodsComplete: unitComplete)
            {
                TestResultKeys = resultKeys,
            });
        }

        return recordings;
    }

    private static void MergeScopeModules(
        Dictionary<Guid, (bool[] Points, bool[] Branches)> destination,
        Dictionary<Guid, (bool[] Points, bool[] Branches)> source)
    {
        foreach (var (mvid, (pts, brs)) in source)
        {
            if (!destination.TryGetValue(mvid, out var existing))
            {
                destination[mvid] = ((bool[])pts.Clone(), (bool[])brs.Clone());
            }
            else
            {
                OrInto(existing.Points, pts);
                OrInto(existing.Branches, brs);
            }
        }
    }

    private static void OrInto(bool[] destination, bool[] source)
    {
        var count = Math.Min(destination.Length, source.Length);
        for (var i = 0; i < count; i++)
        {
            destination[i] |= source[i];
        }
    }

    private static bool IsModifiedSince(string path, DateTime utc)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path) > utc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
