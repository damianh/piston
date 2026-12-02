// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using Xunit;

namespace Piston.Engine.Tests;

public sealed class TestProcessTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task RunAsyncDrainsBothStreamsAndBoundsCapturedOutput()
    {
        var startInfo = Shell(
            "for /L %i in (1,1,2000) do @(echo out-%i & echo err-%i 1>&2)",
            "i=0; while [ \"$i\" -lt 2000 ]; do echo out-$i; echo err-$i >&2; i=$((i+1)); done");

        var result = await TestProcess.RunAsync(startInfo, TimeSpan.FromSeconds(15));

        (result.ExitCode).ShouldBe(0);
        (result.Output).ShouldContain("[stdout]");
        (result.Output).ShouldContain("[stderr]");
        (result.Output.Split(Environment.NewLine).Length).ShouldBeInRange(1, 100);
    }

    [Fact]
    public async Task RunAsyncTimeoutKillsProcessAndReportsCommandDirectoryAndOutput()
    {
        var startInfo = Shell(
            "echo timeout-marker & echo error-marker 1>&2 & ping -n 30 127.0.0.1 > nul",
            "echo timeout-marker; echo error-marker >&2; sleep 30 & echo child:$!; wait");
        startInfo.WorkingDirectory = Directory.GetCurrentDirectory();
        var sw = Stopwatch.StartNew();

        var error = await (() =>
            TestProcess.RunAsync(startInfo, TimeSpan.FromSeconds(2))).ShouldThrowExactlyAsync<TimeoutException>();

        (sw.Elapsed < TimeSpan.FromSeconds(10)).ShouldBeTrue(error.Message);
        (error.Message).ShouldContain("timed out after 2s");
        (error.Message).ShouldContain(startInfo.FileName);
        (error.Message).ShouldContain(startInfo.WorkingDirectory);
        (error.Message).ShouldContain("[stdout] timeout-marker");
        (error.Message).ShouldContain("[stderr] error-marker");
        (error.Message).ShouldContain("Process tree terminated.");
        var pidLine = error.Message.Split('\n').Single(line => line.StartsWith("PID:"));
        await AssertProcessExitedAsync(int.Parse(pidLine.Split(';')[0]["PID: ".Length..]));
        if (!OperatingSystem.IsWindows())
        {
            var childLine = error.Message.Split('\n').Single(line => line.StartsWith("[stdout] child:"));
            await AssertProcessExitedAsync(int.Parse(childLine["[stdout] child:".Length..]));
        }
    }

    [Fact]
    public async Task RunAsyncCleansUpPipeHoldingChildAfterParentExits()
    {
        if (OperatingSystem.IsWindows())
        {
            // The Windows job closes as soon as the command exits, so there is
            // no EOF timeout: its remaining descendants are terminated immediately.
            var result = await TestProcess.RunAsync(
                Shell("start /b ping -n 30 127.0.0.1 & echo parent-exiting", ""),
                TimeSpan.FromSeconds(10));
            (result.ExitCode).ShouldBe(0);
            (result.Output).ShouldContain("parent-exiting");
            return;
        }

        var error = await (() =>
            TestProcess.RunAsync(Shell("", "sleep 30 & echo child:$!; echo parent-exiting; exit 0"),
                TimeSpan.FromSeconds(2))).ShouldThrowExactlyAsync<TimeoutException>();

        (error.Message).ShouldContain("Exit state: exited with code 0");
        (error.Message).ShouldContain("Process tree terminated.");
        var childLine = error.Message.Split('\n').Single(line => line.StartsWith("[stdout] child:"));
        await AssertProcessExitedAsync(int.Parse(childLine["[stdout] child:".Length..]));
    }

    [Fact]
    public async Task RunDotnetAsyncParallelMsBuildNodesCompleteWithoutRetainingOutputPipes()
    {
        var root = Directory.CreateTempSubdirectory("piston-node-reuse-test-").FullName;
        try
        {
            foreach (var name in new[] { "First", "Second" })
            {
                await File.WriteAllTextAsync(Path.Combine(root, $"{name}.proj"), $"""
                    <Project>
                      <Target Name="Build">
                        <Error Condition="'$(MSBUILDDISABLENODEREUSE)' != '1'" Text="Node reuse guard is missing." />
                        <Message Text="{name} completed" Importance="high" />
                      </Target>
                    </Project>
                    """, _ct);
            }
            await File.WriteAllTextAsync(Path.Combine(root, "All.proj"), """
                <Project>
                  <Target Name="Build">
                    <MSBuild Projects="First.proj;Second.proj" BuildInParallel="true" />
                  </Target>
                </Project>
                """, _ct);

            for (var run = 0; run < 2; run++)
            {
                var result = await TestProcess.RunDotnetResultAsync("msbuild All.proj -m:2 -nologo", root);
                (result.ExitCode == 0).ShouldBeTrue(result.Output);
                (result.Output).ShouldContain("First completed");
                (result.Output).ShouldContain("Second completed");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsyncReturnsNonzeroExitAndDiagnostics()
    {
        var result = await TestProcess.RunAsync(Shell("echo failed 1>&2 & exit /b 7", "echo failed >&2; exit 7"),
            TimeSpan.FromSeconds(10));

        (result.ExitCode).ShouldBe(7);
        (result.Output).ShouldContain("[stderr] failed");
    }

    [Fact]
    public async Task RunDotnetAsyncRejectsNonzeroExitWithDiagnostics()
    {
        var error = await (() =>
            TestProcess.RunDotnetAsync("piston-nonexistent-command", Directory.GetCurrentDirectory())).ShouldThrowExactlyAsync<InvalidOperationException>();

        (error.Message).ShouldContain("exit code");
        (error.Message).ShouldContain("piston-nonexistent-command");
        (error.Message).ShouldContain("[");
    }

    private static ProcessStartInfo Shell(string windowsCommand, string unixCommand)
    {
        var startInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh");
        startInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
        startInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? windowsCommand : unixCommand);
        return startInfo;
    }

    private static async Task AssertProcessExitedAsync(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }
            (process.HasExited).ShouldBeTrue($"Process {pid} survived timeout cleanup.");
        }
        catch (ArgumentException)
        {
            // The OS has already reaped the process.
        }
    }
}
