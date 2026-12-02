// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class RedirectedProcessDrainTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Launcher_UsesPistonsRuntimeAndPreservesTheTargetCommand(bool useArgumentList)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            CreateNoWindow = true,
        };
        string[] arguments = ["test", "--filter", "Name=Test with spaces"];
        if (useArgumentList)
        {
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
        }
        else
        {
            start.Arguments = "test --filter \"Name=Test with spaces\"";
        }

        var targetArguments = start.Arguments;
        var targetPath = Path.Combine(Path.GetTempPath(), "another-dotnet-installation");
        start.Environment["PATH"] = targetPath;
        using var ownedProcess = new OwnedProcess(start);
        var launcher = ownedProcess.Process.StartInfo;
        var runtimeRoot = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!;
        var host = Path.Combine(runtimeRoot.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var child = ProcessHost.Program.CreateChildStartInfo([.. launcher.ArgumentList.Skip(2)]);

        (launcher.FileName).ShouldBe(host);
        (File.Exists(launcher.FileName)).ShouldBeTrue();
        (launcher.Environment["PATH"]).ShouldBe(targetPath);
        (Path.IsPathFullyQualified(child.FileName)).ShouldBeTrue();
        (File.Exists(child.FileName)).ShouldBeTrue();
        (child.Arguments).ShouldBe(targetArguments);
        (child.ArgumentList).ShouldBe(useArgumentList ? arguments : []);
        (child.CreateNoWindow).ShouldBeTrue();
        (child.UseShellExecute).ShouldBeFalse();
    }

    [Theory]
    [InlineData("", "\"\"")]
    [InlineData("simple", "simple")]
    [InlineData("with space", "\"with space\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("C:\\path with spaces\\", "\"C:\\path with spaces\\\\\"")]
    public void WindowsArgumentQuoting_PreservesArguments(string argument, string expected) =>
        (ProcessHost.WindowsProcess.QuoteArgument(argument)).ShouldBe(expected);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Launcher_UsesTheTargetHostSelectedInTheOriginalParentContext(bool useArgumentList)
    {
        var root = Directory.CreateTempSubdirectory("piston target host ").FullName;
        var extension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var fixture = typeof(TestProcessHost.Program).Assembly.Location;
        var fixtureDirectory = Path.GetDirectoryName(fixture)!;
        var fixtureName = Path.GetFileNameWithoutExtension(fixture);
        var coordinator = typeof(ExecutionLeaseHolder.Program).Assembly.Location;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(
                Path.GetDirectoryName(coordinator)!, Path.GetFileNameWithoutExtension(coordinator) + extension))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        string[] arguments = ["", "simple", "with space", "a\"b", @"C:\path with spaces\"];
        process.StartInfo.ArgumentList.Add(useArgumentList ? "run" : "run-raw");
        process.StartInfo.ArgumentList.Add("dotnet");
        if (useArgumentList)
        {
            process.StartInfo.ArgumentList.Add("--echo-arguments");
            foreach (var argument in arguments)
            {
                process.StartInfo.ArgumentList.Add(argument);
            }
        }
        else
        {
            process.StartInfo.ArgumentList.Add(
                "--echo-arguments \"\" simple \"with space\" \"a\\\"b\" \"C:\\path with spaces\\\\\"");
        }

        process.StartInfo.Environment["PATH"] = root;
        var started = false;
        try
        {
            File.Copy(Path.Combine(fixtureDirectory, fixtureName + extension), Path.Combine(root, "dotnet" + extension));
            foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            {
                File.Copy(Path.Combine(fixtureDirectory, fixtureName + suffix), Path.Combine(root, fixtureName + suffix));
            }

            _ = process.Start();
            started = true;
            var stdout = process.StandardOutput.ReadToEndAsync(_ct);
            var stderr = process.StandardError.ReadToEndAsync(_ct);
            await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(20), _ct);
            var output = await stdout;
            var error = await stderr;
            TestContext.Current.TestOutputHelper?.WriteLine($"stdout: {output}{Environment.NewLine}stderr: {error}");

            (process.ExitCode).ShouldBe(7);
            (JsonSerializer.Deserialize<string[]>(output)).ShouldBe(arguments);
            (error.Trim()).ShouldBe("stderr");
        }
        finally
        {
            if (started && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WaitForExitAndDrainAsync_CutsOffOutputHeldOpenByChildProcess()
    {
        using var ownedProcess = new OwnedProcess(StartInfo("--spawn-output-holder"));
        var process = ownedProcess.Process;
        var holderId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, e) =>
        {
            if (int.TryParse(e.Data, out var id))
            {
                _ = holderId.TrySetResult(id);
            }
        };
        ownedProcess.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await RedirectedProcessDrain.WaitForProcessExitAsync(process, _ct).WaitAsync(TimeSpan.FromSeconds(15), _ct);
        var childId = await holderId.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        string? timeoutMessage = null;
        var stopwatch = Stopwatch.StartNew();
        var drained = await RedirectedProcessDrain.WaitForExitAndDrainAsync(
            ownedProcess,
            TimeSpan.FromMilliseconds(100),
            _ct,
            message => timeoutMessage = message);

        (drained).ShouldBeFalse();
        (process.HasExited).ShouldBeTrue();
        (timeoutMessage).Contains("output was cut off", StringComparison.Ordinal).ShouldBeTrue();
        (stopwatch.Elapsed < TimeSpan.FromSeconds(3)).ShouldBeTrue();
        try
        {
            using var holder = Process.GetProcessById(childId);
            (holder.HasExited).ShouldBeTrue();
        }
        catch (ArgumentException)
        {
            // The OS has already reaped the terminated output holder.
        }
    }

    [Fact]
    public async Task KillAndWaitAsync_ImmediatelyAfterStart_TerminatesTheHost()
    {
        using var ownedProcess = new OwnedProcess(StartInfo("--hold-output"));
        ownedProcess.Start();
        ownedProcess.Process.BeginOutputReadLine();
        ownedProcess.Process.BeginErrorReadLine();

        await RedirectedProcessDrain.KillAndWaitAsync(ownedProcess, _ct, message => throw new InvalidOperationException(message));

        (ownedProcess.Process.HasExited).ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForExitAndDrainAsync_PreservesNormalOutputAndExitCode()
    {
        using var ownedProcess = new OwnedProcess(StartInfo("--write-output"));
        var process = ownedProcess.Process;
        var stdout = new ConcurrentQueue<string>();
        var stderr = new ConcurrentQueue<string>();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stdout.Enqueue(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stderr.Enqueue(e.Data);
            }
        };
        ownedProcess.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var drained = await RedirectedProcessDrain.WaitForExitAndDrainAsync(
            ownedProcess, RedirectedProcessDrain.DefaultTimeout, _ct, message => throw new InvalidOperationException(message));

        (drained).ShouldBeTrue();
        (process.ExitCode).ShouldBe(7);
        (stdout).ShouldBe(["stdout"]);
        (stderr).ShouldBe(["stderr"]);
    }

    private static ProcessStartInfo StartInfo(string mode)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(typeof(TestProcessHost.Program).Assembly.Location);
        start.ArgumentList.Add(mode);
        return start;
    }
}
