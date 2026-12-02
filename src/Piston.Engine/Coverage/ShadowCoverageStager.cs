// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Piston.Engine.Execution;
using Piston.Engine.Services;

namespace Piston.Engine.Coverage;

/// <summary>Result of staging a compiled test output directory for shadow IL coverage execution.</summary>
internal sealed record ShadowStageResult(
    bool IsSupported,
    string? ShadowTargetAssemblyPath,
    IReadOnlyList<ModuleCoverageManifest> Manifests,
    IDisposable? SlotLease,
    string? UnsupportedReason = null)
{
    public static ShadowStageResult Unsupported(string reason) =>
        new(false, null, [], null, reason);

    public static ShadowStageResult Supported(
        string shadowTargetAssemblyPath,
        IReadOnlyList<ModuleCoverageManifest> manifests,
        IDisposable slotLease) =>
        new(true, shadowTargetAssemblyPath, manifests, slotLease);
}

/// <summary>
/// Stages a compiled test project's output directory into a sibling <c>.piston-cov-&lt;leaf&gt;-&lt;slot&gt;</c>
/// directory after <c>dotnet build</c>, preserving relative <c>..</c> path depth while leaving <c>bin/</c> untouched.
/// </summary>
internal sealed class ShadowCoverageStager
{
    private const string RuntimeAssemblyFileName = "Piston.CoverageRuntime.dll";
    private const string RuntimeLibraryPrefix = "Piston.CoverageRuntime/";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly HashSet<string> HardlinkableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll",
        ".exe",
        ".so",
        ".dylib",
        ".wasm",
        ".pdb",
        ".a",
        ".lib",
    };

    private readonly ConcurrentDictionary<string, SlotPool> _slotPools = new(PathComparer);

    public static ShadowCoverageStager Shared { get; } = new();

    public ShadowStageResult TryStage(
        string targetAssemblyPath,
        string solutionDirectory,
        IReadOnlySet<string> closureAssemblyNames,
        IReadOnlyList<string> testProjectDirectories,
        string? runtimeAssemblyPath = null,
        string? cacheDirectory = null)
    {
        var resolvedRuntime = runtimeAssemblyPath ?? CoveragePayloadReader.RuntimeAssemblyPath;
        if (string.IsNullOrWhiteSpace(resolvedRuntime) || !File.Exists(resolvedRuntime))
        {
            return ShadowStageResult.Unsupported("Piston.CoverageRuntime.dll is not deployed.");
        }

        if (string.IsNullOrWhiteSpace(targetAssemblyPath) || !File.Exists(targetAssemblyPath))
        {
            return ShadowStageResult.Unsupported($"Compiled target '{targetAssemblyPath}' was not found.");
        }

        var fullTarget = PathNormalizer.GetFullPath(targetAssemblyPath);
        var realOutputDir = Path.GetDirectoryName(fullTarget);
        if (string.IsNullOrWhiteSpace(realOutputDir) || !Directory.Exists(realOutputDir))
        {
            return ShadowStageResult.Unsupported($"Output directory for '{fullTarget}' was not found.");
        }

        var trimmedOutputDir = Path.TrimEndingDirectorySeparator(realOutputDir);
        var parentDir = Path.GetDirectoryName(trimmedOutputDir);
        var leafName = Path.GetFileName(trimmedOutputDir);
        if (string.IsNullOrWhiteSpace(parentDir) || string.IsNullOrWhiteSpace(leafName))
        {
            return ShadowStageResult.Unsupported($"Cannot create sibling shadow directory for '{realOutputDir}'.");
        }

        var candidateNames = new HashSet<string>(closureAssemblyNames, StringComparer.OrdinalIgnoreCase);
        var entryFileName = Path.GetFileName(fullTarget);
        if (entryFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var managedDllCandidate = Path.ChangeExtension(fullTarget, ".dll");
            if (File.Exists(managedDllCandidate))
            {
                _ = candidateNames.Add(Path.GetFileName(managedDllCandidate));
            }
        }

        _ = candidateNames.Add(entryFileName);
        _ = candidateNames.Remove(RuntimeAssemblyFileName);
        _ = candidateNames.Remove("Piston.LiveCollector.dll");

        var effectiveCacheDir = cacheDirectory
            ?? Path.Combine(PathNormalizer.GetFullPath(solutionDirectory), ".piston", "instrumented-cache");
        var singleProjectClosure = candidateNames.Count <= 1;

        var rewrittenSources = new Dictionary<string, string>(PathComparer);
        var manifests = new List<ModuleCoverageManifest>();
        var anyInstrumented = false;

        try
        {
            foreach (var dllPath in Directory.EnumerateFiles(trimmedOutputDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                var dllName = Path.GetFileName(dllPath);
                if (!candidateNames.Contains(dllName))
                {
                    continue;
                }

                var instrResult = AssemblyCoverageInstrumenter.InstrumentOrGetCached(
                    dllPath,
                    effectiveCacheDir,
                    resolvedRuntime,
                    [trimmedOutputDir],
                    solutionDirectory,
                    includeAllWatchedSources: singleProjectClosure,
                    excludedSourceDirectories: testProjectDirectories);

                if (instrResult.Outcome == AssemblyInstrumentationOutcome.Unsupported)
                {
                    return ShadowStageResult.Unsupported(
                        instrResult.UnsupportedReason ?? $"'{dllName}' cannot be shadow-instrumented.");
                }

                if (instrResult.Manifest is { } manifest && (manifest.Points.Count > 0 || manifest.Branches.Count > 0))
                {
                    manifests.Add(manifest);
                }

                if (instrResult.Outcome == AssemblyInstrumentationOutcome.Instrumented
                    && instrResult.InstrumentedAssemblyPath is { } rewrittenDll)
                {
                    anyInstrumented = true;
                    rewrittenSources[dllName] = rewrittenDll;
                    if (instrResult.InstrumentedPdbPath is { } rewrittenPdb && File.Exists(rewrittenPdb))
                    {
                        rewrittenSources[Path.ChangeExtension(dllName, ".pdb")] = rewrittenPdb;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ShadowStageResult.Unsupported($"Shadow instrumentation failed: {ex.Message}");
        }

        if (!anyInstrumented)
        {
            return ShadowStageResult.Unsupported("No instrumentable managed assemblies or test methods were found.");
        }

        var pool = _slotPools.GetOrAdd(trimmedOutputDir, static _ => new SlotPool());
        var slot = pool.Acquire();
        var released = false;
        try
        {
            var shadowDir = Path.Combine(parentDir, $"{SourceFingerprinter.ShadowOutputPrefix}-{leafName}-{slot}");
            var runtimeAsmName = AssemblyName.GetAssemblyName(resolvedRuntime);
            SyncShadowDirectory(fullTarget, trimmedOutputDir, shadowDir, rewrittenSources, resolvedRuntime, runtimeAsmName.Version ?? new Version(1, 0, 0, 0));

            var relativeTarget = Path.GetRelativePath(trimmedOutputDir, fullTarget);
            var shadowTarget = Path.Combine(shadowDir, relativeTarget);
            var lease = new SlotLease(pool, slot);
            released = true;
            return ShadowStageResult.Supported(shadowTarget, manifests, lease);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ShadowStageResult.Unsupported($"Shadow staging failed: {ex.Message}");
        }
        finally
        {
            if (!released)
            {
                pool.Release(slot);
            }
        }
    }

    private static void SyncShadowDirectory(
        string realTarget,
        string realOutputDir,
        string shadowDir,
        Dictionary<string, string> rewrittenTopLevelSources,
        string runtimeAssemblyPath,
        Version runtimeVersion)
    {
        _ = Directory.CreateDirectory(shadowDir);
        var expectedRelativeFiles = new HashSet<string>(PathComparer);

        var pendingDirs = new Stack<string>();
        pendingDirs.Push(realOutputDir);
        while (pendingDirs.TryPop(out var currentDir))
        {
            var relativeDir = Path.GetRelativePath(realOutputDir, currentDir);
            var isTopLevel = relativeDir == ".";
            var targetSubDir = isTopLevel ? shadowDir : Path.Combine(shadowDir, relativeDir);
            if (!isTopLevel)
            {
                _ = Directory.CreateDirectory(targetSubDir);
            }

            foreach (var sourceFile in Directory.EnumerateFiles(currentDir))
            {
                var fileName = Path.GetFileName(sourceFile);
                var relativeFile = isTopLevel ? fileName : Path.Combine(relativeDir, fileName);
                _ = expectedRelativeFiles.Add(relativeFile);
                var shadowFile = Path.Combine(shadowDir, relativeFile);

                if (isTopLevel && rewrittenTopLevelSources.TryGetValue(fileName, out var rewrittenSource))
                {
                    CopyIfChanged(rewrittenSource, shadowFile);
                }
                else if (isTopLevel && fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
                {
                    PatchDepsJsonIfChanged(sourceFile, shadowFile, runtimeVersion);
                }
                else if (isTopLevel && fileName.Equals(RuntimeAssemblyFileName, StringComparison.OrdinalIgnoreCase))
                {
                    CopyIfChanged(runtimeAssemblyPath, shadowFile);
                }
                else if (HardlinkableExtensions.Contains(Path.GetExtension(fileName)))
                {
                    HardlinkOrCopyIfChanged(sourceFile, shadowFile);
                }
                else
                {
                    CopyIfChanged(sourceFile, shadowFile);
                }
            }

            foreach (var childDir in Directory.EnumerateDirectories(currentDir))
            {
                var childName = Path.GetFileName(childDir);
                if (!SourceFingerprinter.IsExcludedComponent(childName)
                    || childName is "bin" or "obj" or "TestResults" or "node_modules")
                {
                    if (!childName.StartsWith(SourceFingerprinter.ShadowOutputPrefix, StringComparison.Ordinal))
                    {
                        pendingDirs.Push(childDir);
                    }
                }
            }
        }

        // Copy rewritten top-level files not present in realOutputDir (e.g. standalone PDBs emitted for embedded-PDB assemblies).
        foreach (var (fileName, rewrittenSource) in rewrittenTopLevelSources)
        {
            if (expectedRelativeFiles.Add(fileName))
            {
                CopyIfChanged(rewrittenSource, Path.Combine(shadowDir, fileName));
            }
        }

        _ = expectedRelativeFiles.Add(RuntimeAssemblyFileName);
        CopyIfChanged(runtimeAssemblyPath, Path.Combine(shadowDir, RuntimeAssemblyFileName));

        if (File.Exists(Path.Combine(realOutputDir, "xunit.v3.core.dll")))
        {
            PreserveXunitAssemblyId(realTarget, shadowDir, expectedRelativeFiles);
        }

        PruneStaleEntries(shadowDir, shadowDir, expectedRelativeFiles);
    }

    private static void PreserveXunitAssemblyId(string realTarget, string shadowDir, HashSet<string> expectedRelativeFiles)
    {
        var assemblyPath = Path.ChangeExtension(realTarget, ".dll");
        var fileName = Path.GetFileName(Path.ChangeExtension(assemblyPath, ".uniqueid"));
        var idPath = Path.Combine(shadowDir, fileName);
        if (expectedRelativeFiles.Contains(fileName) && File.ReadLines(idPath).Any(line => !string.IsNullOrWhiteSpace(line)))
        {
            return;
        }

        // xUnit v3 supports a .uniqueid override. The default assembly ID hashes
        // the assembly path and empty config path, each followed by a NUL byte.
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(assemblyPath + "\0\0")));
        _ = expectedRelativeFiles.Add(fileName);
        if (!File.Exists(idPath) || File.ReadAllText(idPath) != id)
        {
            File.WriteAllText(idPath, id);
        }
    }

    private static void CopyIfChanged(string sourcePath, string destinationPath)
    {
        var srcInfo = new FileInfo(sourcePath);
        var dstInfo = new FileInfo(destinationPath);
        if (dstInfo.Exists
            && dstInfo.Length == srcInfo.Length
            && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
        {
            return;
        }

        if (dstInfo.Exists)
        {
            // Unlink before writing in case destinationPath was previously a hardlink.
            File.Delete(destinationPath);
        }

        File.Copy(sourcePath, destinationPath, overwrite: true);
        CopyPermissionsIfUnix(sourcePath, destinationPath);
        File.SetLastWriteTimeUtc(destinationPath, srcInfo.LastWriteTimeUtc);
    }

    private static void HardlinkOrCopyIfChanged(string sourcePath, string destinationPath)
    {
        var srcInfo = new FileInfo(sourcePath);
        var dstInfo = new FileInfo(destinationPath);
        if (dstInfo.Exists
            && dstInfo.Length == srcInfo.Length
            && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
        {
            return;
        }

        if (dstInfo.Exists)
        {
            File.Delete(destinationPath);
        }

        try
        {
            _ = File.CreateHardLink(destinationPath, sourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException)
        {
            File.Copy(sourcePath, destinationPath, overwrite: true);
            CopyPermissionsIfUnix(sourcePath, destinationPath);
            File.SetLastWriteTimeUtc(destinationPath, srcInfo.LastWriteTimeUtc);
        }
    }

    private static void CopyPermissionsIfUnix(string sourcePath, string destinationPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(destinationPath, File.GetUnixFileMode(sourcePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Best effort on filesystems without POSIX mode support.
            }
        }
    }

    internal static void PatchDepsJsonIfChanged(string sourceDepsPath, string shadowDepsPath, Version runtimeVersion)
    {
        var srcInfo = new FileInfo(sourceDepsPath);
        var dstInfo = new FileInfo(shadowDepsPath);
        if (dstInfo.Exists && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
        {
            return;
        }

        var rawJson = File.ReadAllText(sourceDepsPath);
        var patchedJson = InjectCoverageRuntimeIntoDepsJson(rawJson, runtimeVersion);
        if (dstInfo.Exists)
        {
            File.Delete(shadowDepsPath);
        }

        File.WriteAllText(shadowDepsPath, patchedJson);
        File.SetLastWriteTimeUtc(shadowDepsPath, srcInfo.LastWriteTimeUtc);
    }

    internal static string InjectCoverageRuntimeIntoDepsJson(string depsJson, Version runtimeVersion)
    {
        var root = JsonNode.Parse(depsJson) as JsonObject;
        if (root is null)
        {
            return depsJson;
        }

        var versionString = $"{runtimeVersion.Major}.{runtimeVersion.Minor}.{Math.Max(0, runtimeVersion.Build)}";
        var libraryKey = RuntimeLibraryPrefix + versionString;
        var assemblyVersionString = runtimeVersion.ToString();

        if (root["targets"] is JsonObject targets)
        {
            foreach (var (_, targetNode) in targets)
            {
                if (targetNode is not JsonObject targetMap)
                {
                    continue;
                }

                // Remove any stale Piston.CoverageRuntime/<old> entry first.
                foreach (var existingKey in targetMap.Select(kv => kv.Key)
                    .Where(k => k.StartsWith(RuntimeLibraryPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    _ = targetMap.Remove(existingKey);
                }

                targetMap[libraryKey] = new JsonObject
                {
                    ["runtime"] = new JsonObject
                    {
                        [RuntimeAssemblyFileName] = new JsonObject
                        {
                            ["assemblyVersion"] = assemblyVersionString,
                            ["fileVersion"] = assemblyVersionString,
                        },
                    },
                };
            }
        }

        if (root["libraries"] is JsonObject libraries)
        {
            foreach (var existingKey in libraries.Select(kv => kv.Key)
                .Where(k => k.StartsWith(RuntimeLibraryPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList())
            {
                _ = libraries.Remove(existingKey);
            }

            libraries[libraryKey] = new JsonObject
            {
                ["type"] = "project",
                ["serviceable"] = false,
                ["sha512"] = string.Empty,
            };
        }

        return root.ToJsonString();
    }

    private static void PruneStaleEntries(string shadowRoot, string currentDir, HashSet<string> expectedRelativeFiles)
    {
        foreach (var file in Directory.EnumerateFiles(currentDir))
        {
            var relative = Path.GetRelativePath(shadowRoot, file);
            if (!expectedRelativeFiles.Contains(relative))
            {
                try { File.Delete(file); } catch (IOException) { }
            }
        }

        foreach (var subDir in Directory.EnumerateDirectories(currentDir))
        {
            PruneStaleEntries(shadowRoot, subDir, expectedRelativeFiles);
            try
            {
                if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                {
                    Directory.Delete(subDir, recursive: false);
                }
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    private sealed class SlotPool
    {
        private readonly Lock _gate = new();
        private readonly SortedSet<int> _available = [];
        private int _nextSlot;

        public int Acquire()
        {
            lock (_gate)
            {
                if (_available.Count > 0)
                {
                    var min = _available.Min;
                    _ = _available.Remove(min);
                    return min;
                }

                return _nextSlot++;
            }
        }

        public void Release(int slot)
        {
            lock (_gate)
            {
                _ = _available.Add(slot);
            }
        }
    }

    private sealed class SlotLease(SlotPool pool, int slot) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                pool.Release(slot);
            }
        }
    }
}
