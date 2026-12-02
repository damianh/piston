// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Runtime.ExceptionServices;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;

namespace Piston.Engine.Services;

internal sealed class ScheduledBuildCancelledException(string? message = null)
    : OperationCanceledException(message ?? "Scheduled build was cancelled by the user.");

/// <summary>Runs a build as scheduler work.</summary>
internal sealed class ScheduledBuildService(IBuildService inner, EngineScheduler scheduler, IWorkspace workspace)
    : IBuildService
{
    internal bool CoordinatesOutputs(EngineScheduler otherScheduler, IWorkspace otherWorkspace) =>
        ReferenceEquals(scheduler, otherScheduler)
        && ResourceKey.WorkspaceOutputs(workspace) == ResourceKey.WorkspaceOutputs(otherWorkspace);

    public Task<BuildResult> BuildAsync(string solutionPath, CancellationToken ct) =>
        BuildAsync(solutionPath, null, null, ct);

    public Task<BuildResult> BuildAsync(string solutionPath, IReadOnlyList<string>? projectPaths, CancellationToken ct) =>
        BuildAsync(solutionPath, projectPaths, null, ct);

    public Task<BuildResult> BuildAsync(
        string solutionPath, IReadOnlyList<string>? projectPaths, Action<string>? onProjectBuilt, CancellationToken ct) =>
        BuildAsync(solutionPath, projectPaths, onProjectBuilt, WorkLane.Bulk, WorkOrigin.None, automatic: false, ct);

    internal async Task<BuildResult> BuildAsync(
        string solutionPath, IReadOnlyList<string>? projectPaths, Action<string>? onProjectBuilt,
        WorkLane lane, WorkOrigin origin, bool automatic, CancellationToken ct, WorkInputStamp? inputStamp = null,
        WorkId? automaticParent = null)
    {
        BuildResult? result = null;
        var ticket = scheduler.Submit(new WorkRequest(
            WorkKind.Build, lane, workspace,
            new DelegateWorkExecutor(async (context, token) =>
            {
                result = null;
                result = await inner.BuildAsync(solutionPath, projectPaths, onProjectBuilt, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && result.Status == BuildStatus.Failed)
                {
                    context.ReportFailure(DescribeBuildFailure(result));
                }
            }))
        {
            Project = projectPaths is { Count: 1 } ? projectPaths[0] : null,
            Origin = origin,
            InputStamp = inputStamp,
            Automatic = automatic,
            AutomaticParent = automaticParent,
            Claims = [new ResourceClaim(ResourceKey.WorkspaceOutputs(workspace), ResourceMode.Exclusive)],
        });
        using var registration = ct.Register(() => scheduler.CancelIfActive(ticket.Id));
        var completion = await ticket.Completion.ConfigureAwait(false);
        if (completion.State is WorkState.Cancelled or WorkState.Superseded)
        {
            if (!ct.IsCancellationRequested && completion.State == WorkState.Cancelled
                && completion.CancellationOrigin == WorkCancellationOrigin.User)
            {
                throw new ScheduledBuildCancelledException(completion.Reason);
            }

            throw new OperationCanceledException(completion.Reason, completion.Error, ct);
        }

        if (completion.State == WorkState.Failed)
        {
            if (completion.Error is { } error)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            if (result is { Status: BuildStatus.Failed })
            {
                return result;
            }

            throw new InvalidOperationException(completion.Reason ?? "Scheduled build failed.");
        }

        return result ?? throw new InvalidOperationException("Scheduled build finished without a result.");
    }

    private static string DescribeBuildFailure(BuildResult result)
    {
        var totalErrors = result.Errors.Count + result.OmittedErrors;
        return totalErrors > 0
            ? $"Build failed with {totalErrors} error(s)."
            : "Build failed.";
    }
}
