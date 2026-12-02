// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text;

namespace Piston.Engine.Coverage;

/// <summary>Kind of execution scope recorded inside a <c>.pistoncov</c> binary file.</summary>
internal enum CoverageScopeKind : byte
{
    Unscoped = 0,
    Class = 1,
    Test = 2,
}

/// <summary>Hit bitmaps for a single module inside a <c>.pistoncov</c> payload.</summary>
internal sealed record CoverageModuleHits(Guid Mvid, bool[] Points, bool[] Branches);

/// <summary>Per-module hit bitmaps recorded for a single test or class scope.</summary>
internal sealed record CoverageScopeModuleHits(int ModuleIndex, bool[] Points, bool[] Branches);

/// <summary>Recorded hits for one test method (<c>Ns.Class.Method</c>) or test class (<c>Ns.Class</c>).</summary>
internal sealed record CoverageScopeHits(
    CoverageScopeKind Kind,
    string UnitKey,
    IReadOnlyList<CoverageScopeModuleHits> Modules);

/// <summary>Parsed contents of a <c>.pistoncov</c> binary payload emitted by <c>Piston.CoverageRuntime</c>.</summary>
internal sealed record CoveragePayload(
    IReadOnlyList<CoverageModuleHits> Modules,
    IReadOnlyList<CoverageScopeHits> Scopes);

/// <summary>Reads <c>.pistoncov</c> binary files produced by <c>Piston.CoverageRuntime</c>.</summary>
internal static class CoveragePayloadReader
{
    public const string FileExtension = ".pistoncov";
    public const string OutputDirectoryVariable = "PISTON_COVERAGE_OUTPUT_DIR";

    private const int ExpectedVersion = 1;
    private const byte PackedBitsetEncoding = 0;
    private const byte SparseIndicesEncoding = 1;
    private const int MaxBitsetLength = 16 * 1024 * 1024;
    private const int MaxEntryCount = 1024 * 1024;

    /// <summary>The deployed <c>Piston.CoverageRuntime.dll</c> path, or <see langword="null"/> when unavailable.</summary>
    public static string? RuntimeAssemblyPath
    {
        get
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, "coverage-runtime", "Piston.CoverageRuntime.dll");
            return File.Exists(candidate) ? candidate : null;
        }
    }

    public static CoveragePayload ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return Read(stream);
    }

    public static CoveragePayload Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var magic = reader.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != (byte)'P' || magic[1] != (byte)'C' || magic[2] != (byte)'O' || magic[3] != (byte)'V')
        {
            throw new InvalidDataException("Invalid .pistoncov file header.");
        }

        var version = reader.ReadInt32();
        if (version != ExpectedVersion)
        {
            throw new InvalidDataException($"Unsupported .pistoncov format version: {version}.");
        }

        var moduleCount = ReadBoundedCount(reader, "module count");
        var modules = new List<CoverageModuleHits>(moduleCount);
        for (var i = 0; i < moduleCount; i++)
        {
            var mvidBytes = reader.ReadBytes(16);
            if (mvidBytes.Length != 16)
            {
                throw new InvalidDataException("Truncated module MVID in .pistoncov payload.");
            }

            var points = ReadBitset(reader);
            var branches = ReadBitset(reader);
            modules.Add(new CoverageModuleHits(new Guid(mvidBytes), points, branches));
        }

        var scopeCount = ReadBoundedCount(reader, "scope count");
        var scopes = new List<CoverageScopeHits>(scopeCount);
        for (var s = 0; s < scopeCount; s++)
        {
            var rawKind = reader.ReadByte();
            var kind = rawKind switch
            {
                (byte)CoverageScopeKind.Unscoped => CoverageScopeKind.Unscoped,
                (byte)CoverageScopeKind.Class => CoverageScopeKind.Class,
                (byte)CoverageScopeKind.Test => CoverageScopeKind.Test,
                _ => throw new InvalidDataException($"Unknown coverage scope kind: {rawKind}."),
            };
            var unitKey = reader.ReadString();
            var touchedCount = ReadBoundedCount(reader, "touched module count");
            var touched = new List<CoverageScopeModuleHits>(touchedCount);
            for (var t = 0; t < touchedCount; t++)
            {
                var moduleIndex = reader.ReadInt32();
                if ((uint)moduleIndex >= (uint)moduleCount)
                {
                    throw new InvalidDataException($"Invalid module index {moduleIndex} in .pistoncov scope '{unitKey}'.");
                }

                var points = ReadBitset(reader);
                var branches = ReadBitset(reader);
                if (points.Length != modules[moduleIndex].Points.Length
                    || branches.Length != modules[moduleIndex].Branches.Length)
                {
                    throw new InvalidDataException($"Mismatched bitmap lengths for module {moduleIndex} in scope '{unitKey}'.");
                }

                touched.Add(new CoverageScopeModuleHits(moduleIndex, points, branches));
            }

            scopes.Add(new CoverageScopeHits(kind, unitKey, touched));
        }

        return new CoveragePayload(modules, scopes);
    }

    private static int ReadBoundedCount(BinaryReader reader, string label)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > MaxEntryCount)
        {
            throw new InvalidDataException($"Invalid {label} in .pistoncov payload: {count}.");
        }

        return count;
    }

    private static bool[] ReadBitset(BinaryReader reader)
    {
        var logicalLength = reader.ReadInt32();
        if (logicalLength < 0 || logicalLength > MaxBitsetLength)
        {
            throw new InvalidDataException($"Invalid bitset length in .pistoncov payload: {logicalLength}.");
        }

        var encoding = reader.ReadByte();
        var result = logicalLength == 0 ? [] : new bool[logicalLength];
        switch (encoding)
        {
            case SparseIndicesEncoding:
                {
                    var hitCount = reader.ReadInt32();
                    if (hitCount < 0 || hitCount > logicalLength)
                    {
                        throw new InvalidDataException($"Invalid sparse hit count {hitCount} for length {logicalLength}.");
                    }

                    for (var i = 0; i < hitCount; i++)
                    {
                        var index = reader.ReadInt32();
                        if ((uint)index >= (uint)logicalLength)
                        {
                            throw new InvalidDataException($"Out-of-range hit index {index} for length {logicalLength}.");
                        }

                        result[index] = true;
                    }

                    return result;
                }

            case PackedBitsetEncoding:
                {
                    var byteCount = (logicalLength + 7) >> 3;
                    var packed = reader.ReadBytes(byteCount);
                    if (packed.Length != byteCount)
                    {
                        throw new InvalidDataException("Truncated packed bitset in .pistoncov payload.");
                    }

                    for (var i = 0; i < logicalLength; i++)
                    {
                        if ((packed[i >> 3] & (1 << (i & 7))) != 0)
                        {
                            result[i] = true;
                        }
                    }

                    return result;
                }

            default:
                throw new InvalidDataException($"Unknown bitset encoding in .pistoncov payload: {encoding}.");
        }
    }
}
