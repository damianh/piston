// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Runtime.ExceptionServices;
using Piston.Engine.Execution;
using Piston.Engine.Models;
using Piston.Engine.Scheduling;

namespace Piston.Engine.Services;

internal sealed class ScheduledDiscoveryCancelledException(IReadOnlyList<string> projects)
    : OperationCanceledException("Scheduled discovery was cancelled by the user.")
{
    public IReadOnlyList<string> Projects { get; } = projects;
}

internal sealed class ScheduledMapCoverageCancelledException(ProjectTestResult? partialResult = null)
    : OperationCanceledException("Scheduled coverage mapping was cancelled by the user.")
{
    public ProjectTestResult? PartialResult { get; } = partialResult;
}

/// <summary>Runs each test project and discovery request as scheduler work.</summary>
internal sealed class ScheduledTestRunnerService(
    ITestExecutionStrategy strategy,
    EngineScheduler scheduler,
    IWorkspace workspace,
    ITestResourceGate? resources) : ITestRunnerService
{
    private readonly Lock _discoveryLock = new();
    private readonly Dictionary<DiscoveryKey, SharedDiscovery> _discoveries = [];
    private readonly SharedTestCoordinator _sharedTests = new(strategy, scheduler, workspace, resources);
    internal Action<WorkOrigin, ProjectTestResult>? ProjectCompleted { get; set; }

    internal bool CoordinatesOutputs(EngineScheduler otherScheduler, IWorkspace otherWorkspace) =>
        ReferenceEquals(scheduler, otherScheduler)
        && ResourceKey.WorkspaceOutputs(workspace) == ResourceKey.WorkspaceOutputs(otherWorkspace);

    private IReadOnlyList<ResourceClaim> BuildClaims(string target, TestRunCallbacks callbacks)
    {
        var claims = new List<ResourceClaim>(5)
        {
            new(ResourceKey.WorkspaceOutputs(workspace), ResourceMode.Shared),
            new(
                ResourceKey.InstrumentedOutputs(workspace),
                callbacks.Kind == WorkKind.MapCoverage ? ResourceMode.AlternateShared : ResourceMode.Shared),
            new(
                ResourceKey.TestExecution(workspace, target),
                callbacks.Kind == WorkKind.MapCoverage && callbacks.AllowConcurrentProjectExecution
                    ? ResourceMode.AlternateShared
                    : ResourceMode.Exclusive),
        };
        if (callbacks.OutputGroup is { } output)
        {
            claims.Add(new(ResourceKey.Outputs(workspace, output), ResourceMode.Exclusive));
        }

        if (callbacks.UnknownOutputBarrier is { } unknownBarrier)
        {
            claims.Add(new(ResourceKey.UnknownBackfillOutputs(workspace), unknownBarrier));
        }

        return claims;
    }

    public Task<TestRunResult> RunTestsAsync(
        string solutionPath, string? filter, Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
        RunTestsAsync(solutionPath, null, filter, false, onProgress, ct);

    public Task<TestRunResult> RunTestsAsync(
        string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
        Action<IReadOnlyList<TestSuite>>? onProgress, CancellationToken ct) =>
        RunTestsAsync(solutionPath, testProjectPaths, filter, collectCoverage, onProgress, null, ct);

    public Task<TestRunResult> RunTestsAsync(
        string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
        Action<IReadOnlyList<TestSuite>>? onProgress, Action<ProjectTestResult>? onProjectCompleted, CancellationToken ct) =>
        RunTestsAsync(solutionPath, testProjectPaths, filter, collectCoverage, new TestRunCallbacks
        {
            OnProjectProgress = onProgress is null ? null : (_, suites) => onProgress(suites),
            OnProjectCompleted = onProjectCompleted,
        }, ct);

    public async Task<TestRunResult> RunTestsAsync(
        string solutionPath, IReadOnlyList<string>? testProjectPaths, string? filter, bool collectCoverage,
        TestRunCallbacks callbacks, CancellationToken ct)
    {
        if (ProjectCompleted is { } observer)
        {
            var original = callbacks.OnProjectCompleted;
            callbacks = callbacks with
            {
                OnProjectCompleted = result =>
                {
                    original?.Invoke(result);
                    observer(callbacks.Origin, result);
                },
            };
        }
        var targets = testProjectPaths is { Count: > 0 } ? testProjectPaths : [solutionPath];
        var scheduled = targets.Select((target, index) => (target, index))
            .OrderByDescending(item => callbacks.FailedProjects?.Contains(item.target) == true);
        var tasks = scheduled.Select(async item =>
            (item.index, result: await RunOneAsync(item.target).ConfigureAwait(false))).ToArray();
        (int index, ProjectTestResult result)[] completed;
        try
        {
            completed = await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        catch
        {
            RunnerTemporaryDirectories.CleanUp(tasks
                .Where(task => task.IsCompletedSuccessfully).Select(task => task.Result.result));
            throw;
        }
        var projects = completed.OrderBy(item => item.index).Select(item => item.result).ToArray();
        return new TestRunResult(
            projects.SelectMany(project => project.Suites).ToList(),
            projects.LastOrDefault(project => project.RunnerError is not null)?.RunnerError,
            projects.SelectMany(project => project.CoverageReportPaths).ToList())
        { Projects = projects };

        async Task<ProjectTestResult> RunOneAsync(string target)
        {
            var request = new ProjectTestRequest(target, filter, collectCoverage) { ReuseDiscovery = callbacks.ReuseDiscovery };
            if (callbacks.Kind == WorkKind.TestProject && callbacks.Attempt == 0
                && callbacks.OutputGroup is null && callbacks.ConcurrencyGroup is null
                && callbacks.ProjectInputStamps?.GetValueOrDefault(target) is { } stamp)
            {
                return await _sharedTests.RunAsync(request, stamp, callbacks, ct).ConfigureAwait(false);
            }

            ProjectTestResult? result = null;
            void DiscardResult()
            {
                if (result is { } previous)
                {
                    result = null;
                    try
                    {
                        callbacks.OnDiscardedProjectResult?.Invoke(previous);
                    }
                    finally
                    {
                        RunnerTemporaryDirectories.CleanUp([previous]);
                    }
                }
            }

            var gate = resources is null ? null : new ProjectResources(resources, target, callbacks);
            bool SupersedeIfInputsChanged(WorkContext work, CancellationToken token)
            {
                if (token.IsCancellationRequested
                    || callbacks.ProjectInputStamps?.GetValueOrDefault(target) is not { } stamp)
                {
                    return false;
                }

                var current = SourceFingerprinter.TryCompute(stamp.Scope);
                if (current == stamp.Fingerprint)
                {
                    return false;
                }

                DiagnosticLog.Instance?.Write("Scheduler",
                    current is null
                        ? $"Cannot verify inputs for '{target}'; discarding the work."
                        : $"Inputs for '{target}' changed; discarding the work.");
                scheduler.Supersede(work.Id);
                return true;
            }

            var ticket = scheduler.Submit(new WorkRequest(
                callbacks.Kind, callbacks.Lane, workspace,
                new DelegateWorkExecutor(async (work, token) =>
                {
                    DiscardResult();
                    if (SupersedeIfInputsChanged(work, token))
                    {
                        return;
                    }

                    callbacks.OnProjectStarted?.Invoke(target);
                    var progress = callbacks.OnProjectProgress is { } onProgress
                        ? new Action<IReadOnlyList<TestSuite>>(suites => onProgress(target, suites))
                        : null;
                    try
                    {
                        result = await strategy.ExecuteAsync(request, progress, token).ConfigureAwait(false);
                        _ = SupersedeIfInputsChanged(work, token);
                    }
                    finally
                    {
                        if (token.IsCancellationRequested)
                        {
                            callbacks.OnProjectInterrupted?.Invoke(target);
                        }

                        callbacks.OnProjectExecutionEnded?.Invoke(target);
                    }
                    if (gate?.Lease is { } lease && (lease.Status is not null || lease.Needs.UsesContainers))
                    {
                        result = result with { Resources = lease.Resources };
                    }
                }))
            {
                Project = target,
                Scope = filter,
                Automatic = callbacks.Automatic,
                AutomaticParent = callbacks.AutomaticParent,
                Origin = callbacks.Origin,
                InputStamp = callbacks.ProjectInputStamps?.GetValueOrDefault(target),
                InputGeneration = callbacks.InputGeneration,
                Attempt = callbacks.Attempt,
                FailedLastTime = callbacks.FailedProjects?.Contains(target) == true,
                ConcurrencyGroup = callbacks.ConcurrencyGroup,
                ConcurrencyLimit = callbacks.ConcurrencyLimit,
                External = gate,
                Claims = BuildClaims(target, callbacks),
            });
            using var registration = ct.Register(() => scheduler.CancelIfActive(ticket.Id));
            var completion = await ticket.Completion.ConfigureAwait(false);
            if (completion.State == WorkState.Failed)
            {
                DiscardResult();
                result = new ProjectTestResult(target, [], completion.Reason, [], Crashed: true);
            }
            else if (!ct.IsCancellationRequested && completion.State is (WorkState.Cancelled or WorkState.Superseded))
            {
                if (callbacks.Kind == WorkKind.MapCoverage && completion.CancellationOrigin == WorkCancellationOrigin.User)
                {
                    throw new ScheduledMapCoverageCancelledException(result);
                }

                DiscardResult();
                result = completion.State == WorkState.Superseded
                    ? new ProjectTestResult(target, [], null, [], Crashed: false) { Superseded = true }
                    : new ProjectTestResult(target, [], null, [], Crashed: false) { Cancelled = true };
            }

            result ??= new ProjectTestResult(target, [], null, [], Crashed: false);
            if (!ct.IsCancellationRequested)
            {
                try
                {
                    callbacks.OnProjectCompleted?.Invoke(result);
                }
                catch
                {
                    RunnerTemporaryDirectories.CleanUp([result]);
                    throw;
                }
            }

            return result;
        }
    }

    public async Task DiscoverTestsAsync(
        IReadOnlyList<string> testProjectPaths, string? filter,
        Action<string, IReadOnlyList<TestResult>> onDiscovered, CancellationToken ct) =>
        await DiscoverTestsAsync(testProjectPaths, filter, onDiscovered, new TestRunCallbacks(), ct).ConfigureAwait(false);

    public async Task DiscoverTestsAsync(
        IReadOnlyList<string> testProjectPaths, string? filter,
        Action<string, IReadOnlyList<TestResult>> onDiscovered, TestRunCallbacks callbacks, CancellationToken ct)
    {
        var scheduled = testProjectPaths.OrderByDescending(project => callbacks.FailedProjects?.Contains(project) == true);
        var completions = await Task.WhenAll(scheduled.Select(async project =>
            (Project: project, Result: await DiscoverOneAsync(project).ConfigureAwait(false)))).ConfigureAwait(false);
        var cancelled = completions.Where(item => item.Result.CancellationOrigin == WorkCancellationOrigin.User)
            .Select(item => item.Project).ToArray();
        if (cancelled.Length > 0)
        {
            throw new ScheduledDiscoveryCancelledException(cancelled);
        }

        foreach (var (_, completion) in completions)
        {
            if (completion.Error is { } error && completion.State == WorkState.Failed)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
        }

        async Task<WorkResult> DiscoverOneAsync(string target)
        {
            var stamp = callbacks.ProjectInputStamps?.GetValueOrDefault(target);
            if (stamp is null)
            {
                var unshared = SubmitDiscovery(target, null, tests =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        onDiscovered(target, tests);
                    }
                });
                using var registration = ct.Register(() => scheduler.CancelIfActive(unshared.Id));
                return await unshared.Completion.ConfigureAwait(false);
            }

            var key = new DiscoveryKey(ResourceKey.TestExecution(workspace, target), filter, stamp);
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    return new WorkResult(WorkState.Cancelled);
                }

                SharedDiscovery? shared = null;
                var demand = new DiscoveryDemand(target, callbacks.Lane, !callbacks.Automatic, onDiscovered, ct);
                var attached = false;
                Task<bool>? promotion = null;
                try
                {
                    lock (_discoveryLock)
                    {
                        if (_discoveries.TryGetValue(key, out var existing)
                            && !existing.Ticket.Completion.IsCompleted && !existing.Ticket.CancellationAccepted)
                        {
                            shared = existing;
                            attached = true;
                        }
                        else
                        {
                            shared = new SharedDiscovery();
                            shared.Ticket = SubmitDiscovery(target, stamp, shared.Publish);
                            _discoveries[key] = shared;
                        }
                        shared.Add(demand);
                        if (callbacks.AutomaticParent is { } parent)
                        {
                            scheduler.AddAutomaticParent(shared.Ticket.Id, parent);
                        }
                        if (attached)
                        {
                            var (lane, explicitDemand) = shared.EffectiveDemand();
                            promotion = scheduler.TryUpdateSharedDemandAsync(shared.Ticket.Id, lane, explicitDemand);
                        }
                    }

                    if (promotion is not null && !await promotion.ConfigureAwait(false))
                    {
                        if (shared.Ticket.CancellationAccepted)
                        {
                            try
                            {
                                return await shared.Ticket.Completion.WaitAsync(ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                return new WorkResult(WorkState.Cancelled);
                            }
                        }

                        lock (_discoveryLock)
                        {
                            if (_discoveries.TryGetValue(key, out var current) && ReferenceEquals(current, shared))
                            {
                                _ = _discoveries.Remove(key);
                            }
                        }
                        continue;
                    }

                    if (!ct.IsCancellationRequested && SourceFingerprinter.TryCompute(stamp.Scope) == stamp.Fingerprint)
                    {
                        shared.Replay(demand);
                    }

                    WorkResult completion;
                    try
                    {
                        completion = await shared.Ticket.Completion.WaitAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return new WorkResult(WorkState.Cancelled);
                    }

                    if (completion.State == WorkState.Done && !ct.IsCancellationRequested)
                    {
                        demand.ThrowIfCallbackFailed();
                    }
                    return completion;
                }
                finally
                {
                    if (shared is not null)
                    {
                        lock (_discoveryLock)
                        {
                            shared.Remove(demand);
                            if (callbacks.AutomaticParent is { } parent)
                            {
                                scheduler.RemoveAutomaticParent(shared.Ticket.Id, parent);
                            }
                            if (shared.DemandCount == 0)
                            {
                                if (_discoveries.TryGetValue(key, out var current) && ReferenceEquals(current, shared))
                                {
                                    _ = _discoveries.Remove(key);
                                }
                                if (!shared.Ticket.Completion.IsCompleted)
                                {
                                    scheduler.CancelIfActive(shared.Ticket.Id, "No discovery requesters remain.");
                                }
                            }
                            else if (!shared.Ticket.Completion.IsCompleted)
                            {
                                var (lane, explicitDemand) = shared.EffectiveDemand();
                                scheduler.UpdateSharedDemand(shared.Ticket.Id, lane, explicitDemand);
                            }
                        }
                    }
                }
            }
        }

        WorkTicket SubmitDiscovery(string target, WorkInputStamp? stamp, Action<IReadOnlyList<TestResult>> publish)
        {
            return scheduler.Submit(new WorkRequest(
                WorkKind.Discover, callbacks.Lane, workspace,
                new DelegateWorkExecutor(async (work, token) =>
                {
                    if (InputsChanged())
                    {
                        return;
                    }

                    var tests = await strategy.DiscoverAsync(target, filter, partial =>
                    {
                        if (partial.Count > 0 && !token.IsCancellationRequested
                            && !InputsChanged())
                        {
                            publish(partial);
                        }
                    }, token).ConfigureAwait(false);
                    if (InputsChanged())
                    {
                        return;
                    }
                    if (tests.Count > 0 && !token.IsCancellationRequested)
                    {
                        publish(tests);
                    }

                    bool InputsChanged()
                    {
                        if (token.IsCancellationRequested || stamp is null
                            || SourceFingerprinter.TryCompute(stamp.Scope) == stamp.Fingerprint)
                        {
                            return false;
                        }
                        scheduler.Supersede(work.Id);
                        return true;
                    }
                }))
            {
                Project = target,
                Scope = filter,
                Origin = callbacks.Origin,
                InputStamp = stamp,
                InputGeneration = callbacks.InputGeneration,
                Automatic = callbacks.Automatic,
                AutomaticParent = stamp is null ? callbacks.AutomaticParent : null,
                FailedLastTime = callbacks.FailedProjects?.Contains(target) == true,
                Claims = [new ResourceClaim(ResourceKey.WorkspaceOutputs(workspace), ResourceMode.Shared),
                    new ResourceClaim(ResourceKey.InstrumentedOutputs(workspace), ResourceMode.Shared)],
            });
        }
    }

    private sealed record DiscoveryKey(ResourceKey Project, string? Filter, WorkInputStamp Stamp);

    private sealed class DiscoveryDemand(
        string project, WorkLane lane, bool explicitDemand,
        Action<string, IReadOnlyList<TestResult>> callback, CancellationToken cancellation)
    {
        private readonly Lock _gate = new();
        private long _revision;
        private ExceptionDispatchInfo? _callbackFailure;

        public WorkLane Lane { get; } = lane;
        public bool ExplicitDemand { get; } = explicitDemand;

        public void Apply(DiscoveryProgress progress)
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
                    callback(project, progress.Tests);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _callbackFailure = ExceptionDispatchInfo.Capture(ex);
                    DiagnosticLog.Instance?.Write("Scheduler",
                        $"Discovery callback for '{project}' failed: {ex.GetType().Name}: {ex.Message}");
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

    private sealed record DiscoveryProgress(long Revision, IReadOnlyList<TestResult> Tests);

    private sealed class SharedDiscovery
    {
        private readonly Lock _gate = new();
        private readonly List<DiscoveryDemand> _demands = [];
        private DiscoveryProgress _progress = new(0, []);

        public WorkTicket Ticket { get; set; } = null!;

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

        public void Add(DiscoveryDemand demand)
        {
            lock (_gate)
            {
                _demands.Add(demand);
            }
        }

        public void Remove(DiscoveryDemand demand)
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
                return (_demands.Min(demand => demand.Lane), _demands.Any(demand => demand.ExplicitDemand));
            }
        }

        public void Replay(DiscoveryDemand demand)
        {
            DiscoveryProgress progress;
            lock (_gate)
            {
                progress = _progress;
            }
            demand.Apply(progress);
        }

        public void Publish(IReadOnlyList<TestResult> tests)
        {
            DiscoveryProgress progress;
            DiscoveryDemand[] demands;
            lock (_gate)
            {
                progress = new DiscoveryProgress(_progress.Revision + 1, [.. tests]);
                _progress = progress;
                demands = [.. _demands];
            }
            foreach (var demand in demands)
            {
                demand.Apply(progress);
            }
        }
    }

    internal sealed class ProjectResources(ITestResourceGate gate, string project, TestRunCallbacks callbacks)
        : IExternalResources
    {
        public string? Description => null;
        public TestResourceLease? Lease { get; private set; }

        public async ValueTask<IAsyncDisposable> AcquireAsync(Action<WaitingFor> onWaiting, CancellationToken cancellationToken)
        {
            var needs = gate.Resolve(project);
            var lease = await gate.AcquireAsync(needs, wait =>
            {
                onWaiting(new WaitingFor("Waiting for exclusive test resources.") { TestResources = wait });
                callbacks.OnProjectWaiting?.Invoke(project, wait);
            }, cancellationToken).ConfigureAwait(false);
            try
            {
                callbacks.OnProjectResourcesAcquired?.Invoke(project);
                Lease = lease;
                return new AsyncLease(lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    private sealed class AsyncLease(IDisposable lease) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            lease.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
