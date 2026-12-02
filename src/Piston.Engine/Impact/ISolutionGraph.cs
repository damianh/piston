// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Engine.Impact;

internal interface ISolutionGraph
{
    IReadOnlyList<string> AllProjectPaths { get; }
    IReadOnlyList<string> TestProjectPaths { get; }
    string? FindOwningProject(string filePath);
    IReadOnlySet<string> GetTransitiveDependents(string projectPath);

    /// <summary>Projects <paramref name="projectPath"/> references, directly or transitively.</summary>
    IReadOnlySet<string> GetTransitiveDependencies(string projectPath) => new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    IReadOnlyList<string> GetSourceFiles(string projectPath);
    bool IsTestProject(string projectPath);
    bool IsMtpProject(string projectPath);
    string? GetMtpOutputPath(string projectPath);

    /// <summary>Whether the project builds more than one target framework.</summary>
    bool IsMultiTargeted(string projectPath) => false;

    /// <summary>The number of target frameworks, or zero when it cannot be established.</summary>
    int GetTargetFrameworkCount(string projectPath) => IsMultiTargeted(projectPath) ? 0 : 1;

    /// <summary>Framework names and MTP outputs for a multi-targeted project, or empty when incomplete.</summary>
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

    /// <summary>How a test project runs tests, or <see langword="null"/> when it is not a known test project.</summary>
    TestProjectFacts? GetTestProjectFacts(string projectPath) => null;
    string? VerificationCoverageIssue => "Build-input coverage is unavailable.";

    /// <summary>The project-scoped source inputs, or null when every file under the solution directory counts.</summary>
    Services.SourceInputScope? SourceScope => null;

    /// <summary>A project's complete input closure, or an explanation why it cannot be established.</summary>
    (Services.SourceInputScope? Scope, string? Issue) GetProjectClosureScope(string projectPath) =>
        (null, "Project closure inputs are unavailable.");

    /// <summary>
    /// Whether a project was evaluated before NuGet restore wrote its assets, so properties its packages set
    /// (e.g. <c>IsTestingPlatformApplication</c> from xUnit v3 or TUnit) are missing until the graph is reloaded.
    /// </summary>
    bool EvaluatedBeforeRestore => false;
}
