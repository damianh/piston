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
                Assert.False(File.Exists(path + ".1"));

                for (var i = 0; i < 100; i++)
                {
                    log.Write("Test", $"entry-{i:D3} {new string('x', 80)}");
                }
            }

            Assert.True(File.Exists(path + ".1"));
            var current = File.ReadAllText(path);
            var rotated = File.ReadAllText(path + ".1");
            Assert.Contains("entry-099", current, StringComparison.Ordinal);
            Assert.Contains("Rotated diagnostics.log", current, StringComparison.Ordinal);
            Assert.DoesNotContain("entry-099", rotated, StringComparison.Ordinal);
            Assert.InRange(new FileInfo(path).Length, 1, 1024);
            Assert.InRange(new FileInfo(path + ".1").Length, 1, 1024);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Open_WithoutCentralTarget_WritesNoCentralFiles()
    {
        var root = Directory.CreateTempSubdirectory("piston-diagnostic-log-test-");
        try
        {
            string? logPath;
            using (var log = new DiagnosticLog(root.FullName))
            {
                log.Open();
                log.Event("Test", new DiagnosticEvent("probe", DiagnosticSeverity.Warning, "local only"));
                Assert.Null(log.CentralLocation);
                logPath = log.FilePath;
            }

            Assert.Contains("local only", File.ReadAllText(logPath!), StringComparison.Ordinal);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Open_WithCentralTarget_MirrorsLogWithDatesAndRecordsEvents()
    {
        var root = Directory.CreateTempSubdirectory("piston-diagnostic-log-test-");
        var solutionDir = Directory.CreateDirectory(Path.Combine(root.FullName, "worktree"));
        var solutionPath = Path.Combine(solutionDir.FullName, "app.slnx");
        var centralBase = Path.Combine(root.FullName, "logs");
        try
        {
            DiagnosticLogLocation location;
            using (var log = new DiagnosticLog(solutionDir.FullName, central: new CentralDiagnosticsTarget(centralBase, solutionPath)))
            {
                log.Write("Test", "written before open");
                log.Open();
                log.Event("Test", new DiagnosticEvent("project-timed-out", DiagnosticSeverity.Warning, "T.Slow \"hung\"")
                {
                    RunId = "run-1",
                    Project = "/src/App.Tests.csproj",
                    Duration = TimeSpan.FromSeconds(2),
                });
                location = log.CentralLocation!;
            }

            Assert.StartsWith(centralBase, location.LogPath, StringComparison.Ordinal);
            var central = File.ReadAllText(location.LogPath);
            Assert.Matches(@"\[\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z\] \[Test\] written before open", central);
            Assert.Contains("written before open", File.ReadAllText(Path.Combine(solutionDir.FullName, ".piston", "diagnostics.log")), StringComparison.Ordinal);

            var line = Assert.Single(File.ReadAllLines(location.EventsPath));
            using var json = System.Text.Json.JsonDocument.Parse(line);
            var e = json.RootElement;
            Assert.Equal("project-timed-out", e.GetProperty("kind").GetString());
            Assert.Equal("warning", e.GetProperty("severity").GetString());
            Assert.Equal("T.Slow \"hung\"", e.GetProperty("message").GetString());
            Assert.Equal("run-1", e.GetProperty("runId").GetString());
            Assert.Equal(2000, e.GetProperty("durationMs").GetInt64());
            Assert.Equal(Path.GetFileName(location.LogPath), e.GetProperty("log").GetString());
            Assert.False(e.TryGetProperty("test", out _));

            using var info = System.Text.Json.JsonDocument.Parse(File.ReadAllText(location.WorktreeInfoPath));
            Assert.Equal(Path.GetFullPath(solutionPath), info.RootElement.GetProperty("solution").GetString());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Open_WhenCentralFilesCannotBeCreated_KeepsLocalLogAndSaysWhy()
    {
        var root = Directory.CreateTempSubdirectory("piston-diagnostic-log-test-");
        var blocker = Path.Combine(root.FullName, "not-a-directory");
        File.WriteAllText(blocker, "");
        try
        {
            string? logPath;
            using (var log = new DiagnosticLog(root.FullName,
                       central: new CentralDiagnosticsTarget(blocker, Path.Combine(root.FullName, "app.slnx"))))
            {
                log.Open();
                Assert.Null(log.CentralLocation);
                logPath = log.FilePath;
            }

            Assert.Contains("Central diagnostics are off", File.ReadAllText(logPath!), StringComparison.Ordinal);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
