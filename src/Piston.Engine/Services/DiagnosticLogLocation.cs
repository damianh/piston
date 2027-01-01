// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Globalization;
using Piston.Engine.History;

namespace Piston.Engine.Services;

/// <summary>
/// Where one engine process keeps its central diagnostics, when they are turned on with
/// <see cref="EnvironmentVariable"/>: grouped by repository and worktree in the same folders as run history,
/// with one log and one events file per process so a restart never overwrites earlier evidence.
/// </summary>
/// <remarks>
/// <c>&lt;base&gt;/&lt;repository&gt;-&lt;hash&gt;/&lt;worktree&gt;-&lt;hash&gt;/&lt;yyyyMMddTHHmmssfffZ&gt;-&lt;pid&gt;.log</c>
/// and <c>….events.jsonl</c>, plus <c>worktree.json</c> naming the repository, worktree and solution.
/// </remarks>
internal sealed record DiagnosticLogLocation(
    string BaseDirectory,
    string RepositoryPath,
    string WorktreePath,
    string SolutionPath,
    string Directory,
    string FileStem)
{
    /// <summary>Turns central diagnostics on and names their base directory; must be an absolute path. Off when unset.</summary>
    public const string EnvironmentVariable = "PISTON_LOG_DIRECTORY";

    public const string LogExtension = ".log";
    public const string EventsExtension = ".events.jsonl";
    public const string WorktreeInfoFileName = "worktree.json";

    public string LogPath => Path.Combine(Directory, FileStem + LogExtension);

    public string EventsPath => Path.Combine(Directory, FileStem + EventsExtension);

    public string WorktreeInfoPath => Path.Combine(Directory, WorktreeInfoFileName);

    /// <summary>The base directory named by <see cref="EnvironmentVariable"/>; null when central diagnostics are off.</summary>
    public static string? ConfiguredBaseDirectory() => ConfiguredBaseDirectory(Environment.GetEnvironmentVariable);

    internal static string? ConfiguredBaseDirectory(Func<string, string?> getEnvironmentVariable) =>
        getEnvironmentVariable(EnvironmentVariable) switch
        {
            null or "" => null,
            var configured when Path.IsPathFullyQualified(configured) => configured,
            var configured => throw new InvalidOperationException(
                $"{EnvironmentVariable} must be an absolute path; got '{configured}'."),
        };

    public static DiagnosticLogLocation Resolve(string baseDirectory, string solutionPath, DateTimeOffset startedAt, int processId)
    {
        var folders = HistoryLocation.Resolve(baseDirectory, solutionPath);
        var stem = startedAt.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)
            + "-" + processId.ToString(CultureInfo.InvariantCulture);
        return new DiagnosticLogLocation(
            baseDirectory,
            folders.RepositoryPath,
            folders.WorktreePath,
            Path.GetFullPath(solutionPath),
            folders.Directory,
            stem);
    }
}
