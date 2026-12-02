// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;
using Piston.Engine.Execution;
using Piston.Engine.Services;

namespace Piston.Engine.Impact;

internal sealed class MsBuildSolutionGraph : ISolutionGraph
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly List<string> _allProjects;
    private readonly List<string> _testProjects;
    // Multi-targeted projects have an outer node plus one inner node per target framework,
    // all sharing a path; each can carry framework-specific references.
    private readonly Dictionary<string, List<ProjectGraphNode>> _nodesByPath;
    private readonly Dictionary<string, IReadOnlyList<string>> _sourceFilesByProject;
    private readonly Dictionary<string, bool> _mtpProjects;
    private readonly Dictionary<string, string> _mtpOutputPaths;
    private readonly HashSet<string> _multiTargetedProjects;
    private readonly Dictionary<string, TestProjectFacts> _testProjectFacts;
    private readonly string _solutionPath;
    private readonly ConcurrentBag<Project> _evaluated = [];
    private readonly Lazy<SourceInputScope> _sourceScope;

    // Sorted list of (projectDirectory, projectPath) for directory-based ownership lookup
    private readonly List<(string Directory, string ProjectPath)> _sortedProjectDirs;

    public IReadOnlyList<string> AllProjectPaths => _allProjects;
    public IReadOnlyList<string> TestProjectPaths => _testProjects;
    public string? VerificationCoverageIssue => VerificationInputCoverage.FindIssue(_solutionPath, _evaluated);
    public SourceInputScope SourceScope => _sourceScope.Value;


    public MsBuildSolutionGraph(string solutionPath)
    {
        solutionPath = PathNormalizer.GetFullPath(solutionPath);
        // MsBuildLocatorGuard.EnsureRegistered() MUST have been called before this
        // constructor is executed (i.e. before this class's assembly is JIT-loaded).
        // The caller (PistonEngine or test setup) is responsible for doing so.

        using var collection = new ProjectCollection();

        _solutionPath = solutionPath;
        var graph = new ProjectGraph([new ProjectGraphEntryPoint(solutionPath)], collection,
            (path, properties, projectCollection) =>
            {
                var project = new Project(path, properties, null, projectCollection);
                _evaluated.Add(project);
                return project.CreateProjectInstance();
            }, CancellationToken.None);

        _allProjects = [];
        _sourceScope = new Lazy<SourceInputScope>(() => SourceInputScope.ForProjects(_solutionPath, _allProjects,
            VerificationInputCoverage.Collect(_solutionPath, _evaluated).Inputs));
        _testProjects = [];
        _nodesByPath = new Dictionary<string, List<ProjectGraphNode>>(PathComparer);
        _sourceFilesByProject = new Dictionary<string, IReadOnlyList<string>>(PathComparer);
        _mtpProjects = new Dictionary<string, bool>(PathComparer);
        _mtpOutputPaths = new Dictionary<string, string>(PathComparer);
        _multiTargetedProjects = new HashSet<string>(PathComparer);
        _testProjectFacts = new Dictionary<string, TestProjectFacts>(PathComparer);
        _sortedProjectDirs = [];
        var knownTestProjects = new HashSet<string>(PathComparer);

        var log = DiagnosticLog.Instance;
        log?.Write("SolutionGraph", $"Loading solution: {solutionPath}");
        log?.Write("SolutionGraph", $"ProjectNodes count: {graph.ProjectNodes.Count}");

        foreach (var node in graph.ProjectNodes)
        {
            var projectPath = PathNormalizer.GetFullPath(node.ProjectInstance.FullPath);
            bool isNewProject;
            if (!_nodesByPath.TryGetValue(projectPath, out var nodes))
            {
                isNewProject = true;
                _allProjects.Add(projectPath);
                _nodesByPath[projectPath] = nodes = [];
            }
            else
            {
                isNewProject = false;
            }

            nodes.Add(node);

            var assetsFile = node.ProjectInstance.GetPropertyValue("ProjectAssetsFile");
            if (!string.IsNullOrEmpty(assetsFile) && !File.Exists(assetsFile))
            {
                EvaluatedBeforeRestore = true;
            }

            var isTest = IsTestProjectNode(node);
            var isMtp = IsMtpProjectNode(node);

            // Determine if this is a test project.
            // MTP v2 projects are implicitly test projects — they may lack
            // <IsTestProject>true</IsTestProject> or Microsoft.NET.Test.Sdk.
            if ((isTest || isMtp) && knownTestProjects.Add(projectPath))
            {
                _testProjects.Add(projectPath);
            }

            // Determine if this is an MTP v2 project
            if (isMtp)
            {
                _mtpProjects[projectPath] = true;
                var targetPath = node.ProjectInstance.GetPropertyValue("TargetPath");
                if (!string.IsNullOrEmpty(targetPath))
                {
                    _mtpOutputPaths[projectPath] = PathNormalizer.GetFullPath(targetPath);
                }
            }

            var targetFrameworks = node.ProjectInstance.GetPropertyValue("TargetFrameworks")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            if (targetFrameworks > 1)
            {
                _ = _multiTargetedProjects.Add(projectPath);
            }

            log?.Write("SolutionGraph",
                $"  Project: {Path.GetFileName(projectPath)} | " +
                $"isTest={isTest} | isMtp={isMtp}" +
                (isMtp && _mtpOutputPaths.TryGetValue(projectPath, out var mtpOut) ? $" | mtpOutput={mtpOut}" : ""));

            if (isNewProject)
            {
                // Cache source files (.cs) for this project (excluding bin/obj)
                var projectDir = Path.GetDirectoryName(projectPath) is { } directory
                    ? PathNormalizer.GetFullPath(directory) : string.Empty;
                var sourceFiles = new List<string>();
                if (Directory.Exists(projectDir))
                {
                    foreach (var csFile in Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories))
                    {
                        if (!IsInBinOrObj(csFile))
                        {
                            sourceFiles.Add(PathNormalizer.GetFullPath(csFile));
                        }
                    }
                }
                _sourceFilesByProject[projectPath] = sourceFiles;

                // Track directory for ownership lookup
                if (!string.IsNullOrEmpty(projectDir))
                {
                    _sortedProjectDirs.Add((projectDir, projectPath));
                }
            }
        }

        foreach (var projectPath in _testProjects.Distinct(PathComparer))
        {
            var nodes = _nodesByPath[projectPath];
            var (runSettingsPath, hasUnsupportedVsTest) = EvaluateVsTestSettings(projectPath, nodes);
            _testProjectFacts[projectPath] = new TestProjectFacts(
                nodes.Select(n => n.ProjectInstance.GetPropertyValue("OutputType"))
                    .FirstOrDefault(output => !string.IsNullOrEmpty(output)) ?? "",
                nodes.Any(IsMtpProjectNode),
                nodes.SelectMany(n => n.ProjectInstance.GetItems("PackageReference"))
                    .Select(item => item.EvaluatedInclude)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                runSettingsPath,
                hasUnsupportedVsTest);
        }

        // Sort by directory length descending (longest first) so we match most-specific first
        _sortedProjectDirs.Sort((a, b) =>
            b.Directory.Length.CompareTo(a.Directory.Length));

        log?.Write("SolutionGraph",
            $"Graph loaded: {_allProjects.Count} projects, " +
            $"{_testProjects.Count} test, {_mtpProjects.Count} MTP" +
            (EvaluatedBeforeRestore ? " (some projects not yet restored)" : ""));
    }

    public string? FindOwningProject(string filePath)
    {
        var normalizedFile = PathNormalizer.GetFullPath(filePath);

        foreach (var (dir, projPath) in _sortedProjectDirs)
        {
            if (normalizedFile.StartsWith(dir + Path.DirectorySeparatorChar, PathComparison)
                || normalizedFile.StartsWith(dir + Path.AltDirectorySeparatorChar, PathComparison)
                || string.Equals(normalizedFile, projPath, PathComparison))
            {
                return projPath;
            }
        }

        return null;
    }

    public IReadOnlySet<string> GetTransitiveDependents(string projectPath) =>
        Collect(projectPath, static node => node.ReferencingProjects);

    public IReadOnlySet<string> GetTransitiveDependencies(string projectPath) =>
        Collect(projectPath, static node => node.ProjectReferences);

    public (SourceInputScope? Scope, string? Issue) GetProjectClosureScope(string projectPath)
    {
        var project = PathNormalizer.GetFullPath(projectPath);
        if (!_nodesByPath.ContainsKey(project))
        {
            return (null, $"Project '{projectPath}' is not in the solution graph.");
        }

        if (EvaluatedBeforeRestore)
        {
            return (null, "The solution graph was evaluated before restore.");
        }

        var closure = GetTransitiveDependencies(project).ToHashSet(PathComparer);
        _ = closure.Add(project);
        var evaluated = _evaluated.Where(item => closure.Contains(PathNormalizer.GetFullPath(item.FullPath)));
        var (issue, inputs) = VerificationInputCoverage.Collect(_solutionPath, evaluated);
        var globalInputs = _allProjects.Concat(SourceScope.DeclaredInputs.Where(SourceInputScope.IsGlobalBuildInput));
        return issue is not null
            ? (null, issue)
            : (SourceInputScope.ForProjectClosure(_solutionPath, closure, inputs.Concat(globalInputs)), null);
    }

    public IReadOnlyList<string> GetSourceFiles(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        return _sourceFilesByProject.TryGetValue(normalized, out var files) ? files : [];
    }

    public bool EvaluatedBeforeRestore { get; }

    public bool IsTestProject(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        return _testProjects.Contains(normalized, PathComparer);
    }

    public bool IsMtpProject(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        return _mtpProjects.ContainsKey(normalized);
    }

    public string? GetMtpOutputPath(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        return _mtpOutputPaths.TryGetValue(normalized, out var p) ? p : null;
    }

    public bool IsMultiTargeted(string projectPath) =>
        _multiTargetedProjects.Contains(PathNormalizer.GetFullPath(projectPath));

    public int GetTargetFrameworkCount(string projectPath) => GetTargetFrameworks(projectPath).Count;

    private IReadOnlyList<string> GetTargetFrameworks(string projectPath)
    {
        if (!_nodesByPath.TryGetValue(PathNormalizer.GetFullPath(projectPath), out var nodes))
        {
            return [];
        }

        var frameworks = nodes.SelectMany(node => node.ProjectInstance.GetPropertyValue("TargetFrameworks")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return frameworks.Count > 0 ? frameworks
            : [.. nodes.Select(node => node.ProjectInstance.GetPropertyValue("TargetFramework"))
                .Where(framework => !string.IsNullOrWhiteSpace(framework))
                .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public IReadOnlyList<(string Framework, string OutputPath)> GetMtpTargetOutputs(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        if (!_multiTargetedProjects.Contains(normalized))
        {
            return [];
        }

        if (!_nodesByPath.TryGetValue(normalized, out var nodes))
        {
            return [];
        }

        var frameworks = GetTargetFrameworks(normalized);
        var outputs = new List<(string Framework, string OutputPath)>();
        foreach (var framework in frameworks)
        {
            var paths = nodes
                .Where(node => IsMtpProjectNode(node)
                    && string.Equals(node.ProjectInstance.GetPropertyValue("TargetFramework"), framework, StringComparison.OrdinalIgnoreCase))
                .Select(node => node.ProjectInstance.GetPropertyValue("TargetPath"))
                .Where(path => !string.IsNullOrEmpty(path))
                .Select(PathNormalizer.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (paths.Count != 1)
            {
                return [];
            }

            outputs.Add((framework, paths[0]));
        }

        return frameworks.Count > 1 && outputs.Select(output => output.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == frameworks.Count
            ? outputs
            : [];
    }

    public IReadOnlyList<(string Framework, string OutputPath)> GetTestTargetOutputs(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        if (!_testProjects.Contains(normalized, PathComparer) || !_nodesByPath.TryGetValue(normalized, out var nodes))
        {
            return [];
        }

        var frameworks = GetTargetFrameworks(normalized);
        if (frameworks.Count == 0)
        {
            var singlePaths = nodes
                .Select(node => node.ProjectInstance.GetPropertyValue("TargetPath"))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(PathNormalizer.GetFullPath)
                .Distinct(PathComparer)
                .ToList();
            return singlePaths.Count == 1 ? [("", singlePaths[0])] : [];
        }

        var outputs = new List<(string Framework, string OutputPath)>(frameworks.Count);
        foreach (var framework in frameworks)
        {
            var paths = nodes
                .Where(node => string.Equals(
                    node.ProjectInstance.GetPropertyValue("TargetFramework"), framework, StringComparison.OrdinalIgnoreCase))
                .Select(node => node.ProjectInstance.GetPropertyValue("TargetPath"))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(PathNormalizer.GetFullPath)
                .Distinct(PathComparer)
                .ToList();
            if (paths.Count != 1)
            {
                return [];
            }

            outputs.Add((framework, paths[0]));
        }

        return outputs.Select(output => output.OutputPath).Distinct(PathComparer).Count() == frameworks.Count
            ? outputs
            : [];
    }

    public IReadOnlySet<string> GetClosureAssemblyNames(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        if (!_nodesByPath.ContainsKey(normalized))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var closure = GetTransitiveDependencies(normalized).ToHashSet(PathComparer);
        _ = closure.Add(normalized);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in closure)
        {
            if (!_nodesByPath.TryGetValue(path, out var nodes))
            {
                continue;
            }

            foreach (var node in nodes)
            {
                var targetFileName = Path.GetFileName(node.ProjectInstance.GetPropertyValue("TargetPath"));
                if (!string.IsNullOrWhiteSpace(targetFileName) && !IsInfrastructureRuntimeAssembly(targetFileName))
                {
                    _ = names.Add(targetFileName);
                }
            }
        }

        return names;
    }

    private static bool IsInfrastructureRuntimeAssembly(string fileName) =>
        fileName.Equals("Piston.CoverageRuntime.dll", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("Piston.LiveCollector.dll", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<string> GetOutputDirectories(string projectPath)
    {
        var normalized = PathNormalizer.GetFullPath(projectPath);
        if (!_nodesByPath.TryGetValue(normalized, out var nodes))
        {
            return [];
        }

        var frameworks = GetTargetFrameworks(normalized);
        if (frameworks.Count == 0)
        {
            var directories = nodes
                .Select(node => node.ProjectInstance.GetPropertyValue("TargetPath"))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.GetDirectoryName(PathNormalizer.GetFullPath(path)))
                .Where(dir => !string.IsNullOrEmpty(dir))
                .Select(dir => dir!)
                .Distinct(PathComparer)
                .ToList();
            return directories.Count == 1 ? directories : [];
        }

        var result = new List<string>();
        foreach (var framework in frameworks)
        {
            var dirs = nodes
                .Where(node => string.Equals(
                    node.ProjectInstance.GetPropertyValue("TargetFramework"), framework, StringComparison.OrdinalIgnoreCase))
                .Select(node => node.ProjectInstance.GetPropertyValue("TargetPath"))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.GetDirectoryName(PathNormalizer.GetFullPath(path)))
                .Where(dir => !string.IsNullOrEmpty(dir))
                .Select(dir => dir!)
                .Distinct(PathComparer)
                .ToList();
            if (dirs.Count != 1)
            {
                return [];
            }

            result.Add(dirs[0]);
        }

        return [.. result.Distinct(PathComparer)];
    }

    public TestProjectFacts? GetTestProjectFacts(string projectPath) =>
        _testProjectFacts.GetValueOrDefault(PathNormalizer.GetFullPath(projectPath));

    private static (string? RunSettingsPath, bool HasUnsupportedProperties) EvaluateVsTestSettings(
        string projectPath, IReadOnlyList<ProjectGraphNode> nodes)
    {
        var targetNodes = nodes
            .Where(n => !string.IsNullOrWhiteSpace(n.ProjectInstance.GetPropertyValue("TargetFramework")))
            .ToList();
        if (targetNodes.Count == 0)
        {
            targetNodes = [.. nodes];
        }

        var projectDir = Path.GetDirectoryName(projectPath) ?? string.Empty;
        string? resolvedSettings = null;
        var hasAnySettings = false;
        var hasAnyMissingSettings = false;

        foreach (var node in targetNodes)
        {
            var instance = node.ProjectInstance;
            if (!string.IsNullOrWhiteSpace(instance.GetPropertyValue("VSTestCLIRunSettings"))
                || !string.IsNullOrWhiteSpace(instance.GetPropertyValue("VSTestTestAdapterPath"))
                || !string.IsNullOrWhiteSpace(instance.GetPropertyValue("VSTestRunSettings"))
                || !string.IsNullOrWhiteSpace(instance.GetPropertyValue("VSTestCollect")))
            {
                return (null, true);
            }

            var rawSettings = instance.GetPropertyValue("VSTestSetting");
            if (string.IsNullOrWhiteSpace(rawSettings))
            {
                rawSettings = instance.GetPropertyValue("RunSettingsFilePath");
            }

            if (string.IsNullOrWhiteSpace(rawSettings))
            {
                hasAnyMissingSettings = true;
                continue;
            }

            var trimmed = rawSettings.Trim();
            var fullPath = PathNormalizer.GetFullPath(
                Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(projectDir, trimmed));
            if (!File.Exists(fullPath))
            {
                return (null, true);
            }

            if (!hasAnySettings)
            {
                resolvedSettings = fullPath;
                hasAnySettings = true;
            }
            else if (!PathComparer.Equals(resolvedSettings, fullPath))
            {
                return (null, true);
            }
        }

        return hasAnySettings && hasAnyMissingSettings
            ? (null, true)
            : (resolvedSettings, false);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static bool IsTestProjectNode(ProjectGraphNode node)
    {
        // Check <IsTestProject>true</IsTestProject> property
        var isTestProp = node.ProjectInstance.GetPropertyValue("IsTestProject");
        if (string.Equals(isTestProp, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Heuristic: references Microsoft.NET.Test.Sdk
        foreach (var item in node.ProjectInstance.GetItems("PackageReference"))
        {
            if (string.Equals(item.EvaluatedInclude, "Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMtpProjectNode(ProjectGraphNode node)
    {
        // Check explicit MSBuild properties set by MTP-enabled test frameworks
        var props = new[]
        {
            "IsTestingPlatformApplication",
            "EnableMSTestRunner",
            "UseMicrosoftTestingPlatformRunner",
            "EnableNUnitRunner",
        };

        foreach (var prop in props)
        {
            if (string.Equals(node.ProjectInstance.GetPropertyValue(prop), "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Heuristic: direct reference to Microsoft.Testing.Platform package
        foreach (var item in node.ProjectInstance.GetItems("PackageReference"))
        {
            if (string.Equals(item.EvaluatedInclude, "Microsoft.Testing.Platform", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private HashSet<string> Collect(
        string projectPath, Func<ProjectGraphNode, IEnumerable<ProjectGraphNode>> edges)
    {
        var start = PathNormalizer.GetFullPath(projectPath);
        var result = new HashSet<string>(PathComparer);
        if (!_nodesByPath.TryGetValue(start, out var startNodes))
        {
            return result;
        }

        // Visit by node identity so every inner build of a multi-targeted project is walked;
        // dedupe by path only in the result.
        var visited = new HashSet<ProjectGraphNode>(startNodes);
        var pending = new Stack<ProjectGraphNode>(startNodes);
        while (pending.TryPop(out var node))
        {
            foreach (var next in edges(node))
            {
                if (!visited.Add(next))
                {
                    continue;
                }

                var path = PathNormalizer.GetFullPath(next.ProjectInstance.FullPath);
                if (!string.Equals(path, start, PathComparison))
                {
                    _ = result.Add(path);
                }

                pending.Push(next);
            }
        }

        return result;
    }

    private static bool IsInBinOrObj(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.Ordinal)
            || normalized.Contains("/obj/", StringComparison.Ordinal)
            || normalized.Contains("/" + SourceFingerprinter.ShadowOutputPrefix, StringComparison.Ordinal);
    }
}
