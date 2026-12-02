// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using System.Text.Json;
using Piston.Protocol.Dtos;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Piston.Protocol.Transports;
using Xunit;

namespace Piston.Tests;

[Collection("Status command tests")]
public sealed class StatusCommandTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("status", 1, "No daemon running for this solution.")]
    [InlineData("stop", 0, "No daemon running.")]
    public async Task LegacyBudgets_DoNotPreventStatusOrStop(string command, int expectedExit, string expectedMessage)
    {
        var root = Directory.CreateTempSubdirectory("piston-legacy-status-").FullName;
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            await File.WriteAllTextAsync(solution, "<Solution />", _ct);
            await File.WriteAllTextAsync(Path.Combine(root, ".piston.json"),
                """{ "execution": { "memoryMb": "invalid" } }""", _ct);
            var coordination = Path.Combine(root, "coordination");
            _ = Directory.CreateDirectory(coordination);
            var budget = Path.Combine(coordination, "budget.json");
            await File.WriteAllTextAsync(budget, """{ "cpuSlots": 1 }""", _ct);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Piston.dll"));
            start.ArgumentList.Add(command);
            start.ArgumentList.Add(solution);
            start.Environment["PISTON_EXECUTION_DIRECTORY"] = coordination;

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Piston.");
            var stdout = process.StandardOutput.ReadToEndAsync(_ct);
            var stderr = process.StandardError.ReadToEndAsync(_ct);
            try
            {
                await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(20), _ct);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }

            var output = await stdout + await stderr;
            (process.ExitCode).ShouldBe(expectedExit);
            (output).ShouldContain(expectedMessage);
            (output).ShouldNotContain("execution.memoryMb");
            (File.Exists(budget)).ShouldBeTrue();
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(root);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MetadataUnavailable_PrintsAvailableStatusWithinTimeout(bool sendSnapshot, bool disconnect)
    {
        var root = Path.Combine(Path.GetTempPath(), $"piston-status-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(root);
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution />", _ct);
        var pipeName = $"piston-status-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerTransport(pipeName);
        var accept = server.AcceptClientAsync(_ct);
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Piston.dll"));
        startInfo.ArgumentList.Add("status");
        startInfo.ArgumentList.Add(solution);
        startInfo.ArgumentList.Add("--pipe-name");
        startInfo.ArgumentList.Add(pipeName);

        using var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            started = process.Start();
            (started).ShouldBeTrue();
            var stdout = process.StandardOutput.ReadToEndAsync(_ct);
            var stderr = process.StandardError.ReadToEndAsync(_ct);
            var stream = await accept.WaitAsync(TimeSpan.FromSeconds(10), _ct);
            if (sendSnapshot)
            {
                var snapshot = new StateSnapshotNotification(
                    PistonPhaseDto.Idle, [], [], null, null, null, null, null, 0, 0, 0, null, solution,
                    null, null, null, false, false, null, 0, 0, null);
                var notification = new JsonRpcNotification(ProtocolMethods.EngineStateSnapshot,
                    JsonSerializer.SerializeToNode(snapshot, JsonRpcSerializer.Options));
                await MessageFramer.WriteMessageAsync(stream, JsonRpcSerializer.Serialize(notification), _ct);
            }

            var requestBytes = await MessageFramer.ReadMessageAsync(stream, _ct)
                .WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var request = (JsonRpcSerializer.DeserializeMessage((requestBytes).ShouldNotBeNull())).ShouldBeOfType<JsonRpcRequest>();
            (request.Method).ShouldBe(ProtocolMethods.DaemonInfo);
            if (disconnect)
            {
                await stream.DisposeAsync();
            }

            await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            var output = await stdout;
            var error = await stderr;
            (process.ExitCode).ShouldBe(0);
            (output).ShouldContain($"Solution : {solution}");
            (output).ShouldContain($"Pipe     : {pipeName}");
            (output).ShouldContain(sendSnapshot ? "Phase    : Idle" : "no state available yet");
            (error).ShouldContain("Could not retrieve daemon metadata");
        }
        finally
        {
            if (started && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            await DeleteDirectoryWithRetryAsync(root);
        }
    }

    private static async Task DeleteDirectoryWithRetryAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                await Task.Delay(100);
            }
        }
    }
}
