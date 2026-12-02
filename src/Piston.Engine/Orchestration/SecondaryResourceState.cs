// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;

namespace Piston.Engine.Orchestration;

// Concurrent backfill measurements share this overlay so one cannot erase another's wait.
internal sealed class SecondaryResourceState : IDisposable
{
    private readonly PistonState _state;
    private readonly Func<Func<EngineSnapshot, EngineSnapshot>, bool>? _updateOwner;
    private readonly string? _ownerRunId;
    private readonly long _ownerTimelineRevision;
    private readonly long _ownerGeneration;
    private readonly Lock _gate = new();
    private readonly IReadOnlyDictionary<string, ProjectRunStatus> _originalStatuses;
    private readonly IReadOnlyDictionary<string, TestResourceWait> _originalWaits;
    private readonly HashSet<object> _runs = [];
    private readonly Dictionary<(object Run, string Project), ProjectState> _projects = [];
    private bool _disposed;

    public SecondaryResourceState(PistonState state)
        : this(state, state.Snapshot, null)
    {
    }

    public SecondaryResourceState(
        PistonState state, EngineSnapshot snapshot, Func<Func<EngineSnapshot, EngineSnapshot>, bool>? updateOwner)
    {
        _state = state;
        _updateOwner = updateOwner;
        _ownerRunId = snapshot.CurrentRun?.RunId;
        _ownerTimelineRevision = snapshot.SessionTimelineRevision;
        _ownerGeneration = snapshot.ResourceOverlayGeneration;
        _originalStatuses = new Dictionary<string, ProjectRunStatus>(snapshot.ProjectStatuses, StringComparer.Ordinal);
        _originalWaits = new Dictionary<string, TestResourceWait>(snapshot.ProjectResourceWaits, StringComparer.Ordinal);
    }

    public Run StartRun()
    {
        var id = new object();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _ = _runs.Add(id);
        }

        return new Run(this, id);
    }

    private void Update(object run, string project, TestResourceWait? wait, ProjectRunStatus? status)
    {
        bool published;
        lock (_gate)
        {
            if (!_runs.Contains(run))
            {
                return;
            }

            if (wait is null && status is null)
            {
                _ = _projects.Remove((run, project));
            }
            else
            {
                _projects[(run, project)] = new ProjectState(status ?? ProjectRunStatus.WaitingForResources, wait);
            }

            published = PublishLocked();
        }

        if (published)
        {
            _state.NotifyChanged();
        }
    }

    private void EndRun(object run)
    {
        bool published;
        lock (_gate)
        {
            if (!_runs.Remove(run))
            {
                return;
            }

            foreach (var key in _projects.Keys.Where(key => ReferenceEquals(key.Run, run)).ToArray())
            {
                _ = _projects.Remove(key);
            }

            published = PublishLocked();
        }

        if (published)
        {
            _state.NotifyChanged();
        }
    }

    private bool PublishLocked()
    {
        var statuses = new Dictionary<string, ProjectRunStatus>(_originalStatuses, StringComparer.Ordinal);
        var waits = new Dictionary<string, TestResourceWait>(_originalWaits, StringComparer.Ordinal);
        foreach (var group in _projects.GroupBy(item => item.Key.Project, StringComparer.Ordinal))
        {
            var wait = group.Select(item => item.Value.Wait).FirstOrDefault(item => item is not null);
            if (wait is not null)
            {
                waits[group.Key] = wait;
                statuses[group.Key] = ProjectRunStatus.WaitingForResources;
            }
            else
            {
                _ = waits.Remove(group.Key);
                statuses[group.Key] = group.Any(item => item.Value.Status == ProjectRunStatus.Running)
                    ? ProjectRunStatus.Running
                    : ProjectRunStatus.Pending;
            }
        }

        return Publish(statuses, waits);
    }

    private bool Publish(
        IReadOnlyDictionary<string, ProjectRunStatus> statuses, IReadOnlyDictionary<string, TestResourceWait> waits)
    {
        if (_updateOwner is { } updateOwner)
        {
            var changed = false;
            var updated = updateOwner(snapshot =>
            {
                if (!IsOwner(snapshot))
                {
                    return snapshot;
                }

                changed = true;
                return snapshot with { ProjectResourceWaits = waits, ProjectStatuses = statuses };
            });
            return updated && changed;
        }

        if (!IsOwner(_state.Snapshot))
        {
            return false;
        }

        var published = false;
        _state.UpdateSnapshot(snapshot =>
        {
            if (!IsOwner(snapshot))
            {
                return snapshot;
            }

            published = true;
            return snapshot with { ProjectResourceWaits = waits, ProjectStatuses = statuses };
        });
        return published;
    }

    private bool IsOwner(EngineSnapshot snapshot) =>
        snapshot.ResourceOverlayGeneration == _ownerGeneration && snapshot.CurrentRun?.RunId == _ownerRunId
        && (_ownerRunId is not null || snapshot.SessionTimelineRevision == _ownerTimelineRevision);

    public void Dispose()
    {
        bool published;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _runs.Clear();
            _projects.Clear();
            published = Publish(_originalStatuses, _originalWaits);
        }

        if (published)
        {
            _state.NotifyChanged();
        }
    }

    private sealed record ProjectState(ProjectRunStatus Status, TestResourceWait? Wait);

    public sealed class Run(SecondaryResourceState owner, object id) : IDisposable
    {
        public void Update(string project, TestResourceWait? wait, ProjectRunStatus? status = null) =>
            owner.Update(id, project, wait, status);

        public void Dispose() => owner.EndRun(id);
    }
}
