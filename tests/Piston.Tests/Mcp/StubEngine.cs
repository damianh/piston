// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using Piston.Engine;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Verification;

namespace Piston.Tests.Mcp;

internal sealed class StubEngine : IEngine, IQueueController
{
    private static readonly StringComparer FilePathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public PistonState State { get; } = new();
    public bool ForceRunCalled { get; private set; }
    public string? LastFilter { get; private set; }
    public bool ClearResultsCalled { get; private set; }
    public PistonPhase CompletedPhase { get; set; } = PistonPhase.Idle;
    public Task ForceRunCompletion { get; set; } = Task.CompletedTask;
    public WorkId? LastCancelledQueueItem { get; private set; }
    public WorkId? LastPromotedQueueItem { get; private set; }
    public bool QueueActionAccepted { get; set; } = true;

    public Task<bool> CancelQueueItemAsync(WorkId id)
    {
        LastCancelledQueueItem = id;
        return Task.FromResult(QueueActionAccepted);
    }

    public Task<bool> RunQueueItemNextAsync(WorkId id)
    {
        LastPromotedQueueItem = id;
        return Task.FromResult(QueueActionAccepted);
    }

    /// <summary>Run record published as the latest finished run when ForceRunAsync completes.</summary>
    public TestRunRecord? NextRun { get; set; }

    /// <summary>Histories returned by the history queries; null means history is off.</summary>
    public IReadOnlyList<TestHistory>? Histories { get; set; }

    public string? LastHistoryProject { get; private set; }
    public ArgumentException? GetTestHistoryError { get; set; }

    public IReadOnlyList<TestHistory>? GetTestHistory(string test, string? project = null)
    {
        LastHistoryProject = project;
        if (GetTestHistoryError is { } error)
        {
            throw error;
        }

        return Histories?.Where(h => h.Test == test || h.Test.StartsWith(test + " [", StringComparison.Ordinal)).ToList();
    }

    public IReadOnlyList<TestHistory>? GetFlakyTests() => Histories?.Where(h => h.Flaky).ToList();

    /// <summary>Failures returned by <see cref="GetLatestFailures"/>; null means history is off.</summary>
    public IReadOnlyList<FailureClassification>? LatestFailures { get; set; }

    public IReadOnlyList<FailureClassification>? GetLatestFailures() => LatestFailures;

    /// <summary>Runs returned by the stored-run queries; null means history is off.</summary>
    public IReadOnlyList<StoredRun>? StoredRuns { get; set; }

    public IReadOnlyList<StoredRunSummary>? GetStoredRuns() => StoredRuns?.Select(r => r.Summary).ToList();

    public StoredRun? GetStoredRun(string runId) => StoredRuns?.FirstOrDefault(r => r.Summary.RunId == runId);

    public Task StartAsync(string solutionPath)
    {
        State.SolutionPath = solutionPath;
        return Task.CompletedTask;
    }

    public async Task ForceRunAsync()
    {
        ForceRunCalled = true;
        await ForceRunCompletion;
        State.Phase = CompletedPhase;
        if (NextRun is not null)
        {
            State.LastRun = NextRun;
            State.RecentRuns = [NextRun, .. State.RecentRuns];
        }
    }

    public void Stop() { }

    /// <summary>Project path passed to the last <see cref="StopTest"/> call.</summary>
    public string? LastStopTestProject { get; private set; }

    public Piston.Engine.Services.StopTestResult StopTest(string? projectPath = null)
    {
        LastStopTestProject = projectPath;
        return new(projectPath is not null, projectPath, projectPath is null ? null : "Ns.Hangs");
    }

    /// <summary>Selection passed to the last <see cref="RunSelectedAsync"/> call.</summary>
    public TestSelection? LastSelection { get; private set; }

    /// <summary>Thrown by <see cref="RunSelectedAsync"/> instead of starting a run.</summary>
    public Exception? RunSelectedError { get; set; }

    /// <summary>The run returned by <see cref="RunSelectedAsync"/>; never completes by default.</summary>
    public Task<TestRunRecord> RunSelectedRun { get; set; } = new TaskCompletionSource<TestRunRecord>().Task;

    public Task<TestRunRecord> RunSelectedAsync(TestSelection selection)
    {
        if (RunSelectedError is { } error)
        {
            throw error;
        }

        LastSelection = selection;
        return RunSelectedRun;
    }

    /// <summary>Result of <see cref="RunAffectedAsync"/>; while null the call waits until it is cancelled.</summary>
    public AffectedRun? AffectedRun { get; set; }
    public Task<AffectedRun>? AffectedRunTask { get; set; }
    public TaskCompletionSource AffectedRunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<IReadOnlyList<string>> AffectedRunInputs { get; } = new();

    /// <summary>Thrown by <see cref="RunAffectedAsync"/> instead of returning a result.</summary>
    public Exception? RunAffectedError { get; set; }

    /// <summary>Files passed to the last <see cref="RunAffectedAsync"/> call.</summary>
    public IReadOnlyList<string>? RunAffectedFiles { get; private set; }

    public async Task<AffectedRun> RunAffectedAsync(IReadOnlyList<string> filePaths, CancellationToken ct)
    {
        RunAffectedFiles = filePaths;
        AffectedRunInputs.Enqueue(filePaths);
        _ = AffectedRunStarted.TrySetResult();
        if (RunAffectedError is { } error)
        {
            throw error;
        }

        if (AffectedRunTask is { } pending)
        {
            return await pending.WaitAsync(ct);
        }

        if (AffectedRun is null)
        {
            await Task.Delay(Timeout.Infinite, ct);
        }

        return AffectedRun!;
    }

    /// <summary>Result returned by <see cref="VerifyAsync"/>.</summary>
    public VerificationResult? NextVerification { get; set; }
    public Task<VerificationResult>? VerificationTask { get; set; }
    public TaskCompletionSource VerificationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TimeSpan? LastVerifyTimeout { get; private set; }

    public Task<VerificationResult> VerifyAsync(TimeSpan timeout, CancellationToken ct)
    {
        LastVerifyTimeout = timeout;
        _ = VerificationStarted.TrySetResult();
        return VerificationTask?.WaitAsync(ct)
            ?? Task.FromResult(NextVerification ?? throw new InvalidOperationException("No verification configured."));
    }

    public void SetFilter(string? filter)
    {
        LastFilter = filter;
        State.TestFilter = filter;
    }

    public void ClearResults()
    {
        ClearResultsCalled = true;
        State.TestSuites = [];
        State.CompletedTests = 0;
        State.TotalExpectedTests = 0;
    }

    /// <summary>
    /// Coverage report returned by <see cref="GetCoverageReport"/>; null means coverage is disabled. Setting it also
    /// sets <see cref="PistonState.CoverageEnabled"/>, as the engine does.
    /// </summary>
    public Engine.Coverage.CoverageReportSnapshot? CoverageReport
    {
        get;
        set
        {
            field = value;
            State.CoverageEnabled = value is not null;
        }
    }

    // The engine owns these setters; the host-facing fake injects its observed state without
    // changing production visibility or constructing a real engine.
    public void SetProjectCoverage(params ProjectCoverageStatus[] projects) =>
        typeof(PistonState).GetProperty(nameof(PistonState.ProjectCoverage))!.SetValue(
            State, projects.ToDictionary(project => project.ProjectPath, StringComparer.Ordinal));

    public void SetCoverageError(string? error) =>
        typeof(PistonState).GetProperty(nameof(PistonState.CoverageError))!.SetValue(State, error);

    /// <summary>Replaces <see cref="CoverageReport"/> in <see cref="GetCoverageReport"/>, e.g. to block like the coverage lock.</summary>
    public Func<Engine.Coverage.CoverageReportSnapshot?>? OnGetCoverageReport { get; set; }

    /// <summary>Per-file coverage returned by <see cref="GetFileCoverage"/>, keyed by the requested path.</summary>
    public Dictionary<string, Engine.Coverage.FileCoverageSnapshot> FileCoverage { get; } = new(FilePathComparer);

    public Engine.Coverage.CoverageReportSnapshot? GetCoverageReport() => OnGetCoverageReport is { } get ? get() : CoverageReport;

    /// <summary>Plan returned by <see cref="PlanAffected"/>.</summary>
    public ImpactAnalysisResult? AffectedPlan { get; set; }

    /// <summary>Files passed to the last <see cref="PlanAffected"/> call.</summary>
    public IReadOnlyList<string>? PlannedFiles { get; private set; }

    public ImpactAnalysisResult? PlanAffected(IReadOnlyList<string> filePaths)
    {
        PlannedFiles = filePaths;
        return AffectedPlan;
    }

    /// <summary>Called with the requested path before <see cref="GetFileCoverage"/> returns, e.g. to publish a run mid-read.</summary>
    public Action<string>? OnGetFileCoverage { get; set; }

    public Engine.Coverage.FileCoverageSnapshot? GetFileCoverage(string filePath)
    {
        OnGetFileCoverage?.Invoke(filePath);
        return FileCoverage.GetValueOrDefault(filePath);
    }

    /// <summary>Covering tests returned by <see cref="GetCoveringTests"/>, keyed by the requested path.</summary>
    public Dictionary<string, IReadOnlyList<Engine.Coverage.CoveringTest>> CoveringTests { get; } = new(FilePathComparer);

    public IReadOnlyList<Engine.Coverage.CoveringTest>? GetCoveringTests(string filePath) =>
        CoveringTests.GetValueOrDefault(filePath);

    public Dictionary<(string RunId, int Index), string> TestArtifacts { get; } = [];

    public string? GetTestArtifact(string runId, int index) =>
        TestArtifacts.GetValueOrDefault((runId, index));

    /// <summary>Test project paths returned by <see cref="GetTestProjectPaths"/>.</summary>
    public IReadOnlyList<string>? TestProjectPaths { get; set; }

    public IReadOnlyList<string>? GetTestProjectPaths() => TestProjectPaths;

    public void Dispose() { }
}
