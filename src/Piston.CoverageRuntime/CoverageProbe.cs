// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

namespace Piston.CoverageRuntime;

/// <summary>
/// Records sequence-point and branch hits in instrumented assemblies, attributing hits inside test and
/// test-class lifecycle methods via an <see cref="AsyncLocal{T}"/> synchronized to a <see cref="ThreadStaticAttribute"/>
/// pointer so hot-path method prologues perform a single thread-local read.
/// </summary>
public static class CoverageProbe
{
    public const string OutputDirectoryVariable = "PISTON_COVERAGE_OUTPUT_DIR";
    public const string FilePrefix = "piston-coverage-";
    public const string FileExtension = ".pistoncov";
    public const int FormatVersion = 1;
    public const byte UnscopedScopeKind = 0;
    public const byte ClassScopeKind = 1;
    public const byte TestScopeKind = 2;
    public const byte PackedBitsetEncoding = 0;
    public const byte SparseIndicesEncoding = 1;

    private static readonly byte[] Magic = [(byte)'P', (byte)'C', (byte)'O', (byte)'V'];
    private static readonly byte[] EmptyBytes = [];
    private static readonly object ModulesLock = new();
    private static readonly object FlushLock = new();
    private static readonly AsyncLocal<ScopeState?> CurrentScope = new(static args => _threadScope = args.CurrentValue);

    [ThreadStatic]
    private static ScopeState? _threadScope;

    private static ModuleState[] _modules = [];
    private static ConcurrentDictionary<string, ScopeState> _classScopes = new(StringComparer.Ordinal);
    private static ConcurrentDictionary<string, ScopeState> _testScopes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, string> TypeNames = new();
    private static readonly ConcurrentDictionary<(Type Type, string Method), string> InstanceTestKeys = new();
    private static volatile bool _exitHooksRegistered;
    private static int _processExitFlushed;

    public static int RegisterModule(string mvid, int pointCount, int branchCount)
    {
        var parsedMvid = Guid.Parse(mvid);
        lock (ModulesLock)
        {
            var existing = _modules;
            for (var i = 0; i < existing.Length; i++)
            {
                if (existing[i].Mvid == parsedMvid)
                {
                    return i;
                }
            }

            EnsureExitHooksRegisteredLocked();
            var slot = existing.Length;
            var updated = new ModuleState[slot + 1];
            Array.Copy(existing, updated, slot);
            updated[slot] = new ModuleState(parsedMvid, pointCount, branchCount);
            Volatile.Write(ref _modules, updated);
            return slot;
        }
    }

    public static byte[] GetPoints(int moduleSlot)
    {
        var scope = _threadScope;
        if (scope is not null)
        {
            return scope.GetOrCreatePoints(moduleSlot);
        }

        var modules = Volatile.Read(ref _modules);
        return (uint)moduleSlot < (uint)modules.Length ? modules[moduleSlot].GlobalPoints : EmptyBytes;
    }

    public static byte[] GetBranches(int moduleSlot)
    {
        var scope = _threadScope;
        if (scope is not null)
        {
            return scope.GetOrCreateBranches(moduleSlot);
        }

        var modules = Volatile.Read(ref _modules);
        return (uint)moduleSlot < (uint)modules.Length ? modules[moduleSlot].GlobalBranches : EmptyBytes;
    }

    public static object? EnterTest(string testUnitKey)
    {
        EnsureExitHooksRegistered();
        var previous = CurrentScope.Value;
        var scope = _testScopes.GetOrAdd(testUnitKey, static key => new ScopeState(TestScopeKind, key));
        if (!ReferenceEquals(previous, scope))
        {
            CurrentScope.Value = scope;
        }

        return previous;
    }

    public static object? EnterClass(string classUnitKey)
    {
        EnsureExitHooksRegistered();
        var previous = CurrentScope.Value;
        if (previous is not null && previous.Kind == TestScopeKind)
        {
            return previous;
        }

        var scope = _classScopes.GetOrAdd(classUnitKey, static key => new ScopeState(ClassScopeKind, key));
        if (!ReferenceEquals(previous, scope))
        {
            CurrentScope.Value = scope;
        }

        return previous;
    }

    public static object? EnterInstanceTest(object? instance, string fallbackClassKey, string methodName)
    {
        if (instance is null)
        {
            return EnterTest(fallbackClassKey + "." + methodName);
        }

        var key = InstanceTestKeys.GetOrAdd(
            (instance.GetType(), methodName),
            static pair => GetCleanTypeName(pair.Type) + "." + pair.Method);
        return EnterTest(key);
    }

    public static object? EnterInstanceClass(object? instance, string fallbackClassKey) =>
        EnterClass(instance is null ? fallbackClassKey : GetCleanTypeName(instance.GetType()));

    private static string GetCleanTypeName(Type type) =>
        TypeNames.GetOrAdd(type, static t =>
        {
            var target = t.IsGenericType ? t.GetGenericTypeDefinition() : t;
            return target.FullName ?? target.Name;
        });

    public static void Restore(object? previous)
    {
        var target = (ScopeState?)previous;
        if (!ReferenceEquals(CurrentScope.Value, target))
        {
            CurrentScope.Value = target;
        }
    }

    public static void Flush()
    {
        if (Interlocked.CompareExchange(ref _processExitFlushed, 1, 0) != 0)
        {
            return;
        }

        var outputDir = Environment.GetEnvironmentVariable(OutputDirectoryVariable);
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return;
        }

        try
        {
            _ = Directory.CreateDirectory(outputDir);
            var pid = Process.GetCurrentProcess().Id;
            var id = Guid.NewGuid().ToString("N");
            var tempPath = Path.Combine(outputDir, $"{FilePrefix}{pid}-{id}.tmp");
            var finalPath = Path.Combine(outputDir, $"{FilePrefix}{pid}-{id}{FileExtension}");
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                WriteSnapshot(stream);
                stream.Flush();
            }

            File.Move(tempPath, finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Runner temporary directories may already be deleted when a run is cancelled or times out.
        }
    }

    public static void WriteSnapshot(Stream stream)
    {
        lock (FlushLock)
        {
            var modules = Volatile.Read(ref _modules);
            var unscopedPoints = new byte[modules.Length][];
            var unscopedBranches = new byte[modules.Length][];
            var mergedPoints = new byte[modules.Length][];
            var mergedBranches = new byte[modules.Length][];
            var unscopedTouched = new List<(int ModuleIndex, byte[] Points, byte[] Branches)>();
            for (var m = 0; m < modules.Length; m++)
            {
                var rawPts = CloneBytes(modules[m].GlobalPoints);
                var rawBrs = CloneBytes(modules[m].GlobalBranches);
                unscopedPoints[m] = rawPts;
                unscopedBranches[m] = rawBrs;
                mergedPoints[m] = CloneBytes(rawPts);
                mergedBranches[m] = CloneBytes(rawBrs);

                var hasPts = HasAnyHit(rawPts);
                var hasBrs = HasAnyHit(rawBrs);
                if (hasPts || hasBrs)
                {
                    unscopedTouched.Add((
                        m,
                        hasPts ? rawPts : EmptyBytes,
                        hasBrs ? rawBrs : EmptyBytes));
                }
            }

            var scopes = new List<ScopeState>(_classScopes.Count + _testScopes.Count);
            scopes.AddRange(_classScopes.Values);
            scopes.AddRange(_testScopes.Values);
            scopes.Sort(static (a, b) =>
            {
                var kindCmp = a.Kind.CompareTo(b.Kind);
                return kindCmp != 0 ? kindCmp : string.CompareOrdinal(a.UnitKey, b.UnitKey);
            });

            var activeScopes = new List<(byte Kind, string UnitKey, List<(int ModuleIndex, byte[] Points, byte[] Branches)> Touched)>(
                scopes.Count + (unscopedTouched.Count > 0 ? 1 : 0));
            if (unscopedTouched.Count > 0)
            {
                activeScopes.Add((UnscopedScopeKind, string.Empty, unscopedTouched));
            }

            foreach (var scope in scopes)
            {
                var touched = new List<(int ModuleIndex, byte[] Points, byte[] Branches)>();
                for (var m = 0; m < modules.Length; m++)
                {
                    // Snapshot live hit buffers before counting/merging so background threads cannot tear WriteBitset passes.
                    var rawPts = scope.TryGetPoints(m);
                    var rawBrs = scope.TryGetBranches(m);
                    var pts = rawPts is not null ? CloneBytes(rawPts) : null;
                    var brs = rawBrs is not null ? CloneBytes(rawBrs) : null;
                    var hasPts = pts is not null && HasAnyHit(pts);
                    var hasBrs = brs is not null && HasAnyHit(brs);
                    if (!hasPts && !hasBrs)
                    {
                        continue;
                    }

                    if (hasPts)
                    {
                        OrInto(mergedPoints[m], pts!);
                    }

                    if (hasBrs)
                    {
                        OrInto(mergedBranches[m], brs!);
                    }

                    touched.Add((
                        m,
                        hasPts ? pts! : EmptyBytes,
                        hasBrs ? brs! : EmptyBytes));
                }

                // Emit every entered scope (even with zero production hits) so callers can distinguish
                // wrapped tests with no instrumented hits from unwrapped tests (e.g. inherited external tests).
                activeScopes.Add((scope.Kind, scope.UnitKey, touched));
            }

            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(modules.Length);
            for (var m = 0; m < modules.Length; m++)
            {
                writer.Write(modules[m].Mvid.ToByteArray());
                WriteBitset(writer, mergedPoints[m], modules[m].GlobalPoints.Length);
                WriteBitset(writer, mergedBranches[m], modules[m].GlobalBranches.Length);
            }

            writer.Write(activeScopes.Count);
            foreach (var (kind, unitKey, touched) in activeScopes)
            {
                writer.Write(kind);
                writer.Write(unitKey);
                writer.Write(touched.Count);
                foreach (var entry in touched)
                {
                    writer.Write(entry.ModuleIndex);
                    WriteBitset(writer, entry.Points, modules[entry.ModuleIndex].GlobalPoints.Length);
                    WriteBitset(writer, entry.Branches, modules[entry.ModuleIndex].GlobalBranches.Length);
                }
            }

            writer.Flush();
        }
    }

    public static void ResetForTesting()
    {
        lock (ModulesLock)
        {
            lock (FlushLock)
            {
                CurrentScope.Value = null;
                _threadScope = null;
                Volatile.Write(ref _modules, []);
                _classScopes = new ConcurrentDictionary<string, ScopeState>(StringComparer.Ordinal);
                _testScopes = new ConcurrentDictionary<string, ScopeState>(StringComparer.Ordinal);
                _ = Interlocked.Exchange(ref _processExitFlushed, 0);
            }
        }
    }

    private static void EnsureExitHooksRegistered()
    {
        if (_exitHooksRegistered)
        {
            return;
        }

        lock (ModulesLock)
        {
            EnsureExitHooksRegisteredLocked();
        }
    }

    private static void EnsureExitHooksRegisteredLocked()
    {
        if (_exitHooksRegistered)
        {
            return;
        }

        _exitHooksRegistered = true;
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Flush();
        TryRegisterAssemblyLoadContextUnload();
    }

    private static void TryRegisterAssemblyLoadContextUnload()
    {
        try
        {
            var alcType = Type.GetType("System.Runtime.Loader.AssemblyLoadContext, System.Runtime.Loader", throwOnError: false);
            var defaultProp = alcType?.GetProperty("Default", BindingFlags.Public | BindingFlags.Static);
            var unloadingEvent = alcType?.GetEvent("Unloading", BindingFlags.Public | BindingFlags.Instance);
            var defaultAlc = defaultProp?.GetValue(null);
            if (defaultAlc is not null && unloadingEvent?.EventHandlerType is { } handlerType)
            {
                var method = typeof(CoverageProbe).GetMethod(nameof(OnUnloading), BindingFlags.NonPublic | BindingFlags.Static);
                if (method is not null)
                {
                    var handler = Delegate.CreateDelegate(handlerType, method);
                    unloadingEvent.AddEventHandler(defaultAlc, handler);
                }
            }
        }
        catch
        {
            // ProcessExit remains registered on runtimes without System.Runtime.Loader.
        }
    }

    private static void OnUnloading(object? _) => Flush();

    private static byte[] CloneBytes(byte[] source)
    {
        if (source.Length == 0)
        {
            return EmptyBytes;
        }

        var copy = new byte[source.Length];
        Buffer.BlockCopy(source, 0, copy, 0, source.Length);
        return copy;
    }

    private static bool HasAnyHit(byte[] buffer)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static void OrInto(byte[] destination, byte[] source)
    {
        var count = Math.Min(destination.Length, source.Length);
        for (var i = 0; i < count; i++)
        {
            destination[i] |= source[i];
        }
    }

    private static void WriteBitset(BinaryWriter writer, byte[] hits, int logicalLength)
    {
        writer.Write(logicalLength);
        if (logicalLength == 0 || hits.Length == 0)
        {
            writer.Write(SparseIndicesEncoding);
            writer.Write(0);
            return;
        }

        var hitCount = 0;
        for (var i = 0; i < hits.Length; i++)
        {
            if (hits[i] != 0)
            {
                hitCount++;
            }
        }

        var packedByteCount = (logicalLength + 7) >> 3;
        if (hitCount * sizeof(int) + sizeof(int) <= packedByteCount)
        {
            writer.Write(SparseIndicesEncoding);
            writer.Write(hitCount);
            for (var i = 0; i < hits.Length; i++)
            {
                if (hits[i] != 0)
                {
                    writer.Write(i);
                }
            }

            return;
        }

        writer.Write(PackedBitsetEncoding);
        var packed = new byte[packedByteCount];
        for (var i = 0; i < hits.Length; i++)
        {
            if (hits[i] != 0)
            {
                packed[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        writer.Write(packed);
    }

    private sealed class ModuleState(Guid mvid, int pointCount, int branchCount)
    {
        public Guid Mvid { get; } = mvid;
        public byte[] GlobalPoints { get; } = pointCount > 0 ? new byte[pointCount] : EmptyBytes;
        public byte[] GlobalBranches { get; } = branchCount > 0 ? new byte[branchCount] : EmptyBytes;
    }

    private sealed class ScopeState(byte kind, string unitKey)
    {
        private readonly object _gate = new();
        private byte[]?[] _points = new byte[]?[8];
        private byte[]?[] _branches = new byte[]?[8];

        public byte Kind { get; } = kind;
        public string UnitKey { get; } = unitKey;

        public byte[] GetOrCreatePoints(int moduleSlot)
        {
            var current = Volatile.Read(ref _points);
            if ((uint)moduleSlot < (uint)current.Length && current[moduleSlot] is { } existing)
            {
                return existing;
            }

            return GetOrCreateSlow(ref _points, moduleSlot, branches: false);
        }

        public byte[] GetOrCreateBranches(int moduleSlot)
        {
            var current = Volatile.Read(ref _branches);
            if ((uint)moduleSlot < (uint)current.Length && current[moduleSlot] is { } existing)
            {
                return existing;
            }

            return GetOrCreateSlow(ref _branches, moduleSlot, branches: true);
        }

        public byte[]? TryGetPoints(int moduleSlot)
        {
            var current = Volatile.Read(ref _points);
            return (uint)moduleSlot < (uint)current.Length ? current[moduleSlot] : null;
        }

        public byte[]? TryGetBranches(int moduleSlot)
        {
            var current = Volatile.Read(ref _branches);
            return (uint)moduleSlot < (uint)current.Length ? current[moduleSlot] : null;
        }

        private byte[] GetOrCreateSlow(ref byte[]?[] slots, int moduleSlot, bool branches)
        {
            lock (_gate)
            {
                if ((uint)moduleSlot < (uint)slots.Length && slots[moduleSlot] is { } existing)
                {
                    return existing;
                }

                var modules = Volatile.Read(ref _modules);
                if ((uint)moduleSlot >= (uint)modules.Length)
                {
                    return EmptyBytes;
                }

                var length = branches
                    ? modules[moduleSlot].GlobalBranches.Length
                    : modules[moduleSlot].GlobalPoints.Length;
                var buffer = length > 0 ? new byte[length] : EmptyBytes;
                var target = slots;
                if (moduleSlot >= target.Length)
                {
                    var newSize = Math.Max(moduleSlot + 1, target.Length * 2);
                    var grown = new byte[]?[newSize];
                    Array.Copy(target, grown, target.Length);
                    target = grown;
                }

                target[moduleSlot] = buffer;
                Volatile.Write(ref slots, target);
                return buffer;
            }
        }
    }
}
