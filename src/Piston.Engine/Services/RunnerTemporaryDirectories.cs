// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;

namespace Piston.Engine.Services;

internal static class RunnerTemporaryDirectories
{
    public static void CleanUp(IEnumerable<ProjectTestResult> projects)
    {
        var results = projects.ToArray();
        foreach (var lease in results.Select(project => project.TemporaryDirectoryLease).OfType<IDisposable>().Distinct())
        {
            lease.Dispose();
        }

        Delete(results.Where(project => project.TemporaryDirectoryLease is null)
            .SelectMany(project => project.TemporaryDirectories));
    }

    public static void Delete(IEnumerable<string> directories)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var directory in directories.Distinct(comparer))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // A result may have been released by both the callback and its owner.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Instance?.Write("Orchestrator",
                    $"Could not remove temporary test results directory {directory}: {ex.Message}");
            }
        }
    }
}
