// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class DiagnosticLogTests
{
    [Fact]
    public void Open_DeletesOldRotatedFile_AndWritesStayWithinRotationLimit()
    {
        var root = Directory.CreateTempSubdirectory("piston-diagnostic-log-test-");
        var path = Path.Combine(root.FullName, ".piston", "diagnostics.log");
        try
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".1", "stale");
            using (var log = new DiagnosticLog(root.FullName, maxFileBytes: 1024))
            {
                log.Open();
                (File.Exists(path + ".1")).ShouldBeFalse();

                for (var i = 0; i < 100; i++)
                {
                    log.Write("Test", $"entry-{i:D3} {new string('x', 80)}");
                }
            }

            (File.Exists(path + ".1")).ShouldBeTrue();
            var current = File.ReadAllText(path);
            var rotated = File.ReadAllText(path + ".1");
            (current).Contains("entry-099", StringComparison.Ordinal).ShouldBeTrue();
            (current).Contains("Rotated diagnostics.log", StringComparison.Ordinal).ShouldBeTrue();
            (rotated).Contains("entry-099", StringComparison.Ordinal).ShouldBeFalse();
            (new FileInfo(path).Length).ShouldBeInRange(1, 1024);
            (new FileInfo(path + ".1").Length).ShouldBeInRange(1, 1024);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
