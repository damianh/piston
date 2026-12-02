// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Services;

namespace Piston.Engine.Scheduling;

internal sealed class SourceChangeHistory
{
    private const int Capacity = 256;
    private readonly SortedDictionary<long, SourceChange> _changes = [];
    private long _discardedThrough;

    public void Record(long generation, string[] paths, bool invalidateAll)
    {
        if (generation <= _discardedThrough)
        {
            return;
        }

        _changes[generation] = _changes.TryGetValue(generation, out var existing)
            ? new SourceChange([.. existing.Paths, .. paths], existing.InvalidateAll || invalidateAll)
            : new SourceChange(paths, invalidateAll);
        while (_changes.Count > Capacity)
        {
            var oldest = _changes.First();
            _discardedThrough = oldest.Key;
            _ = _changes.Remove(oldest.Key);
        }
    }

    public bool ChangedSince(WorkInputStamp stamp)
    {
        if (stamp.Generation < _discardedThrough)
        {
            return true;
        }

        try
        {
            return _changes.Any(change => change.Key > stamp.Generation
                && (change.Value.InvalidateAll
                    || change.Value.Paths.Any(path => SourceInputScope.IsGlobalBuildInput(path) || stamp.Scope.Covers(path))));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            DiagnosticLog.Instance?.Write("Scheduler", $"Cannot check changed source inputs: {ex.Message}");
            return true;
        }
    }

    public bool AnyChangeSince(long generation) =>
        generation < _discardedThrough || _changes.Keys.Any(changed => changed > generation);

    private sealed record SourceChange(string[] Paths, bool InvalidateAll);
}
