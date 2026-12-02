// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Coverage;
using Piston.Engine.Models;

namespace Piston.Engine.Services;

/// <summary>
/// <see cref="ITestExecutionStrategy"/> implementation that delegates to
/// <see cref="TestProcessRunner.RunAsync"/> — the universal fallback that spawns a
/// <c>dotnet vstest</c> (for shadow-instrumented coverage) or <c>dotnet test</c> process per project.
/// </summary>
internal sealed class ProcessTestExecutionStrategy(
    ITestResultParser parser,
    string? solutionDirectory = null,
    ShadowCoverageStager? shadowStager = null,
    Func<string, IReadOnlyList<(string Framework, string OutputPath)>>? getTargetOutputs = null,
    Func<string, IReadOnlySet<string>>? getClosureAssemblyNames = null,
    Func<IReadOnlyList<string>>? getTestProjectDirectories = null,
    Func<string, Impact.TestProjectFacts?>? getTestProjectFacts = null) : ITestExecutionStrategy
{
    /// <inheritdoc/>
    /// <remarks>Always returns <see langword="true"/> — process-based execution works for any project.</remarks>
    public bool CanExecute(string projectPath) => true;

    /// <inheritdoc/>
    public Task<ProjectTestResult> ExecuteAsync(
        ProjectTestRequest request,
        Action<IReadOnlyList<TestSuite>>? onProgress,
        CancellationToken ct)
    {
        IReadOnlyList<(string Framework, string OutputPath)>? targets = null;
        Func<string, ShadowStageResult>? stageTarget = null;
        string? runSettingsPath = null;
        if (request.CollectCoverage && shadowStager is not null && solutionDirectory is not null && getTargetOutputs is not null)
        {
            var facts = getTestProjectFacts?.Invoke(request.ProjectPath);
            if (facts?.HasUnsupportedVsTestProperties == true)
            {
                DiagnosticLog.Instance?.Write("VSTestRunner",
                    $"Project {request.ProjectPath} configures unsupported VSTest MSBuild properties; falling back to dotnet test.");
            }
            else
            {
                var resolvedTargets = getTargetOutputs(request.ProjectPath);
                if (resolvedTargets.Count > 0 && resolvedTargets.All(t => File.Exists(t.OutputPath)))
                {
                    targets = resolvedTargets;
                    runSettingsPath = facts?.VsTestRunSettingsPath;
                    var closureNames = getClosureAssemblyNames?.Invoke(request.ProjectPath)
                        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var testDirs = getTestProjectDirectories?.Invoke() ?? [];
                    stageTarget = targetPath => shadowStager.TryStage(targetPath, solutionDirectory, closureNames, testDirs);
                }
            }
        }

        return TestProcessRunner.RunAsync(
            request.ProjectPath,
            request.Filter,
            request.CollectCoverage,
            onProgress,
            parser,
            ct,
            targets,
            stageTarget,
            runSettingsPath);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<TestResult>> DiscoverAsync(
        string projectPath,
        string? filter,
        Action<IReadOnlyList<TestResult>>? onPartial,
        CancellationToken ct) =>
        TestProcessRunner.DiscoverAsync(projectPath, filter, onPartial, ct);
}
