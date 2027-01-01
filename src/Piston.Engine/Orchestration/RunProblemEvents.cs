// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Orchestration;

/// <summary>The <see cref="DiagnosticEvent"/>s a finished run warrants: anything short of a clean, complete run.</summary>
internal static class RunProblemEvents
{
    public static IReadOnlyList<DiagnosticEvent> From(TestRunRecord run)
    {
        var duration = run is { StartedAt: { } started, CompletedAt: { } completed } ? completed - started : (TimeSpan?)null;
        var events = new List<DiagnosticEvent>();

        DiagnosticEvent Event(string kind, DiagnosticSeverity severity, string message, string? project = null, string? test = null) =>
            new(kind, severity, message) { RunId = run.RunId, Project = project, Test = test, Duration = duration };

        var reason = run.StatusReason is null ? "" : $": {run.StatusReason}";
        switch (run.Status)
        {
            case TestRunStatus.Incomplete:
                events.Add(Event("run-incomplete", DiagnosticSeverity.Warning, $"Run {run.RunId} ({run.Trigger}) was incomplete{reason}"));
                break;
            case TestRunStatus.BuildFailed:
                events.Add(Event("build-failed", DiagnosticSeverity.Info, $"Run {run.RunId} ({run.Trigger}) build failed{reason}"));
                break;
            case TestRunStatus.Faulted:
                events.Add(Event("run-faulted", DiagnosticSeverity.Error, $"Run {run.RunId} ({run.Trigger}) faulted{reason}"));
                break;
            case TestRunStatus.Cancelled when !run.CancelledByUser:
                events.Add(Event("run-cancelled", DiagnosticSeverity.Info, $"Run {run.RunId} ({run.Trigger}) was cancelled{reason}"));
                break;
        }

        foreach (var project in run.Projects)
        {
            var name = Path.GetFileName(project.ProjectPath);
            switch (project.Status)
            {
                case ProjectRunStatus.Superseded:
                    events.Add(Event("project-superseded", DiagnosticSeverity.Info,
                        $"{name} was superseded in run {run.RunId}.", project.ProjectPath));
                    break;
                case ProjectRunStatus.Crashed:
                    events.Add(Event("project-crashed", DiagnosticSeverity.Error,
                        $"{name} crashed in run {run.RunId}.", project.ProjectPath));
                    break;
                case ProjectRunStatus.Failed:
                    events.Add(Event("project-failed", DiagnosticSeverity.Error,
                        $"{name} produced no results in run {run.RunId}.", project.ProjectPath));
                    break;
                case ProjectRunStatus.TimedOut when project.TimedOut is { Stopped: true } stopped:
                    events.Add(Event("project-stopped", DiagnosticSeverity.Info,
                        $"{name} was {stopped.Describe()} in run {run.RunId}.", project.ProjectPath, stopped.Test));
                    break;
                case ProjectRunStatus.TimedOut:
                    events.Add(Event("project-timed-out", DiagnosticSeverity.Warning,
                        $"{name} timed out in run {run.RunId}" + (project.TimedOut is { } timeout ? $": {timeout.Describe()}" : "."),
                        project.ProjectPath, project.TimedOut?.Test));
                    break;
                case ProjectRunStatus.Completed when project.TestCount == 0 && project.NoTestsReason is { } noTests:
                    events.Add(Event("no-tests", DiagnosticSeverity.Warning,
                        $"{name} reported no tests in run {run.RunId}: {noTests}", project.ProjectPath));
                    break;
            }
        }

        foreach (var test in run.PossiblyHangingTests)
        {
            events.Add(Event("possibly-hanging-test", DiagnosticSeverity.Warning,
                $"{test} ran longer than the hang threshold in run {run.RunId}.", test: test));
        }

        if (run.RunnerError is { } runnerError)
        {
            events.Add(Event("runner-error", DiagnosticSeverity.Error, $"Runner error in run {run.RunId}: {runnerError}"));
        }

        return events;
    }
}
