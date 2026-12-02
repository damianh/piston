// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using Piston.Engine.Execution;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;

namespace Piston.Engine.Coverage;

/// <summary>How a project's coverage collector interacts with its build output directory during backfill.</summary>
internal enum BackfillIsolationMode
{
    /// <summary>Output directories are unknown or unsafe; must run exclusively against all other backfill work.</summary>
    Unknown,

    /// <summary>Collector may instrument binaries on disk; serialize per isolated output root.</summary>
    Static,

    /// <summary>Collector instruments in memory only (no on-disk writes); concurrent units of the same project are safe.</summary>
    Dynamic,
}

/// <summary>Per-project coverage isolation characteristics resolved before planning backfill concurrency.</summary>
internal sealed record BackfillProjectIsolation(
    BackfillIsolationMode Mode,
    IReadOnlyList<string> OutputDirectories);

/// <summary>Resolved scheduling rules for one test project in a backfill pass.</summary>
internal sealed record BackfillProjectSchedule(
    bool AllowConcurrentProjectExecution,
    string? OutputGroup,
    ResourceMode? UnknownOutputBarrier);

/// <summary>Resolved concurrency and per-project isolation plan for a backfill pass.</summary>
internal sealed record BackfillIsolationPlan(
    IReadOnlyDictionary<string, BackfillProjectSchedule> Projects,
    int ConcurrencyLimit,
    IReadOnlyList<string> Diagnostics)
{
    public bool HasUnknownProjects =>
        Projects.Values.Any(project => project.UnknownOutputBarrier == ResourceMode.Exclusive);
}

/// <summary>
/// Classifies test projects by whether their coverage collector modifies binaries on disk (static instrumentation)
/// or instruments in memory only (dynamic CLR profiler), and builds a partial-isolation schedule so one static or
/// unknown-output project never collapses unrelated projects to serial execution.
/// </summary>
internal static class BackfillInstrumentation
{
    private static readonly JsonDocumentOptions TestConfigJsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>
    /// Classifies <paramref name="projectPath"/> from its solution graph outputs and MTP coverage extension.
    /// On Windows, Microsoft.Testing.Extensions.CodeCoverage uses dynamic in-memory CLR profiling by default
    /// unless a <c>testconfig.json</c> enables static instrumentation. Non-Windows platforms and VSTest
    /// (<c>coverlet.collector</c>) default to static on-disk instrumentation.
    /// </summary>
    public static BackfillProjectIsolation Classify(
        string projectPath, IImpactAnalyzer analyzer, bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        if (windows && TryGetDynamicMtpOutputs(projectPath, analyzer, out var dynamicDirs))
        {
            return new BackfillProjectIsolation(BackfillIsolationMode.Dynamic, dynamicDirs);
        }

        var outputs = analyzer.GetOutputDirectories(projectPath);
        return outputs.Count > 0
            ? new BackfillProjectIsolation(BackfillIsolationMode.Static, outputs)
            : new BackfillProjectIsolation(BackfillIsolationMode.Unknown, []);
    }

    /// <summary>
    /// Checks whether any <c>testconfig.json</c> or <c>*.testconfig.json</c> in <paramref name="outputDirectory"/>
    /// enables static managed or native instrumentation. Returns <see langword="true"/> conservatively if a config
    /// file exists and cannot be read or parsed.
    /// </summary>
    internal static bool HasStaticInstrumentationEnabled(string outputDirectory)
    {
        try
        {
            if (!Directory.Exists(outputDirectory))
            {
                return false;
            }

            foreach (var file in Directory.EnumerateFiles(outputDirectory, "*testconfig.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (!name.Equals("testconfig.json", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".testconfig.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ConfigEnablesStaticInstrumentation(file))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Computes per-project backfill scheduling claims and concurrency cap without all-or-nothing collapse.
    /// </summary>
    public static BackfillIsolationPlan Plan(
        IReadOnlyList<string> projects,
        Func<string, BackfillProjectIsolation> classify,
        int requestedConcurrency,
        CancellationToken ct = default)
    {
        var distinctProjects = projects.Distinct(StringComparer.Ordinal).ToList();
        var maxConcurrency = Math.Max(1, requestedConcurrency);
        var diagnostics = new List<string>();
        var raw = new Dictionary<string, (BackfillIsolationMode Mode, IReadOnlyList<string> CanonicalDirs)>(StringComparer.Ordinal);

        foreach (var project in distinctProjects)
        {
            var info = classify(project);
            if (info.Mode == BackfillIsolationMode.Unknown || info.OutputDirectories.Count == 0)
            {
                raw[project] = (BackfillIsolationMode.Unknown, []);
                continue;
            }

            var canonical = new List<string>(info.OutputDirectories.Count);
            var ok = true;
            foreach (var dir in info.OutputDirectories)
            {
                if (string.IsNullOrEmpty(dir))
                {
                    ok = false;
                    break;
                }

                try
                {
                    canonical.Add(WorktreeIdentity.CanonicalizePath(dir));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExecutionCoordinationException)
                {
                    diagnostics.Add($"Cannot identify output for {project}; isolating exclusively: {ex.Message}");
                    ok = false;
                    break;
                }
            }

            raw[project] = ok && canonical.Count > 0
                ? (info.Mode, [.. canonical.Distinct(StringComparer.Ordinal)])
                : (BackfillIsolationMode.Unknown, []);
        }

        // Collapse overlapping or nested known directories into minimal parent roots.
        var allKnownDirs = raw.Values
            .Where(entry => entry.Mode != BackfillIsolationMode.Unknown)
            .SelectMany(entry => entry.CanonicalDirs)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path.Length)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToList();

        var roots = new List<string>();
        var rootByDir = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dir in allKnownDirs)
        {
            var root = roots.FirstOrDefault(candidate => IsSameOrParentDirectory(candidate, dir));
            if (root is null)
            {
                roots.Add(dir);
                root = dir;
            }

            rootByDir[dir] = root;
        }

        var staticRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in raw.Values)
        {
            if (entry.Mode == BackfillIsolationMode.Static)
            {
                foreach (var dir in entry.CanonicalDirs)
                {
                    _ = staticRoots.Add(rootByDir[dir]);
                }
            }
        }

        // Only static collectors mutate binaries on disk; verify that static roots have no hardlinks,
        // reparse points, or shared physical directory identities with any other known output root
        // (including dynamic roots accessed through path aliases such as Windows 8.3 short paths).
        var unsafeRoots = new HashSet<string>(StringComparer.Ordinal);
        if (staticRoots.Count > 0 && maxConcurrency > 1 && distinctProjects.Count > 1)
        {
            var staticOwnersByIdentity = new Dictionary<(uint Device, uint DevicePart, ulong Id), string>();
            var candidateStaticRoots = new List<string>();
            foreach (var root in staticRoots.Order(StringComparer.Ordinal))
            {
                var identities = new HashSet<(uint Device, uint DevicePart, ulong Id)>();
                if (!CoverageOutputIsolation.TryCollectDirectoryIdentities(
                    root, checkFileLinkCounts: true, identities, out var reason, ct))
                {
                    _ = unsafeRoots.Add(root);
                    diagnostics.Add($"Cannot isolate static output directory '{root}' ({reason}); running exclusively");
                    continue;
                }

                candidateStaticRoots.Add(root);
                var reportedCollision = false;
                foreach (var identity in identities)
                {
                    if (!staticOwnersByIdentity.TryAdd(identity, root) && !reportedCollision)
                    {
                        var otherRoot = staticOwnersByIdentity[identity];
                        _ = unsafeRoots.Add(otherRoot);
                        _ = unsafeRoots.Add(root);
                        diagnostics.Add(
                            $"Cannot isolate static output directories '{otherRoot}' and '{root}' (shared physical directory); running exclusively");
                        reportedCollision = true;
                    }
                }
            }

            if (candidateStaticRoots.Count > 0)
            {
                foreach (var root in roots.Where(candidate => !staticRoots.Contains(candidate)).Order(StringComparer.Ordinal))
                {
                    var identities = new HashSet<(uint Device, uint DevicePart, ulong Id)>();
                    if (!CoverageOutputIsolation.TryCollectDirectoryIdentities(
                        root, checkFileLinkCounts: false, identities, out var reason, ct))
                    {
                        _ = unsafeRoots.Add(root);
                        diagnostics.Add($"Cannot verify isolation for output directory '{root}' ({reason}); running exclusively");
                        continue;
                    }

                    foreach (var identity in identities)
                    {
                        if (staticOwnersByIdentity.TryGetValue(identity, out var collidingStaticRoot))
                        {
                            _ = unsafeRoots.Add(collidingStaticRoot);
                            _ = unsafeRoots.Add(root);
                            diagnostics.Add(
                                $"Cannot isolate output directories '{collidingStaticRoot}' and '{root}' (shared physical directory); running exclusively");
                            break;
                        }
                    }
                }
            }
        }

        var effectiveModes = new Dictionary<string, (BackfillIsolationMode Mode, string? Group)>(StringComparer.Ordinal);
        foreach (var project in distinctProjects)
        {
            var (mode, dirs) = raw[project];
            if (mode == BackfillIsolationMode.Unknown)
            {
                effectiveModes[project] = (BackfillIsolationMode.Unknown, null);
                continue;
            }

            var projectRoots = dirs.Select(dir => rootByDir[dir]).Distinct(StringComparer.Ordinal).ToList();
            if (projectRoots.Any(unsafeRoots.Contains))
            {
                effectiveModes[project] = (BackfillIsolationMode.Unknown, null);
                continue;
            }

            // A dynamic project sharing a root with a static collector must serialize with that static root.
            if (mode == BackfillIsolationMode.Dynamic && !projectRoots.Any(staticRoots.Contains))
            {
                effectiveModes[project] = (BackfillIsolationMode.Dynamic, null);
                continue;
            }

            // Multi-root static projects (e.g. multi-targeted VSTest) claim a deterministic combined group when
            // isolated, or fall back to Unknown if their roots overlap another static project's roots partially.
            if (projectRoots.Count == 1)
            {
                effectiveModes[project] = (BackfillIsolationMode.Static, projectRoots[0]);
            }
            else
            {
                // Check whether any other static project shares one of these roots; if so, isolate exclusively
                // rather than risking partial overlap across multiple roots.
                var overlapsOther = distinctProjects.Any(other =>
                    other != project
                    && raw[other].Mode != BackfillIsolationMode.Unknown
                    && raw[other].CanonicalDirs.Select(d => rootByDir[d]).Any(projectRoots.Contains));
                effectiveModes[project] = overlapsOther
                    ? (BackfillIsolationMode.Unknown, null)
                    : (BackfillIsolationMode.Static, string.Join('|', projectRoots.Order(StringComparer.Ordinal)));
            }
        }

        var hasUnknown = effectiveModes.Values.Any(entry => entry.Mode == BackfillIsolationMode.Unknown);
        if (hasUnknown && !diagnostics.Any(d => d.Contains("unknown", StringComparison.OrdinalIgnoreCase)
                || d.Contains("isolate", StringComparison.OrdinalIgnoreCase)))
        {
            diagnostics.Add("A test output directory is unknown; isolating unknown-output project(s) exclusively");
        }

        var schedules = new Dictionary<string, BackfillProjectSchedule>(StringComparer.Ordinal);
        foreach (var (project, (mode, group)) in effectiveModes)
        {
            schedules[project] = mode switch
            {
                BackfillIsolationMode.Dynamic => new BackfillProjectSchedule(
                    AllowConcurrentProjectExecution: true,
                    OutputGroup: null,
                    UnknownOutputBarrier: hasUnknown ? ResourceMode.Shared : null),
                BackfillIsolationMode.Static => new BackfillProjectSchedule(
                    AllowConcurrentProjectExecution: false,
                    OutputGroup: group,
                    UnknownOutputBarrier: hasUnknown ? ResourceMode.Shared : null),
                _ => new BackfillProjectSchedule(
                    AllowConcurrentProjectExecution: false,
                    OutputGroup: string.Empty,
                    UnknownOutputBarrier: ResourceMode.Exclusive),
            };
        }

        var hasDynamic = effectiveModes.Values.Any(entry => entry.Mode == BackfillIsolationMode.Dynamic);
        var distinctStaticGroups = effectiveModes.Values
            .Where(entry => entry.Mode == BackfillIsolationMode.Static)
            .Select(entry => entry.Group!)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var concurrencyLimit = hasDynamic
            ? maxConcurrency
            : Math.Min(maxConcurrency, Math.Max(1, distinctStaticGroups));

        return new BackfillIsolationPlan(schedules, concurrencyLimit, diagnostics);
    }

    private static bool TryGetDynamicMtpOutputs(
        string projectPath, IImpactAnalyzer analyzer, out IReadOnlyList<string> directories)
    {
        directories = [];
        if (!analyzer.IsMtpProject(projectPath))
        {
            return false;
        }

        var appPaths = new List<string>();
        if (!analyzer.IsMultiTargeted(projectPath))
        {
            var appPath = analyzer.GetMtpOutputPath(projectPath);
            if (string.IsNullOrEmpty(appPath) || !File.Exists(appPath)
                || !MtpTestExecutionStrategy.HasCoverageExtension(appPath))
            {
                return false;
            }

            appPaths.Add(appPath);
        }
        else
        {
            var targets = analyzer.GetMtpTargetOutputs(projectPath);
            if (targets.Count < 2
                || targets.Any(target => !File.Exists(target.OutputPath)
                    || string.IsNullOrWhiteSpace(target.Framework)
                    || !MtpTestExecutionStrategy.HasCoverageExtension(target.OutputPath))
                || targets.Select(target => target.Framework).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Count
                || targets.Select(target => target.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Count)
            {
                return false;
            }

            appPaths.AddRange(targets.Select(target => target.OutputPath));
        }

        var dirs = new List<string>(appPaths.Count);
        foreach (var appPath in appPaths)
        {
            var dir = Path.GetDirectoryName(appPath);
            if (string.IsNullOrEmpty(dir) || HasStaticInstrumentationEnabled(dir))
            {
                return false;
            }

            dirs.Add(dir);
        }

        directories = [.. dirs.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
        return directories.Count > 0;
    }

    private static bool ConfigEnablesStaticInstrumentation(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var doc = JsonDocument.Parse(stream, TestConfigJsonOptions);
            return ElementEnablesStaticInstrumentation(doc.RootElement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    private static bool ElementEnablesStaticInstrumentation(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if ((property.Name.Equals("EnableStaticManagedInstrumentation", StringComparison.OrdinalIgnoreCase)
                        || property.Name.Equals("EnableStaticNativeInstrumentation", StringComparison.OrdinalIgnoreCase))
                    && TryGetBool(property.Value, out var enabled) && enabled)
                {
                    return true;
                }

                if ((property.Name.Equals("EnableDynamicManagedInstrumentation", StringComparison.OrdinalIgnoreCase)
                        || property.Name.Equals("EnableDynamicNativeInstrumentation", StringComparison.OrdinalIgnoreCase))
                    && TryGetBool(property.Value, out var dynamicEnabled) && !dynamicEnabled)
                {
                    return true;
                }

                if (ElementEnablesStaticInstrumentation(property.Value))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (ElementEnablesStaticInstrumentation(item))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetBool(JsonElement value, out bool result)
    {
        if (value.ValueKind == JsonValueKind.True)
        {
            result = true;
            return true;
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            result = false;
            return true;
        }

        if (value.ValueKind == JsonValueKind.String
            && bool.TryParse(value.GetString(), out var parsed))
        {
            result = parsed;
            return true;
        }

        result = false;
        return false;
    }

    private static bool IsSameOrParentDirectory(string parent, string path) =>
        string.Equals(parent, path, StringComparison.Ordinal)
        || (path.StartsWith(parent, StringComparison.Ordinal)
            && (Path.EndsInDirectorySeparator(parent)
                || path[parent.Length] == Path.DirectorySeparatorChar
                || path[parent.Length] == Path.AltDirectorySeparatorChar));
}
