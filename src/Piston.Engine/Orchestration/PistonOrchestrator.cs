// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Piston.Engine.Coverage;
using Piston.Engine.History;
using Piston.Engine.Impact;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;
using Piston.Engine.Services;
using Piston.Engine.Verification;

namespace Piston.Engine.Orchestration;

public sealed partial class PistonOrchestrator : IPistonOrchestrator, IAsyncDisposable
{
    private readonly IFileWatcherService _fileWatcher;
    private readonly IBuildService _buildService;
    private readonly ITestRunnerService _testRunner;
    private readonly IImpactAnalyzer _impactAnalyzer;
    private readonly PistonState _state;
    private readonly ICoverageStore? _coverageStore;
    private readonly ICoverageProcessor? _coverageProcessor;
    private readonly bool _coverageEnabled;
    private bool _coverageStoreReady;
    private readonly IActivityEventSink _activitySink;
    private readonly EngineScheduler? _scheduler;
    private readonly IWorkspace? _workspace;
    internal SavedResultsStore? ResultsStore { get; set; }
    internal TestArtifactStore? ArtifactStore { get; set; }

    private readonly List<CancellationTokenSource> _pipelineTokens = [];
    private readonly Dictionary<CancellationTokenSource, long> _pipelineEpochs = [];
    private readonly HashSet<CancellationTokenSource> _partialInvalidationRuns = [];
    private readonly HashSet<CancellationTokenSource> _pauseCoordinatedRuns = [];
    private TaskCompletionSource? _runningPipelinesDrained;
    private TaskCompletionSource _pipelineChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ActiveStartupInput? _activeStartupInput;
    private volatile bool _stopping;
    private readonly Lock _lifecycleLock = new();
    private int _activePipelines;
    private TaskCompletionSource? _pipelinesDrained;
    private Task? _disposeTask;
    private bool _disposed;
    private TaskCompletionSource<TestRunRecord>? _resetCompletion;
    private TaskCompletionSource? _resetGraphReady;
    private QueuedResetRun? _queuedResetRun;
    private long _resetGeneration;
    private long _resultsGeneration;
    private IReadOnlyList<TestSuite> _restoredBaseline = [];
    private Task _resetSelectionTail = Task.CompletedTask;
    private readonly List<(TestSelection Selection, Task<TestRunRecord> Result, WorkTicket? Ticket)> _resetSelections = [];
    private readonly HashSet<WorkId> _scheduledDemand = [];

    private string? _solutionPath;
    private Task? _graphInitTask;
    private bool _graphLoadCancelled;
    private WorkId? _graphLoadId;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly SemaphoreSlim _graphMutationLock = new(1, 1);
    private readonly SemaphoreSlim _coverageLock = new(1, 1);
    // Retention, retries and result publication form one transaction with respect to clearing artifacts.
    private readonly SemaphoreSlim _artifactPublicationLock = new(1, 1);
    private readonly string _engineInstanceId = Guid.NewGuid().ToString("N");
    private readonly Lock _runRecordsLock = new();
    private readonly Dictionary<string, TaskCompletionSource<TestRunRecord>> _runWaiters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EngineSnapshot> _activeRunViews = new(StringComparer.Ordinal);
    // Accessed while _artifactPublicationLock is held.
    private readonly Dictionary<string, long> _publishedRunSequences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _publishedProjectSequences = new(PathComparer);
    private readonly Dictionary<string, long> _completeProjectSequences = new(StringComparer.Ordinal);
    private long _runSequence;
    private long _fileChangeGeneration;

    // Changed files that no completed run has analysed yet, each with the generation of its latest change.
    // A superseded, failed or incomplete run leaves its files here for the next file-change run.
    private readonly Lock _pendingChangesLock = new();
    private readonly Dictionary<string, (FileChangeEvent Change, long Generation)> _pendingChanges = new(PathComparer);
    private readonly SourceChangeHistory _sourceChangeHistory = new();

    // As the file watcher: paths differing only in case are one file on Windows and may be two elsewhere.
    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // The last successful build whose run finished Current; read by scheduled backfill independently of the pipeline.
    private volatile BuildBaseline? _buildBaseline;

    /// <summary>Maximum runs reused, awaited or requested by one <see cref="VerifyAsync"/> call.</summary>
    internal int MaxVerificationAttempts { get; set; } = 3;

    /// <summary>Longest time <see cref="VerifyAsync"/> waits for debounced watcher changes to be raised.</summary>
    internal TimeSpan VerificationSettleTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Resolves the .NET SDK version recorded in run context; null when unknown.</summary>
    /// <summary>The SDK version <c>dotnet</c> selects in the given directory.</summary>
    internal Func<string, string?>? SdkVersionProvider { get; set; }

    public PistonOrchestrator(
        IFileWatcherService fileWatcher,
        IBuildService buildService,
        ITestRunnerService testRunner,
        IImpactAnalyzer impactAnalyzer,
        PistonState state)
        : this(fileWatcher, buildService, testRunner, impactAnalyzer, state,
               null, null, false, NullActivityEventSink.Instance)
    {
    }

    internal PistonOrchestrator(
        IFileWatcherService fileWatcher,
        IBuildService buildService,
        ITestRunnerService testRunner,
        IImpactAnalyzer impactAnalyzer,
        PistonState state,
        ICoverageStore? coverageStore,
        ICoverageProcessor? coverageProcessor,
        bool coverageEnabled)
        : this(fileWatcher, buildService, testRunner, impactAnalyzer, state,
               coverageStore, coverageProcessor, coverageEnabled, NullActivityEventSink.Instance)
    {
    }

    internal PistonOrchestrator(
        IFileWatcherService fileWatcher,
        IBuildService buildService,
        ITestRunnerService testRunner,
        IImpactAnalyzer impactAnalyzer,
        PistonState state,
        ICoverageStore? coverageStore,
        ICoverageProcessor? coverageProcessor,
        bool coverageEnabled,
        IActivityEventSink activitySink,
        EngineScheduler? scheduler = null,
        IWorkspace? workspace = null)
    {
        _fileWatcher = fileWatcher;
        _buildService = buildService;
        _testRunner = testRunner;
        _impactAnalyzer = impactAnalyzer;
        _state = state;
        _coverageStore = coverageStore;
        _coverageProcessor = coverageProcessor;
        _coverageEnabled = coverageEnabled;
        _activitySink = activitySink;
        if ((scheduler is null) != (workspace is null))
        {
            throw new ArgumentException("The scheduler and workspace must be supplied together.");
        }
        _scheduler = scheduler;
        _workspace = workspace;

        _fileWatcher.FileChanged += OnFileChanged;
        _impactAnalyzer.SourceScopeChanged += OnSourceScopeChanged;
    }

    private void OnSourceScopeChanged(SourceInputScope? scope)
    {
        lock (_lifecycleLock)
        {
            if (_resetCompletion is null && !_disposed)
            {
                _fileWatcher.UpdateScope(scope);
            }
        }
    }

    /// <summary>
    /// The source inputs of <paramref name="solutionDir"/>: the loaded graph's project scope, or every file
    /// under the directory until a graph for it has loaded.
    /// </summary>
    internal SourceInputScope SourceScopeFor(string solutionDir)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(solutionDir));
        return _impactAnalyzer.SourceScope is { } scope
            && string.Equals(scope.Root, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? scope
            : SourceInputScope.ForDirectory(root);
    }

    private SourceFingerprint? ComputeSource(string solutionDir) =>
        SourceFingerprinter.TryCompute(SourceScopeFor(solutionDir));

    public async Task StartAsync(string solutionPath)
    {
        _solutionPath = solutionPath;
        _state.UpdateSnapshot(snapshot => snapshot with { SolutionPath = solutionPath });

        RestoreSavedResults();
        ArtifactStore?.Prune(_state.RecentRuns, _state.TestSuites);

        var solutionDir = Path.GetDirectoryName(solutionPath)
            ?? throw new ArgumentException("Cannot resolve solution directory.", nameof(solutionPath));

        _state.UpdateSnapshot(snapshot => snapshot with { Phase = PistonPhase.Watching });
        _state.NotifyChanged();

        // Initialize the coverage store when enabled
        if (_coverageEnabled && _coverageStore is not null)
        {
            try
            {
                await _coverageStore.InitializeAsync(solutionDir).ConfigureAwait(false);
                _coverageStoreReady = true;
                var hasCoverageData = _coverageStore.GetReportFiles().Count > 0;
                _state.UpdateSnapshot(snapshot => snapshot with
                {
                    HasCoverageData = hasCoverageData,
                    CoverageError = null,
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _coverageStoreReady = false;
                var error = $"Cannot initialize coverage storage: {ex.Message}. Check .piston/piston.db and restart the engine.";
                _state.SetCoverageError(error);
                DiagnosticLog.Instance?.Write("Coverage", error);
            }
        }

        _graphInitTask = LoadGraphAsync(solutionPath, isReset: false);

        _fileWatcher.Start(solutionDir);

        RegisteredRun? startup = null;
        lock (_lifecycleLock)
        {
            if (!_disposed && _resetCompletion is null)
            {
                if (_scheduler is not null && _workspace is not null)
                {
                    _startupRunPending = true;
                    _startupProjectsPending = true;
                    QueueStartupLocked(solutionPath);
                }
                else if (_paused)
                {
                    _startupRunPending = true;
                    _startupProjectsPending = true;
                }
                else
                {
                    startup = RegisterRunLocked(null, TestRunTrigger.Startup);
                }
            }
        }

        if (startup is not null)
        {
            _ = RunTrackedAsync(solutionPath, null, startup, null);
        }
    }

    public async Task ForceRunAsync() => await RequestRunAsync().ConfigureAwait(false);

    /// <summary>
    /// Re-initialises the engine in-process: cancels the active run, clears results and coverage,
    /// reloads the solution graph, restarts file monitoring and starts a full run, which re-discovers
    /// every test project. Returns once that run is requested; the filter and run history are kept.
    /// </summary>
    public async Task ResetAsync()
    {
        var solutionPath = _solutionPath ?? throw new InvalidOperationException("Engine has not been started.");
        var solutionDir = Path.GetDirectoryName(solutionPath)
            ?? throw new InvalidOperationException("Cannot resolve solution directory.");

        TaskCompletionSource<TestRunRecord> resetCompletion;
        TaskCompletionSource graphReady;
        Task previousPipelines;
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_resetCompletion is not null)
            {
                return;
            }

            resetCompletion = new TaskCompletionSource<TestRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            graphReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Post the epoch change before releasing the lock, so requests accepted during reset
            // are queued in the new epoch rather than superseded by this reset.
            _scheduler?.Reset();
            _queuedFileChange = null;
            _queuedStartup = null;
            _queuedResetRun = null;
            _unfinishedStartupProjects = null;
            _resetCompletion = resetCompletion;
            _resetGraphReady = graphReady;
            lock (_runRecordsLock)
            {
                _resetGeneration++;
            }
            _stopping = false;
            previousPipelines = SchedulerCoordinatesOutputs() || _pipelineTokens.Count == 0
                ? Task.CompletedTask : _runningPipelinesDrained!.Task;
            if (_activePipelines++ == 0)
            {
                _pipelinesDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        try
        {
            lock (_lifecycleLock)
            {
                CancelPipelinesLocked();
                CancelBackfill();
                if (!_disposed && !_stopping)
                {
                    _fileWatcher.Stop();
                    _fileWatcher.UpdateScope(null);
                    _fileWatcher.Start(solutionDir);
                }
            }

            // Unscheduled services still need the old pipeline to release their output barrier.
            await previousPipelines.ConfigureAwait(false);
            await _runLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_graphInitTask is { } previousGraph)
                {
                    try
                    {
                        await previousGraph.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Reset cancelled the previous scheduler epoch.
                    }
                    if (ReferenceEquals(_graphInitTask, previousGraph))
                    {
                        _graphInitTask = null;
                    }
                }

                // A cancelled analysis can still be leaving the graph or coverage store. Fence
                // that short operation, but not the test process or the rest of its pipeline.
                await _graphMutationLock.WaitAsync().ConfigureAwait(false);
                _ = _graphMutationLock.Release();
                ClearResults(solutionDir, resetRunState: true);
                await InvalidateGraphAsync().ConfigureAwait(false);
            }
            finally
            {
                _ = _runLock.Release();
            }

            RegisteredRun? runRegistration = null;
            Task<TestRunRecord>? scheduledRun = null;
            WorkTicket? scheduledTicket = null;
            WorkInputStamp? scheduledStamp = null;
            TaskCompletionSource? resetRunObservation = null;
            QueuedResetRun? queuedReset = null;
            while (true)
            {
                var graphGeneration = Interlocked.Read(ref _fileChangeGeneration);
                _graphInitTask = LoadGraphAsync(solutionPath, isReset: true);
                await _graphInitTask.ConfigureAwait(false);
                var inputStamp = _scheduler is not null && _workspace is not null
                    ? CaptureFullDemandInput(solutionPath) : null;

                var reload = false;
                lock (_lifecycleLock)
                {
                    if (!_disposed && !_stopping && graphGeneration != Interlocked.Read(ref _fileChangeGeneration))
                    {
                        reload = true;
                    }
                    else
                    {
                        if (!_disposed && !_stopping)
                        {
                            _fileWatcher.UpdateScope(_impactAnalyzer.SourceScope);
                        }
                        if (!_disposed && !_stopping && _scheduler is not null && _workspace is not null)
                        {
                            scheduledStamp = inputStamp is not null
                                && inputStamp.Generation == Interlocked.Read(ref _fileChangeGeneration)
                                && SourceScopeFor(inputStamp.Scope.Root).HasSameInputs(inputStamp.Scope)
                                ? inputStamp : null;
                            scheduledRun = QueueSelectedRunLocked(solutionPath, () => null, null, null, null, null,
                                out scheduledTicket, TestRunTrigger.Forced, originTrigger: "Reset", inputStamp: scheduledStamp,
                                onStarting: cts =>
                                {
                                    if (queuedReset is not null)
                                    {
                                        queuedReset.Started = true;
                                    }
                                    if (scheduledStamp is not null
                                        && _queuedFullDemand.TryGetValue(scheduledStamp, out var demand)
                                        && ReferenceEquals(demand.Ticket, scheduledTicket))
                                    {
                                        demand.Started = cts;
                                    }
                                });
                            if (scheduledStamp is not null && scheduledTicket is not null)
                            {
                                _queuedFullDemand[scheduledStamp] = new QueuedFullDemand(scheduledRun, scheduledTicket);
                            }
                            if (scheduledTicket is not null)
                            {
                                resetRunObservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                queuedReset = new QueuedResetRun(scheduledTicket, resetRunObservation.Task);
                                _queuedResetRun = queuedReset;
                            }
                        }
                        else
                        {
                            runRegistration = !_disposed && !_stopping ? RegisterRunLocked(null, TestRunTrigger.Forced) : null;
                        }
                        FinishResetAdmissionLocked(resetCompletion, graphReady);
                    }
                }
                if (!reload)
                {
                    break;
                }

                await InvalidateGraphAsync().ConfigureAwait(false);
            }

            var runTask = scheduledRun ?? (runRegistration is null
                ? Task.FromResult(CompleteRun(CreateRunRecord(TestRunTrigger.Forced), TestRunStatus.Cancelled,
                    "Engine stopped during reset."))
                : RunTrackedAsync(solutionPath, null, runRegistration, null));
            _ = CompleteResetRequestsAsync(runTask, resetCompletion, graphReady, scheduledStamp, scheduledTicket,
                resetRunObservation, queuedReset);
        }
        catch (Exception ex)
        {
            Exception? restoreError = null;
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_resetCompletion, resetCompletion))
                {
                    _graphInitTask = null;
                    try
                    {
                        if (!_disposed && !_stopping)
                        {
                            _fileWatcher.UpdateScope(_impactAnalyzer.SourceScope);
                        }
                    }
                    catch (Exception error)
                    {
                        restoreError = error;
                    }
                    finally
                    {
                        _resetSelections.Clear();
                        _resetCompletion = null;
                        _resetGraphReady = null;
                    }
                }
            }
            var failure = restoreError is null ? ex : new AggregateException(ex, restoreError);
            _ = graphReady.TrySetException(failure);
            _ = resetCompletion.TrySetException(failure);
            if (restoreError is not null)
            {
                throw failure;
            }
            throw;
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (--_activePipelines == 0)
                {
                    _pipelinesDrained!.SetResult();
                }
                SignalPipelineChangedLocked();
            }
        }
    }

    private async Task LoadGraphAsync(string solutionPath, bool isReset)
    {
        var resetGeneration = Interlocked.Read(ref _resetGeneration);
        async Task InitializeAsync(CancellationToken ct)
        {
            await _graphMutationLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (resetGeneration != Interlocked.Read(ref _resetGeneration))
                {
                    throw new OperationCanceledException("The graph load belongs to an earlier reset.", ct);
                }
                await _impactAnalyzer.InitializeAsync(solutionPath, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!isReset && _coverageEnabled)
                {
                    AddUnknownCoverageProjects(_impactAnalyzer.GetAllTestProjectPaths(), resetGeneration);
                    _state.NotifyChanged();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException
                && !(ex is OperationCanceledException
                    && (ct.IsCancellationRequested || resetGeneration != Interlocked.Read(ref _resetGeneration))))
            {
                DiagnosticLog.Instance?.Event("Orchestrator", new DiagnosticEvent("graph-load-failed", DiagnosticSeverity.Warning, $"Graph load failed; falling back to full runs: {ex.Message}"));
            }
            finally
            {
                _ = _graphMutationLock.Release();
            }
        }

        if (_scheduler is null || _workspace is null)
        {
            await Task.Run(() => InitializeAsync(CancellationToken.None)).ConfigureAwait(false);
            _graphLoadCancelled = false;
            return;
        }

        var ticket = _scheduler.Submit(new WorkRequest(
            WorkKind.LoadGraph, isReset ? WorkLane.Interactive : WorkLane.Bulk, _workspace,
            new DelegateWorkExecutor((_, ct) => InitializeAsync(ct)))
        {
            Origin = new WorkOrigin(isReset ? "Reset" : "Startup", [], null),
            NeedsWorker = false,
        });
        lock (_lifecycleLock)
        {
            _graphLoadId = ticket.Id;
            if (_stopping || _disposed)
            {
                _scheduler.CancelIfActive(ticket.Id, "Engine stopped.");
            }
        }

        WorkResult completion;
        try
        {
            completion = await ticket.Completion.ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (_graphLoadId == ticket.Id)
                {
                    _graphLoadId = null;
                }
            }
        }

        if (completion.State == WorkState.Failed)
        {
            if (completion.Error is { } error)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
            throw new InvalidOperationException(completion.Reason ?? "Scheduled graph reload failed.");
        }
        if (completion.State is WorkState.Cancelled or WorkState.Superseded)
        {
            _graphLoadCancelled = true;
            throw new OperationCanceledException(completion.Reason ?? "The graph load was cancelled.", completion.Error);
        }

        _graphLoadCancelled = false;
    }

    // Caller holds _lifecycleLock.
    private void FinishResetAdmissionLocked(
        TaskCompletionSource<TestRunRecord> completion, TaskCompletionSource graphReady)
    {
        if (ReferenceEquals(_resetCompletion, completion))
        {
            _resetSelections.Clear();
            _resetCompletion = null;
            _resetGraphReady = null;
        }
        _ = graphReady.TrySetResult();
    }

    private async Task CompleteResetRequestsAsync(
        Task<TestRunRecord> run, TaskCompletionSource<TestRunRecord> completion, TaskCompletionSource graphReady,
        WorkInputStamp? stamp, WorkTicket? ticket, TaskCompletionSource? observation, QueuedResetRun? queuedReset)
    {
        try
        {
            _ = completion.TrySetResult(await run.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            _ = completion.TrySetException(ex);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                RemoveQueuedFullDemand(stamp, ticket);
                if (queuedReset is not null && ReferenceEquals(_queuedResetRun, queuedReset))
                {
                    _queuedResetRun = null;
                    SignalPipelineChangedLocked();
                }
                FinishResetAdmissionLocked(completion, graphReady);
            }
            _ = observation?.TrySetResult();
        }
    }

    // Resets the per-run state shown by clients together with the cleared results.
    private static EngineSnapshot ResetRunState(EngineSnapshot snapshot) =>
        snapshot with
        {
            ResourceOverlayGeneration = snapshot.ResourceOverlayGeneration + 1,
            Phase = PistonPhase.Watching,
            InProgressSuites = [],
            LastBuild = null,
            LastBuildDuration = null,
            LastTestDuration = null,
            LastTestRunnerError = null,
            TotalExpectedTests = 0,
            CompletedTests = 0,
            TotalTestProjects = 0,
            CompletedTestProjects = 0,
            TotalBuildProjects = 0,
            CompletedBuildProjects = 0,
            LastBuiltProject = null,
            ProjectStatuses = new Dictionary<string, ProjectRunStatus>(),
            ProjectResourceWaits = new Dictionary<string, TestResourceWait>(),
            ProjectProgressCounts = new Dictionary<string, TestProjectProgressCount>(),
            AffectedProjects = null,
            AffectedTestProjects = null,
            LastFileChangeTime = null,
            LastChangedFiles = null,
            VerifiedSinceChangeCount = 0,
            ImpactBackfill = null,
            LongestRunningTest = null,
            RetryStatus = null,
            CurrentRun = null,
            ActiveRuns = [],
        };

    /// <summary>
    /// Requests a full-scope run and returns its provenance record once it reaches a terminal state.
    /// Returns null when the engine has not been started.
    /// </summary>
    public async Task<TestRunRecord?> RequestRunAsync()
    {
        if (_solutionPath is null)
        {
            return null;
        }

        if (_scheduler is null || _workspace is null)
        {
            return await TriggerRunAsync(_solutionPath, null, TestRunTrigger.Forced).ConfigureAwait(false);
        }

        return (await RequestQueuedFullRunAsync(_solutionPath, "Run tests").ConfigureAwait(false)).Run;
    }

    /// <summary>
    /// Starts a run of the selected tests and returns once it is requested; the returned task completes
    /// with the run's record. Unlike file-change and forced runs it never supersedes another run.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The selection has no project ID, an ID that is not a test project, or a test whose name contains a double quote.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The engine is not ready, or a run is already in progress without a scheduler.
    /// </exception>
    public Task<TestRunRecord> RunSelectedAsync(TestSelection selection) =>
        TryRunSelected(selection) ?? throw new InvalidOperationException("A test run is already in progress.");

    /// <summary>
    /// <see cref="RunSelectedAsync"/>, except that it returns null when a run is already in progress without a scheduler.
    /// </summary>
    private Task<TestRunRecord>? TryRunSelected(
        TestSelection selection, bool deferDuringReset = true, long? expectedResetGeneration = null,
        Action<WorkTicket, WorkTicket, bool>? onQueued = null, bool queuedOnly = false,
        IReadOnlyList<string>? affectedFiles = null, CancellationToken requestCancellation = default,
        CancellationToken planningCancellation = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        lock (_lifecycleLock)
        {
            if (expectedResetGeneration is { } generation && generation != _resetGeneration)
            {
                return CancelledResetSelection(generation);
            }

            if (_resetCompletion is { } reset)
            {
                return deferDuringReset ? QueueResetSelectionLocked(selection, reset.Task) : null;
            }
        }

        var solutionPath = _solutionPath ?? throw new InvalidOperationException("The engine has not been started.");
        var selected = ResolveSelection(solutionPath, selection);
        if (_scheduler is not null && _workspace is not null)
        {
            var inputStamp = CaptureFullDemandInput(solutionPath);
            lock (_lifecycleLock)
            {
                if (expectedResetGeneration is { } generation && generation != _resetGeneration)
                {
                    return CancelledResetSelection(generation);
                }

                if (_resetCompletion is { } reset)
                {
                    return deferDuringReset ? QueueResetSelectionLocked(selection, reset.Task) : null;
                }

                var result = QueueEquivalentSelectionLocked(solutionPath, selected, inputStamp,
                    queuedOnly, out var ticket, out var existing);
                if (ticket is not null)
                {
                    var workTicket = ticket;
                    if (affectedFiles is not null && existing is not null)
                    {
                        result = QueueAttachedSelectedRunLocked(existing, affectedFiles, out var attachedTicket);
                        ticket = attachedTicket;
                        result = AwaitAttachedAffectedDemandAsync(
                            result, attachedTicket, requestCancellation, planningCancellation);
                    }
                    onQueued?.Invoke(ticket, workTicket, existing is not null);
                }
                return result;
            }
        }

        var requested = TryTriggerRun(solutionPath, null, TestRunTrigger.Targeted,
            selected, supersede: false, expectedResetGeneration);
        if (requested is null && deferDuringReset)
        {
            lock (_lifecycleLock)
            {
                if (_resetCompletion is { } reset)
                {
                    return QueueResetSelectionLocked(selection, reset.Task);
                }
            }
        }
        return requested;
    }

    private SelectedRun ResolveSelection(string solutionPath, TestSelection selection)
    {
        if (selection.ProjectIds.Count == 0)
        {
            throw new ArgumentException("Select at least one test project.", nameof(selection));
        }

        var allTestProjects = _impactAnalyzer.GetAllTestProjectPaths();
        if (allTestProjects.Count == 0)
        {
            throw new InvalidOperationException("Test projects are still loading.");
        }

        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? Path.GetFullPath(solutionPath);
        var paths = new List<string>();
        var projectIds = selection.ProjectIds.Distinct(StringComparer.Ordinal).ToList();
        foreach (var projectId in projectIds)
        {
            var path = allTestProjects.FirstOrDefault(p =>
                string.Equals(TestProjectNames.ProjectId(solutionDirectory, p), projectId, StringComparison.Ordinal));
            if (path is null)
            {
                throw new ArgumentException($"'{projectId}' is not a test project in this solution.", nameof(selection));
            }

            paths.Add(path);
        }

        var known = _state.TestSuites
            .Where(s => projectIds.Contains(s.Key, StringComparer.Ordinal))
            .SelectMany(s => s.Tests);
        return new SelectedRun(paths, TestSelectionFilter.Build(selection.Tests, known));
    }

    // Caller holds _lifecycleLock.
    private Task<TestRunRecord> QueueResetSelectionLocked(TestSelection selection, Task<TestRunRecord> reset)
    {
        foreach (var existing in _resetSelections)
        {
            if (!existing.Result.IsCompleted && existing.Ticket?.CancellationAccepted != true
                && existing.Selection.ProjectIds.SequenceEqual(selection.ProjectIds, StringComparer.Ordinal)
                && (existing.Selection.Tests is null && selection.Tests is null
                    || existing.Selection.Tests is not null && selection.Tests is not null
                    && existing.Selection.Tests.SequenceEqual(selection.Tests, StringComparer.Ordinal)))
            {
                return existing.Result;
            }
        }

        var captured = selection with
        {
            ProjectIds = [.. selection.ProjectIds],
            Tests = selection.Tests is null ? null : [.. selection.Tests],
        };
        WorkTicket? ticket = null;
        var barrier = SchedulerCoordinatesOutputs() ? _resetGraphReady!.Task : reset;
        var result = _scheduler is not null && _workspace is not null
            ? QueueSelectedRunLocked(_solutionPath!, () => ResolveSelection(_solutionPath!, captured),
                captured.ProjectIds.Count == 1 ? captured.ProjectIds[0] : null,
                captured.Tests is null ? null : string.Join(", ", captured.Tests), barrier, _resetGeneration, out ticket)
            : ReplayResetSelectionAsync(captured, _resetSelectionTail, reset, _resetGeneration);
        _resetSelections.Add((captured, result, ticket));
        if (_scheduler is null || _workspace is null)
        {
            _resetSelectionTail = result.ContinueWith(_ => { }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return result;
    }

    private async Task<TestRunRecord> ReplayResetSelectionAsync(
        TestSelection selection, Task previous, Task<TestRunRecord> reset, long resetGeneration)
    {
        await previous.ConfigureAwait(false);
        _ = await reset.ConfigureAwait(false);
        while (true)
        {
            lock (_lifecycleLock)
            {
                if (_disposed || _stopping)
                {
                    return CompleteRun(CreateRunRecord(TestRunTrigger.Targeted, resetGeneration), TestRunStatus.Cancelled,
                        "Engine stopped before the selected run started.");
                }
            }

            var requested = TryRunSelected(selection, deferDuringReset: false, expectedResetGeneration: resetGeneration);
            if (requested is not null)
            {
                return await requested.ConfigureAwait(false);
            }

            await AwaitPipelinesDrainedAsync().ConfigureAwait(false);
        }
    }

    private Task<TestRunRecord> CancelledResetSelection(long generation) =>
        Task.FromResult(CompleteRun(CreateRunRecord(TestRunTrigger.Targeted, generation), TestRunStatus.Cancelled,
            "A newer reset superseded the selected run."));

    /// <summary>
    /// Waits for the run with <paramref name="runId"/> to reach a terminal state. Returns the retained
    /// record immediately when already terminal, or null when the run is neither active nor retained.
    /// </summary>
    public async Task<TestRunRecord?> AwaitRunAsync(string runId, CancellationToken ct)
    {
        TaskCompletionSource<TestRunRecord>? waiter;
        lock (_runRecordsLock)
        {
            var finished = _state.RecentRuns.FirstOrDefault(r => r.RunId == runId);
            if (finished is not null)
            {
                return finished;
            }

            if (!_runWaiters.TryGetValue(runId, out waiter))
            {
                if (_state.CurrentRun?.RunId != runId && !_activeRunViews.ContainsKey(runId))
                {
                    return null;
                }

                waiter = new TaskCompletionSource<TestRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
                _runWaiters[runId] = waiter;
            }
        }

        return await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task AwaitExecutingPipelinesDrainedAsync(CancellationToken ct = default)
    {
        while (true)
        {
            Task? pending;
            lock (_lifecycleLock)
            {
                pending = _activePipelines != 0 ? _pipelinesDrained!.Task
                    : _queuedResetRun is { Observation.IsCompleted: false } resetRun ? resetRun.Observation : null;
            }

            if (pending is null)
            {
                return;
            }

            await pending.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal async Task AwaitPipelinesDrainedAsync(CancellationToken ct = default)
    {
        while (true)
        {
            Task? pending;
            Task? pauseChanged;
            lock (_lifecycleLock)
            {
                pending = _activePipelines != 0 ? _pipelinesDrained!.Task
                    : _queuedResetRun is { Observation.IsCompleted: false } resetRun ? resetRun.Observation
                    : (!_paused || _stopping) && _queuedFileChange is { } fileChange
                        && !fileChange.Observation.IsCompleted ? fileChange.Observation
                    : (!_paused || _stopping) && _queuedStartup is { } startup
                        && !startup.Observation.IsCompleted ? startup.Observation : null;
                pauseChanged = pending is not null && _activePipelines == 0
                    && !ReferenceEquals(pending, _queuedResetRun?.Observation)
                    && !_stopping ? _pauseChanged.Task : null;
            }

            if (pending is null)
            {
                return;
            }

            if (pauseChanged is null)
            {
                await pending.WaitAsync(ct).ConfigureAwait(false);
            }
            else if (ReferenceEquals(await Task.WhenAny(pending, pauseChanged).WaitAsync(ct).ConfigureAwait(false), pending))
            {
                await pending.ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Produces current full verification for the present source: reuses the newest qualifying
    /// terminal run, awaits an active full-scope run, or requests a forced full run. Retries a bounded
    /// number of times when the source changes or the run is superseded. Never reports a result that
    /// is not bound to the present source fingerprint as passing.
    /// </summary>
    /// <param name="timeout">Overall limit; on expiry the verdict is <see cref="VerificationVerdict.TimedOut"/> and any run continues.</param>
    /// <param name="ct">Caller cancellation; throws <see cref="OperationCanceledException"/> without cancelling the run.</param>
    public async Task<VerificationResult> VerifyAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_solutionPath is null)
        {
            return new VerificationResult(VerificationVerdict.Faulted, "Engine has not been started.",
                VerificationSource.None, 0, null, null);
        }

        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(_solutionPath)) ?? _solutionPath;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;

        var attempts = 0;
        VerificationResult? last = null;
        TestRunRecord? pending = null;
        try
        {
            while (true)
            {
                await WaitForWatcherToSettleAsync(token).ConfigureAwait(false);

                Task<TestRunRecord>? reset;
                lock (_lifecycleLock)
                {
                    reset = _resetCompletion?.Task;
                }
                if (reset is not null)
                {
                    try
                    {
                        _ = await reset.WaitAsync(token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return new VerificationResult(VerificationVerdict.Faulted,
                            $"Reset failed: {ex.GetType().Name}: {ex.Message}",
                            VerificationSource.None, attempts, null, null);
                    }
                    continue;
                }

                var verificationResetGeneration = Interlocked.Read(ref _resetGeneration);
                var verificationGeneration = Interlocked.Read(ref _fileChangeGeneration);
                var scope = SourceScopeFor(solutionDir);
                var current = SourceFingerprinter.TryCompute(scope);
                if (_fileWatcher.MonitoringError is { } monitoringError)
                {
                    return new VerificationResult(VerificationVerdict.Faulted,
                        $"File monitoring is unreliable: {monitoringError} Restart the daemon before verifying.",
                        VerificationSource.None, attempts, null, current);
                }
                string? coverageIssue;
                IReadOnlyList<string> requiredTestProjects;
                try
                {
                    var coverage = await Task.Run(
                        () => UseGraphAsync(verificationResetGeneration, token, () =>
                        {
                            var issue = _impactAnalyzer.GetVerificationCoverageIssue(_solutionPath, out var projects);
                            return (Issue: issue, Projects: projects);
                        }), CancellationToken.None)
                        .WaitAsync(token).ConfigureAwait(false);
                    coverageIssue = coverage.Issue;
                    requiredTestProjects = coverage.Projects;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested
                    && verificationResetGeneration != Interlocked.Read(ref _resetGeneration))
                {
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return new VerificationResult(VerificationVerdict.Faulted,
                        $"Could not evaluate build-input coverage: {ex.GetType().Name}: {ex.Message}",
                        VerificationSource.None, attempts, null, current);
                }

                // The refreshed graph can select different inputs (e.g. the first graph replacing the directory scope).
                if (SourceScopeFor(solutionDir) is var refreshedScope && !refreshedScope.HasSameInputs(scope))
                {
                    current = SourceFingerprinter.TryCompute(refreshedScope);
                }

                if (_fileWatcher.MonitoringError is { } decisionMonitoringError)
                {
                    return new VerificationResult(VerificationVerdict.Faulted,
                        $"File monitoring is unreliable: {decisionMonitoringError} Restart the daemon before verifying.",
                        VerificationSource.None, attempts, null, current);
                }

                if (coverageIssue is not null)
                {
                    return new VerificationResult(VerificationVerdict.NotFullScope,
                        coverageIssue, VerificationSource.None, attempts, null, current);
                }

                TestRunRecord? active;
                TestRunRecord[] activeRuns;
                IReadOnlyList<TestRunRecord> recent;
                IReadOnlyList<TestRunRecord> retainedRuns;
                lock (_runRecordsLock)
                {
                    activeRuns = [.. _activeRunViews.Values.Select(view => view.CurrentRun!)
                        .Where(run => run.ResetGeneration == verificationResetGeneration)];
                    active = activeRuns
                        .Where(run => run.Scope == TestRunScope.Full
                            || run.Scope is null && run.Trigger != TestRunTrigger.Targeted)
                        .MaxBy(run => run.Sequence);
                    if (active is null && _state.CurrentRun is { } currentRun
                        && currentRun.ResetGeneration == verificationResetGeneration)
                    {
                        active = currentRun;
                    }
                    retainedRuns = _state.RecentRuns;
                    recent = [.. retainedRuns.Where(run => run.ResetGeneration == verificationResetGeneration)];
                }

                var decision = VerificationPolicy.Decide(
                    current, active, recent, _state.TestFilter,
                    _fileWatcher.HasPendingChanges || HasUnprocessedChanges(), requiredTestProjects);
                if (decision.Action == VerificationAction.Final)
                {
                    return new VerificationResult(decision.Verdict!.Value, decision.Reason,
                        VerificationSource.None, attempts, null, current);
                }

                IReadOnlyList<string>? verificationProjects = null;
                if (decision.Action == VerificationAction.RequestForced && current is not null
                    && !_fileWatcher.HasPendingChanges && !HasUnprocessedChanges() && requiredTestProjects.Count > 0)
                {
                    var projectInputs = await Task.Run(
                        () => CaptureProjectInputs(requiredTestProjects, token), CancellationToken.None)
                        .WaitAsync(token).ConfigureAwait(false);
                    if (projectInputs.Count == requiredTestProjects.Count)
                    {
                        var fingerprints = projectInputs.ToDictionary(pair => pair.Key, pair => pair.Value.Fingerprint, PathComparer);
                        bool ProjectIsCurrent(TestRunRecord run, TestRunProjectOutcome outcome) =>
                            HasCurrentProjectInput(run.EngineInstanceId, outcome, projectInputs);
                        var evidence = VerificationPolicy.Compose(fingerprints, recent, ProjectIsCurrent);
                        var composedSource = ComputeSource(solutionDir);
                        bool runsUnchanged;
                        bool noActiveRuns;
                        lock (_runRecordsLock)
                        {
                            var currentActive = _activeRunViews.Values.Select(view => view.CurrentRun!)
                                .Where(run => run.ResetGeneration == verificationResetGeneration)
                                .Select(run => run.RunId).ToHashSet(StringComparer.Ordinal);
                            noActiveRuns = currentActive.Count == 0 && _state.CurrentRun is null;
                            runsUnchanged = ReferenceEquals(retainedRuns, _state.RecentRuns)
                                && verificationResetGeneration == _resetGeneration
                                && currentActive.SetEquals(activeRuns.Select(run => run.RunId))
                                && (_state.CurrentRun is null || currentActive.Contains(_state.CurrentRun.RunId));
                        }

                        if (composedSource == current && runsUnchanged && !_stopping
                            && string.IsNullOrWhiteSpace(_state.TestFilter)
                            && !_fileWatcher.HasPendingChanges && !HasUnprocessedChanges()
                            && _fileWatcher.MonitoringError is null
                            && verificationResetGeneration == Interlocked.Read(ref _resetGeneration)
                            && Interlocked.Read(ref _fileChangeGeneration) == verificationGeneration)
                        {
                            var currentFullBuild = VerificationPolicy.HasCurrentFullBuild(current, recent);
                            if (noActiveRuns && evidence is not null && currentFullBuild)
                            {
                                var failed = evidence.SelectMany(e => e.Suites).SelectMany(s => s.Tests)
                                    .Count(t => t.Status == TestStatus.Failed);
                                return new VerificationResult(
                                    failed == 0 ? VerificationVerdict.Passed : VerificationVerdict.TestsFailed,
                                    failed == 0 ? null : $"{failed} test(s) failed.",
                                    VerificationSource.Composed, attempts + 1, null, composedSource)
                                {
                                    ComposedProjects = evidence,
                                };
                            }

                            if (attempts + 1 < MaxVerificationAttempts)
                            {
                                var missing = VerificationPolicy.ProjectsWithoutEvidence(fingerprints, recent, ProjectIsCurrent)
                                    .ToHashSet(PathComparer);
                                foreach (var activeRun in activeRuns)
                                {
                                    if (activeRun.Context?.TestProjects is { } projects)
                                    {
                                        missing.UnionWith(projects);
                                    }
                                    else
                                    {
                                        missing.UnionWith(requiredTestProjects);
                                    }
                                }
                                var needed = requiredTestProjects.Where(missing.Contains).ToArray();
                                if (needed.Length < requiredTestProjects.Count || !noActiveRuns && currentFullBuild)
                                {
                                    // A full build is still required, even if all project tests are current.
                                    verificationProjects = needed.Length == 0 ? [requiredTestProjects[0]] : needed;
                                }
                            }
                        }
                    }
                }

                attempts++;
                TestRunRecord? run;
                VerificationSource source;
                var projectAttempt = false;
                switch (decision.Action)
                {
                    case VerificationAction.Reuse:
                        run = decision.Run;
                        source = VerificationSource.Reused;
                        break;
                    case VerificationAction.AwaitActive:
                        pending = decision.Run;
                        source = VerificationSource.AwaitedActive;
                        try
                        {
                            var attached = AttachVerificationToStartup(decision.Run!, token);
                            run = attached is null
                                ? await AwaitRunAsync(decision.Run!.RunId, token).ConfigureAwait(false)
                                : await attached.ConfigureAwait(false);
                            if (run?.CancelledByUser == true)
                            {
                                return new VerificationResult(VerificationVerdict.Cancelled,
                                    run.StatusReason ?? "Verification was cancelled.", source, attempts, run, current);
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                        {
                            return new VerificationResult(VerificationVerdict.Faulted,
                                $"{ex.GetType().Name}: {ex.Message}", source, attempts, decision.Run, current);
                        }
                        break;
                    default:
                        source = VerificationSource.Forced;
                        try
                        {
                            // Run the request off the caller so synchronous pipeline work (e.g. fingerprinting
                            // a large tree) cannot delay the timeout.
                            if (verificationProjects is null)
                            {
                                var requested = await Task.Run(
                                    () => RequestQueuedFullRunAsync(_solutionPath, "Verify"), CancellationToken.None)
                                    .WaitAsync(token).ConfigureAwait(false);
                                run = requested.Run;
                                if (requested.CancelledByUser)
                                {
                                    return new VerificationResult(VerificationVerdict.Cancelled,
                                        run?.StatusReason ?? "Verification was cancelled.", source, attempts, run, current);
                                }
                            }
                            else
                            {
                                projectAttempt = true;
                                var requested = await Task.Run(
                                    () => TryRequestVerificationProjectsAsync(_solutionPath, verificationProjects),
                                    CancellationToken.None).WaitAsync(token).ConfigureAwait(false);
                                run = requested?.Run;
                                if (requested?.CancelledByUser == true)
                                {
                                    return new VerificationResult(VerificationVerdict.Cancelled,
                                        run?.StatusReason ?? "Verification was cancelled.", source, attempts, run, current);
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            return new VerificationResult(VerificationVerdict.Faulted,
                                $"{ex.GetType().Name}: {ex.Message}", source, attempts, _state.LastRun, current);
                        }
                        break;
                }

                pending = null;
                if (run is null)
                {
                    if (attempts >= MaxVerificationAttempts)
                    {
                        return new VerificationResult(VerificationVerdict.Stale,
                            $"The awaited run is no longer retained. Gave up after {attempts} attempt(s); " +
                            "no current full result exists for the present source.",
                            source, attempts, last?.Run, current);
                    }

                    continue;
                }

                if (source == VerificationSource.AwaitedActive)
                {
                    bool newerRun;
                    lock (_runRecordsLock)
                    {
                        newerRun = _activeRunViews.Values.Any(view => view.CurrentRun!.ResetGeneration == verificationResetGeneration
                                && view.CurrentRun.Sequence > run.Sequence)
                            || _state.RecentRuns.Any(record => record.ResetGeneration == verificationResetGeneration
                                && !record.Restored && record.Sequence > run.Sequence);
                    }
                    if (newerRun)
                    {
                        continue;
                    }
                }

                if (run.ResetGeneration != verificationResetGeneration
                    || verificationResetGeneration != Interlocked.Read(ref _resetGeneration))
                {
                    last = new VerificationResult(VerificationVerdict.Stale,
                        "Reset superseded the verification run.", source, attempts, run, current);
                    if (attempts >= MaxVerificationAttempts)
                    {
                        return last;
                    }
                    continue;
                }

                var after = ComputeSource(solutionDir);
                if (projectAttempt && after == current && run.Status == TestRunStatus.Completed
                    && run.Freshness == ResultFreshness.Current && run.InputCoverageVerified
                    && !run.IsFiltered && run.Context is { BuildTargets: null }
                    && _fileWatcher.MonitoringError is null && !_fileWatcher.HasPendingChanges
                    && !HasUnprocessedChanges())
                {
                    if (activeRuns.Length > 0)
                    {
                        _ = await Task.WhenAll(activeRuns.Select(activeRun => AwaitRunAsync(activeRun.RunId, token)))
                            .ConfigureAwait(false);
                    }
                    continue;
                }

                var evaluation = after != current
                    ? new VerificationEvaluation(VerificationVerdict.Stale, true,
                        "Source changed after build-input coverage was evaluated.")
                    : projectAttempt
                        ? EvaluateVerificationProjectRun(run)
                        : VerificationPolicy.Evaluate(run, after, requiredTestProjects);
                if (_fileWatcher.MonitoringError is { } afterMonitoringError)
                {
                    evaluation = new VerificationEvaluation(VerificationVerdict.Faulted, false,
                        $"File monitoring is unreliable: {afterMonitoringError} Restart the daemon before verifying.");
                }
                if (evaluation.Verdict == VerificationVerdict.Passed
                    && (_fileWatcher.HasPendingChanges || HasUnprocessedChanges()
                        || verificationResetGeneration != Interlocked.Read(ref _resetGeneration)
                        || Interlocked.Read(ref _fileChangeGeneration) != verificationGeneration))
                {
                    evaluation = new VerificationEvaluation(VerificationVerdict.Stale, true,
                        "File changes were observed while verifying the result.");
                }
                last = new VerificationResult(evaluation.Verdict, evaluation.Reason, source, attempts, run, after);
                if (!evaluation.Retryable || _stopping || attempts >= MaxVerificationAttempts)
                {
                    if (evaluation.Retryable && !_stopping && attempts >= MaxVerificationAttempts)
                    {
                        // Retries exhausted: whatever the last run's own status, no current full result exists.
                        last = last with
                        {
                            Verdict = VerificationVerdict.Stale,
                            Reason = $"{evaluation.Reason} Gave up after {attempts} attempt(s); the source may still be changing.",
                        };
                    }

                    return last;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var activeRun = pending ?? _state.CurrentRun;
            return new VerificationResult(VerificationVerdict.TimedOut,
                $"No current full result within {timeout.TotalSeconds:0.#}s" +
                (activeRun is null ? "." : $"; run {activeRun.RunId} is still {activeRun.Status} and continues.") +
                (last?.Reason is { } previous ? $" Previous attempt: {last.Verdict}: {previous}" : ""),
                last?.Source ?? VerificationSource.None, attempts, activeRun ?? last?.Run, last?.SourceFingerprint);
        }
    }

    private async Task<FullRunRequest> RequestQueuedFullRunAsync(string solutionPath, string originTrigger)
    {
        Task<TestRunRecord>? activeReset;
        lock (_lifecycleLock)
        {
            activeReset = _resetCompletion?.Task;
        }
        if (activeReset is not null)
        {
            return new(await activeReset.ConfigureAwait(false), false);
        }

        var inputStamp = _scheduler is not null && _workspace is not null
            ? await Task.Run(() => CaptureFullDemandInput(solutionPath)).ConfigureAwait(false)
            : null;
        while (true)
        {
            Task<TestRunRecord>? requested = null;
            WorkTicket? ticket = null;
            Task? wait = null;
            RegisteredRun? registration = null;
            lock (_lifecycleLock)
            {
                if (_disposed || _stopping)
                {
                    return new(null, false);
                }

                if (_resetCompletion is { } reset)
                {
                    requested = reset.Task;
                }
                else if (_scheduler is not null && _workspace is not null)
                {
                    var stamp = inputStamp is not null
                        && inputStamp.Generation == Interlocked.Read(ref _fileChangeGeneration)
                        && SourceScopeFor(inputStamp.Scope.Root).HasSameInputs(inputStamp.Scope)
                        ? inputStamp : null;
                    var snapshot = _state.Snapshot;
                    if (stamp is not null && _queuedFullDemand.TryGetValue(stamp, out var existing)
                        && !existing.Result.IsCompleted && !existing.Ticket.CancellationAccepted
                        && (existing.Started is null
                            || (existing.MatchingRunId is { } runId
                                && _pipelineTokens.Contains(existing.Started)
                                && !existing.Started.IsCancellationRequested
                                && GetActiveRun(runId) is { Scope: TestRunScope.Full, Context: { } context } active
                                && active.RunId == runId
                                && string.Equals(context.UserFilter,
                                    string.IsNullOrWhiteSpace(snapshot.TestFilter) ? null : snapshot.TestFilter,
                                    StringComparison.Ordinal))))
                    {
                        requested = existing.Result;
                        ticket = existing.Ticket;
                        _scheduler.Note(ticket.Id, "Attached equivalent full-run request.");
                    }
                    else if (FindAttachableStartupLocked(stamp) is { } startup)
                    {
                        requested = QueueAttachedFullRunLocked(
                            startup.Demand, stamp!, originTrigger, startup.Run.RunId, WorkLane.Bulk, null, out ticket);
                        _queuedFullDemand[stamp!] = new QueuedFullDemand(requested, ticket)
                        {
                            Started = startup.Demand.Started,
                            MatchingRunId = startup.Run.RunId,
                        };
                    }
                    if (requested is null)
                    {
                        requested = QueueSelectedRunLocked(solutionPath, () => null, null, null, null, null,
                            out ticket, TestRunTrigger.Forced, originTrigger: originTrigger, inputStamp: stamp,
                            onStarting: cts =>
                            {
                                if (stamp is not null && _queuedFullDemand.TryGetValue(stamp, out var demand)
                                    && ReferenceEquals(demand.Ticket, ticket))
                                {
                                    demand.Started = cts;
                                }
                            });
                        if (stamp is not null && ticket is not null)
                        {
                            _queuedFullDemand[stamp] = new QueuedFullDemand(requested, ticket);
                        }
                    }
                }
                else if (_activePipelines == 0)
                {
                    registration = RegisterRunLocked(null, TestRunTrigger.Forced);
                }
                else
                {
                    wait = _pipelinesDrained!.Task;
                }
            }

            if (requested is not null)
            {
                try
                {
                    var run = await requested.ConfigureAwait(false);
                    var completion = ticket is null ? null : await ticket.Completion.ConfigureAwait(false);
                    return new(run, run?.CancelledByUser == true
                        || completion is { State: WorkState.Cancelled, CancellationOrigin: WorkCancellationOrigin.User });
                }
                finally
                {
                    lock (_lifecycleLock)
                    {
                        RemoveQueuedFullDemand(inputStamp, ticket);
                    }
                }
            }

            if (registration is not null)
            {
                return new(await RunTrackedAsync(solutionPath, null, registration, null)
                    .ConfigureAwait(false), false);
            }

            await wait!.ConfigureAwait(false);
        }
    }

    private sealed record FullRunRequest(TestRunRecord? Run, bool CancelledByUser);

    private async Task<FullRunRequest?> TryRequestVerificationProjectsAsync(string solutionPath, IReadOnlyList<string> projects)
    {
        var selection = new SelectedRun(projects, null) { BuildFullSolution = true };
        var inputStamp = _scheduler is not null && _workspace is not null
            ? CaptureFullDemandInput(solutionPath) : null;
        Task<TestRunRecord>? requested = null;
        WorkTicket? ticket = null;
        lock (_lifecycleLock)
        {
            if (_resetCompletion is not null)
            {
                return null;
            }

            if (_scheduler is not null && _workspace is not null)
            {
                requested = QueueSelectedRunLocked(solutionPath, () => selection,
                    selection.TestProjectPaths.Count == 1 ? selection.TestProjectPaths[0] : null,
                    selection.Filter, null, null, out ticket, TestRunTrigger.Forced, originTrigger: "Verify",
                    inputStamp: inputStamp, concurrentVerification: true);
            }
        }

        requested ??= TryTriggerRun(solutionPath, null, TestRunTrigger.Forced, selection, supersede: false);
        if (requested is null)
        {
            return null;
        }

        var run = await requested.ConfigureAwait(false);
        var completion = ticket is null ? null : await ticket.Completion.ConfigureAwait(false);
        return new(run, run?.CancelledByUser == true
            || completion is { State: WorkState.Cancelled, CancellationOrigin: WorkCancellationOrigin.User });
    }

    private static VerificationEvaluation EvaluateVerificationProjectRun(TestRunRecord run)
    {
        if (run.Status == TestRunStatus.Faulted)
        {
            return new(VerificationVerdict.Faulted, false, run.StatusReason ?? "The run faulted.");
        }
        if (run.Status is TestRunStatus.Cancelled or TestRunStatus.Queued or TestRunStatus.Running)
        {
            return new(VerificationVerdict.Cancelled, !run.CancelledByUser, run.StatusReason ?? "The run did not finish.");
        }
        if (run.Freshness != ResultFreshness.Current || !run.InputCoverageVerified
            || run.IsFiltered || run.Context is not { BuildTargets: null })
        {
            return new(VerificationVerdict.Stale, true, run.FreshnessReason ?? "The project run is not current.");
        }

        return run.Status switch
        {
            TestRunStatus.BuildFailed => new(VerificationVerdict.BuildFailed, false, run.StatusReason ?? "Build failed."),
            TestRunStatus.Incomplete => new(VerificationVerdict.Incomplete, false, run.StatusReason ?? "Run was incomplete."),
            _ => new(VerificationVerdict.Stale, true, "Project evidence must be rechecked against the current graph."),
        };
    }

    private async Task WaitForWatcherToSettleAsync(CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + VerificationSettleTimeout;
        while (_fileWatcher.MonitoringError is null
            && _fileWatcher.HasPendingChanges && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    internal void ClearResults(string solutionDirectory, string? solutionPath = null, bool resetRunState = false)
    {
        lock (_lifecycleLock)
        {
            CancelBackfill();
        }

        _artifactPublicationLock.Wait();
        try
        {
            _coverageLock.Wait();
            _state.BeginResultsUpdate();
            try
            {
                try
                {
                    SqliteCoverageStore.Clear(solutionDirectory);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    ReportCoverageStorageFailure("clearing coverage", ex);
                    throw;
                }

                lock (_runRecordsLock)
                {
                    _ = Interlocked.Increment(ref _resultsGeneration);
                    _restoredBaseline = [];
                    if (ResultsStore is { } savedResultsStore)
                    {
                        savedResultsStore.Clear();
                    }
                    else if ((solutionPath ?? _solutionPath) is { } resultsSolutionPath)
                    {
                        SavedResultsStore.Delete(resultsSolutionPath, message => DiagnosticLog.Instance?.Write("Results", message));
                    }

                    ArtifactStore?.Clear();
                    _publishedRunSequences.Clear();
                    _publishedProjectSequences.Clear();
                    _completeProjectSequences.Clear();
                    if (resetRunState)
                    {
                        _buildBaseline = null;
                        _backfillFailed.Clear();
                        _activeRunViews.Clear();
                    }

                    _state.UpdateSnapshot(snapshot =>
                    {
                        var cleared = snapshot with
                        {
                            TestSuites = [],
                            LastRunTime = null,
                            LastRun = snapshot.LastRun is { } lastRun
                                ? lastRun.Restored ? null : ClearRunArtifacts(lastRun)
                                : null,
                            RecentRuns = snapshot.RecentRuns.Where(run => !run.Restored).Select(ClearRunArtifacts).ToList(),
                            HasCoverageData = false,
                            CoverageImpactDetail = null,
                            ProjectCoverage = new Dictionary<string, ProjectCoverageStatus>(StringComparer.Ordinal),
                        };
                        return resetRunState ? ResetRunState(cleared) : cleared;
                    });
                }
            }
            finally
            {
                _state.EndResultsUpdate();
                _ = _coverageLock.Release();
            }
        }
        finally
        {
            _ = _artifactPublicationLock.Release();
        }
        _state.NotifyChanged();
    }

    private static TestRunRecord ClearRunArtifacts(TestRunRecord run) => run with
    {
        Suites = run.Suites.Select(suite => suite with
        {
            Tests = suite.Tests.Select(test => test with
            {
                Attachments = test.Attachments.Select(attachment => attachment.Retained
                    ? attachment with { Path = null, Retained = false, NotRetainedReason = "Results were cleared." }
                    : attachment).ToList(),
            }).ToList(),
        }).ToList(),
    };

    private void RestoreSavedResults()
    {
        try
        {
            if (ResultsStore?.TryLoad() is not { } saved)
            {
                return;
            }

            var freshnessReason =
                $"Restored from the previous Piston session (saved {saved.SavedAt:O}); not re-verified since restart.";
            var suites = saved.TestSuites.Select(s => s with { Restored = true }).ToList();
            _restoredBaseline = suites;
            var lastRun = saved.LastRun is null
                ? null
                : saved.LastRun with
                {
                    Sequence = 0,
                    Restored = true,
                    Freshness = ResultFreshness.Unknown,
                    FreshnessReason = freshnessReason,
                    Suites = saved.LastRun.Suites.Select(s => s with { Restored = true }).ToList(),
                };

            _state.Update(snapshot => snapshot with
            {
                TestSuites = suites,
                LastRunTime = saved.LastRunTime,
                LastBuildDuration = saved.LastBuildDuration,
                LastTestDuration = saved.LastTestDuration,
                LastBuild = saved.LastBuild,
                LastRun = lastRun,
                RecentRuns = lastRun is null ? [] : [lastRun],
                VerifiedSinceChangeCount = 0,
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Instance?.Write("Results",
                $"Cannot restore saved results: {ex.GetType().Name}: {ex.Message}; starting without saved results.");
        }
    }

    /// <summary>Absolute paths of the solution's test projects; empty until the project graph has loaded.</summary>
    internal IReadOnlyList<string> GetTestProjectPaths() => _impactAnalyzer.GetAllTestProjectPaths();

    /// <summary>What a run triggered by changes to <paramref name="filePaths"/> would select, without changing state.</summary>
    internal ImpactAnalysisResult PlanAffected(IReadOnlyList<string> filePaths) =>
        _impactAnalyzer.Preview([.. filePaths.Select(p => new FileChangeEvent(
            p, File.Exists(p) ? WatcherChangeTypes.Changed : WatcherChangeTypes.Deleted, DateTimeOffset.UtcNow))]);

    /// <summary>Returns the coverage report, or null when coverage is disabled.</summary>
    internal CoverageReportSnapshot? GetCoverageReport()
    {
        if (_coverageStore is null)
        {
            return null;
        }

        ThrowIfCoverageUnavailable();
        IReadOnlyList<CoverageFileSummary> files;
        _coverageLock.Wait();
        try
        {
            files = _coverageStore.GetReportFiles();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            ReportCoverageStorageFailure("reading the coverage report", ex);
            throw;
        }
        finally
        {
            _ = _coverageLock.Release();
        }

        return new CoverageReportSnapshot([.. files.Select(WithCurrentStaleness)]);
    }

    /// <summary>
    /// Returns the coverage of <paramref name="filePath"/>, or null when coverage is disabled or the file
    /// was not measured.
    /// </summary>
    internal FileCoverageSnapshot? GetFileCoverage(string filePath)
    {
        if (_coverageStore is null)
        {
            return null;
        }

        ThrowIfCoverageUnavailable();
        CoverageFileSummary? file;
        IReadOnlyList<LineCoverage> lines;
        IReadOnlyList<LineSpan> staleLines;
        _coverageLock.Wait();
        try
        {
            file = _coverageStore.GetReportFile(filePath);
            lines = file is null ? [] : _coverageStore.GetReportLines(filePath);
            staleLines = file is null ? [] : _coverageStore.GetReportStaleLines(filePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            ReportCoverageStorageFailure("reading file coverage", ex);
            throw;
        }
        finally
        {
            _ = _coverageLock.Release();
        }

        return file is null
            ? null
            : new FileCoverageSnapshot(WithCurrentStaleness(file), lines)
            {
                StaleLines = [.. staleLines.Select(range => new CoveredLineRange(range.Start, range.End))],
            };
    }

    /// <summary>
    /// Returns the tests the impact map credits with executing <paramref name="filePath"/>, or null when coverage is
    /// disabled.
    /// </summary>
    internal IReadOnlyList<CoveringTest>? GetCoveringTests(string filePath)
    {
        if (_coverageStore is not IImpactMapStore store)
        {
            return null;
        }

        ThrowIfCoverageUnavailable();
        IReadOnlyList<ImpactExecutor> executors;
        _coverageLock.Wait();
        try
        {
            executors = store.GetTestsExecuting(filePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            ReportCoverageStorageFailure("reading test coverage", ex);
            throw;
        }
        finally
        {
            _ = _coverageLock.Release();
        }

        if (executors.Count == 0)
        {
            return [];
        }

        return [.. executors.Select(e => new CoveringTest(
            e.TestFqn,
            e.ProjectPath,
            e.Granularity.ToString().ToLowerInvariant(),
            [.. e.Spans.Select(s => new CoveredLineRange(s.Start, s.End))],
            e.IsUnitCurrent && e.IsContentCurrent,
            e.Branches is null
                ? null
                : [.. e.Branches.Select(b => new BranchEvidence(b.Line, b.Covered, b.Total))]))];
    }

    /// <summary>
    /// One run-granularity impact unit per test project. A project's unit is replaced only when all its tests ran
    /// cleanly; otherwise the run adds to what is stored.
    /// </summary>
    internal static IReadOnlyList<CoverageRunUnit> RunImpactUnits(
        IReadOnlyList<ProjectTestResult> projects,
        string solutionPath,
        IReadOnlyList<string> reportPaths,
        IReadOnlyList<string> testFqns,
        string? filter,
        IReadOnlyList<TestSuite>? knownSuites = null)
    {
        var filtered = !string.IsNullOrWhiteSpace(filter);
        if (projects.Count == 0)
        {
            return [new CoverageRunUnit(solutionPath, RunUnitKey, reportPaths, testFqns, Merge: true)
            {
                IsFiltered = filtered,
                ProjectRunComplete = false,
            }];
        }

        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath));
        return [.. projects.Where(p => !p.Superseded && !p.Cancelled).Select(p =>
        {
            var executed = p.Suites.SelectMany(s => s.Tests).ToList();
            var projectId = solutionDir is null
                ? TestProjectNames.SuiteName(p.ProjectPath)
                : TestProjectNames.ProjectId(solutionDir, p.ProjectPath);
            var known = !filtered
                ? executed
                : knownSuites is null
                    ? []
                    : knownSuites
                        .Where(s => string.Equals(s.ProjectId ?? s.Name, projectId, StringComparison.Ordinal))
                        .SelectMany(s => s.Tests)
                        .ToList();
            var projectRunComplete = ProjectRunCompleted(p) && p.CoverageIssue is null;

            return new CoverageRunUnit(
                p.ProjectPath,
                RunUnitKey,
                p.CoverageReportPaths,
                [.. executed
                    .Where(t => t.Status is TestStatus.Passed or TestStatus.Failed or TestStatus.Skipped)
                    .Select(t => t.FullyQualifiedName).Distinct(StringComparer.Ordinal)],
                Merge: filtered || !projectRunComplete || executed.Any(t => t.Status == TestStatus.Failed),
                MethodsComplete: filtered && projectRunComplete)
            {
                ExecutedResults = executed,
                KnownProjectResults = known,
                IsFiltered = filtered,
                ProjectRunComplete = projectRunComplete,
            };
        })];
    }

    private const string RunUnitKey = "run";

    /// <summary>Flags a file stale when its content no longer matches what was measured, e.g. after edits while stopped.</summary>
    private static CoverageFileSummary WithCurrentStaleness(CoverageFileSummary file)
    {
        var content = ImpactContent.TryRead(file.FilePath);
        if (content is null)
        {
            return file with { IsStale = true };
        }

        return (file.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !file.IsStale)
            || string.Equals(file.SnapshotHash ?? file.ContentHash, ImpactContent.Hash(content), StringComparison.Ordinal)
            ? file
            : file with { IsStale = true };
    }

    private void ThrowIfCoverageUnavailable()
    {
        if (_state.CoverageError is { } error)
        {
            throw new InvalidOperationException(error);
        }
    }

    internal async Task<CoverageProcessingResult> ProcessCoverageAsync(
        long runId,
        IReadOnlyList<string> reportPaths,
        IReadOnlyList<string> testFqns,
        bool isFullRun = false,
        CoverageImpactOptions? impact = null,
        Func<Action, bool>? commit = null)
    {
        var processor = _coverageProcessor
            ?? throw new InvalidOperationException("Coverage processing is not enabled.");
        var store = _coverageStore
            ?? throw new InvalidOperationException("Coverage storage is not enabled.");
        await _coverageLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var solutionDir = _solutionPath is null ? null : Path.GetDirectoryName(_solutionPath);
            var result = await processor.ProcessCoverageAsync(runId, reportPaths, testFqns, store, isFullRun, solutionDir, impact, commit)
                .ConfigureAwait(false);
            var hasCoverageData = store.GetReportFiles().Count > 0;
            _state.UpdateSnapshot(snapshot => snapshot with { HasCoverageData = hasCoverageData });
            return result;
        }
        finally
        {
            _ = _coverageLock.Release();
        }
    }

    private static bool ProjectRunCompleted(ProjectTestResult project)
    {
        var tests = project.Suites.SelectMany(suite => suite.Tests).ToList();
        return !project.Superseded && !project.Cancelled && !project.Crashed && project.TimedOut is null && project.RunnerError is null
            && tests.Count > 0 && tests.All(test => test.Status is not (TestStatus.NotRun or TestStatus.Running));
    }

    internal void AddUnknownCoverageProjects(IReadOnlyList<string> projects, long? resetGeneration = null)
    {
        lock (_runRecordsLock)
        {
            if (resetGeneration is { } generation && generation != _resetGeneration)
            {
                return;
            }

            var existing = _state.Snapshot.ProjectCoverage;
            if (projects.All(existing.ContainsKey))
            {
                return;
            }

            _state.BeginResultsUpdate();
            try
            {
                _state.UpdateSnapshot(snapshot =>
                {
                    var updated = new Dictionary<string, ProjectCoverageStatus>(snapshot.ProjectCoverage, StringComparer.Ordinal);
                    foreach (var project in projects)
                    {
                        _ = updated.TryAdd(project, new ProjectCoverageStatus(project, CoverageCollectionStatus.Unknown,
                            "The project has not been measured in this engine session.", null));
                    }

                    return snapshot with { ProjectCoverage = updated };
                });
            }
            finally
            {
                _state.EndResultsUpdate();
            }
        }
    }

    private void ReportCoverageStorageFailure(string operation, Exception ex)
    {
        var error = $"Coverage {operation} failed: {ex.Message}. Check coverage storage and restart the engine.";
        _state.SetCoverageError(error);
        DiagnosticLog.Instance?.Write("Coverage", error);
    }

    private IReadOnlyDictionary<string, ProjectCoverageStatus> UpdateProjectCoverage(
        IReadOnlyDictionary<string, ProjectCoverageStatus> previous,
        IReadOnlyList<ProjectTestResult> projects,
        IReadOnlyList<string>? targets,
        bool fullRun,
        bool filtered,
        CoverageProcessingResult? processed,
        string? processingError,
        bool sourceUnverified,
        TestRunRecord run)
    {
        var updated = fullRun && !filtered && targets is not null
            ? new Dictionary<string, ProjectCoverageStatus>(StringComparer.Ordinal)
            : new Dictionary<string, ProjectCoverageStatus>(previous, StringComparer.Ordinal);

        if (processingError is not null)
        {
            foreach (var (path, status) in updated.ToArray())
            {
                updated[path] = status with
                {
                    Status = CoverageCollectionStatus.Unknown,
                    Message = "Coverage storage failed; run this project again after the error is resolved.",
                };
            }
        }

        foreach (var project in projects)
        {
            var old = previous.GetValueOrDefault(project.ProjectPath);
            CoverageCollectionStatus status;
            string? message;
            if (processingError is not null)
            {
                status = CoverageCollectionStatus.Failed;
                message = processingError;
            }
            else if (project.Superseded)
            {
                status = CoverageCollectionStatus.Unknown;
                message = "The project was superseded; run it again to verify coverage.";
            }
            else if (project.Cancelled)
            {
                status = CoverageCollectionStatus.Unknown;
                message = "The project was cancelled; run it again to verify coverage.";
            }
            else if (!ProjectRunCompleted(project))
            {
                status = CoverageCollectionStatus.Failed;
                message = project.RunnerError ?? project.CoverageIssue
                    ?? "The project did not complete all selected tests, so its coverage is incomplete.";
            }
            else if (project.CoverageReportPaths.Count == 0)
            {
                status = CoverageCollectionStatus.Unavailable;
                message = project.CoverageIssue ?? "The test run produced no Cobertura coverage report.";
            }
            else if (project.CoverageIssue is not null)
            {
                status = CoverageCollectionStatus.Partial;
                message = project.CoverageIssue;
            }
            else if (sourceUnverified
                || (run.Freshness != ResultFreshness.Current
                    && !run.Projects.Any(outcome => PathComparer.Equals(outcome.ProjectPath, project.ProjectPath)
                        && outcome.Freshness == ResultFreshness.Current))
                || project.CoverageReportPaths.Any(path => processed?.Reports.GetValueOrDefault(path)?.SourceChanged == true))
            {
                status = CoverageCollectionStatus.Partial;
                message = run.FreshnessReason is { } reason
                    ? $"The measured sources could not be verified: {reason}"
                    : "Some measured sources changed or could not be verified during the run.";
            }
            else if (project.CoverageReportPaths
                .Select(path => processed?.Reports.GetValueOrDefault(path))
                .FirstOrDefault(report => report is null || report.Error is not null || report.FileCount == 0) is { } badReport)
            {
                status = CoverageCollectionStatus.Failed;
                message = badReport.Error ?? "The coverage report contains no measured files in this solution.";
            }
            else if (processed is null || project.CoverageReportPaths.Any(path => !processed.Reports.ContainsKey(path)))
            {
                status = CoverageCollectionStatus.Failed;
                message = "A coverage report could not be processed.";
            }
            else if (!TestProjectNames.IsProjectFile(project.ProjectPath)
                || (filtered && old?.Status != CoverageCollectionStatus.Measured))
            {
                status = CoverageCollectionStatus.Partial;
                message = "An unfiltered run of this project is needed to establish complete coverage.";
            }
            else
            {
                status = CoverageCollectionStatus.Measured;
                message = null;
                if (old?.Status != CoverageCollectionStatus.Measured)
                {
                    foreach (var key in _backfillFailed.Keys.Where(key => key.Project == project.ProjectPath))
                    {
                        _ = _backfillFailed.TryRemove(key, out _);
                    }
                }
            }

            updated[project.ProjectPath] = new ProjectCoverageStatus(project.ProjectPath, status, message, run.RunId);
        }

        if (targets is not null)
        {
            var completed = projects.Select(project => project.ProjectPath).ToHashSet(StringComparer.Ordinal);
            foreach (var target in targets.Where(target => !completed.Contains(target)))
            {
                updated[target] = new ProjectCoverageStatus(target, CoverageCollectionStatus.Unknown,
                    "The project did not return a coverage outcome for this run.", run.RunId);
            }
        }

        return updated;
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _stopping = true;
            _fileWatcher.Stop();
            CancelPipelinesLocked();
            CancelGraphLoadLocked();
            CancelScheduledDemandLocked();
            CancelBackfill();
        }

        _state.UpdateSnapshot(snapshot => snapshot with { Phase = PistonPhase.Idle });
        _state.NotifyChanged();
    }

    // Caller holds _lifecycleLock.
    private void CancelGraphLoadLocked()
    {
        if (_graphLoadId is { } id)
        {
            _scheduler!.CancelIfActive(id, "Engine stopped.");
        }
    }

    private void OnFileChanged(FileChangeBatch batch)
    {
        if (_solutionPath is null || _stopping)
        {
            return;
        }

        foreach (var change in batch.Changes)
        {
            DiagnosticLog.Instance?.Write("FileWatcher", $"{change.ChangeType}: {change.FilePath}");
        }

        var changedFiles = batch.Changes.Select(e => e.FilePath).ToList();
        long generation;
        bool invalidateAll;
        lock (_pendingChangesLock)
        {
            generation = Interlocked.Increment(ref _fileChangeGeneration);
            invalidateAll = HasUnknownSourceInputs(_impactAnalyzer.SourceScope, changedFiles);
            _sourceChangeHistory.Record(generation, [.. changedFiles], invalidateAll);
            foreach (var change in batch.Changes)
            {
                _pendingChanges[change.FilePath] = (change, generation);
            }
            _state.UpdateSnapshot(snapshot => snapshot with
            {
                LastFileChangeTime = batch.Timestamp,
                LastChangedFiles = changedFiles,
            });
        }

        _activitySink.Emit(new FileChangesDetectedActivityEvent(
            _solutionPath, changedFiles));

        // The pause check and the run registration are atomic, so a concurrent Pause() either sees this run or queues it.
        RegisteredRun? registration = null;
        var queued = false;
        lock (_lifecycleLock)
        {
            if (_disposed || _stopping)
            {
                return;
            }

            var paused = TryQueuePausedChangeLocked(batch);
            var resetting = _resetCompletion is not null;
            queued = paused || resetting;
            if (paused && !resetting && _scheduler is not null && _workspace is not null)
            {
                QueueFileChangeLocked(_solutionPath, batch, generation);
            }
            else if (queued && HasQueuedFileChangeLocked())
            {
                _scheduler!.MergeOriginFiles(_queuedFileChange!.Ticket.Id, changedFiles);
            }
            if (_scheduler is not null && _workspace is not null)
            {
                _scheduler.InvalidateInputs(_workspace, generation, changedFiles, supersedeLive: !queued,
                    invalidateAll: invalidateAll);
            }
            if (!queued && generation == Interlocked.Read(ref _fileChangeGeneration))
            {
                if (_scheduler is not null && _workspace is not null)
                {
                    CancelBackfill();
                    if (!HasQueuedFileChangeLocked())
                    {
                        foreach (var active in _pipelineTokens.Where(token => !_partialInvalidationRuns.Contains(token)).ToArray())
                        {
                            active.Cancel();
                        }
                    }
                    SignalPipelineChangedLocked();
                    QueueFileChangeLocked(_solutionPath, batch, generation);
                }
                else
                {
                    registration = RegisterRunLocked(batch, TestRunTrigger.FileChange);
                }
            }
        }

        if (queued)
        {
            _state.NotifyChanged();
        }
        else if (registration is not null)
        {
            _ = RunTrackedAsync(_solutionPath, batch, registration, null);
        }
    }

    internal static bool HasUnknownSourceInputs(SourceInputScope? scope, IReadOnlyList<string> paths)
    {
        if (scope is null || !scope.IsProjectScoped)
        {
            return true;
        }

        try
        {
            return paths.Any(path => !scope.Covers(path));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            DiagnosticLog.Instance?.Write("Scheduler", $"Cannot classify changed source inputs: {ex.Message}");
            return true;
        }
    }

    /// <summary>
    /// The changes a file-change run analyses, oldest first, and the newest change generation among them:
    /// its own batch plus every change left pending by runs that did not complete.
    /// </summary>
    private (IReadOnlyList<FileChangeEvent> Changes, long Generation) TakePendingChanges(FileChangeBatch batch)
    {
        lock (_pendingChangesLock)
        {
            var pending = _pendingChanges.Values.OrderBy(p => p.Generation).ToList();
            var changes = pending.Select(p => p.Change).ToList();

            // A full run that completed since the batch was raised has already forgotten the batch's files.
            changes.AddRange(batch.Changes.Where(c => !_pendingChanges.ContainsKey(c.FilePath)));
            return (changes, pending.Count > 0 ? pending[^1].Generation : 0);
        }
    }

    private bool HasUnprocessedChanges()
    {
        lock (_pendingChangesLock)
        {
            return _pendingChanges.Count > 0;
        }
    }

    // Changes raised later than the generation stay pending: the completed run did not see them.
    private void ForgetPendingChanges(long throughGeneration)
    {
        lock (_pendingChangesLock)
        {
            foreach (var path in _pendingChanges.Where(p => p.Value.Generation <= throughGeneration).Select(p => p.Key).ToList())
            {
                _ = _pendingChanges.Remove(path);
            }
        }
    }

    /// <summary>The test projects and filter of a <see cref="TestRunTrigger.Targeted"/> run.</summary>
    private sealed record SelectedRun(IReadOnlyList<string> TestProjectPaths, string? Filter)
    {
        public bool BuildFullSolution { get; init; }
    }

    // A superseding run is never refused, so it always starts.
    private Task<TestRunRecord> TriggerRunAsync(string solutionPath, FileChangeBatch? batch, TestRunTrigger trigger) =>
        TryTriggerRun(solutionPath, batch, trigger, selection: null, supersede: true)
        ?? throw new InvalidOperationException("A test run is already in progress.");

    /// <summary>
    /// Starts a run. With <paramref name="supersede"/> it replaces the active run; without, it returns null
    /// when a run is active.
    /// </summary>
    private Task<TestRunRecord>? TryTriggerRun(
        string solutionPath, FileChangeBatch? batch, TestRunTrigger trigger, SelectedRun? selection, bool supersede,
        long? expectedResetGeneration = null, WorkLane? lane = null)
    {
        RegisteredRun registration;
        lock (_lifecycleLock)
        {
            if (expectedResetGeneration is { } generation && generation != _resetGeneration)
            {
                return CancelledResetSelection(generation);
            }

            if (_disposed)
            {
                return Task.FromResult(CompleteRun(CreateRunRecord(trigger), TestRunStatus.Cancelled, "Engine is shutting down."));
            }

            if (_resetCompletion is { } reset)
            {
                return supersede ? reset.Task : null;
            }

            // Checked under the lock so the run cannot cancel a run that started meanwhile.
            if (!supersede && _activePipelines > 0)
            {
                return null;
            }

            registration = RegisterRunLocked(batch, trigger);
        }

        // Targeted callers acknowledge admission now; fingerprinting and publishing the first large
        // snapshot can otherwise run inline before the pipeline reaches an incomplete await.
        Task<TestRunRecord> Run() => RunTrackedAsync(solutionPath, batch, registration, selection, lane);
        return trigger == TestRunTrigger.Targeted ? Task.Run(Run) : Run();
    }

    private sealed record RegisteredRun(TestRunRecord Record, CancellationTokenSource Cts);

    // Assign sequence numbers in admission order, even if the pipelines start in a different order.
    // Caller holds _lifecycleLock and starts RunTrackedAsync outside the lock.
    private RegisteredRun RegisterRunLocked(FileChangeBatch? batch, TestRunTrigger trigger, bool concurrent = false)
    {
        var record = CreateRunRecord(trigger, _resetGeneration);
        if (_activePipelines++ == 0)
        {
            _pipelinesDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (trigger is not (TestRunTrigger.Targeted or TestRunTrigger.Forced)
            || BackfillGranularity is null || !SchedulerCoordinatesOutputs())
        {
            CancelBackfill();
        }
        var cts = new CancellationTokenSource();
        if (_pipelineTokens.Count == 0)
        {
            _runningPipelinesDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        else if (!concurrent)
        {
            CancelPipelinesLocked();
        }
        _pipelineTokens.Add(cts);
        _pipelineEpochs.Add(cts, _resetGeneration);
        _startupRunPending |= trigger == TestRunTrigger.Startup;
        _startupProjectsPending |= trigger == TestRunTrigger.Startup;
        if (trigger == TestRunTrigger.Startup)
        {
            _unfinishedStartupProjects = null;
        }
        SignalPipelineChangedLocked();
        return new RegisteredRun(record, cts);
    }

    // Caller holds _lifecycleLock.
    private void CancelPipelinesLocked()
    {
        foreach (var token in _pipelineTokens.ToArray())
        {
            token.Cancel();
        }
        SignalPipelineChangedLocked();
    }

    // Caller holds _lifecycleLock.
    private void SignalPipelineChangedLocked()
    {
        var previous = _pipelineChanged;
        _pipelineChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = previous.TrySetResult();
    }

    private async Task<TestRunRecord> RunTrackedAsync(
        string solutionPath, FileChangeBatch? batch, RegisteredRun registration, SelectedRun? selection,
        WorkLane? lane = null, Action<TestRunRecord?>? onFinishing = null,
        WorkId? pauseCoordinator = null, WorkId? priorityCoordinator = null)
    {
        var (run, cts) = registration;
        TestRunRecord? result = null;
        try
        {
            result = await RunPipelineAsync(solutionPath, batch, run, selection, cts, lane, pauseCoordinator, priorityCoordinator)
                .ConfigureAwait(false);
            return result;
        }
        finally
        {
            lock (_lifecycleLock)
            {
                onFinishing?.Invoke(result);
                _ = _pipelineTokens.Remove(cts);
                _ = _pipelineEpochs.Remove(cts);
                if (ReferenceEquals(_activeStartupInput?.Cts, cts))
                {
                    _activeStartupInput = null;
                }
                _ = _partialInvalidationRuns.Remove(cts);
                _ = _pauseCoordinatedRuns.Remove(cts);

                cts.Dispose();
                if (_pipelineTokens.Count == 0)
                {
                    _ = _runningPipelinesDrained!.TrySetResult();
                }
                SignalPipelineChangedLocked();
                if (--_activePipelines == 0)
                {
                    _pipelinesDrained!.SetResult();
                    ScheduleBackfill();
                }
            }
        }
    }

    private async Task<TestRunRecord> RunPipelineAsync(
        string solutionPath, FileChangeBatch? batch, TestRunRecord run, SelectedRun? selection,
        CancellationTokenSource newCts, WorkLane? lane, WorkId? pauseCoordinator, WorkId? priorityCoordinator)
    {
        var trigger = run.Trigger;
        run = run with
        {
            ChangedFiles = batch is null ? [] : [.. batch.Changes.Select(c => c.FilePath).Distinct(StringComparer.Ordinal)],
        };

        if (SchedulerCoordinatesOutputs())
        {
            return await RunAdmittedPipelineAsync(solutionPath, batch, trigger, selection, newCts, lane, run,
                    pauseCoordinator, priorityCoordinator)
                .ConfigureAwait(false);
        }

        // Unscheduled services still need the legacy output barrier.
        try
        {
            await _runLock.WaitAsync(newCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CompleteRun(run, TestRunStatus.Cancelled, _stopping
                ? "Engine stopped before the run started."
                : "Superseded by a newer run before it started.");
        }

        try
        {
            return await RunAdmittedPipelineAsync(solutionPath, batch, trigger, selection, newCts, lane, run,
                    pauseCoordinator, priorityCoordinator)
                .ConfigureAwait(false);
        }
        finally
        {
            _ = _runLock.Release();
        }
    }

    private async Task<TestRunRecord> RunAdmittedPipelineAsync(
        string solutionPath, FileChangeBatch? batch, TestRunTrigger trigger, SelectedRun? selection,
        CancellationTokenSource newCts, WorkLane? lane, TestRunRecord run, WorkId? pauseCoordinator, WorkId? priorityCoordinator)
    {
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? solutionPath;
        var changeGenerationAtStart = Interlocked.Read(ref _fileChangeGeneration);

        // A file-change run analyses its batch and every change that no completed run has analysed.
        IReadOnlyList<FileChangeEvent>? changes = null;
        long? testedThroughGeneration = null;
        if (batch is not null)
        {
            (changes, testedThroughGeneration) = TakePendingChanges(batch);
        }

        var startedAt = DateTimeOffset.UtcNow;
        var initialScope = SourceScopeFor(solutionDir);
        var initialSource = SourceFingerprinter.TryCompute(initialScope);
        run = run with
        {
            Status = TestRunStatus.Running,
            StartedAt = startedAt,
            ChangedFiles = changes is null ? run.ChangedFiles : [.. changes.Select(c => c.FilePath)],
        };
        PublishActiveRun(run, starting: true);

        var ctx = new RunContext
        {
            SolutionPath = solutionPath,
            Batch = batch,
            Trigger = trigger,
            Lane = lane ?? (trigger is TestRunTrigger.FileChange or TestRunTrigger.Targeted
                ? WorkLane.Interactive : WorkLane.Bulk),
            PauseCoordinator = pauseCoordinator,
            PriorityCoordinator = priorityCoordinator,
            Selection = selection,
            Cts = newCts,
            SolutionDir = solutionDir,
            ChangeGenerationAtStart = changeGenerationAtStart,
            InputStamp = initialSource is null ? null : new WorkInputStamp(initialScope, initialSource, changeGenerationAtStart),
            Changes = changes,
            Run = run,
            TestedThroughGeneration = testedThroughGeneration,
        };

        lock (_lifecycleLock)
        {
            if (trigger == TestRunTrigger.Startup && _queuedStartup is { } queuedStartup
                && ReferenceEquals(queuedStartup.Started, newCts))
            {
                queuedStartup.ActiveRunId = run.RunId;
            }
        }

        try
        {
            var early = await ScheduleAnalysisAsync(ctx).ConfigureAwait(false)
                ?? await BuildAsync(ctx).ConfigureAwait(false);
            if (early is not null)
            {
                return early;
            }

            lock (_lifecycleLock)
            {
                if (SchedulerCoordinatesOutputs()
                    && _pipelineTokens.Contains(newCts) && !newCts.IsCancellationRequested
                    && Interlocked.Read(ref _fileChangeGeneration) == changeGenerationAtStart)
                {
                    _ = _partialInvalidationRuns.Add(newCts);
                    if (trigger == TestRunTrigger.Startup && _activeStartupInput is { } startup
                        && ReferenceEquals(startup.Cts, newCts))
                    {
                        _activeStartupInput = startup with
                        {
                            ProjectInputsComplete = !ctx.Run.IsFiltered && ctx.Run.InputCoverageVerified
                                && ctx.TestTargets is { Count: > 0 } targets
                                && targets.All(ctx.ProjectInputs.ContainsKey),
                        };
                    }
                    if (ctx.BuiltBaseline is { } baseline)
                    {
                        _buildBaseline = baseline;
                    }
                    SignalPipelineChangedLocked();
                }
            }

            return await TestAsync(ctx).ConfigureAwait(false)
                ?? await ScheduleRetryAsync(ctx).ConfigureAwait(false)
                ?? await SchedulePublicationAsync(ctx).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer run or paused — reset phase cleanly
            return FinishRun(ctx, TestRunStatus.Cancelled, "Superseded by a newer run.", phase: PistonPhase.Watching);
        }
        catch (Exception ex)
        {
            _ = FinishRun(ctx, TestRunStatus.Faulted, $"{ex.GetType().Name}: {ex.Message}", phase: PistonPhase.Error);
            throw;
        }
        finally
        {
            ctx.Progress?.Dispose();
            var completedProjects = ctx.TemporaryProjects.Concat(ctx.CompletedTemporaryProjects).ToList();
            CleanUpRunnerTemporaryDirectories(completedProjects);
            if (ctx.ArtifactPublicationLockHeld)
            {
                _ = _artifactPublicationLock.Release();
            }
        }
    }

    private sealed record ActiveStartupInput(
        CancellationTokenSource Cts, string RunId, WorkInputStamp Stamp, bool ProjectInputsComplete = false);

    private void CaptureRunSourceBaseline(RunContext ctx, SourceInputScope scope)
    {
        var sourceBefore = SourceFingerprinter.TryCompute(scope);
        ctx.SourceScope = scope;
        ctx.InputStamp = sourceBefore is null
            ? null
            : new WorkInputStamp(scope, sourceBefore, ctx.ChangeGenerationAtStart);
        ctx.Run = ctx.Run with { SourceBefore = sourceBefore };

        if (ctx.InputStamp is not { } stamp)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (!_pipelineTokens.Contains(ctx.Cts) || ctx.Cts.IsCancellationRequested)
            {
                return;
            }

            if (ctx.Trigger == TestRunTrigger.Startup)
            {
                _activeStartupInput = new ActiveStartupInput(ctx.Cts, ctx.Run.RunId, stamp);
            }
            if (_queuedFullDemand.TryGetValue(stamp, out var demand) && ReferenceEquals(demand.Started, ctx.Cts))
            {
                demand.MatchingRunId = ctx.Run.RunId;
            }

            foreach (var selectedDemand in _queuedSelectedDemand)
            {
                if (selectedDemand.Stamp == stamp && ReferenceEquals(selectedDemand.Started, ctx.Cts))
                {
                    selectedDemand.MatchingRunId = ctx.Run.RunId;
                }
            }
        }
    }

    // A stage returns the finished record when it ends the run, and null when the run goes on to the next
    // stage. What a stage computes for the next one is kept on the context.

    // A coordinated automatic admission waits while its build and project work are paused.
    // Waits for the solution graph, then decides what the run builds and tests.
    private async Task<TestRunRecord?> ScheduleAnalysisAsync(RunContext ctx)
    {
        if (_scheduler is null || _workspace is null)
        {
            return await AnalyzeAsync(ctx).ConfigureAwait(false);
        }

        return await SchedulePlanStageAsync(
            ctx, new WorkOrigin(ctx.Trigger.ToString(), ctx.Run.ChangedFiles, ctx.Run.RunId),
            AnalyzeAsync, "Scheduled impact analysis failed.", pauseWithCoordinator: true).ConfigureAwait(false);
    }

    private async Task<TestRunRecord?> SchedulePlanStageAsync(
        RunContext ctx, WorkOrigin origin, Func<RunContext, Task<TestRunRecord?>> execute, string failureMessage,
        bool pauseWithCoordinator = false)
    {
        TestRunRecord? result = null;
        var ticket = _scheduler!.Submit(new WorkRequest(
            WorkKind.Plan,
            ctx.Lane,
            _workspace!,
            new DelegateWorkExecutor(async (_, token) =>
            {
                using var registration = token.Register(() =>
                {
                    if (!ctx.Ct.IsCancellationRequested)
                    {
                        ctx.Cts.Cancel();
                    }
                });
                result = await execute(ctx).ConfigureAwait(false);
            }))
        {
            Origin = origin,
            InputStamp = ctx.InputStamp,
            NeedsWorker = false,
            Automatic = pauseWithCoordinator && ctx.PauseCoordinator is not null,
            AutomaticParent = ctx.PriorityCoordinator,
            ContinueOnPause = pauseWithCoordinator,
        });
        using var cancellation = ctx.Ct.Register(() => _scheduler.CancelIfActive(ticket.Id));
        var completion = await ticket.Completion.ConfigureAwait(false);
        if (completion.State == WorkState.Failed)
        {
            if (completion.Error is { } error)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
            throw new InvalidOperationException(completion.Reason ?? failureMessage);
        }

        if (result is null && completion.State is (WorkState.Cancelled or WorkState.Superseded))
        {
            throw new OperationCanceledException(completion.Reason, completion.Error, ctx.Ct);
        }

        return result;
    }

    private async Task<TestRunRecord?> AnalyzeAsync(RunContext ctx)
    {
        var solutionPath = ctx.SolutionPath;
        var solutionDir = ctx.SolutionDir;
        var batch = ctx.Batch;
        var changes = ctx.Changes;
        var selection = ctx.Selection;
        var changeGenerationAtStart = ctx.ChangeGenerationAtStart;
        var ct = ctx.Ct;

        // Wait for the solution graph to finish loading before analyzing impact.
        // This prevents the race where AnalyzeFullRun() runs with a null graph,
        // producing empty project lists and routing the solution path to VSTest.
        Task? initTask;
        lock (_lifecycleLock)
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.Run.ResetGeneration != _resetGeneration)
            {
                throw new OperationCanceledException("The run belongs to an earlier reset.", ct);
            }
            if (_graphInitTask is null && _graphLoadCancelled)
            {
                _graphInitTask = LoadGraphAsync(solutionPath, isReset: false);
            }
            initTask = _graphInitTask;
        }

        if (initTask is not null)
        {
            var log0 = DiagnosticLog.Instance;
            log0?.Write("Orchestrator", "Waiting for graph initialization...");
            try
            {
                await initTask.ConfigureAwait(false);
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_graphInitTask, initTask))
                    {
                        _graphInitTask = null;
                    }
                }
            }
            log0?.Write("Orchestrator", "Graph initialization complete.");
        }

        ct.ThrowIfCancellationRequested();

        // Fingerprinted after the graph loads so the startup run uses the project scope, not every file.
        CaptureRunSourceBaseline(ctx, SourceScopeFor(solutionDir));
        PublishActiveRun(ctx.Run);

        if (_coverageEnabled)
        {
            AddUnknownCoverageProjects(_impactAnalyzer.GetAllTestProjectPaths(), ctx.Run.ResetGeneration);
        }

        // ── Analyzing ─────────────────────────────────────────────────────
        if (UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with { Phase = PistonPhase.Analyzing }))
        {
            _state.NotifyChanged();
        }

        var log = DiagnosticLog.Instance;
        log?.Write("Orchestrator", (changes, selection) switch
        {
            ({ } c, _) => $"TriggerRun: {c.Count} file change(s), {batch!.Changes.Count} in this batch",
            (_, { } s) => $"TriggerRun: {s.TestProjectPaths.Count} selected test project(s)",
            _ => "TriggerRun: full run (no batch)",
        });

        ImpactAnalysisResult impactResult;
        try
        {
            bool preserveStartupProjects;
            IReadOnlySet<string>? unfinishedStartupProjects;
            lock (_lifecycleLock)
            {
                preserveStartupProjects = _startupProjectsPending && ctx.Trigger == TestRunTrigger.FileChange;
                unfinishedStartupProjects = _unfinishedStartupProjects;
                if (preserveStartupProjects && HasCoordinatedStartupProjectsLocked()
                    && changes is { Count: > 0 }
                    && !changes.Any(change => SourceInputScope.IsGlobalBuildInput(change.FilePath))
                    && !HasUnknownSourceInputs(_impactAnalyzer.SourceScope, [.. changes.Select(change => change.FilePath)]))
                {
                    preserveStartupProjects = false;
                }
            }

            impactResult = await UseGraphAsync(ctx.Run.ResetGeneration, ct, () =>
            {
                // Building a test project also builds the projects it references.
                var impact = (changes, selection) switch
                {
                    ({ } c, _) => _impactAnalyzer.Analyze(c),
                    (_, { } s) => new ImpactAnalysisResult([], s.TestProjectPaths, RequiresGraphRebuild: false, IsFullRun: false),
                    _ => _impactAnalyzer.AnalyzeFullRun(),
                };

                if (preserveStartupProjects && !impact.IsFullRun)
                {
                    var changedPaths = changes?.Select(change => change.FilePath).ToArray() ?? [];
                    if (unfinishedStartupProjects is null
                        || changedPaths.Any(SourceInputScope.IsGlobalBuildInput)
                        || HasUnknownSourceInputs(_impactAnalyzer.SourceScope, changedPaths))
                    {
                        var fullImpact = _impactAnalyzer.AnalyzeFullRun();
                        impact = fullImpact with
                        {
                            RequiresGraphRebuild = fullImpact.RequiresGraphRebuild || impact.RequiresGraphRebuild,
                            Explanation = "The interrupted startup run has unfinished test projects.",
                        };
                    }
                    else
                    {
                        impact = impact with
                        {
                            AffectedTestProjectPaths = [.. impact.AffectedTestProjectPaths
                                .Concat(unfinishedStartupProjects).Distinct(PathComparer)],
                            AffectedTestFqns = null,
                            SelectionReasons = null,
                            Explanation = "The interrupted startup run has unfinished test projects.",
                        };
                    }
                }

                return impact;
            }).ConfigureAwait(false);

            if (impactResult.IsFullRun)
            {
                ctx.TestedThroughGeneration = Math.Max(ctx.TestedThroughGeneration ?? 0, changeGenerationAtStart);
            }
        }
        catch (OperationCanceledException)
        {
            return FinishRun(ctx, TestRunStatus.Cancelled, "Cancelled during impact analysis.", phase: PistonPhase.Watching);
        }

        _ = UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with
        {
            AffectedProjects = impactResult.AffectedProjectPaths.Count > 0
                ? impactResult.AffectedProjectPaths
                : null,
            AffectedTestProjects = impactResult.AffectedTestProjectPaths.Count > 0
                ? impactResult.AffectedTestProjectPaths
                : null,
        });

        log?.Write("Orchestrator",
            $"Impact: fullRun={impactResult.IsFullRun} | " +
            $"affectedProjects={impactResult.AffectedProjectPaths.Count} | " +
            $"affectedTestProjects={impactResult.AffectedTestProjectPaths.Count}");
        foreach (var tp in impactResult.AffectedTestProjectPaths)
        {
            log?.Write("Orchestrator", $"  TestProject: {Path.GetFileName(tp)}");
        }

        var buildTargets = impactResult.IsFullRun || selection?.BuildFullSolution == true
            ? null : impactResult.BuildTargetPaths;

        // When the graph is available, always enumerate individual test projects
        // so the composite strategy can route MTP projects to the MTP runner.
        // Only fall back to null (single-solution-target) when no graph is loaded.
        IReadOnlyList<string>? testTargets;
        if (impactResult.IsFullRun)
        {
            var allTestProjects = _impactAnalyzer.GetAllTestProjectPaths();
            testTargets = allTestProjects.Count > 0 ? allTestProjects : null;
        }
        else
        {
            testTargets = impactResult.AffectedTestProjectPaths;
        }

        // Build the effective test filter:
        //   - A selected run runs exactly its selection, ignoring the user's TestFilter
        //   - If Tier 3 produced FQNs, build a dotnet-test filter expression
        //   - If the user also has a TestFilter, AND the two together
        var configuredFilter = _state.TestFilter;
        var userFilter = selection is null ? configuredFilter : null;
        var effectiveFilter = selection is null
            ? BuildEffectiveFilter(impactResult, userFilter)
            : selection.Filter;

        ctx.Run = ctx.Run with
        {
            Scope = impactResult.IsFullRun ? TestRunScope.Full : TestRunScope.Selective,
            Context = new TestRunContext(
                SolutionPath: Path.GetFullPath(solutionPath),
                TestProjects: testTargets?.ToList(),
                BuildTargets: buildTargets?.ToList(),
                UserFilter: string.IsNullOrWhiteSpace(userFilter) ? null : userFilter,
                EffectiveFilter: string.IsNullOrWhiteSpace(effectiveFilter) ? null : effectiveFilter,
                CoverageSelectedTestCount: impactResult.NarrowsToTests ? impactResult.AffectedTestFqns!.Count : null,
                CoverageEnabled: _coverageEnabled,
                BuildConfiguration: "Debug",
                SdkVersion: SafeSdkVersion(solutionDir),
                Runtime: System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                OperatingSystem: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                WorkingDirectory: solutionDir,
                TestWorkingDirectories: TestWorkingDirectories(ctx, testTargets),
                SelectionExplanation: selection is not null ? "The tests were chosen explicitly." : impactResult.RunExplanation,
                SelectionReasons: selection is null && impactResult.NarrowsToTests ? impactResult.SelectionReasons : null),
        };
        if (!ctx.Run.IsFiltered)
        {
            ctx.Run = ctx.Run with
            {
                InputCoverageVerified = await UseGraphAsync(ctx.Run.ResetGeneration, ct,
                    () => IsInputCoverageVerified(solutionPath)).ConfigureAwait(false),
            };
        }

        // Analysis and the input-coverage check can refresh the graph, so the scope the build will use is
        // the run's baseline; edits made meanwhile are still caught by the watcher generation.
        if (SourceScopeFor(solutionDir) is var analyzedScope && !analyzedScope.HasSameInputs(ctx.SourceScope))
        {
            CaptureRunSourceBaseline(ctx, analyzedScope);
        }

        PublishActiveRun(ctx.Run);

        if (ct.IsCancellationRequested)
        {
            return FinishRun(ctx, TestRunStatus.Cancelled, "Cancelled after impact analysis.", phase: PistonPhase.Watching);
        }

        ctx.Impact = impactResult;
        ctx.BuildTargets = buildTargets;
        ctx.TestTargets = testTargets;
        ctx.EffectiveFilter = effectiveFilter;
        ctx.ProjectInputs = CaptureProjectInputs(testTargets, ct);
        ctx.ProjectInputStamps = ctx.ProjectInputs.ToDictionary(
            item => item.Key,
            item => new WorkInputStamp(item.Value.Scope, item.Value.Fingerprint, changeGenerationAtStart),
            PathComparer);
        return null;
    }

    private Dictionary<string, ProjectInput> CaptureProjectInputs(IReadOnlyList<string>? projects, CancellationToken ct)
    {
        var inputs = new Dictionary<string, ProjectInput>(PathComparer);
        foreach (var project in projects ?? [])
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var (scope, issue) = _impactAnalyzer.GetProjectClosureScope(project);
                if (scope is null)
                {
                    DiagnosticLog.Instance?.Write("Orchestrator", $"Cannot stamp '{project}': {issue}");
                    continue;
                }

                if (SourceFingerprinter.TryCompute(scope) is { } fingerprint)
                {
                    inputs[project] = new ProjectInput(scope, fingerprint);
                }
                else
                {
                    DiagnosticLog.Instance?.Write("Orchestrator", $"Cannot read project inputs for '{project}'.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                DiagnosticLog.Instance?.Write("Orchestrator",
                    $"Cannot stamp '{project}': {ex.GetType().Name}: {ex.Message}");
            }
        }

        return inputs;
    }

    // Builds the projects the run tests, unless the outputs of the last build are still current.
    private async Task<TestRunRecord?> BuildAsync(RunContext ctx)
    {
        var solutionPath = ctx.SolutionPath;
        var solutionDir = ctx.SolutionDir;
        var selection = ctx.Selection;
        var changeGenerationAtStart = ctx.ChangeGenerationAtStart;
        var ct = ctx.Ct;
        var log = DiagnosticLog.Instance;
        var impactResult = ctx.Impact;
        var buildTargets = ctx.BuildTargets;

        // A targeted run reuses the outputs of the last build when nothing it could
        // depend on has changed since; dotnet's own no-op build still costs seconds.
        if (selection is not null && CanReuseLastBuild(solutionPath, ctx.Run.SourceBefore, buildTargets))
        {
            log?.Write("Orchestrator", "Build skipped: sources unchanged since the last successful build.");
            _ = UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with
            {
                TotalBuildProjects = 0,
                CompletedBuildProjects = 0,
                LastBuiltProject = null,
            });
            ctx.Run = ctx.Run with { Build = new BuildResult(BuildStatus.Skipped, [], [], TimeSpan.Zero) };
            PublishActiveRun(ctx.Run);
        }
        else
        {
            lock (_lifecycleLock)
            {
                ct.ThrowIfCancellationRequested();
                if (ctx.Run.ResetGeneration != _resetGeneration)
                {
                    throw new OperationCanceledException("The run belongs to an earlier reset.", ct);
                }
                _buildBaseline = null;
                SignalPipelineChangedLocked();
            }

            // Progress counts projects by name as dotnet build reports their output.
            var expectedBuildProjects = _impactAnalyzer.GetBuildProjectPaths(buildTargets)
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var builtProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buildProgressLock = new object();
            void OnProjectBuilt(string projectName)
            {
                bool published;
                lock (buildProgressLock)
                {
                    if (!builtProjects.Add(projectName))
                    {
                        return;
                    }

                    var counted = expectedBuildProjects.Count == 0 || expectedBuildProjects.Contains(projectName);
                    published = UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with
                    {
                        CompletedBuildProjects = snapshot.CompletedBuildProjects + (counted ? 1 : 0),
                        LastBuiltProject = projectName,
                    });
                }

                if (published)
                {
                    _state.NotifyChanged();
                }
            }

            if (UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with
            {
                TotalBuildProjects = expectedBuildProjects.Count,
                CompletedBuildProjects = 0,
                LastBuiltProject = null,
                Phase = PistonPhase.Building,
            }))
            {
                _state.NotifyChanged();
            }

            BuildResult buildResult;
            try
            {
                buildResult = _buildService is ScheduledBuildService scheduled
                    ? await scheduled.BuildAsync(solutionPath, buildTargets, OnProjectBuilt,
                        ctx.Lane,
                        new Scheduling.WorkOrigin(ctx.Trigger.ToString(), ctx.Run.ChangedFiles, ctx.Run.RunId),
                        automatic: ctx.PauseCoordinator is not null, ct, ctx.InputStamp, ctx.PriorityCoordinator)
                        .ConfigureAwait(false)
                    : await _buildService.BuildAsync(solutionPath, buildTargets, OnProjectBuilt, ct).ConfigureAwait(false);
            }
            catch (ScheduledBuildCancelledException ex)
            {
                ctx.Run = ctx.Run with { CancelledByUser = true };
                return FinishRun(ctx, TestRunStatus.Cancelled, ex.Message, phase: PistonPhase.Watching);
            }
            catch (OperationCanceledException)
            {
                return FinishRun(ctx, TestRunStatus.Cancelled, "Cancelled during build.", phase: PistonPhase.Watching);
            }

            _ = UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with
            {
                LastBuild = buildResult,
                LastBuildDuration = buildResult.Duration,
            });
            ctx.Run = ctx.Run with
            {
                Build = buildResult with { Errors = buildResult.Errors.ToArray(), Warnings = buildResult.Warnings.ToArray() },
            };
            PublishActiveRun(ctx.Run);

            // A superseded build is killed and reports Failed with no diagnostics; it must
            // not be published as a build failure.
            if (ct.IsCancellationRequested)
            {
                return FinishRun(ctx, TestRunStatus.Cancelled, "Cancelled after build.", phase: PistonPhase.Watching);
            }

            _activitySink.Emit(new BuildCompletedActivityEvent(
                solutionPath,
                buildResult.Status == BuildStatus.Succeeded,
                buildResult.Duration.TotalMilliseconds,
                [.. buildResult.Errors.Take(RetentionLimits.MaxActivityBuildErrors)
                        .Select(e => RetentionLimits.TruncateHead(e, RetentionLimits.MaxActivityMessageLength)!)])
            {
                ErrorCount = buildResult.Errors.Count + buildResult.OmittedErrors,
            });

            if (buildResult.Status == BuildStatus.Failed)
            {
                await ScheduleGraphRebuildIfNeededAsync(ctx, impactResult).ConfigureAwait(false);
                return FinishRun(ctx, TestRunStatus.BuildFailed,
                    $"Build failed with {buildResult.Errors.Count + buildResult.OmittedErrors} error(s).",
                    computeAfter: true, phase: PistonPhase.Error);
            }

            // The build restored packages the graph was evaluated without (a fresh clone): reload it, so test
            // projects recognized only through package properties (xUnit v3, TUnit) are found and run.
            var graphRefreshed = await UseGraphAsync(ctx.Run.ResetGeneration, ct,
                _impactAnalyzer.RefreshGraphIfEvaluatedBeforeRestore).ConfigureAwait(false);
            if (graphRefreshed && impactResult.IsFullRun)
            {
                var allTestProjects = _impactAnalyzer.GetAllTestProjectPaths();
                var testTargets = allTestProjects.Count > 0 ? allTestProjects : null;
                ctx.TestTargets = testTargets;
                log?.Write("Orchestrator", $"Graph reloaded after restore: {testTargets?.Count ?? 0} test project(s)");
                ctx.Run = ctx.Run with
                {
                    Context = ctx.Run.Context! with
                    {
                        TestProjects = testTargets?.ToList(),
                        TestWorkingDirectories = TestWorkingDirectories(ctx, testTargets),
                    },
                };
                PublishActiveRun(ctx.Run);
            }

            // Outputs become reusable once the run finishes with stable sources (see FinishRun).
            if (ctx.Run.SourceBefore is { } builtFrom && Interlocked.Read(ref _fileChangeGeneration) == changeGenerationAtStart)
            {
                ctx.BuiltBaseline = new BuildBaseline(
                    Path.GetFullPath(solutionPath),
                    builtFrom,
                    buildTargets?.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal),
                    changeGenerationAtStart);
            }
        }

        if (_impactAnalyzer.GetRestoredTestProjectPaths() is { } identityProjects)
        {
            RunHistory?.ResolveLegacyProjects(identityProjects, solutionDir);
        }

        return null;
    }

    // Runs the tests of the affected projects and keeps what they report on the context.
    private async Task<TestRunRecord?> TestAsync(RunContext ctx)
    {
        var solutionPath = ctx.SolutionPath;
        var trigger = ctx.Trigger;
        var ct = ctx.Ct;
        var log = DiagnosticLog.Instance;
        var impactResult = ctx.Impact;
        var testTargets = ctx.TestTargets;
        var effectiveFilter = ctx.EffectiveFilter;
        var run = ctx.Run;

        // No test project depends on the change. An empty list would make the
        // runner fall back to running the whole solution, so skip testing instead.
        if (testTargets is { Count: 0 })
        {
            log?.Write("Orchestrator", "Selective run has no affected test projects; skipping tests.");
            await ScheduleGraphRebuildIfNeededAsync(ctx, impactResult).ConfigureAwait(false);
            return FinishRun(ctx, TestRunStatus.Completed,
                "No affected test projects; tests were not run.", computeAfter: true, phase: PistonPhase.Watching);
        }

        var coverageImpactDetail = impactResult.AffectedTestFqns is { Count: > 0 } fqns
            ? impactResult.SelectionReasons is { } reasons
                ? $"Tier 3: {fqns.Count} test(s) (changed lines, {string.Join("/", reasons.Values.SelectMany(r => r).Select(r => r.Granularity).Distinct().Order(StringComparer.Ordinal))}-level)"
                : $"Tier 3: {fqns.Count} test(s) (coverage)"
            : null;
        _ = UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with
        {
            Phase = PistonPhase.Testing,
            CoverageImpactDetail = coverageImpactDetail,
        });

        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? Path.GetFullPath(solutionPath);

        TimeoutPolicy?.Refresh();
        var testStart = DateTimeOffset.UtcNow;
        var progress = new TestPhaseProgress(
            new TestPhaseProgressSettings(
                _state, solutionDirectory, testTargets, effectiveFilter, _impactAnalyzer.GetTestProjectFacts)
            {
                RunId = ctx.Run.RunId,
                Time = RunningTestTime,
                CheckInterval = RunningTestCheckInterval,
                HangThreshold = EffectiveHangThreshold,
                TestTimeout = TimeoutPolicy?.Timeout,
                ProjectFinished = ctx.CompletedTemporaryProjects.Add,
                UpdateRun = update => UpdateActiveRun(ctx.Run.RunId, update),
            },
            ct);
        ctx.Progress = progress;

        var failedProjectIds = _state.TestSuites
            .Where(suite => suite.ProjectId is not null && suite.Tests.Any(test => test.Status == TestStatus.Failed))
            .Select(suite => suite.ProjectId!)
            .ToHashSet(StringComparer.Ordinal);
        var failedProjects = (testTargets ?? [])
            .Where(project => failedProjectIds.Contains(TestProjectNames.ProjectId(solutionDirectory, project)))
            .ToHashSet(StringComparer.Ordinal);
        var callbacks = progress.Callbacks with
        {
            Lane = ctx.Lane,
            Automatic = ctx.PauseCoordinator is not null,
            AutomaticParent = ctx.PriorityCoordinator,
            Origin = new Scheduling.WorkOrigin(ctx.Trigger.ToString(), ctx.Run.ChangedFiles, ctx.Run.RunId),
            FailedProjects = failedProjects,
            ProjectInputStamps = ctx.ProjectInputStamps,
            InputGeneration = ctx.ChangeGenerationAtStart,
            OnDiscardedProjectResult = project =>
            {
                CleanUpRunnerTemporaryDirectories([project]);
            },
        };
        progress.StartDiscovery(_testRunner, callbacks);

        // Generate a run ID before running tests (per plan: CreateRunId before ProcessCoverageAsync)
        var runId = 0L;
        if (_coverageEnabled && _coverageStoreReady && _state.CoverageError is null && _coverageStore is not null)
        {
            try
            {
                runId = _coverageStore.CreateRunId();
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                ReportCoverageStorageFailure("starting a coverage run", ex);
            }
        }

        IReadOnlyList<TestSuite> newSuites;
        IReadOnlyList<string> coverageReportPaths;
        IReadOnlyList<ProjectTestResult> projectResults;
        string? runnerError;
        IReadOnlyList<string> discoveryCancelled = [];
        try
        {
            var result = await _testRunner.RunTestsAsync(
                solutionPath,
                testTargets,
                effectiveFilter,
                _coverageEnabled && _coverageStoreReady && _state.CoverageError is null,
                callbacks,
                ct).ConfigureAwait(false);
            ctx.TemporaryProjects = result.Projects;
            await _artifactPublicationLock.WaitAsync(ct).ConfigureAwait(false);
            ctx.ArtifactPublicationLockHeld = true;
            coverageReportPaths = result.CoverageReportPaths;
            projectResults = result.Projects.Select(project =>
            {
                var suites = project.Suites.Select(suite => suite with
                {
                    ProjectId = TestProjectNames.IsProjectFile(project.ProjectPath)
                        ? TestProjectNames.ProjectId(solutionDirectory, project.ProjectPath) : suite.ProjectId,
                    RunId = run.RunId,
                }).ToList();
                var retainedSuites = ArtifactStore?.Retain(run.RunId, suites) ?? suites;
                var coverageIssue = project.CoverageIssue;
                if (_coverageEnabled && coverageIssue is null && project.CoverageReportPaths.Count > 0
                    && TestProjectNames.IsProjectFile(project.ProjectPath))
                {
                    var frameworkCount = _impactAnalyzer.GetTargetFrameworkCount(project.ProjectPath);
                    if (frameworkCount == 0)
                    {
                        coverageIssue = "The number of target frameworks could not be verified.";
                    }
                    else if (project.CoverageReportPaths.Count < frameworkCount)
                    {
                        coverageIssue = $"The test run produced {project.CoverageReportPaths.Count} coverage report(s) for {frameworkCount} target frameworks.";
                    }
                }

                return project with { Suites = retainedSuites, CoverageIssue = coverageIssue };
            }).ToList();
            newSuites = projectResults.Count > 0
                ? projectResults.SelectMany(project => project.Suites).ToList()
                : ArtifactStore?.Retain(run.RunId,
                    result.Suites.Select(suite => suite with { RunId = run.RunId }).ToList())
                    ?? result.Suites.Select(suite => suite with { RunId = run.RunId }).ToList();
            runnerError = result.RunnerError;
            _ = UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with { LastTestRunnerError = result.RunnerError });

            var totalTests = newSuites.SelectMany(s => s.Tests).Count();
            log?.Write("Orchestrator",
                $"TestRun complete: {totalTests} test(s) in {newSuites.Count} suite(s)" +
                (result.RunnerError is not null ? $" | runnerError={result.RunnerError}" : ""));
        }
        catch (OperationCanceledException)
        {
            return FinishRun(ctx, TestRunStatus.Cancelled, "Cancelled during test execution.", phase: PistonPhase.Watching);
        }
        finally
        {
            discoveryCancelled = await progress.CompleteAsync().ConfigureAwait(false);
        }

        foreach (var project in discoveryCancelled)
        {
            ctx.InterruptedWork[project] = ProjectRunStatus.Cancelled;
        }

        if (ct.IsCancellationRequested)
        {
            return FinishRun(ctx, TestRunStatus.Cancelled, "Cancelled after test execution; results discarded.",
                phase: PistonPhase.Watching);
        }

        ctx.TestStart = testStart;
        ctx.CoverageRunId = runId;
        ctx.NewSuites = newSuites;
        ctx.CoverageReportPaths = coverageReportPaths;
        ctx.ProjectResults = projectResults;
        ctx.RunnerError = runnerError;
        return null;
    }

    private async Task<TestRunRecord?> ScheduleRetryAsync(RunContext ctx)
    {
        if (_scheduler is null || _workspace is null || RetryFailedTests <= 0
            || !ctx.NewSuites.SelectMany(suite => suite.Tests).Any(test => test.Status == TestStatus.Failed))
        {
            return await RetryAsync(ctx).ConfigureAwait(false);
        }

        return await SchedulePlanStageAsync(
            ctx, new WorkOrigin("Retry failed tests", ctx.Run.ChangedFiles, ctx.Run.RunId),
            RetryAsync, "Scheduled retry failed.", pauseWithCoordinator: true).ConfigureAwait(false);
    }

    // Retries the failed tests of the run when retries are enabled.
    private async Task<TestRunRecord?> RetryAsync(RunContext ctx)
    {
        string? retriesSkippedReason;
        try
        {
            IReadOnlyDictionary<string, ProjectRunStatus> interruptedRetries;
            (ctx.NewSuites, retriesSkippedReason, interruptedRetries) = await RetryFailedTestsAsync(
                ctx.Run.RunId, ctx.SolutionPath, ctx.TestTargets, ctx.NewSuites, ctx.ProjectResults, ctx.Ct,
                ctx.Lane,
                automatic: ctx.PauseCoordinator is not null,
                new Scheduling.WorkOrigin(ctx.Trigger.ToString(), ctx.Run.ChangedFiles, ctx.Run.RunId),
                ctx.ProjectInputStamps, ctx.ChangeGenerationAtStart, ctx.PriorityCoordinator).ConfigureAwait(false);
            foreach (var (project, status) in interruptedRetries)
            {
                ctx.InterruptedWork[project] = status;
            }
        }
        catch (OperationCanceledException)
        {
            return FinishRun(ctx, TestRunStatus.Cancelled, "Cancelled while retrying failed tests; results discarded.",
                phase: PistonPhase.Watching);
        }

        if (retriesSkippedReason is not null)
        {
            DiagnosticLog.Instance?.Write("Orchestrator", $"Retries skipped: {retriesSkippedReason}");
        }

        ctx.RetriesSkippedReason = retriesSkippedReason;
        return null;
    }

    private async Task<TestRunRecord> SchedulePublicationAsync(RunContext ctx)
    {
        if (_scheduler is null || _workspace is null)
        {
            return await PublishAsync(ctx).ConfigureAwait(false);
        }

        TestRunRecord? result = null;
        var ticket = _scheduler.Submit(new WorkRequest(
            WorkKind.Publish,
            ctx.Lane,
            _workspace,
            new DelegateWorkExecutor(async (_, token) =>
            {
                using var registration = token.Register(() =>
                {
                    if (!ctx.Ct.IsCancellationRequested)
                    {
                        ctx.Cts.Cancel();
                    }
                });
                result = await PublishAsync(ctx).ConfigureAwait(false);
            }))
        {
            Origin = new WorkOrigin(ctx.Trigger.ToString(), ctx.Run.ChangedFiles, ctx.Run.RunId),
            InputStamp = ctx.InputStamp,
            NeedsWorker = false,
            AutomaticParent = ctx.PriorityCoordinator,
            Claims = [new ResourceClaim(ResourceKey.CoverageStore(_workspace), ResourceMode.Exclusive)],
        });
        using var cancellation = ctx.Ct.Register(() => _scheduler.CancelIfActive(ticket.Id));
        var completion = await ticket.Completion.ConfigureAwait(false);
        if (completion.State == WorkState.Failed)
        {
            if (completion.Error is { } error)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
            throw new InvalidOperationException(completion.Reason ?? "Scheduled publication failed.");
        }

        if (result is null && completion.State is (WorkState.Cancelled or WorkState.Superseded))
        {
            throw new OperationCanceledException(completion.Reason, completion.Error, ctx.Ct);
        }

        return result ?? throw new InvalidOperationException("Scheduled publication finished without a result.");
    }

    // Folds the results into the engine state and completes the run record.
    private async Task<TestRunRecord> PublishAsync(RunContext ctx)
    {
        var solutionPath = ctx.SolutionPath;
        var solutionDir = ctx.SolutionDir;
        var changeGenerationAtStart = ctx.ChangeGenerationAtStart;
        var ct = ctx.Ct;
        var log = DiagnosticLog.Instance;
        var impactResult = ctx.Impact;
        var testTargets = ctx.TestTargets;
        var effectiveFilter = ctx.EffectiveFilter;
        var newSuites = ctx.NewSuites;
        var coverageReportPaths = ctx.CoverageReportPaths;
        var projectResults = ctx.ProjectResults;
        var runnerError = ctx.RunnerError;
        var retriesSkippedReason = ctx.RetriesSkippedReason;
        var runId = ctx.CoverageRunId;
        var testStart = ctx.TestStart;
        var progress = ctx.Progress!;

        var (outcomes, hangingTests) = progress.Outcomes();
        if (ctx.InterruptedWork.Count > 0)
        {
            var recorded = outcomes.Select(outcome => outcome.ProjectPath).ToHashSet(StringComparer.Ordinal);
            outcomes = [.. outcomes.Select(outcome => ctx.InterruptedWork.TryGetValue(outcome.ProjectPath, out var status)
                ? outcome with { Status = status } : outcome),
                .. ctx.InterruptedWork.Where(pair => !recorded.Contains(pair.Key)).Select(pair =>
                    new TestRunProjectOutcome(pair.Key, pair.Value, 0)
                    { ProjectId = TestProjectNames.ProjectId(solutionDir, pair.Key) })];
        }

        void RejectStaleCompletedProjects()
        {
            outcomes = CaptureProjectResults(outcomes, ctx.ProjectInputs, changeGenerationAtStart);
            var hasUnstampedProjects = outcomes.Any(outcome => outcome.Status == ProjectRunStatus.Completed
                && !ctx.ProjectInputs.ContainsKey(outcome.ProjectPath));
            var unverifiedInputsChanged = hasUnstampedProjects
                && (Interlocked.Read(ref _fileChangeGeneration) != changeGenerationAtStart
                    || (ctx.InputStamp is { } input
                        && input.Fingerprint != SourceFingerprinter.TryCompute(input.Scope)));
            var staleProjects = outcomes.Where(outcome => outcome.Status == ProjectRunStatus.Completed
                    && (ctx.ProjectInputs.ContainsKey(outcome.ProjectPath)
                        ? !HasCurrentProjectInput(ctx.Run.EngineInstanceId, outcome, ctx.ProjectInputs)
                        : unverifiedInputsChanged))
                .Select(outcome => outcome.ProjectPath).ToHashSet(PathComparer);
            if (staleProjects.Count == 0)
            {
                return;
            }

            outcomes = [.. outcomes.Select(outcome => staleProjects.Contains(outcome.ProjectPath)
                ? outcome with { Status = ProjectRunStatus.Superseded } : outcome)];
            foreach (var project in staleProjects)
            {
                ctx.InterruptedWork[project] = ProjectRunStatus.Superseded;
            }

            var staleProjectIds = staleProjects.Select(project => TestProjectNames.ProjectId(solutionDir, project))
                .ToHashSet(StringComparer.Ordinal);
            var staleReports = projectResults.Where(project => staleProjects.Contains(project.ProjectPath))
                .SelectMany(project => project.CoverageReportPaths).ToHashSet(StringComparer.Ordinal);
            newSuites = [.. newSuites.Where(suite => suite.ProjectId is null || !staleProjectIds.Contains(suite.ProjectId))];
            coverageReportPaths = [.. coverageReportPaths.Where(path => !staleReports.Contains(path))];
            projectResults = [.. projectResults.Select(project => staleProjects.Contains(project.ProjectPath)
                ? project with { Superseded = true, Suites = [] } : project)];
        }

        RejectStaleCompletedProjects();

        // A later request may have published while this run was still waiting for other projects.
        // Do not let its older coverage replace the later project's coverage or impact data.
        var newerProjects = projectResults
            .Where(project => _publishedProjectSequences.GetValueOrDefault(project.ProjectPath) > ctx.Run.Sequence)
            .Select(project => project.ProjectPath).ToHashSet(PathComparer);
        var coverageProjects = projectResults.Where(project => !newerProjects.Contains(project.ProjectPath)).ToArray();
        var newerReports = projectResults.Where(project => newerProjects.Contains(project.ProjectPath))
            .SelectMany(project => project.CoverageReportPaths).ToHashSet(StringComparer.Ordinal);
        var eligibleReports = coverageReportPaths.Where(path => !newerReports.Contains(path)).ToArray();
        var newerProjectIds = newerProjects.Where(TestProjectNames.IsProjectFile)
            .Select(project => TestProjectNames.ProjectId(solutionDir, project)).ToHashSet(StringComparer.Ordinal);
        var coverageSuites = newSuites.Where(suite => suite.ProjectId is null || !newerProjectIds.Contains(suite.ProjectId)).ToArray();

        // Coverage and outcomes change together: readers that combine them see the update and retry.
        IReadOnlyList<TestOutcomeReference> fixedTests, newlyFailingTests;
        var noEarlierResults = false;
        CoverageProcessingResult? coverageResult = null;
        var coverageProcessingError = _state.CoverageError;
        var coverageSourceUnverified = false;
        _state.BeginResultsUpdate();
        try
        {
            if (_coverageEnabled && _coverageStoreReady && _state.CoverageError is null
                && _coverageStore is IImpactMapStore impactMap)
            {
                try
                {
                    await _coverageLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        foreach (var project in coverageProjects.Where(project => TestProjectNames.IsProjectFile(project.ProjectPath)))
                        {
                            var results = project.Suites.SelectMany(suite => suite.Tests).ToList();
                            if (results.Count > 0)
                            {
                                await ImpactBackfill.InvalidateOutdatedAsync(
                                    impactMap, project.ProjectPath, results,
                                    complete: string.IsNullOrWhiteSpace(effectiveFilter) && ProjectRunCompleted(project), ct)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        _ = _coverageLock.Release();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    ReportCoverageStorageFailure("validating impact measurements", ex);
                    coverageProcessingError = _state.CoverageError;
                }
            }

            // ── Coverage processing ────────────────────────────────────────────
            if (_coverageEnabled && _coverageStoreReady && _state.CoverageError is null
                && _coverageStore is not null && _coverageProcessor is not null
                && eligibleReports.Length > 0 && coverageSuites.Length > 0)
            {
                var testFqns = coverageSuites
                    .SelectMany(s => s.Tests)
                    .Where(t => t.Status is TestStatus.Passed or TestStatus.Failed or TestStatus.Skipped)
                    .Select(t => t.FullyQualifiedName)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                try
                {
                    var verifiedScope = VerificationScope(ctx.SourceScope, SourceScopeFor(solutionDir));
                    var sourceAfter = verifiedScope is null ? null : SourceFingerprinter.TryCompute(verifiedScope);
                    var sourceChanged = ctx.Run.SourceBefore is not { } before
                        || sourceAfter != before
                        || Interlocked.Read(ref _fileChangeGeneration) != changeGenerationAtStart
                        || ct.IsCancellationRequested;
                    var suppliedReports = eligibleReports.ToHashSet(StringComparer.Ordinal);
                    bool CoverageProjectsAreCurrent()
                    {
                        var contributors = coverageProjects
                            .Where(project => project.CoverageReportPaths.Any(suppliedReports.Contains))
                            .ToArray();
                        if (contributors.Length == 0
                            || suppliedReports.Any(report => !contributors.Any(project =>
                                project.CoverageReportPaths.Contains(report, StringComparer.Ordinal))))
                        {
                            return false;
                        }

                        var currentOutcomes = CaptureProjectResults(outcomes, ctx.ProjectInputs, changeGenerationAtStart);
                        return contributors.All(project => ProjectRunCompleted(project)
                            && currentOutcomes.Any(outcome =>
                                PathComparer.Equals(outcome.ProjectPath, project.ProjectPath)
                                && outcome.Status == ProjectRunStatus.Completed
                                && HasCurrentProjectInput(ctx.Run.EngineInstanceId, outcome, ctx.ProjectInputs)));
                    }

                    var projectScopedCoverage = sourceChanged && !ct.IsCancellationRequested
                        && ctx.Run.SourceBefore is not null && ctx.InputStamp is not null && sourceAfter is not null
                        && CoverageProjectsAreCurrent();
                    coverageSourceUnverified = sourceChanged && !projectScopedCoverage;
                    var isFullCoverageRun = !sourceChanged && newerProjects.Count == 0 && impactResult.IsFullRun
                        && string.IsNullOrWhiteSpace(effectiveFilter)
                        && runnerError is null
                        && testTargets is { Count: > 0 }
                        && testTargets.All(target => coverageProjects.Any(project =>
                            project.ProjectPath == target && ProjectRunCompleted(project)
                            && project.CoverageReportPaths.Count > 0 && project.CoverageIssue is null
                            && project.CoverageReportPaths.All(suppliedReports.Contains)));
                    var impact = new CoverageImpactOptions(
                        RunImpactUnits(coverageProjects, solutionPath, eligibleReports, testFqns, effectiveFilter, _state.TestSuites),
                        ImpactGranularity.Run,
                        (ctx.Run.StartedAt ?? DateTimeOffset.UtcNow).UtcDateTime)
                    {
                        AttributionGranularity = AttributionGranularity,
                    };
                    if (coverageSourceUnverified)
                    {
                        log?.Write("Coverage", "Skipped coverage because the sources changed or could not be verified during the run.");
                    }
                    else
                    {
                        bool CommitCurrentCoverage(Action commit)
                        {
                            lock (_pendingChangesLock)
                            {
                                if (ct.IsCancellationRequested || ctx.InputStamp is not { } input)
                                {
                                    return false;
                                }
                                if (projectScopedCoverage)
                                {
                                    if (SourceFingerprinter.TryCompute(input.Scope) is null || !CoverageProjectsAreCurrent())
                                    {
                                        return false;
                                    }
                                }
                                else if (Interlocked.Read(ref _fileChangeGeneration) != changeGenerationAtStart
                                    || VerificationScope(ctx.SourceScope, SourceScopeFor(solutionDir)) is not { } commitScope
                                    || input.Fingerprint != SourceFingerprinter.TryCompute(commitScope))
                                {
                                    return false;
                                }
                                var currentOutcomes = CaptureProjectResults(outcomes, ctx.ProjectInputs, changeGenerationAtStart);
                                if (currentOutcomes
                                    .Where(outcome => outcome.Status == ProjectRunStatus.Completed
                                        && ctx.ProjectInputs.ContainsKey(outcome.ProjectPath))
                                    .Any(outcome => !HasCurrentProjectInput(ctx.Run.EngineInstanceId, outcome, ctx.ProjectInputs)))
                                {
                                    return false;
                                }
                                commit();
                                return true;
                            }
                        }

                        coverageResult = await ProcessCoverageAsync(
                            runId, eligibleReports, testFqns, isFullCoverageRun, impact, CommitCurrentCoverage)
                            .ConfigureAwait(false);
                        coverageSourceUnverified = coverageResult.PublicationRejected;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    coverageProcessingError = $"Coverage processing failed: {ex.Message}. Check coverage storage and restart the engine.";
                    _state.SetCoverageError(coverageProcessingError);
                    log?.Write("Coverage", coverageProcessingError);
                }
            }

            ct.ThrowIfCancellationRequested();
            RejectStaleCompletedProjects();
            coverageProjects = projectResults.Where(project => !newerProjects.Contains(project.ProjectPath)).ToArray();

            var previousSuites = _state.TestSuites;
            var publishedSuites = MergeOrderedResults(previousSuites, newSuites, projectResults,
                solutionDir, ctx.Run.Sequence, impactResult.IsFullRun);
            noEarlierResults = !previousSuites.Any(s => s.Tests.Count > 0)
                && publishedSuites.Any(s => s.Tests.Count > 0);
            (fixedTests, newlyFailingTests) = TestOutcomeChanges.Compare(previousSuites, publishedSuites);

            var completedAt = DateTimeOffset.UtcNow;
            var testDuration = completedAt - testStart;
            EngineSnapshot PublishResults(EngineSnapshot snapshot, TestRunRecord finished)
            {
                var suites = MergeOrderedResults(snapshot.TestSuites, newSuites, projectResults,
                    solutionDir, ctx.Run.Sequence, impactResult.IsFullRun);
                RememberPublishedResults(suites, projectResults, solutionDir, ctx.Run,
                    string.IsNullOrWhiteSpace(effectiveFilter));
                var verified = snapshot.LastFileChangeTime is { } changeTime
                    ? suites.Where(s => !s.Restored && s.Timestamp >= changeTime).SelectMany(s => s.Tests).Count()
                    : suites.Where(s => !s.Restored).SelectMany(s => s.Tests).Count();
                var statuses = new Dictionary<string, ProjectRunStatus>(snapshot.ProjectStatuses, StringComparer.Ordinal);
                foreach (var (project, status) in ctx.InterruptedWork)
                {
                    statuses[project] = status;
                }
                return snapshot with
                {
                    TestSuites = suites,
                    InProgressSuites = [],
                    ProjectStatuses = statuses,
                    LastRunTime = completedAt,
                    LastTestDuration = testDuration,
                    VerifiedSinceChangeCount = verified,
                    ProjectCoverage = _coverageEnabled
                        ? UpdateProjectCoverage(snapshot.ProjectCoverage, coverageProjects,
                            testTargets?.Where(target => !newerProjects.Contains(target)).ToArray(),
                            impactResult.IsFullRun && newerProjects.Count == 0,
                            !string.IsNullOrWhiteSpace(effectiveFilter), coverageResult, coverageProcessingError,
                            coverageSourceUnverified, finished)
                        : snapshot.ProjectCoverage,
                };
            }

            // Emit test run completion activity event
            EmitTestRunCompleted(solutionPath, newSuites, testDuration);

            var duplicates = newSuites
                .SelectMany(s => s.Tests.Select(t => (Project: s.Key, t.ResultKey)))
                .GroupBy(t => (t.Project, t.ResultKey))
                .Where(g => g.Count() > 1)
                .Select(g => g.Key.ResultKey)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();

            ctx.Run = ctx.Run with
            {
                Suites = newSuites,
                Projects = outcomes,
                DuplicateTestIds = duplicates,
                PossiblyHangingTests = hangingTests,
                FixedTests = fixedTests,
                NewlyFailingTests = newlyFailingTests,
                NoEarlierResults = noEarlierResults,
                RunnerError = runnerError,
                RetryLimit = RetryFailedTests,
                RetriesSkippedReason = retriesSkippedReason,
            };

            var incompleteReason = DescribeIncomplete(
                outcomes, testTargets is null, newSuites, runnerError,
                filtered: !string.IsNullOrWhiteSpace(effectiveFilter));
            var finished = FinishRun(
                ctx,
                incompleteReason is null ? TestRunStatus.Completed : TestRunStatus.Incomplete,
                incompleteReason,
                computeAfter: true, phase: PistonPhase.Watching, finalUpdate: PublishResults);

            await ScheduleGraphRebuildIfNeededAsync(ctx, impactResult).ConfigureAwait(false);
            return finished;
        }
        catch (OperationCanceledException)
        {
            if (_coverageEnabled)
            {
                _ = UpdateActiveRun(ctx.Run.RunId, snapshot => snapshot with
                {
                    ProjectCoverage = snapshot.ProjectCoverage.ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value with
                        {
                            Status = CoverageCollectionStatus.Unknown,
                            Message = "Coverage publication was interrupted; run this project again.",
                        },
                        StringComparer.Ordinal),
                });
            }

            throw;
        }
        finally
        {
            _state.EndResultsUpdate();
        }
    }

    // Completes the run record, then updates what later runs reuse from it.
    private TestRunRecord FinishRun(
        RunContext ctx, TestRunStatus status, string? reason, bool computeAfter = true, PistonPhase? phase = null,
        Func<EngineSnapshot, TestRunRecord, EngineSnapshot>? finalUpdate = null)
    {
        ctx.Run = ctx.Run with
        {
            Projects = CaptureProjectResults(ctx.Run.Projects, ctx.ProjectInputs, ctx.ChangeGenerationAtStart),
        };
        var finished = CompleteRun(ctx.Run, status, reason, ctx.SolutionDir, ctx.ChangeGenerationAtStart,
            computeAfter, phase, finalUpdate, ctx.ProjectInputs, ctx.SourceScope);

        lock (_lifecycleLock)
        {
            if (ctx.Run.ResetGeneration != _resetGeneration)
            {
                return finished;
            }

            if (status == TestRunStatus.Completed && ctx.TestedThroughGeneration is { } generation)
            {
                ForgetPendingChanges(generation);
            }

            if (ctx.Trigger == TestRunTrigger.Startup && status == TestRunStatus.Incomplete && _startupProjectsPending
                && _pipelineTokens.Contains(ctx.Cts) && !ctx.Ct.IsCancellationRequested)
            {
                _unfinishedStartupProjects = FindUnfinishedStartupProjects(ctx);
                if (_unfinishedStartupProjects is { Count: 0 })
                {
                    _startupProjectsPending = false;
                    _unfinishedStartupProjects = null;
                    _startupRunPending = false;
                }
            }
            if (status == TestRunStatus.Completed
                && (ctx.Impact.IsFullRun || ctx.Trigger == TestRunTrigger.Startup
                    || ctx.Trigger == TestRunTrigger.FileChange && _unfinishedStartupProjects is { } unfinished
                        && !ctx.Run.IsFiltered && ctx.TestTargets is { } targets
                        && unfinished.All(project => targets.Contains(project, PathComparer)))
                && _pipelineTokens.Contains(ctx.Cts) && !ctx.Ct.IsCancellationRequested
                && Interlocked.Read(ref _fileChangeGeneration) == ctx.ChangeGenerationAtStart)
            {
                _startupProjectsPending = false;
                _unfinishedStartupProjects = null;
                _startupRunPending = false;
                if (HasQueuedStartupLocked()
                    && (_queuedStartup!.Started is not { } started || !_pipelineTokens.Contains(started)))
                {
                    _queuedStartup!.CoveredBy = finished;
                    _scheduler!.CancelIfActive(_queuedStartup.Ticket.Id, "The startup scope was covered by another run.");
                }
            }
        }

        DropPausedChangesCoveredBy(finished, ctx.ChangeGenerationAtStart, ctx.TestedThroughGeneration);
        if (ctx.ArtifactPublicationLockHeld)
        {
            lock (_runRecordsLock)
            {
                ArtifactStore?.Prune(_state.RecentRuns, _state.TestSuites);
            }
        }

        // Outputs are reusable only if the sources were stable for the whole run.
        lock (_lifecycleLock)
        {
            if (ctx.Run.ResetGeneration == _resetGeneration && _pipelineTokens.Contains(ctx.Cts)
                && ctx.BuiltBaseline is not null && finished.Freshness == ResultFreshness.Current
                && (_buildBaseline is null || _buildBaseline == ctx.BuiltBaseline))
            {
                _buildBaseline = ctx.BuiltBaseline;
            }
        }

        return finished;
    }

    // Caller holds _lifecycleLock. Unknown or global changes retain the conservative full-run fallback.
    private IReadOnlySet<string>? FindUnfinishedStartupProjects(RunContext ctx)
    {
        if (ctx.Run.IsFiltered || ctx.TestTargets is not { Count: > 0 } targets)
        {
            return null;
        }

        lock (_pendingChangesLock)
        {
            var changed = _pendingChanges.Values.Where(value => value.Generation > ctx.ChangeGenerationAtStart)
                .Select(value => value.Change.FilePath).ToArray();
            if (changed.Any(SourceInputScope.IsGlobalBuildInput) || HasUnknownSourceInputs(_impactAnalyzer.SourceScope, changed))
            {
                return null;
            }

            try
            {
                var completed = ctx.Run.Projects.Where(project =>
                        project.Status == ProjectRunStatus.Completed
                        && HasCurrentProjectInput(ctx.Run.EngineInstanceId, project, ctx.ProjectInputs))
                    .Select(project => project.ProjectPath).ToHashSet(PathComparer);
                var unfinished = targets.Where(target => !completed.Contains(target)).ToHashSet(PathComparer);
                if (unfinished.Count > 0 && changed.Length == 0
                    && _fileWatcher.MonitoringError is null && !_fileWatcher.HasPendingChanges
                    && ComputeSource(ctx.SolutionDir) is { } current)
                {
                    var currentInputs = CaptureProjectInputs([.. unfinished], CancellationToken.None);
                    var covered = _state.RecentRuns
                        .Where(run => run.ResetGeneration == ctx.Run.ResetGeneration
                            && run.EngineInstanceId == ctx.Run.EngineInstanceId && run.Sequence > ctx.Run.Sequence
                            && run.Status == TestRunStatus.Completed && run.Freshness == ResultFreshness.Current
                            && run.InputCoverageVerified && run.Context is { EffectiveFilter: null }
                            && run.SourceAfter == current)
                        .SelectMany(run => run.Projects)
                        .Where(project => project.Status == ProjectRunStatus.Completed
                            && project.Freshness == ResultFreshness.Current
                            && HasCurrentProjectInput(ctx.Run.EngineInstanceId, project, currentInputs))
                        .Select(project => project.ProjectPath);
                    unfinished.ExceptWith(covered);
                }
                return unfinished;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                DiagnosticLog.Instance?.Write("Orchestrator", $"Cannot classify interrupted startup projects: {ex.Message}");
                return null;
            }
        }
    }

    private IReadOnlyList<TestRunProjectOutcome> CaptureProjectResults(
        IReadOnlyList<TestRunProjectOutcome> outcomes, IReadOnlyDictionary<string, ProjectInput> inputs,
        long generation) => outcomes.Select(outcome =>
                                 {
                                     if (!inputs.TryGetValue(outcome.ProjectPath, out var before))
                                     {
                                         return outcome;
                                     }

                                     try
                                     {
                                         var (scope, issue) = _impactAnalyzer.GetProjectClosureScope(outcome.ProjectPath);
                                         if (scope is null || !before.Scope.HasSameInputs(scope))
                                         {
                                             DiagnosticLog.Instance?.Event("Orchestrator", new DiagnosticEvent("recheck-unavailable", DiagnosticSeverity.Warning,
                                                 $"Cannot recheck '{outcome.ProjectPath}': {issue ?? "project input scope changed."}")
                                             { Project = outcome.ProjectPath });
                                             return outcome with { SourceBefore = before.Fingerprint, SourceAfter = null, SourceGeneration = generation };
                                         }

                                         var after = SourceFingerprinter.TryCompute(scope);
                                         if (after is null)
                                         {
                                             DiagnosticLog.Instance?.Write("Orchestrator",
                                                 $"Cannot read project inputs for '{outcome.ProjectPath}' after the run.");
                                         }

                                         return outcome with { SourceBefore = before.Fingerprint, SourceAfter = after, SourceGeneration = generation };
                                     }
                                     catch (Exception ex) when (ex is not OutOfMemoryException)
                                     {
                                         DiagnosticLog.Instance?.Event("Orchestrator", new DiagnosticEvent("recheck-unavailable", DiagnosticSeverity.Warning,
                                             $"Cannot recheck '{outcome.ProjectPath}': {ex.GetType().Name}: {ex.Message}")
                                         { Project = outcome.ProjectPath });
                                         return outcome with { SourceBefore = before.Fingerprint, SourceAfter = null, SourceGeneration = generation };
                                     }
                                 }).ToArray();

    private bool HasCurrentProjectInput(
        string engineInstanceId, TestRunProjectOutcome outcome, IReadOnlyDictionary<string, ProjectInput> inputs)
    {
        if (engineInstanceId != _engineInstanceId || outcome.SourceGeneration is not { } generation
            || !inputs.TryGetValue(outcome.ProjectPath, out var input)
            || outcome.SourceBefore != input.Fingerprint || outcome.SourceAfter != input.Fingerprint)
        {
            return false;
        }

        lock (_pendingChangesLock)
        {
            return !_sourceChangeHistory.ChangedSince(new WorkInputStamp(input.Scope, input.Fingerprint, generation));
        }
    }

    private Dictionary<string, string> TestWorkingDirectories(RunContext ctx, IReadOnlyList<string>? targets) =>
        (targets ?? [Path.GetFullPath(ctx.SolutionPath)])
            .ToDictionary(
                path => path,
                path => _impactAnalyzer.GetMtpOutputPath(path) is not null
                    ? ctx.SolutionDir
                    : TestProcessRunner.WorkingDirectoryFor(path) ?? Environment.CurrentDirectory,
                StringComparer.Ordinal);

    /// <summary>What one run carries from stage to stage.</summary>
    private sealed class RunContext
    {
        public required string SolutionPath { get; init; }

        public required FileChangeBatch? Batch { get; init; }

        public required TestRunTrigger Trigger { get; init; }

        public required WorkLane Lane { get; init; }

        public WorkId? PauseCoordinator { get; init; }

        public WorkId? PriorityCoordinator { get; init; }

        public required SelectedRun? Selection { get; init; }

        public required CancellationTokenSource Cts { get; init; }

        public required string SolutionDir { get; init; }

        public required long ChangeGenerationAtStart { get; init; }

        // Set once the graph has loaded: a run is verified against the scope it started with, because a graph
        // refresh may change the scope mid-run and fingerprints over different scopes always differ.
        public SourceInputScope? SourceScope { get; set; }

        public WorkInputStamp? InputStamp { get; set; }

        public required IReadOnlyList<FileChangeEvent>? Changes { get; init; }

        public CancellationToken Ct => Cts.Token;

        public required TestRunRecord Run { get; set; }

        public long? TestedThroughGeneration { get; set; }

        // Set by the analyze stage.
        public ImpactAnalysisResult Impact { get; set; } = null!;

        public IReadOnlyList<string>? BuildTargets { get; set; }

        public IReadOnlyList<string>? TestTargets { get; set; }

        public string? EffectiveFilter { get; set; }

        public IReadOnlyDictionary<string, ProjectInput> ProjectInputs { get; set; } =
            new Dictionary<string, ProjectInput>(PathComparer);

        public IReadOnlyDictionary<string, WorkInputStamp> ProjectInputStamps { get; set; } =
            new Dictionary<string, WorkInputStamp>(PathComparer);

        // Set by the build stage; FinishRun keeps it as the build baseline of a run whose sources stayed stable.
        public BuildBaseline? BuiltBaseline { get; set; }

        // Set by the test and retry stages.
        public TestPhaseProgress? Progress { get; set; }

        public DateTimeOffset TestStart { get; set; }

        public long CoverageRunId { get; set; }

        public IReadOnlyList<TestSuite> NewSuites { get; set; } = [];

        public IReadOnlyList<string> CoverageReportPaths { get; set; } = [];

        public IReadOnlyList<ProjectTestResult> ProjectResults { get; set; } = [];

        public string? RunnerError { get; set; }

        public string? RetriesSkippedReason { get; set; }
        public Dictionary<string, ProjectRunStatus> InterruptedWork { get; } = new(StringComparer.Ordinal);

        // What the cleanup after the run releases.
        public bool ArtifactPublicationLockHeld { get; set; }

        public IReadOnlyList<ProjectTestResult> TemporaryProjects { get; set; } = [];

        public ConcurrentBag<ProjectTestResult> CompletedTemporaryProjects { get; } = new();
    }

    // ── Run provenance ────────────────────────────────────────────────────────

    private sealed record BuildBaseline(
        string SolutionPath,
        SourceFingerprint Fingerprint,
        IReadOnlySet<string>? Targets,
        long ChangeGeneration);

    private sealed record ProjectInput(SourceInputScope Scope, SourceFingerprint Fingerprint);

    // True when the last successful build covered the targets, nothing in the fingerprint changed
    // since and no watcher change was seen, and the known test outputs still exist.
    private bool CanReuseLastBuild(string solutionPath, SourceFingerprint? fingerprint, IReadOnlyList<string>? targets)
    {
        if (_buildBaseline is not { } baseline
            || fingerprint is null
            || baseline.Fingerprint != fingerprint
            || Interlocked.Read(ref _fileChangeGeneration) != baseline.ChangeGeneration
            || !string.Equals(baseline.SolutionPath, Path.GetFullPath(solutionPath), StringComparison.Ordinal))
        {
            return false;
        }

        if (targets is null)
        {
            return baseline.Targets is null;
        }

        return targets.All(target =>
            (baseline.Targets is null || baseline.Targets.Contains(Path.GetFullPath(target)))
            && (_impactAnalyzer.GetMtpOutputPath(target) is not { } output || File.Exists(output)));
    }

    // Captured per run so a later verification never binds a result to inputs it cannot see.
    private bool IsInputCoverageVerified(string solutionPath)
    {
        try
        {
            return _impactAnalyzer.GetVerificationCoverageIssue(solutionPath) is null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Instance?.Write("Orchestrator",
                $"Build-input coverage evaluation failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private TestRunRecord CreateRunRecord(TestRunTrigger trigger, long? resetGeneration = null) => new()
    {
        ResetGeneration = resetGeneration ?? Interlocked.Read(ref _resetGeneration),
        ResultsGeneration = Interlocked.Read(ref _resultsGeneration),
        RunId = Guid.NewGuid().ToString("N"),
        SolutionPath = _state.SolutionPath,
        EngineInstanceId = _engineInstanceId,
        Sequence = Interlocked.Increment(ref _runSequence),
        Trigger = trigger,
        RequestedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// The scope a run's post-run source is compared in: its starting scope while that covers the current
    /// scope's inputs (a directory scope covers every project scope), or the current scope when no starting
    /// scope was captured. <see langword="null"/> when a graph refresh widened the scope mid-run: the added
    /// inputs were never fingerprinted, so the run cannot be verified, whatever the hashes say.
    /// </summary>
    private static SourceInputScope? VerificationScope(SourceInputScope? startScope, SourceInputScope currentScope) =>
        startScope switch
        {
            null => currentScope,
            { IsProjectScoped: false } => startScope,
            _ when startScope.HasSameInputs(currentScope) => startScope,
            _ => null,
        };

    /// <summary>
    /// Finalises a run record: captures the post-run fingerprint and decides freshness.
    /// A run is <see cref="ResultFreshness.Current"/> only when both fingerprints are available and
    /// equal and the file watcher reported no change while it executed.
    /// </summary>
    private TestRunRecord CompleteRun(
        TestRunRecord run,
        TestRunStatus status,
        string? reason,
        string? solutionDir = null,
        long changeGenerationAtStart = 0,
        bool computeAfter = false,
        PistonPhase? phase = null,
        Func<EngineSnapshot, TestRunRecord, EngineSnapshot>? finalUpdate = null,
        IReadOnlyDictionary<string, ProjectInput>? projectInputs = null,
        SourceInputScope? startScope = null)
    {
        var started = run.StartedAt is not null;
        var changeObserved = started && Interlocked.Read(ref _fileChangeGeneration) != changeGenerationAtStart;
        SourceFingerprint? after = null;
        SourceFingerprint? reportedAfter = null;
        var scopeWidened = false;
        if (computeAfter && solutionDir is not null)
        {
            var currentScope = SourceScopeFor(solutionDir);
            var current = SourceFingerprinter.TryCompute(currentScope);
            var verifiedScope = VerificationScope(startScope, currentScope);
            scopeWidened = verifiedScope is null;
            after = verifiedScope is null || verifiedScope.HasSameInputs(currentScope)
                ? current
                : SourceFingerprinter.TryCompute(verifiedScope);

            // A directory scope covers every project scope's inputs, and it is checked after the current
            // scope is fingerprinted, so an unchanged directory means the current fingerprint is what ran.
            reportedAfter = startScope is { IsProjectScoped: false } && after == run.SourceBefore && current is not null
                ? current
                : after;
        }

        (var freshness, var freshnessReason) = (run.SourceBefore, after) switch
        {
            _ when !started => (ResultFreshness.Unknown, "Run did not start."),
            _ when scopeWidened =>
                (ResultFreshness.Stale, "Source inputs changed during the run."),
            ({ } before, { } afterFp) when before != afterFp =>
                (ResultFreshness.Stale, "Source fingerprint changed during the run."),
            _ when changeObserved =>
                (ResultFreshness.Stale, "File watcher reported a source change during the run."),
            (null, _) => (ResultFreshness.Unknown, "Pre-run source fingerprint unavailable."),
            (_, null) when computeAfter => (ResultFreshness.Unknown, "Post-run source fingerprint unavailable."),
            (_, null) => (ResultFreshness.Unknown, "Run did not finish; post-run fingerprint not captured."),
            _ => (ResultFreshness.Current, null),
        };

        var finished = run with
        {
            Status = status,
            StatusReason = reason,
            CompletedAt = DateTimeOffset.UtcNow,
            SourceAfter = reportedAfter,
            SourceChangeObserved = changeObserved,
            Freshness = freshness,
            FreshnessReason = freshnessReason,
            Projects = [.. run.Projects.Select(project => project with
            {
                Freshness = (project.Status, project.SourceBefore, project.SourceAfter, freshness) switch
                {
                    (ProjectRunStatus.Completed or ProjectRunStatus.Superseded, { } before, { } afterSource, _)
                        when before != afterSource => ResultFreshness.Stale,
                    (ProjectRunStatus.Superseded, { }, { }, _) when projectInputs is not null
                        && !HasCurrentProjectInput(run.EngineInstanceId, project, projectInputs) => ResultFreshness.Stale,
                    (ProjectRunStatus.Completed, { }, { }, _) when projectInputs is not null =>
                        HasCurrentProjectInput(run.EngineInstanceId, project, projectInputs)
                            ? ResultFreshness.Current : ResultFreshness.Stale,
                    _ => ResultFreshness.Unknown,
                },
            })],
        };

        lock (_runRecordsLock)
        {
            if (run.ResetGeneration != _resetGeneration)
            {
                finished = finished with
                {
                    Status = TestRunStatus.Cancelled,
                    StatusReason = "A newer reset superseded the run.",
                    CancelledByUser = false,
                    Freshness = ResultFreshness.Unknown,
                    FreshnessReason = "Results from before reset were discarded.",
                    Suites = [],
                    Projects = [.. finished.Projects.Select(project => project with { Freshness = ResultFreshness.Unknown })],
                };
                if (_runWaiters.Remove(finished.RunId, out var supersededWaiter))
                {
                    _ = supersededWaiter.TrySetResult(finished);
                }
                return finished;
            }

            if (finalUpdate is not null)
            {
                finished = finished with { ResultsGeneration = _resultsGeneration };
            }

            var inRunHistory = false;
            var historyRecorded = false;
            var history = RunHistory;
            if (history is not null)
            {
                try
                {
                    var failures = history.Record(finished);
                    historyRecorded = finished.Tests.Any(test => test.Status is TestStatus.Passed or TestStatus.Failed or TestStatus.Skipped);
                    if (failures.Count > 0)
                    {
                        finished = finished with { FailureClassifications = failures };
                    }

                    inRunHistory = history.GetRun(finished.RunId) is not null;
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Instance?.Write("History", $"Cannot record run {finished.RunId}: {ex.Message}");
                }
            }

            var beforePublication = _state.Snapshot;
            var lateArrival = ShouldReconcile(finished, finalUpdate is not null, beforePublication);
            var refreshHistory = historyRecorded
                && (beforePublication.RecentRuns.Any(record => record.Sequence > finished.Sequence)
                    || beforePublication.SessionTimeline.Any(entry => entry.Sequence > finished.Sequence));
            IReadOnlyDictionary<string, IReadOnlyList<FailureClassification>> classificationsByRun =
                new Dictionary<string, IReadOnlyList<FailureClassification>>(StringComparer.Ordinal);
            var retainedRunIds = new HashSet<string>(StringComparer.Ordinal);
            if (refreshHistory && history is not null)
            {
                var affectedRunIds = beforePublication.RecentRuns.Append(finished)
                    .Where(record => record.Sequence >= finished.Sequence)
                    .Select(record => record.RunId)
                    .Concat(beforePublication.SessionTimeline
                        .Where(entry => entry.Sequence > finished.Sequence)
                        .Select(entry => entry.RunId))
                    .Distinct(StringComparer.Ordinal);
                retainedRunIds = affectedRunIds.Where(runId => history.GetRun(runId) is not null).ToHashSet(StringComparer.Ordinal);
                classificationsByRun = history.GetFailureClassifications(retainedRunIds);
            }

            _state.UpdateSnapshot(snapshot =>
            {
                var currentIsTracked = snapshot.CurrentRun is { } current
                    && _activeRunViews.ContainsKey(current.RunId);
                var ownsCurrent = snapshot.CurrentRun?.RunId == finished.RunId;
                if (ownsCurrent || currentIsTracked && _activeRunViews.ContainsKey(finished.RunId))
                {
                    snapshot = finalUpdate?.Invoke(snapshot, finished) ?? snapshot;
                }
                _ = _activeRunViews.Remove(finished.RunId);

                var candidates = snapshot.RecentRuns.Append(finished)
                    .GroupBy(record => record.RunId, StringComparer.Ordinal)
                    .Select(group => group.Last())
                    .OrderBy(record => record.Sequence)
                    .ToArray();
                var reconciled = lateArrival
                    ? TestOutcomeChanges.Reconcile(candidates, snapshot.SessionTimeline,
                        snapshot.SessionTimelineDroppedRuns, finished.Sequence, finished.ResultsGeneration,
                        _restoredBaseline)
                    : candidates;
                var reconciledById = reconciled.ToDictionary(record => record.RunId, StringComparer.Ordinal);
                if (refreshHistory)
                {
                    foreach (var (runId, record) in reconciledById.ToArray())
                    {
                        if (record.Sequence < finished.Sequence || !retainedRunIds.Contains(runId))
                        {
                            continue;
                        }

                        var classifications = classificationsByRun.GetValueOrDefault(runId, []);
                        if (!record.FailureClassifications.SequenceEqual(classifications))
                        {
                            reconciledById[runId] = record with { FailureClassifications = classifications };
                        }
                    }
                }

                finished = reconciledById.GetValueOrDefault(finished.RunId, finished);
                var recent = reconciledById.Values
                    .OrderByDescending(record => record.Sequence)
                    .Take(PistonState.MaxRecentRuns)
                    .Select((record, index) => index == 0 ? record : DropExecutionLogs(record))
                    .ToList();
                var lastRun = snapshot.LastRun is { } previousLast
                    ? reconciledById.GetValueOrDefault(previousLast.RunId, previousLast)
                    : null;
                if (lastRun is null || lastRun.Sequence < finished.Sequence)
                {
                    lastRun = finished;
                }

                var timeline = snapshot.SessionTimeline.Append(SessionTimelineEntry.From(finished, inRunHistory))
                    .OrderBy(entry => entry.Sequence)
                    .Select(entry =>
                    {
                        if (entry.RunId == finished.RunId)
                        {
                            return entry;
                        }

                        if ((!lateArrival && !refreshHistory) || entry.Sequence <= finished.Sequence)
                        {
                            return entry;
                        }

                        if (!reconciledById.TryGetValue(entry.RunId, out var record))
                        {
                            if (lateArrival && entry.ResultsGeneration == finished.ResultsGeneration
                                && entry.Passed + entry.Failed + entry.Skipped > 0)
                            {
                                entry = ReconcileTimelineWithoutDetails(entry, finished);
                            }

                            return refreshHistory
                                ? UpdateTimelineHistory(entry, entry.RunId, true, retainedRunIds, classificationsByRun)
                                : entry;
                        }

                        if (lateArrival && record.ResultsGeneration == finished.ResultsGeneration)
                        {
                            entry = UpdateTimelineOutcome(entry, record);
                        }

                        return refreshHistory
                            ? UpdateTimelineHistory(entry, entry.RunId, true, retainedRunIds, classificationsByRun)
                            : entry;
                    })
                    .ToList();

                // Runs can finish out of request order, so trim the oldest requests by sequence.
                var skip = Math.Max(0, timeline.Count - PistonState.MaxSessionTimelineEntries);
                snapshot = snapshot with
                {
                    Phase = ownsCurrent && phase is { } terminalPhase
                        ? terminalPhase : snapshot.Phase,
                    CurrentRun = ownsCurrent ? null : snapshot.CurrentRun,
                    ActiveRuns = [.. _activeRunViews.Values.Select(view => view.CurrentRun!)
                        .OrderByDescending(active => active.Sequence)],
                    LastRun = lastRun,
                    RecentRuns = recent,
                    SessionTimeline = [.. timeline.Skip(skip)],
                    SessionTimelineDroppedRuns = snapshot.SessionTimelineDroppedRuns + skip,
                    SessionTimelineRevision = snapshot.SessionTimelineRevision + 1,
                };
                return currentIsTracked && _activeRunViews.Count > 0
                    ? RenderActiveRuns(snapshot)
                    : snapshot;
            });

            if (_runWaiters.Remove(finished.RunId, out var waiter))
            {
                _ = waiter.TrySetResult(finished);
            }

            ResultsStore?.Schedule(new SavedResultsSnapshot(
                DateTimeOffset.UtcNow,
                _state.LastRunTime,
                _state.LastBuildDuration,
                _state.LastTestDuration,
                _state.LastBuild,
                _state.TestSuites,
                _state.LastRun));
        }

        if (DiagnosticLog.Instance is { } diagnostics)
        {
            foreach (var problem in RunProblemEvents.From(finished))
            {
                diagnostics.Event("Orchestrator", problem);
            }
        }

        _state.NotifyChanged();
        return finished;
    }

    private static TestRunRecord DropExecutionLogs(TestRunRecord run) =>
        run.Suites.All(s => s.ExecutionLog is null)
            ? run
            : run with { Suites = [.. run.Suites.Select(s => s with { ExecutionLog = null })] };

    internal static bool ShouldReconcile(TestRunRecord run, bool publishesResults, EngineSnapshot snapshot) =>
        publishesResults
        && (snapshot.RecentRuns.Any(record => record.Sequence > run.Sequence
                && record.ResultsGeneration == run.ResultsGeneration
                && record.Status is TestRunStatus.Completed or TestRunStatus.Incomplete
                && (record.Tests.Any() || record.IsFullScope))
            || snapshot.SessionTimeline.Any(entry => entry.Sequence > run.Sequence
                && entry.ResultsGeneration == run.ResultsGeneration
                && entry.Status is TestRunStatus.Completed or TestRunStatus.Incomplete
                && (entry.Passed + entry.Failed + entry.Skipped > 0 || entry.IsFullScope)));

    internal static SessionTimelineEntry ReconcileTimelineWithoutDetails(SessionTimelineEntry entry, TestRunRecord late)
    {
        var fixedTests = entry.FixedTests.Where(test => !TestOutcomeChanges.Affects(late, test)).ToArray();
        var newlyFailing = entry.NewlyFailingTests.Where(test => !TestOutcomeChanges.Affects(late, test)).ToArray();
        var affectsAll = TestOutcomeChanges.AffectsAll(late);
        return entry with
        {
            NewlyFailingTests = newlyFailing,
            NewlyFailingCount = affectsAll ? 0 : entry.NewlyFailingCount - (entry.NewlyFailingTests.Count - newlyFailing.Length),
            FixedTests = fixedTests,
            FixedCount = affectsAll ? 0 : entry.FixedCount - (entry.FixedTests.Count - fixedTests.Length),
            NoEarlierResults = true,
        };
    }

    private static SessionTimelineEntry UpdateTimelineOutcome(
        SessionTimelineEntry entry, TestRunRecord run, bool? inRunHistory = null) =>
        entry with
        {
            NewlyFailingTests = [.. run.NewlyFailingTests.Take(SessionTimelineEntry.MaxListItems)],
            NewlyFailingCount = run.NewlyFailingTests.Count,
            FixedTests = [.. run.FixedTests.Take(SessionTimelineEntry.MaxListItems)],
            FixedCount = run.FixedTests.Count,
            FailureClassifications = [.. run.FailureClassifications.Take(SessionTimelineEntry.MaxListItems)],
            InRunHistory = inRunHistory ?? entry.InRunHistory,
            NoEarlierResults = run.NoEarlierResults,
        };

    internal static SessionTimelineEntry UpdateTimelineHistory(
        SessionTimelineEntry entry,
        string runId,
        bool historyEnabled,
        IReadOnlySet<string> retainedRunIds,
        IReadOnlyDictionary<string, IReadOnlyList<FailureClassification>> classificationsByRun)
    {
        if (!historyEnabled)
        {
            return entry;
        }

        if (!retainedRunIds.Contains(runId))
        {
            return entry with { InRunHistory = false };
        }

        return entry with
        {
            FailureClassifications = [.. classificationsByRun.GetValueOrDefault(runId, []).Take(SessionTimelineEntry.MaxListItems)],
            InRunHistory = true,
        };
    }

    private static string? DescribeIncomplete(
        IReadOnlyList<TestRunProjectOutcome> outcomes,
        bool solutionTarget,
        IReadOnlyList<TestSuite> suites,
        string? runnerError,
        bool filtered)
    {
        // A filter can legitimately select no tests in a project; filtered runs are never full scope anyway.
        var problems = outcomes
            .Where(o => o.Status != Models.ProjectRunStatus.Completed || (o.TestCount == 0 && !filtered))
            .Select(o => $"{Path.GetFileNameWithoutExtension(o.ProjectPath)}: " + o.Status switch
            {
                Models.ProjectRunStatus.Completed => "no test results" + (o.NoTestsReason is null ? "" : $" ({o.NoTestsReason})"),
                Models.ProjectRunStatus.TimedOut when o.TimedOut is { } timeout =>
                    timeout.Stopped ? timeout.Describe() : $"timed out ({timeout.Describe()})",
                _ => o.Status.ToString(),
            })
            .ToList();

        if (solutionTarget && suites.Count == 0 && !filtered)
        {
            problems.Add("solution-level run produced no test results");
        }

        if (runnerError is not null && problems.Count == 0)
        {
            problems.Add("runner reported an error");
        }

        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    private string? SafeSdkVersion(string workingDirectory)
    {
        try { return SdkVersionProvider?.Invoke(workingDirectory); }
        catch { return null; }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void EmitTestRunCompleted(string solutionPath, IReadOnlyList<TestSuite> suites, TimeSpan duration)
    {
        var allTests = suites.SelectMany(s => s.Tests).ToList();
        var passed = allTests.Count(t => t.Status == TestStatus.Passed);
        var failed = allTests.Count(t => t.Status == TestStatus.Failed);
        var skipped = allTests.Count(t => t.Status == TestStatus.Skipped);

        var failures = allTests
            .Where(t => t.Status == TestStatus.Failed)
            .Take(RetentionLimits.MaxActivityFailures)
            .Select(t => new TestFailure(
                RetentionLimits.TruncateHead(t.ResultKey, RetentionLimits.MaxActivityMessageLength)!,
                RetentionLimits.TruncateHead(t.ErrorMessage, RetentionLimits.MaxActivityMessageLength)))
            .ToList();

        _activitySink.Emit(new TestRunCompletedActivityEvent(
            solutionPath, passed, failed, skipped, duration.TotalMilliseconds, failures));
    }

    /// <summary>
    /// Builds the effective dotnet-test filter expression, combining Tier 3 FQN filter
    /// with the user's optional test filter.
    /// </summary>
    private static string? BuildEffectiveFilter(ImpactAnalysisResult impactResult, string? userFilter)
    {
        string? tier3Filter = null;

        if (impactResult.AffectedTestFqns is { Count: > 0 } fqns)
        {
            // Limit to 100 FQNs to avoid command-line length issues; fall back to Tier 2 if over limit
            if (fqns.Count <= ImpactAnalysisResult.MaxFilteredTests)
            {
                tier3Filter = string.Join("|",
                    fqns.Select(f => $"FullyQualifiedName={f}"));
            }
        }

        if (tier3Filter is null)
        {
            return userFilter;
        }

        if (string.IsNullOrWhiteSpace(userFilter))
        {
            return tier3Filter;
        }

        return $"({tier3Filter})&({userFilter})";
    }

    private static void CleanUpRunnerTemporaryDirectories(IReadOnlyList<ProjectTestResult> projects) => RunnerTemporaryDirectories.CleanUp(projects);

    private async Task<T> UseGraphAsync<T>(long resetGeneration, CancellationToken ct, Func<T> operation)
    {
        await _graphMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (resetGeneration != Interlocked.Read(ref _resetGeneration))
            {
                throw new OperationCanceledException("The work belongs to an earlier reset.", ct);
            }
            return operation();
        }
        finally
        {
            _ = _graphMutationLock.Release();
        }
    }

    private async Task InvalidateGraphAsync()
    {
        await _graphMutationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _impactAnalyzer.InvalidateGraph();
        }
        finally
        {
            _ = _graphMutationLock.Release();
        }
    }

    private async Task ScheduleGraphRebuildIfNeededAsync(RunContext ctx, ImpactAnalysisResult impactResult)
    {
        if (!impactResult.RequiresGraphRebuild)
        {
            return;
        }

        try
        {
            _ = await UseGraphAsync(ctx.Run.ResetGeneration, ctx.Ct, () =>
            {
                _impactAnalyzer.InvalidateGraph();
                return true;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.Ct.IsCancellationRequested
            || ctx.Run.ResetGeneration != Interlocked.Read(ref _resetGeneration))
        {
        }
    }

    internal static IReadOnlyList<TestSuite> MergeUnfinishedFullRunResults(
        IReadOnlyList<TestSuite> existing,
        IReadOnlyList<TestSuite> newResults,
        IReadOnlyList<ProjectTestResult> projects,
        string solutionDirectory)
    {
        var unfinished = projects.Where(project => project.Superseded || project.Cancelled).ToArray();
        if (unfinished.Any(project => !TestProjectNames.IsProjectFile(project.ProjectPath)))
        {
            return MergeTestSuites(existing, newResults);
        }

        var ids = unfinished.Select(project => TestProjectNames.ProjectId(solutionDirectory, project.ProjectPath))
            .ToHashSet(StringComparer.Ordinal);
        return [.. existing.Where(suite => ids.Contains(suite.Key)), .. newResults];
    }

    internal static IReadOnlyList<TestSuite> MergeTestSuites(
        IReadOnlyList<TestSuite> existing,
        IReadOnlyList<TestSuite> newResults)
    {
        if (newResults.Count == 0)
        {
            return existing;
        }

        if (existing.Count == 0)
        {
            return newResults;
        }

        var rerunTests = newResults.SelectMany(s => s.Tests.Select(t => (Project: s.Key, Test: t))).ToList();
        var rerunKeys = rerunTests.Select(t => (t.Project, t.Test.ResultKey)).ToHashSet();
        var rerunNames = rerunTests.Select(t => (t.Project, t.Test.FullyQualifiedName)).ToHashSet();
        var rerunAnyFramework = rerunTests
            .Where(t => t.Test.TargetFramework is null)
            .Select(t => (t.Project, t.Test.FullyQualifiedName))
            .ToHashSet();

        bool Rerun(string project, TestResult t) =>
            rerunKeys.Contains((project, t.ResultKey))
            || rerunAnyFramework.Contains((project, t.FullyQualifiedName))
            || (t.TargetFramework is null && rerunNames.Contains((project, t.FullyQualifiedName)));

        var updatedLogProjects = newResults
            .Where(s => s.ExecutionLog is not null)
            .Select(s => s.ExecutionLog!.ProjectPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resultKeys = newResults.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);

        var merged = existing
            .Where(s => !(s.DiscoveryOnly && resultKeys.Contains(s.Key)))
            .Select(s => s with
            {
                Tests = s.Tests.Where(t => !Rerun(s.Key, t)).ToList(),
                ExecutionLog = s.ExecutionLog is { } log && updatedLogProjects.Contains(log.ProjectPath)
                    ? null
                    : s.ExecutionLog,
            })
            .Where(s => s.Tests.Count > 0)
            .ToList();

        merged.AddRange(newResults);
        return merged;
    }

    /// <summary>
    /// Builds the live test overlay shown while tests run. Starts from the last known results for the
    /// targeted suites, adds discovered tests, then applies live results per test, so only tests the
    /// runner reports as started are <see cref="TestStatus.Running"/>. Tests without a live result are
    /// <see cref="TestStatus.NotRun"/> (queued) — except in a <paramref name="filtered"/> run, where a known
    /// test that discovery did not select keeps its last status because it is not part of the run.
    /// </summary>
    internal static IReadOnlyList<TestSuite> ComposeTestOverlay(
        IReadOnlyList<TestSuite> lastSuites,
        IReadOnlyDictionary<string, IReadOnlyList<TestResult>> discoveredByProject,
        IReadOnlyDictionary<string, IReadOnlyList<TestSuite>> liveByProject,
        bool filtered) =>
        ComposeTestOverlay(lastSuites, discoveredByProject, liveByProject, filtered, out _, out _);

    /// <inheritdoc cref="ComposeTestOverlay(IReadOnlyList{TestSuite}, IReadOnlyDictionary{string, IReadOnlyList{TestResult}}, IReadOnlyDictionary{string, IReadOnlyList{TestSuite}}, bool)"/>
    /// <param name="expectedTests">The number of overlay tests that are part of this run.</param>
    /// <param name="completedTests">How many of those have finished (passed, failed or skipped).</param>
    internal static IReadOnlyList<TestSuite> ComposeTestOverlay(
        IReadOnlyList<TestSuite> lastSuites,
        IReadOnlyDictionary<string, IReadOnlyList<TestResult>> discoveredByProject,
        IReadOnlyDictionary<string, IReadOnlyList<TestSuite>> liveByProject,
        bool filtered,
        out int expectedTests,
        out int completedTests,
        string? solutionDirectory = null)
    {
        // Duplicate identities are tolerated here (last wins) and reported on the run record. Live results
        // are keyed by name and framework; one without a framework (VSTest console and collector progress)
        // stands for the test under every framework until the final results tell them apart.
        var liveByKey = new Dictionary<(string Project, string Key), TestResult>();
        foreach (var (projectPath, projectSuites) in liveByProject)
        {
            var projectId = TestProjectNames.IsProjectFile(projectPath)
                ? solutionDirectory is null
                    ? TestProjectNames.SuiteName(projectPath)
                    : TestProjectNames.ProjectId(solutionDirectory, projectPath)
                : null;
            foreach (var suite in projectSuites)
            {
                var projectKey = suite.ProjectId ?? projectId ?? suite.Name;
                foreach (var test in suite.Tests)
                {
                    liveByKey[(projectKey, test.ResultKey)] = test;
                }
            }
        }

        var selected = filtered ? new HashSet<(string Project, string Test)>() : null;
        var placeholders = new List<(string SuiteName, string? ProjectId, string ProjectKey, TestResult Test)>();
        foreach (var (projectPath, tests) in discoveredByProject)
        {
            var suiteName = TestProjectNames.SuiteName(projectPath);
            var projectId = solutionDirectory is null ? suiteName : TestProjectNames.ProjectId(solutionDirectory, projectPath);
            var matcher = new DiscoveredNameMatcher(
                lastSuites.Where(s => string.Equals(s.Key, projectId, StringComparison.Ordinal))
                    .Concat(liveByProject.GetValueOrDefault(projectPath) ?? [])
                    .SelectMany(s => s.Tests)
                    .Select(t => t.FullyQualifiedName));
            foreach (var test in tests)
            {
                var matches = matcher.Match(test.FullyQualifiedName);
                if (matches.Count == 0)
                {
                    placeholders.Add((suiteName, projectId, projectId, test));
                    _ = selected?.Add((projectId, test.FullyQualifiedName));
                }
                else
                {
                    if (selected is not null)
                    {
                        foreach (var match in matches)
                        {
                            _ = selected.Add((projectId, match));
                        }
                    }
                }
            }
        }

        var expected = 0;
        var completed = 0;

        var suites = new List<(string Name, string? ProjectId, DateTimeOffset Timestamp, TimeSpan Duration, List<TestResult> Tests)>();
        var suiteIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var placed = new HashSet<(string Project, string Key)>();
        var placedNames = new HashSet<(string Project, string Name)>();

        void Add(string suiteName, string? projectId, string projectKey, TestResult test)
        {
            // A result without a framework is already shown when the test is, under any framework.
            if (test.TargetFramework is null
                ? placedNames.Contains((projectKey, test.FullyQualifiedName))
                : !placed.Add((projectKey, test.ResultKey)))
            {
                return;
            }

            _ = placed.Add((projectKey, test.ResultKey));
            _ = placedNames.Add((projectKey, test.FullyQualifiedName));

            var key = projectId ?? suiteName;
            if (!suiteIndex.TryGetValue(key, out var index))
            {
                index = suites.Count;
                suiteIndex[key] = index;
                suites.Add((suiteName, projectId, DateTimeOffset.UtcNow, TimeSpan.Zero, []));
            }

            suites[index].Tests.Add(Resolve(test, projectKey));
        }

        TestResult Resolve(TestResult test, string projectKey)
        {
            var resolved = liveByKey.TryGetValue((projectKey, test.ResultKey), out var live)
                || (test.TargetFramework is not null && liveByKey.TryGetValue((projectKey, test.FullyQualifiedName), out live))
                ? live with { TargetFramework = test.TargetFramework ?? live.TargetFramework }
                : selected is not null && !selected.Contains((projectKey, test.FullyQualifiedName))
                    ? null
                    : test with { Status = TestStatus.NotRun };
            if (resolved is null)
            {
                // A known test outside this filtered run: shown with its last status, but not counted.
                return test;
            }

            expected++;
            if (resolved.Status is TestStatus.Passed or TestStatus.Failed or TestStatus.Skipped)
            {
                completed++;
            }

            return resolved;
        }

        foreach (var suite in lastSuites)
        {
            var key = suite.Key;
            if (!suiteIndex.ContainsKey(key))
            {
                suiteIndex[key] = suites.Count;
                suites.Add((suite.Name, suite.ProjectId, suite.Timestamp, suite.TotalDuration, []));
            }

            foreach (var test in suite.Tests)
            {
                Add(suite.Name, suite.ProjectId, key, test);
            }
        }

        // Discovery does not say which framework a test is listed for; once results for a test arrive
        // per framework, they stand in for its placeholder.
        var namesWithFrameworkResults = liveByKey
            .Where(pair => pair.Value.TargetFramework is not null)
            .Select(pair => (pair.Key.Project, pair.Value.FullyQualifiedName))
            .ToHashSet();
        foreach (var (suiteName, projectId, projectKey, test) in placeholders)
        {
            if (!namesWithFrameworkResults.Contains((projectKey, test.FullyQualifiedName)))
            {
                Add(suiteName, projectId, projectKey, test);
            }
        }

        foreach (var (projectPath, projectSuites) in liveByProject)
        {
            foreach (var suite in projectSuites)
            {
                var suiteName = TestProjectNames.IsProjectFile(projectPath)
                    ? TestProjectNames.SuiteName(projectPath)
                    : suite.Name;
                var projectId = suite.ProjectId
                    ?? (TestProjectNames.IsProjectFile(projectPath) && solutionDirectory is not null
                        ? TestProjectNames.ProjectId(solutionDirectory, projectPath)
                        : null);
                var projectKey = projectId ?? suiteName;
                foreach (var test in suite.Tests)
                {
                    Add(suiteName, projectId, projectKey, test);
                }
            }
        }

        expectedTests = expected;
        completedTests = completed;
        return suites
            .Where(s => s.Tests.Count > 0)
            .Select(s => new TestSuite(s.Name, s.Tests, s.Timestamp, s.Duration) { ProjectId = s.ProjectId })
            .ToList();
    }

    /// <summary>
    /// Matches the names <c>--list-tests</c> prints against one project's known test identities. VSTest
    /// lists display names, which may lack the class (MSTest and NUnit print <c>Method</c> for
    /// <c>Ns.Class.Method</c>), so a name that is not itself a known identity stands for the known tests
    /// of the same project whose identity ends with <c>.name</c>. Matching is per project, never global.
    /// </summary>
    private sealed class DiscoveredNameMatcher(IEnumerable<string> knownIdentities)
    {
        private readonly HashSet<string> _known = knownIdentities.ToHashSet(StringComparer.Ordinal);
        private Dictionary<string, List<string>>? _bySuffix;

        public IReadOnlyCollection<string> Match(string listedName)
        {
            if (_known.Contains(listedName))
            {
                return [listedName];
            }

            _bySuffix ??= IndexBySuffix(_known);
            return _bySuffix.TryGetValue(listedName, out var matches) ? matches : [];
        }

        private static Dictionary<string, List<string>> IndexBySuffix(HashSet<string> identities)
        {
            var index = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var identity in identities)
            {
                for (var dot = identity.IndexOf('.'); dot >= 0; dot = identity.IndexOf('.', dot + 1))
                {
                    var suffix = identity[(dot + 1)..];
                    if (!index.TryGetValue(suffix, out var list))
                    {
                        index[suffix] = list = [];
                    }

                    list.Add(identity);
                }
            }

            return index;
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            _disposed = true;
            _stopping = true;
            CancelPipelinesLocked();
            CancelGraphLoadLocked();
            CancelScheduledDemandLocked();
            CancelBackfill();
            _disposeTask = DisposeCoreAsync(
                _activePipelines == 0 ? Task.CompletedTask : _pipelinesDrained!.Task,
                _backfillTask,
                _queuedStartup?.Observation ?? Task.CompletedTask,
                _queuedFileChange?.Observation ?? Task.CompletedTask,
                _queuedResetRun?.Observation ?? Task.CompletedTask);
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(Task drained, Task backfill, Task startup, Task fileChange, Task resetRun)
    {
        _fileWatcher.FileChanged -= OnFileChanged;
        _impactAnalyzer.SourceScopeChanged -= OnSourceScopeChanged;
        _fileWatcher.Dispose();
        await Task.WhenAll(drained, backfill, startup, fileChange, resetRun).ConfigureAwait(false);
        if (_graphInitTask is { } graphInit)
        {
            try
            {
                await graphInit.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_graphLoadCancelled)
            {
                // A cancelled graph load may not have been observed by a pipeline.
            }
        }

        _runLock.Dispose();
        _coverageLock.Dispose();
        _artifactPublicationLock.Dispose();
    }
}
