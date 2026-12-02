// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;

namespace Piston.Engine.Services;

public interface IImpactAnalyzer
{
    Task InitializeAsync(string solutionPath, CancellationToken ct);
    ImpactAnalysisResult Analyze(IReadOnlyList<FileChangeEvent> changes);

    /// <summary>
    /// What <see cref="Analyze"/> would select for <paramref name="changes"/>, without marking coverage stale or
    /// impact units dirty.
    /// </summary>
    ImpactAnalysisResult Preview(IReadOnlyList<FileChangeEvent> changes) => Analyze(changes);
    ImpactAnalysisResult AnalyzeFullRun();
    void InvalidateGraph();
    IReadOnlyList<string> GetAllTestProjectPaths();

    /// <summary>The complete test project list after restore, or null while the graph is unavailable or incomplete.</summary>
    IReadOnlyList<string>? GetRestoredTestProjectPaths() => GetAllTestProjectPaths();

    bool IsMtpProject(string projectPath);
    string? GetMtpOutputPath(string projectPath);

    /// <summary>
    /// Whether the project builds more than one target framework, so <see cref="GetMtpOutputPath"/>
    /// names only one of its outputs.
    /// </summary>
    bool IsMultiTargeted(string projectPath) => false;

    /// <summary>The number of target frameworks, or zero when it cannot be established.</summary>
    int GetTargetFrameworkCount(string projectPath) => IsMultiTargeted(projectPath) ? 0 : 1;

    /// <summary>Framework names and MTP outputs from the same graph snapshot, or empty when incomplete.</summary>
    IReadOnlyList<(string Framework, string OutputPath)> GetMtpTargetOutputs(string projectPath) => [];

    /// <summary>
    /// Framework names and compiled target assembly paths for every target framework of a test project
    /// (both MTP and VSTest, single- or multi-targeted), or empty when incomplete.
    /// </summary>
    IReadOnlyList<(string Framework, string OutputPath)> GetTestTargetOutputs(string projectPath) =>
        GetMtpOutputPath(projectPath) is { } path ? [("", path)] : [];

    /// <summary>
    /// Managed assembly file names (e.g. <c>MyLib.dll</c>) compiled by <paramref name="projectPath"/> and its
    /// transitive solution project references.
    /// </summary>
    IReadOnlySet<string> GetClosureAssemblyNames(string projectPath) =>
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Output directories for every target framework of <paramref name="projectPath"/>, or empty when any
    /// target framework's output directory cannot be determined.
    /// </summary>
    IReadOnlyList<string> GetOutputDirectories(string projectPath) =>
        GetMtpOutputPath(projectPath) is { } path && Path.GetDirectoryName(path) is { Length: > 0 } dir
            ? [dir]
            : [];

    /// <summary>How a test project runs tests, or <see langword="null"/> when the graph is unavailable.</summary>
    Impact.TestProjectFacts? GetTestProjectFacts(string projectPath) => null;

    /// <summary>
    /// Projects a build of <paramref name="buildTargets"/> compiles: the targets and their references,
    /// or every project in the solution when <paramref name="buildTargets"/> is null or empty.
    /// Empty when the solution graph is unavailable.
    /// </summary>
    IReadOnlyList<string> GetBuildProjectPaths(IReadOnlyList<string>? buildTargets) => buildTargets ?? [];

    /// <summary>
    /// Refreshes the graph used for run selection. Returns null only when evaluated project inputs
    /// are covered by the source fingerprint.
    /// </summary>
    string? GetVerificationCoverageIssue(string solutionPath) => "Build-input coverage is unavailable.";

    /// <summary>Evaluates coverage and captures the refreshed graph's test projects together.</summary>
    string? GetVerificationCoverageIssue(string solutionPath, out IReadOnlyList<string> testProjects)
    {
        var issue = GetVerificationCoverageIssue(solutionPath);
        testProjects = GetAllTestProjectPaths().ToArray();
        return issue;
    }

    /// <summary>
    /// Reloads the graph when it was evaluated before a project's packages were restored (a fresh clone's first
    /// build restores them). Returns whether it reloaded.
    /// </summary>
    bool RefreshGraphIfEvaluatedBeforeRestore() => false;

    /// <summary>The current graph's source inputs, or null while no graph is loaded.</summary>
    SourceInputScope? SourceScope => null;

    /// <summary>A project's complete input closure, or an explanation why it cannot be established.</summary>
    (SourceInputScope? Scope, string? Issue) GetProjectClosureScope(string projectPath) =>
        (null, "Project closure inputs are unavailable.");

    /// <summary>Raised when <see cref="SourceScope"/> selects different inputs.</summary>
    event Action<SourceInputScope?> SourceScopeChanged { add { } remove { } }
}
