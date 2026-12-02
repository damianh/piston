// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Piston.Engine.Execution;
using Xunit;

namespace Piston.Tests.Hosting;

public sealed class CoverageCommandLineTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-coverage-cli-").FullName;
    private bool _fixtureTrusted;

    public void Dispose()
    {
        if (_fixtureTrusted)
        {
            _ = new RepositoryTrustStore(RepositoryTrustStore.ResolveDefaultPath())
                .Revoke(CloneIdentity.FromWorktreePath(_root));
        }
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("daemon", "--coverage")]
    [InlineData("daemon", "--no-coverage")]
    [InlineData("daemon", "--coverage=false")]
    [InlineData("daemon", "--no-coverage=false")]
    [InlineData("mcp", "--coverage")]
    [InlineData("mcp", "--no-coverage")]
    [InlineData("mcp", "--coverage=false")]
    [InlineData("mcp", "--no-coverage=false")]
    public async Task DaemonAndMcpAcceptAndAdvertiseEachCoverageOption(string command, string option)
    {
        var result = await RunAsync(command, option, "--help");

        (result.ExitCode).ShouldBe(0);
        (result.Error).ShouldBeEmpty();
        (result.Output).Contains("--coverage", StringComparison.Ordinal).ShouldBeTrue();
        (result.Output).Contains("--no-coverage", StringComparison.Ordinal).ShouldBeTrue();
        (result.Output.Split('\n')
            .First(line => line.Contains("--coverage ", StringComparison.Ordinal))).Contains("default: False", StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
        (Directory.Exists(Path.Combine(_root, ".piston"))).ShouldBeFalse();
    }

    [Theory]
    [InlineData("daemon", "--coverage", "--no-coverage")]
    [InlineData("daemon", "--coverage=false", "--no-coverage")]
    [InlineData("daemon", "--coverage", "--no-coverage=false")]
    [InlineData("daemon", "--coverage=false", "--no-coverage=false")]
    [InlineData("daemon", "--no-coverage", "--coverage")]
    [InlineData("mcp", "--coverage", "--no-coverage")]
    [InlineData("mcp", "--coverage=false", "--no-coverage")]
    [InlineData("mcp", "--coverage", "--no-coverage=false")]
    [InlineData("mcp", "--coverage=false", "--no-coverage=false")]
    [InlineData("mcp", "--no-coverage", "--coverage")]
    public async Task DaemonAndMcpRejectBothOptionsEvenWhenAnExplicitValueIsFalse(
        string command, string first, string second)
    {
        var result = await RunAsync(command, first, second);

        (result.ExitCode).ShouldBe(1);
        (result.Output).ShouldBeEmpty();
        (result.Error).Contains("--coverage and --no-coverage cannot be used together", StringComparison.Ordinal).ShouldBeTrue();
        (Directory.Exists(Path.Combine(_root, ".piston"))).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, "--coverage=false", false)]
    [InlineData(false, "--coverage=true", true)]
    [InlineData(false, "--coverage", true)]
    [InlineData(false, "--no-coverage=false", true)]
    [InlineData(true, "--no-coverage=true", false)]
    [InlineData(true, "--no-coverage", false)]
    public async Task DaemonExplicitBooleanCoverageOptionsOverrideConfig(
        bool configured, string option, bool expected)
    {
        WriteEmptySolutionAndConfig(configured);
        _fixtureTrusted = true;

        var result = await RunAsync("daemon", "App.slnx", "--stdio", option);

        (result.ExitCode).ShouldBe(0);
        var snapshots = new List<bool>();
        foreach (var line in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.TryGetProperty("method", out var method)
                && method.GetString() == "engine/stateSnapshot")
            {
                snapshots.Add(json.RootElement.GetProperty("params").GetProperty("coverageEnabled").GetBoolean());
            }
        }

        (snapshots).ShouldNotBeEmpty();
        foreach (var enabled in snapshots)
{
    (enabled).ShouldBe(expected);
};
    }

    [Theory]
    [InlineData(true, "--coverage=false", false)]
    [InlineData(false, "--coverage=true", true)]
    [InlineData(false, "--coverage", true)]
    [InlineData(false, "--no-coverage=false", true)]
    [InlineData(true, "--no-coverage=true", false)]
    [InlineData(true, "--no-coverage", false)]
    public async Task McpExplicitBooleanCoverageOptionsOverrideConfig(
        bool configured, string option, bool expected)
    {
        WriteEmptySolutionAndConfig(configured);
        new RepositoryTrustStore(RepositoryTrustStore.ResolveDefaultPath())
            .Trust(CloneIdentity.FromWorktreePath(_root));
        _fixtureTrusted = true;
        using var process = Process.Start(StartInfo("mcp", "App.slnx", option))
            ?? throw new InvalidOperationException("Failed to start piston mcp.");
        var error = process.StandardError.ReadToEndAsync(_ct);
        try
        {
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(
                process.StandardInput.BaseStream, process.StandardOutput.BaseStream), cancellationToken: _ct)
                .WaitAsync(TimeSpan.FromSeconds(20), _ct);

            // Invalid base is validated only when coverage is enabled, without requiring a git repository.
            var result = await client.CallToolAsync("get_changed_line_coverage",
                new Dictionary<string, object?> { ["base"] = "invalid" }, cancellationToken: _ct);

            (result.IsError).ShouldBeTrue();
            var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            (text).Contains(expected ? "'invalid' is not a base" : "Coverage is disabled", StringComparison.Ordinal).ShouldBeTrue();
        }
        finally
        {
            try { process.StandardInput.Close(); } catch (ObjectDisposedException) { } catch (IOException) { }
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
        }

        (process.ExitCode).ShouldBe(0);
        _ = await error;
    }

    private void WriteEmptySolutionAndConfig(bool coverage)
    {
        File.WriteAllText(Path.Combine(_root, "App.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, ".piston.json"),
            $$"""{"coverageEnabled":{{coverage.ToString().ToLowerInvariant()}},"history":false,"persistResults":false}""");
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
    {
        using var process = Process.Start(StartInfo(args))!;
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(_ct);
            var error = process.StandardError.ReadToEndAsync(_ct);
            await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(15), _ct);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private ProcessStartInfo StartInfo(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment[ExecutionCoordinationDirectory.EnvironmentVariable] = Path.Combine(_root, "coordination");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Piston.dll"));
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        return start;
    }
}
