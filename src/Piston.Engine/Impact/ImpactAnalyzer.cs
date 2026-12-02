// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Coverage;
using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Impact;

internal sealed class ImpactAnalyzer : IImpactAnalyzer
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Func<string, ISolutionGraph> _graphFactory;
    private readonly ICoverageStore? _coverageStore;
    private readonly Func<string, bool>? _hasCompleteProjectCoverage;
    private readonly Func<string?>? _coverageError;
    private readonly Action<string>? _reportCoverageError;
    private readonly Action? _beginCoverageUpdate;
    private readonly Action? _endCoverageUpdate;
    private readonly Func<bool, PistonState.ResultsRead>? _readCoverage;
    private ISolutionGraph? _graph;
    private volatile SourceInputScope? _sourceScope;
    private string? _solutionPath;
    private readonly Lock _graphLock = new();

    public ImpactAnalyzer(Func<string, ISolutionGraph> graphFactory) => _graphFactory = graphFactory;

    public ImpactAnalyzer(
        Func<string, ISolutionGraph> graphFactory,
        ICoverageStore? coverageStore,
        Func<string, bool>? hasCompleteProjectCoverage = null,
        Func<string?>? coverageError = null,
        Action<string>? reportCoverageError = null,
        Action? beginCoverageUpdate = null,
        Action? endCoverageUpdate = null,
        Func<bool, PistonState.ResultsRead>? readCoverage = null)
    {
        if (readCoverage is not null && endCoverageUpdate is null)
        {
            throw new ArgumentException("A guarded coverage update must have an end callback.", nameof(endCoverageUpdate));
        }

        _graphFactory = graphFactory;
        _coverageStore = coverageStore;
        _hasCompleteProjectCoverage = hasCompleteProjectCoverage;
        _coverageError = coverageError;
        _reportCoverageError = reportCoverageError;
        _beginCoverageUpdate = beginCoverageUpdate;
        _endCoverageUpdate = endCoverageUpdate;
        _readCoverage = readCoverage;
    }

    public async Task InitializeAsync(string solutionPath, CancellationToken ct) =>
        await Task.Run(() =>
        {
            lock (_graphLock)
            {
                _solutionPath = solutionPath;
                RefreshGraph(solutionPath);
            }
        }, ct).ConfigureAwait(false);

    // Reevaluate rather than trusting the impact graph cached before the agent's latest edit.
    public string? GetVerificationCoverageIssue(string solutionPath) =>
        GetVerificationCoverageIssue(solutionPath, out _);

    public string? GetVerificationCoverageIssue(string solutionPath, out IReadOnlyList<string> testProjects)
    {
        lock (_graphLock)
        {
            RefreshGraph(solutionPath);
            testProjects = _graph!.TestProjectPaths.ToArray();
            return _graph!.VerificationCoverageIssue;
        }
    }

    public ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes) => Analyze(changes, record: true);

    public ImpactAnalysisResult Preview(IReadOnlyList<FileChangeEvent> changes) => Analyze(changes, record: false);

    private ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes, bool record)
    {
        lock (_graphLock)
        {
            var graphRefreshed = false;
            if (record && _solutionPath is not null && changes.Any(c =>
                Path.GetExtension(c.FilePath).ToLowerInvariant() is
                    ".sln" or ".slnx" or ".slnf" or ".csproj" or ".props" or ".targets"))
            {
                graphRefreshed = TryRefreshGraph(_solutionPath);
            }

            var result = AnalyzeCore(changes, record);
            return graphRefreshed ? result with { RequiresGraphRebuild = false } : result;
        }
    }

    private ImpactAnalysisResult AnalyzeCore(IReadOnlyList<FileChangeEvent> changes, bool record)
    {
        // If graph is not available, fall back to full run
        if (_graph is null)
        {
            return FullRunResult() with { Explanation = "The solution graph is not loaded." };
        }

        // Check for solution/project file changes that require graph rebuild
        var hasSolutionChange = changes.Any(c =>
            c.FilePath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
            c.FilePath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
            c.FilePath.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase));

        if (hasSolutionChange)
        {
            return FullRunResult() with { Explanation = "A solution file changed." };
        }

        var graph = _graph;
        var affectedProjects = new HashSet<string>(PathComparer);
        var affectedTestProjects = new HashSet<string>(PathComparer);
        var sourceOwners = new Dictionary<string, string>(PathComparer);
        var requiresGraphRebuild = false;
        string? unknownFile = null;
        var hasTestFileChange = false;

        foreach (var change in changes)
        {
            var ext = Path.GetExtension(change.FilePath);

            if (ext.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".targets", StringComparison.OrdinalIgnoreCase))
            {
                requiresGraphRebuild = true;
                // A props/targets change potentially affects everything — full run
                return FullRunResult() with
                {
                    RequiresGraphRebuild = true,
                    Explanation = $"{Path.GetFileName(change.FilePath)} can affect every project.",
                };
            }

            if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                requiresGraphRebuild = true;
                var projectPath = Path.GetFullPath(change.FilePath);
                if (!File.Exists(projectPath))
                {
                    // A deleted or renamed project cannot be a build target; a full run rebuilds what referenced it.
                    return FullRunResult() with
                    {
                        RequiresGraphRebuild = true,
                        Explanation = $"{Path.GetFileName(projectPath)} no longer exists.",
                    };
                }

                _ = affectedProjects.Add(projectPath);

                foreach (var dep in graph.GetTransitiveDependents(projectPath))
                {
                    _ = affectedProjects.Add(dep);
                }

                continue;
            }

            // For .cs files: use Tier 1 (directory walking) then Tier 2 (graph)
            var owningProject = FindOwningProjectByHeuristic(change.FilePath) ?? graph.FindOwningProject(change.FilePath);

            if (owningProject is null)
            {
                unknownFile ??= change.FilePath;
                continue;
            }

            if (change.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                sourceOwners[Path.GetFullPath(change.FilePath)] = owningProject;
            }

            if (graph.IsTestProject(owningProject))
            {
                // A test file change: rebuild and run only that test project
                _ = affectedTestProjects.Add(owningProject);
                hasTestFileChange |= change.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                _ = affectedProjects.Add(owningProject);
                foreach (var dep in graph.GetTransitiveDependents(owningProject))
                {
                    _ = affectedProjects.Add(dep);
                }
            }
        }

        if (unknownFile is not null)
        {
            return FullRunResult() with { Explanation = $"{unknownFile} is not in a known project." };
        }

        if (affectedProjects.Count == 0 && affectedTestProjects.Count == 0)
        {
            return FullRunResult() with { Explanation = "No project owns the changed files." };
        }

        // From affected projects (non-test), find test projects that depend on them
        foreach (var proj in affectedProjects.ToList())
        {
            if (graph.IsTestProject(proj))
            {
                _ = affectedTestProjects.Add(proj);
            }
        }

        // Non-test affected projects (build targets)
        var buildProjects = affectedProjects
            .Where(p => !graph.IsTestProject(p))
            .ToList();

        var tier2Result = new ImpactAnalysisResult(
            AffectedProjectPaths: buildProjects,
            AffectedTestProjectPaths: [.. affectedTestProjects],
            RequiresGraphRebuild: requiresGraphRebuild,
            IsFullRun: false
        )
        {
            Explanation = "Tests are selected by project.",
        };

        // ── Tier 3: coverage-based test-level narrowing ────────────────────────
        if (_coverageStore is null)
        {
            return tier2Result with { Explanation = "Coverage is disabled, so tests are selected by project." };
        }

        var csPaths = changes
            .Where(c => c.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(c => Path.GetFullPath(c.FilePath))
            .Distinct(PathComparer)
            .ToList();
        var hasNonCSharpChange = changes.Any(c => !c.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        if (csPaths.Count == 0)
        {
            return tier2Result with { Explanation = "No C# source changed, so tests are selected by project." };
        }

        if (_coverageError?.Invoke() is { } storageError)
        {
            return tier2Result with { Explanation = $"Coverage is unavailable ({storageError}), so tests are selected by project." };
        }

        var read = _readCoverage?.Invoke(record);
        if (record && read is null)
        {
            _beginCoverageUpdate?.Invoke();
        }

        try
        {
            if (read is { Available: false })
            {
                return tier2Result with { Explanation = "Coverage is being updated, so tests are selected by project." };
            }

            var selected = SelectCoverage();
            return read is { IsCurrent: false }
                ? tier2Result with { Explanation = "Coverage changed during analysis, so tests are selected by project." }
                : selected;

            ImpactAnalysisResult SelectCoverage()
            {
                var unmeasuredProjects = _hasCompleteProjectCoverage is null
                    ? []
                    : affectedTestProjects.Where(project => !_hasCompleteProjectCoverage(project)).ToList();
                var missingProjectFiles = new List<string>();
                var changed = csPaths.Select(path => new ChangedFile(path, ImpactContent.TryRead(path))).ToList();
                ImpactAnalysisResult? tier3Result = null;
                var abstained = hasTestFileChange
                    ? "A test file changed and coverage cannot know its new tests, so tests are selected by project."
                    : null;

                // An edited test file may add tests no recording knows about, so only Tier 2 is safe.
                if (_coverageStore is IImpactMapStore impactMap)
                {
                    if (_hasCompleteProjectCoverage is not null && !hasTestFileChange)
                    {
                        foreach (var (file, owner) in sourceOwners)
                        {
                            var dependents = graph.GetTransitiveDependents(owner);
                            foreach (var project in affectedTestProjects.Where(dependents.Contains))
                            {
                                if (!impactMap.HasProjectFileCoverage(project, file))
                                {
                                    missingProjectFiles.Add($"{Path.GetFileName(project)} ({Path.GetFileName(file)})");
                                }
                            }
                        }
                    }

                    var selection = impactMap.SelectTests(changed);
                    if (selection.UnmappedFiles.Count == 0
                        && selection.Tests.Count == 0
                        && selection.UnchangedFiles.Count == changed.Count)
                    {
                        tier3Result = tier2Result with
                        {
                            AffectedTestProjectPaths = [],
                            AffectedTestFqns = [],
                            Explanation = "Only comments or whitespace changed, so no tests need to run.",
                        };
                    }
                    else if (hasTestFileChange)
                    {
                        abstained = "A test file changed and coverage cannot know its new tests, so tests are selected by project.";
                    }
                    else if (selection.UnmappedFiles.Count == 0 && selection.Tests.Count > 0)
                    {
                        tier3Result = tier2Result with
                        {
                            AffectedTestFqns = [.. selection.Tests.Keys.Order(StringComparer.Ordinal)],
                            SelectionReasons = selection.Tests.ToDictionary(
                                kv => kv.Key,
                                kv => (IReadOnlyList<TestSelectionReason>)[.. kv.Value.Select(ToSelectionReason)],
                                StringComparer.Ordinal),
                            Explanation = "Tests whose recorded execution touches the changed code.",
                        };
                    }
                    else if (selection.UnmappedFiles.Count > 0)
                    {
                        abstained = $"No coverage recording includes {string.Join(", ", selection.UnmappedFiles.Select(Path.GetFileName))}, so tests are selected by project.";
                    }

                    if (record)
                    {
                        // Class and test recordings of the old content no longer describe the file.
                        var unchanged = selection.UnchangedFiles.ToHashSet(PathComparer);
                        impactMap.MarkChangedAsync([.. changed.Where(file => !unchanged.Contains(file.FilePath))]).GetAwaiter().GetResult();
                    }
                }

                var tier3Fqns = new HashSet<string>(StringComparer.Ordinal);
                var allHaveCoverage = !hasTestFileChange;
                foreach (var path in csPaths)
                {
                    if (!_coverageStore.HasCoverageData(path))
                    {
                        allHaveCoverage = false;
                    }
                    else
                    {
                        tier3Fqns.UnionWith(_coverageStore.GetTestsCoveringFile(path));
                    }

                    if (record)
                    {
                        // Mark stale after reading: prevents the next run from using
                        // this coverage until it has been refreshed by a new test run
                        _coverageStore.MarkFileStaleAsync(path).GetAwaiter().GetResult();
                    }
                }

                if (unmeasuredProjects.Count > 0)
                {
                    return tier2Result with
                    {
                        Explanation = $"Coverage is incomplete for {string.Join(", ", unmeasuredProjects.Select(Path.GetFileName))}, so tests are selected by project.",
                    };
                }

                if (missingProjectFiles.Count > 0)
                {
                    return tier2Result with
                    {
                        Explanation = $"Coverage has no project-specific recording for {string.Join(", ", missingProjectFiles)}, so tests are selected by project.",
                    };
                }

                if (hasNonCSharpChange)
                {
                    return tier2Result with
                    {
                        Explanation = "A non-C# file changed and coverage cannot determine its impact, so tests are selected by project.",
                    };
                }

                if (changed.Any(file => file.Content is null))
                {
                    return tier2Result with
                    {
                        Explanation = "A changed source file could not be read, so tests are selected by project.",
                    };
                }

                if (tier3Result is not null)
                {
                    return tier3Result;
                }

                if (_coverageStore is IImpactMapStore)
                {
                    return tier2Result with
                    {
                        Explanation = abstained ?? "The impact map cannot safely narrow this change, so tests are selected by project.",
                    };
                }

                if (allHaveCoverage && tier3Fqns.Count > 0)
                {
                    // File-level coverage narrowed the run — attach the FQN list
                    return tier2Result with
                    {
                        AffectedTestFqns = [.. tier3Fqns],
                        Explanation = "Tests whose coverage includes the changed files.",
                    };
                }

                return tier2Result with
                {
                    Explanation = abstained ?? "Coverage has not measured every changed file, so tests are selected by project.",
                };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            var error = $"Coverage selection failed: {ex.Message}. Restart the engine after checking coverage storage.";
            DiagnosticLog.Instance?.Write("Coverage", error);
            _reportCoverageError?.Invoke(error);
            return tier2Result with { Explanation = $"{error} Tests are selected by project." };
        }
        finally
        {
            if (record)
            {
                _endCoverageUpdate?.Invoke();
            }
        }
    }

    public ImpactAnalysisResult AnalyzeFullRun()
    {
        lock (_graphLock)
        {
            if (_solutionPath is not null)
            {
                _ = TryRefreshGraph(_solutionPath);
            }
            return FullRunResult() with { Explanation = "A full run was requested." };
        }
    }

    public void InvalidateGraph()
    {
        lock (_graphLock)
        {
            _graph = null;
        }
    }

    private void RefreshGraph(string solutionPath)
    {
        // A failed refresh must not leave a stale graph available for run selection.
        _graph = null;
        _graph = _graphFactory(solutionPath);
        UpdateSourceScope(_graph);
    }

    // A failed refresh keeps the previous scope: flipping to every file under the solution directory while a
    // project file is mid-edit would only churn the watcher and the fingerprint algorithm.
    private void UpdateSourceScope(ISolutionGraph graph)
    {
        SourceInputScope? scope;
        try
        {
            scope = graph.SourceScope;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DiagnosticLog.Instance?.Write("ImpactAnalyzer", $"Source scope unavailable: {ex.Message}");
            scope = null;
        }

        if (scope is null ? _sourceScope is null : scope.HasSameInputs(_sourceScope))
        {
            return;
        }

        _sourceScope = scope;
        SourceScopeChanged?.Invoke(scope);
    }

    public SourceInputScope? SourceScope => _sourceScope;

    public (SourceInputScope? Scope, string? Issue) GetProjectClosureScope(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetProjectClosureScope(projectPath)
                ?? (null, "The solution graph is not loaded.");
        }
    }

    public event Action<SourceInputScope?>? SourceScopeChanged;

    private bool TryRefreshGraph(string solutionPath)
    {
        try
        {
            RefreshGraph(solutionPath);
            return true;
        }
        catch
        {
            // Graph load failure is non-fatal for ordinary runs: use the solution target.
            return false;
        }
    }

    public bool RefreshGraphIfEvaluatedBeforeRestore()
    {
        lock (_graphLock)
        {
            return _graph is { EvaluatedBeforeRestore: true } && _solutionPath is not null && TryRefreshGraph(_solutionPath);
        }
    }

    public IReadOnlyList<string> GetAllTestProjectPaths()
    {
        lock (_graphLock)
        {
            return _graph?.TestProjectPaths ?? [];
        }
    }

    public IReadOnlyList<string>? GetRestoredTestProjectPaths()
    {
        lock (_graphLock)
        {
            return _graph is { EvaluatedBeforeRestore: false } ? _graph.TestProjectPaths : null;
        }
    }

    public IReadOnlyList<string> GetBuildProjectPaths(IReadOnlyList<string>? buildTargets)
    {
        lock (_graphLock)
        {
            if (_graph is null)
            {
                return [];
            }

            if (buildTargets is null || buildTargets.Count == 0)
            {
                return _graph.AllProjectPaths.Distinct(PathComparer).ToList();
            }

            var projects = new HashSet<string>(PathComparer);
            foreach (var target in buildTargets)
            {
                _ = projects.Add(Path.GetFullPath(target));
                projects.UnionWith(_graph.GetTransitiveDependencies(target));
            }

            return [.. projects];
        }
    }

    public bool IsMtpProject(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.IsMtpProject(projectPath) ?? false;
        }
    }

    public string? GetMtpOutputPath(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetMtpOutputPath(projectPath);
        }
    }

    public IReadOnlyList<(string Framework, string OutputPath)> GetMtpTargetOutputs(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetMtpTargetOutputs(projectPath) ?? [];
        }
    }

    public IReadOnlyList<(string Framework, string OutputPath)> GetTestTargetOutputs(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetTestTargetOutputs(projectPath) ?? [];
        }
    }

    public IReadOnlySet<string> GetClosureAssemblyNames(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetClosureAssemblyNames(projectPath)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public IReadOnlyList<string> GetOutputDirectories(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetOutputDirectories(projectPath) ?? [];
        }
    }

    public TestProjectFacts? GetTestProjectFacts(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetTestProjectFacts(projectPath);
        }
    }

    public bool IsMultiTargeted(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.IsMultiTargeted(projectPath) ?? false;
        }
    }

    public int GetTargetFrameworkCount(string projectPath)
    {
        lock (_graphLock)
        {
            return _graph?.GetTargetFrameworkCount(projectPath) ?? 0;
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static TestSelectionReason ToSelectionReason(ImpactReason reason) => new(
        reason.FilePath,
        reason.ChangedLines.ToString(),
        reason.ExecutedSpan?.ToString(),
        reason.Granularity.ToString().ToLowerInvariant(),
        reason.ProjectPath,
        reason.Member,
        reason.Branches is null
            ? null
            : [.. reason.Branches.Select(b => new BranchEvidence(b.Line, b.Covered, b.Total))]);

    private static ImpactAnalysisResult FullRunResult() =>
        new([], [], RequiresGraphRebuild: false, IsFullRun: true);

    /// <summary>
    /// Tier 1: Walk up the directory tree from <paramref name="filePath"/> looking
    /// for a <c>.csproj</c> file. Returns null if none is found or the directory does not exist.
    /// Returns a normalized full path.
    /// </summary>
    private static string? FindOwningProjectByHeuristic(string filePath)
    {
        string? dir;
        try
        {
            dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        }
        catch
        {
            return null;
        }

        while (dir is not null)
        {
            try
            {
                var csproj = Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault();
                if (csproj is not null)
                {
                    return Path.GetFullPath(csproj);
                }
            }
            catch
            {
                return null;
            }

            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }
}
