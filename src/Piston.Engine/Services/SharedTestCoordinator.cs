// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Runtime.ExceptionServices;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;

namespace Piston.Engine.Services;

/// <summary>Shares equivalent, stamped project executions without sharing cancellation or artifact ownership.</summary>
internal sealed class SharedTestCoordinator(
    ITestExecutionStrategy strategy,
    EngineScheduler scheduler,
    IWorkspace workspace,
    ITestResourceGate? resources)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ExecutionKey, SharedExecution> _executions = [];

    public async Task<ProjectTestResult> RunAsync(
        ProjectTestRequest request, WorkInputStamp stamp, TestRunCallbacks callbacks, CancellationToken ct)
    {
        var target = request.ProjectPath;
        var key = new ExecutionKey(ResourceKey.TestExecution(workspace, target), request.Filter,
            request.CollectCoverage, request.ReuseDiscovery, stamp);
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                return Cancelled(target);
            }

            var demand = new ExecutionDemand(target, callbacks, ct);
            SharedExecution? shared = null;
            Task<bool>? promotion = null;
            var startObserver = false;
            var handedOff = false;
            try
            {
                lock (_gate)
                {
                    if (_executions.TryGetValue(key, out var existing)
                        && !existing.Ticket.Completion.IsCompleted && !existing.Ticket.CancellationAccepted)
                    {
                        shared = existing;
                        shared.Add(demand);
                        var (lane, explicitDemand) = shared.EffectiveDemand();
                        promotion = scheduler.TryUpdateSharedDemandAsync(shared.Ticket.Id, lane, explicitDemand);
                    }
                    else
                    {
                        var created = new SharedExecution();
                        created.Ticket = Submit(created, request, stamp, callbacks);
                        shared = created;
                        shared.Add(demand);
                        _executions[key] = shared;
                        startObserver = true;
                    }
                    if (callbacks.AutomaticParent is { } parent)
                    {
                        scheduler.AddAutomaticParent(shared.Ticket.Id, parent);
                    }
                }

                if (startObserver)
                {
                    _ = ObserveAsync(shared);
                }
                shared.Replay(demand);

                if (promotion is not null)
                {
                    if (await promotion.ConfigureAwait(false))
                    {
                        scheduler.NoteIfActive(shared.Ticket.Id, "Attached equivalent project request.");
                    }
                    else if (!shared.Ticket.CancellationAccepted)
                    {
                        lock (_gate)
                        {
                            if (_executions.TryGetValue(key, out var current) && ReferenceEquals(current, shared))
                            {
                                _ = _executions.Remove(key);
                            }
                        }
                        continue;
                    }
                }

                var completion = await shared.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                demand.ThrowIfCallbackFailed();
                var result = completion.State switch
                {
                    WorkState.Failed => new ProjectTestResult(target, [], completion.Reason, [], Crashed: true),
                    WorkState.Superseded => new ProjectTestResult(target, [], null, [], Crashed: false) { Superseded = true },
                    WorkState.Cancelled => Cancelled(target),
                    _ => shared.Result is { } finished
                        ? finished with { ProjectPath = target, TemporaryDirectoryLease = demand.ArtifactLease }
                        : new ProjectTestResult(target, [], null, [], Crashed: false),
                };
                ct.ThrowIfCancellationRequested();
                callbacks.OnProjectCompleted?.Invoke(result);
                handedOff = result.TemporaryDirectoryLease is not null;
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Cancelled(target);
            }
            finally
            {
                if (shared is not null)
                {
                    lock (_gate)
                    {
                        shared.Remove(demand);
                        if (callbacks.AutomaticParent is { } parent)
                        {
                            scheduler.RemoveAutomaticParent(shared.Ticket.Id, parent);
                        }
                        if (shared.DemandCount == 0)
                        {
                            if (_executions.TryGetValue(key, out var current) && ReferenceEquals(current, shared))
                            {
                                _ = _executions.Remove(key);
                            }
                            if (!shared.Ticket.Completion.IsCompleted)
                            {
                                scheduler.CancelIfActive(shared.Ticket.Id, "No test requesters remain.");
                            }
                        }
                        else if (!shared.Ticket.Completion.IsCompleted)
                        {
                            var (lane, explicitDemand) = shared.EffectiveDemand();
                            scheduler.UpdateSharedDemand(shared.Ticket.Id, lane, explicitDemand);
                        }
                    }
                }

                if (!handedOff)
                {
                    demand.ArtifactLease?.Dispose();
                }
            }
        }
    }

    private WorkTicket Submit(
        SharedExecution shared, ProjectTestRequest request, WorkInputStamp stamp, TestRunCallbacks callbacks)
    {
        var target = request.ProjectPath;
        var relay = new TestRunCallbacks
        {
            OnProjectWaiting = (_, wait) => shared.Waiting(wait),
            OnProjectResourcesAcquired = _ => shared.ResourcesAcquired(),
        };
        var gate = resources is null ? null : new ScheduledTestRunnerService.ProjectResources(resources, target, relay);
        return scheduler.Submit(new WorkRequest(
            WorkKind.TestProject, callbacks.Lane, workspace,
            new DelegateWorkExecutor(async (work, token) =>
            {
                shared.DiscardResult();
                if (InputsChanged(work, token))
                {
                    return;
                }

                shared.Started();
                try
                {
                    var result = await strategy.ExecuteAsync(request, shared.Progress, token).ConfigureAwait(false);
                    if (gate?.Lease is { } lease && (lease.Status is not null || lease.Needs.UsesContainers))
                    {
                        result = result with { Resources = lease.Resources };
                    }
                    shared.SetResult(result);
                    _ = InputsChanged(work, token);
                }
                finally
                {
                    if (token.IsCancellationRequested)
                    {
                        shared.Interrupted();
                    }
                }
            }))
        {
            Project = target,
            Scope = request.Filter,
            Automatic = callbacks.Automatic,
            Origin = callbacks.Origin,
            InputStamp = stamp,
            InputGeneration = callbacks.InputGeneration,
            Attempt = callbacks.Attempt,
            FailedLastTime = callbacks.FailedProjects?.Contains(target) == true,
            External = gate,
            Claims = [new ResourceClaim(ResourceKey.WorkspaceOutputs(workspace), ResourceMode.Shared),
                new ResourceClaim(ResourceKey.InstrumentedOutputs(workspace), ResourceMode.Shared),
                new ResourceClaim(ResourceKey.TestExecution(workspace, target), ResourceMode.Exclusive)],
        });

        bool InputsChanged(WorkContext work, CancellationToken token)
        {
            if (token.IsCancellationRequested || SourceFingerprinter.TryCompute(stamp.Scope) == stamp.Fingerprint)
            {
                return false;
            }

            DiagnosticLog.Instance?.Write("Scheduler", $"Inputs for '{target}' changed or could not be verified; discarding the work.");
            scheduler.Supersede(work.Id);
            return true;
        }
    }

    private static async Task ObserveAsync(SharedExecution shared)
    {
        try
        {
            var completion = await shared.Ticket.Completion.ConfigureAwait(false);
            if (completion.State == WorkState.Done)
            {
                shared.Artifacts.Complete(shared.Result?.TemporaryDirectories ?? []);
            }
            else
            {
                shared.DiscardResult();
                shared.Artifacts.Complete([]);
            }
            _ = shared.Completion.TrySetResult(completion);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ = shared.Completion.TrySetException(ex);
        }
    }

    private static ProjectTestResult Cancelled(string project) =>
        new(project, [], null, [], Crashed: false) { Cancelled = true };

    private sealed record ExecutionKey(
        ResourceKey Project, string? Filter, bool Coverage, bool ReuseDiscovery, WorkInputStamp Stamp);

    private sealed class SharedExecution
    {
        private readonly Lock _gate = new();
        private readonly List<ExecutionDemand> _demands = [];
        private ProjectTestResult? _result;
        private ExecutionProgress _progress = new(0, 0, 0, false, false, null, null);

        public WorkTicket Ticket { get; set; } = null!;
        public TaskCompletionSource<WorkResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SharedArtifacts Artifacts { get; } = new();

        public ProjectTestResult? Result
        {
            get
            {
                lock (_gate)
                {
                    return _result;
                }
            }
        }

        public int DemandCount
        {
            get
            {
                lock (_gate)
                {
                    return _demands.Count;
                }
            }
        }

        public void Add(ExecutionDemand demand)
        {
            lock (_gate)
            {
                demand.ArtifactLease = Artifacts.Acquire();
                _demands.Add(demand);
            }
        }

        public void Remove(ExecutionDemand demand)
        {
            lock (_gate)
            {
                _ = _demands.Remove(demand);
            }
        }

        public (WorkLane Lane, bool ExplicitDemand) EffectiveDemand()
        {
            lock (_gate)
            {
                return (_demands.Min(demand => demand.Callbacks.Lane),
                    _demands.Any(demand => !demand.Callbacks.Automatic));
            }
        }

        public void Replay(ExecutionDemand demand)
        {
            ExecutionProgress progress;
            lock (_gate)
            {
                progress = _progress;
            }
            demand.Apply(progress);
        }

        public void Waiting(TestResourceWait wait) =>
            Update(progress => progress with { Wait = wait, Acquired = false });

        public void ResourcesAcquired() =>
            Update(progress => progress with { Wait = null, Acquired = true });

        public void Started() =>
            Update(progress => progress with
            {
                Starts = progress.Starts + 1,
                Running = true,
                Wait = null,
                Suites = null,
            });

        public void Progress(IReadOnlyList<TestSuite> suites) =>
            Update(progress => progress with { Suites = suites.ToArray() });

        public void Interrupted() =>
            Update(progress => progress with
            {
                Interruptions = progress.Interruptions + 1,
                Running = false,
                Acquired = false,
                Wait = null,
                Suites = null,
            });

        public void SetResult(ProjectTestResult result)
        {
            lock (_gate)
            {
                _result = result;
            }
        }

        public void DiscardResult()
        {
            ProjectTestResult? result;
            ExecutionDemand[] demands;
            lock (_gate)
            {
                result = _result;
                _result = null;
                demands = [.. _demands];
            }
            if (result is null)
            {
                return;
            }

            foreach (var demand in demands)
            {
                demand.Discarded(result with { ProjectPath = demand.Project, TemporaryDirectories = [] });
            }
            RunnerTemporaryDirectories.Delete(result.TemporaryDirectories);
        }

        private void Update(Func<ExecutionProgress, ExecutionProgress> update)
        {
            ExecutionProgress progress;
            ExecutionDemand[] demands;
            lock (_gate)
            {
                progress = update(_progress) with { Revision = _progress.Revision + 1 };
                _progress = progress;
                demands = [.. _demands];
            }
            foreach (var demand in demands)
            {
                demand.Apply(progress);
            }
        }
    }

    private sealed record ExecutionProgress(
        long Revision, int Starts, int Interruptions, bool Running, bool Acquired,
        TestResourceWait? Wait, IReadOnlyList<TestSuite>? Suites);

    private sealed class ExecutionDemand(string project, TestRunCallbacks callbacks, CancellationToken cancellation)
    {
        private readonly Lock _gate = new();
        private long _revision;
        private int _starts;
        private int _interruptions;
        private bool _acquired;
        private TestResourceWait? _wait;
        private IReadOnlyList<TestSuite>? _suites;
        private ExceptionDispatchInfo? _callbackFailure;

        public string Project { get; } = project;
        public TestRunCallbacks Callbacks { get; } = callbacks;
        public IDisposable? ArtifactLease { get; set; }

        public void Apply(ExecutionProgress progress)
        {
            lock (_gate)
            {
                if (cancellation.IsCancellationRequested || _callbackFailure is not null || progress.Revision <= _revision)
                {
                    return;
                }

                _revision = progress.Revision;
                try
                {
                    if (progress.Interruptions > _interruptions)
                    {
                        Callbacks.OnProjectInterrupted?.Invoke(Project);
                        _interruptions = progress.Interruptions;
                        _acquired = false;
                        _wait = null;
                        _suites = null;
                    }
                    if (progress.Wait is { } wait && !ReferenceEquals(wait, _wait))
                    {
                        Callbacks.OnProjectWaiting?.Invoke(Project, wait);
                        _wait = wait;
                        _acquired = false;
                    }
                    if (progress.Acquired && !_acquired)
                    {
                        Callbacks.OnProjectResourcesAcquired?.Invoke(Project);
                        _acquired = true;
                        _wait = null;
                    }
                    if (progress.Running && progress.Starts > _starts)
                    {
                        Callbacks.OnProjectStarted?.Invoke(Project);
                        _starts = progress.Starts;
                        _suites = null;
                    }
                    if (progress.Running && progress.Suites is { } suites && !ReferenceEquals(suites, _suites))
                    {
                        Callbacks.OnProjectProgress?.Invoke(Project, suites);
                        _suites = suites;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _callbackFailure = ExceptionDispatchInfo.Capture(ex);
                    DiagnosticLog.Instance?.Write("Scheduler",
                        $"Test progress callback for '{Project}' failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        public void Discarded(ProjectTestResult result)
        {
            lock (_gate)
            {
                if (cancellation.IsCancellationRequested || _callbackFailure is not null)
                {
                    return;
                }
                try
                {
                    Callbacks.OnDiscardedProjectResult?.Invoke(result);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _callbackFailure = ExceptionDispatchInfo.Capture(ex);
                    DiagnosticLog.Instance?.Write("Scheduler",
                        $"Discard callback for '{Project}' failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        public void ThrowIfCallbackFailed()
        {
            lock (_gate)
            {
                _callbackFailure?.Throw();
            }
        }
    }

    private sealed class SharedArtifacts
    {
        private readonly Lock _gate = new();
        private int _leases;
        private IReadOnlyList<string>? _directories;

        public IDisposable Acquire()
        {
            lock (_gate)
            {
                _leases++;
            }
            return new ArtifactLease(this);
        }

        public void Complete(IReadOnlyList<string> directories)
        {
            IReadOnlyList<string>? release = null;
            lock (_gate)
            {
                _directories = directories;
                if (_leases == 0)
                {
                    release = _directories;
                    _directories = null;
                }
            }
            if (release is not null)
            {
                RunnerTemporaryDirectories.Delete(release);
            }
        }

        private void Release()
        {
            IReadOnlyList<string>? release = null;
            lock (_gate)
            {
                if (--_leases == 0 && _directories is not null)
                {
                    release = _directories;
                    _directories = null;
                }
            }
            if (release is not null)
            {
                RunnerTemporaryDirectories.Delete(release);
            }
        }

        private sealed class ArtifactLease(SharedArtifacts owner) : IDisposable
        {
            private SharedArtifacts? _owner = owner;

            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
        }
    }
}
