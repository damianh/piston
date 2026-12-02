// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Engine.Tests.Services;

internal static class TestProcessHostFixture
{
    private const string CoverageRuntimeFileName = "Piston.CoverageRuntime.dll";

    public static void CopyCoverageRuntime(string sourceDirectory, string destinationDirectory)
    {
        var adjacentRuntime = Path.Combine(sourceDirectory, CoverageRuntimeFileName);
        var deployedRuntime = Path.Combine(sourceDirectory, "coverage-runtime", CoverageRuntimeFileName);
        var runtime = File.Exists(adjacentRuntime) ? adjacentRuntime : deployedRuntime;
        if (File.Exists(runtime))
        {
            File.Copy(runtime, Path.Combine(destinationDirectory, CoverageRuntimeFileName));
        }
    }
}
