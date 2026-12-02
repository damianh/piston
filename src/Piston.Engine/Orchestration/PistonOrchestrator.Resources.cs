// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

public sealed partial class PistonOrchestrator
{
    // Retries and backfill run outside the initial-results overlay, but still publish resource contention.
    private async Task<TestRunResult> RunSecondaryTestsAsync(
        string solutionPath,
        IReadOnlyList<string>? targets,
        string? filter,
        bool collectCoverage,
        Action<ProjectTestResult>? onProjectCompleted,
        CancellationToken ct,
        SecondaryResourceState? sharedState = null,
        bool reuseDiscovery = false,
        bool background = false,
        Scheduling.WorkLane lane = Scheduling.WorkLane.Bulk,
        bool automatic = false,
        Scheduling.WorkOrigin? origin = null,
        int attempt = 0,
        string? outputGroup = null,
        bool allowConcurrentProjectExecution = false,
        Scheduling.ResourceMode? unknownOutputBarrier = null,
        string? concurrencyGroup = null,
        int concurrencyLimit = 1,
        Action<string>? onProjectStarted = null,
        Action<string>? onProjectExecutionEnded = null,
        IReadOnlyDictionary<string, Scheduling.WorkInputStamp>? projectInputStamps = null,
        long? inputGeneration = null,
        bool explicitBackfill = false,
        Scheduling.WorkId? priorityCoordinator = null)
    {
        using var ownedState = sharedState is null ? new SecondaryResourceState(_state) : null;
        var resourceState = sharedState ?? ownedState!;
        using var run = resourceState.StartRun();

        var completed = new ConcurrentBag<ProjectTestResult>();
        try
        {
            return await _testRunner.RunTestsAsync(solutionPath, targets, filter, collectCoverage, new TestRunCallbacks
            {
                ReuseDiscovery = reuseDiscovery,
                Lane = background ? explicitBackfill ? Scheduling.WorkLane.Interactive : Scheduling.WorkLane.Background : lane,
                Kind = background ? Scheduling.WorkKind.MapCoverage : Scheduling.WorkKind.TestProject,
                Automatic = background ? !explicitBackfill : automatic,
                AutomaticParent = priorityCoordinator,
                Origin = origin ?? (background
                    ? new Scheduling.WorkOrigin("Backfill", [], _state.LastRun?.RunId)
                    : Scheduling.WorkOrigin.None),
                Attempt = attempt,
                OutputGroup = outputGroup,
                AllowConcurrentProjectExecution = allowConcurrentProjectExecution,
                UnknownOutputBarrier = unknownOutputBarrier,
                ConcurrencyGroup = concurrencyGroup,
                ConcurrencyLimit = concurrencyLimit,
                ProjectInputStamps = projectInputStamps,
                InputGeneration = inputGeneration,
                OnDiscardedProjectResult = project =>
                {
                    CleanUpRunnerTemporaryDirectories([project]);
                },
                OnProjectWaiting = (project, wait) => run.Update(project, wait),
                OnProjectResourcesAcquired = project => run.Update(project, null, ProjectRunStatus.Pending),
                OnProjectStarted = project =>
                {
                    run.Update(project, null, ProjectRunStatus.Running);
                    onProjectStarted?.Invoke(project);
                },
                OnProjectExecutionEnded = onProjectExecutionEnded,
                OnProjectCompleted = project =>
                {
                    completed.Add(project);
                    run.Update(project.ProjectPath, null);
                    onProjectCompleted?.Invoke(project);
                },
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var projects = completed.ToList();
            if (ex is ScheduledMapCoverageCancelledException { PartialResult: { } partialResult })
            {
                projects.Add(partialResult);
            }
            CleanUpRunnerTemporaryDirectories(projects);
            throw;
        }
    }
}
