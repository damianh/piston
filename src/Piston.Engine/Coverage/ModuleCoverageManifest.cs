// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;

namespace Piston.Engine.Coverage;

/// <summary>One instrumented sequence point and the source lines it covers.</summary>
internal sealed record ManifestPointEntry(
    int FileIndex,
    int MethodIndex,
    IReadOnlyList<int> Lines);

/// <summary>One instrumented conditional branch edge mapped to a source line.</summary>
internal sealed record ManifestBranchEntry(
    int FileIndex,
    int MethodIndex,
    int Line);

/// <summary>Static line, method-span, and branch metadata extracted when instrumenting an assembly.</summary>
internal sealed record ModuleCoverageManifest(
    int FormatVersion,
    Guid OriginalMvid,
    string ModuleName,
    IReadOnlyList<string> Files,
    int MethodCount,
    IReadOnlyList<ManifestPointEntry> Points,
    IReadOnlyList<ManifestBranchEntry> Branches,
    int WrappedTestMethodCount = 0,
    int WrappedLifecycleMethodCount = 0)
{
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
    };

    public bool HasInstrumentation =>
        Points.Count > 0 || Branches.Count > 0 || WrappedTestMethodCount > 0 || WrappedLifecycleMethodCount > 0;

    public void Save(string path)
    {
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(this, SerializerOptions);
            File.WriteAllBytes(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch (IOException) { }
            }
        }
    }

    public static ModuleCoverageManifest? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            var manifest = JsonSerializer.Deserialize<ModuleCoverageManifest>(bytes, SerializerOptions);
            return manifest?.FormatVersion == CurrentFormatVersion ? manifest : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
