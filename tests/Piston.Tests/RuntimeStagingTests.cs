// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using Xunit;

namespace Piston.Tests;

public sealed class RuntimeStagingTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-runtime-staging-").FullName;
    private readonly string _source;
    private readonly string _runtimes;

    public RuntimeStagingTests()
    {
        _source = Directory.CreateDirectory(Path.Combine(_root, "store", "tools")).FullName;
        File.WriteAllText(Path.Combine(_source, "Piston.dll"), "dll");
        _ = Directory.CreateDirectory(Path.Combine(_source, "wwwroot"));
        File.WriteAllText(Path.Combine(_source, "wwwroot", "index.html"), "<html />");
        _runtimes = Path.Combine(_root, "runtimes");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Stage_CopiesThePayloadAndMarksItComplete()
    {
        var destination = RuntimeStaging.Stage(_source, Path.Combine(_runtimes, "1.0.0-abc"));

        (File.ReadAllText(Path.Combine(destination, "Piston.dll"))).ShouldBe("dll");
        (File.ReadAllText(Path.Combine(destination, "wwwroot", "index.html"))).ShouldBe("<html />");
        (File.Exists(Path.Combine(destination, RuntimeStaging.Marker))).ShouldBeTrue();
        (Directory.GetDirectories(_runtimes)).ShouldBe([destination]);
    }

    [Fact]
    public void ResolveRuntimeRoot_UsesOverrideOrPerUserDataAndFailsWithoutEither()
    {
        (RuntimeStaging.ResolveRuntimeRoot("override", "user-data")).ShouldBe(Path.Combine("override", "Piston", "runtimes"));
        (RuntimeStaging.ResolveRuntimeRoot(null, "user-data")).ShouldBe(Path.Combine("user-data", "Piston", "runtimes"));
        _ = (() => RuntimeStaging.ResolveRuntimeRoot(null, null)).ShouldThrowExactly<IOException>();
    }

    [Fact]
    public void GetDotnetHostPath_ResolvesTheRuntimeInstallation()
    {
        var host = RuntimeStaging.GetDotnetHostPath();

        (File.Exists(host)).ShouldBeTrue();
        (Path.GetFileName(host)).ShouldBe(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    }

    [Fact]
    public async Task Run_FailsWhenUnixFileLockingIsDisabled()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var stale = StageAged("stale", DateTime.UtcNow - TimeSpan.FromDays(30));
        var start = new ProcessStartInfo(RuntimeStaging.GetDotnetHostPath())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Piston.dll"));
        start.ArgumentList.Add(RuntimeStaging.Command);
        start.ArgumentList.Add(_source);
        start.ArgumentList.Add(Path.Combine(_runtimes, "test"));
        start.Environment["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Piston.");
        var output = process.StandardOutput.ReadToEndAsync(_ct);
        var error = process.StandardError.ReadToEndAsync(_ct);
        await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(30), _ct);

        (process.ExitCode).ShouldBe(1);
        (await error).Contains("not enforced", StringComparison.Ordinal).ShouldBeTrue();
        (await output).ShouldBeEmpty();
        (Directory.Exists(Path.Combine(_runtimes, "test"))).ShouldBeFalse();
        (Directory.Exists(stale)).ShouldBeTrue();
    }

    [Fact]
    public async Task RunFromInstalledRuntime_FailsWhenUnixFileLockingIsDisabled()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var runtime = RuntimeStaging.Stage(AppContext.BaseDirectory, Path.Combine(_runtimes, "installed"));
        var start = new ProcessStartInfo(RuntimeStaging.GetDotnetHostPath())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(runtime, "Piston.dll"));
        start.ArgumentList.Add("--version");
        start.Environment["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Piston.");
        var output = process.StandardOutput.ReadToEndAsync(_ct);
        var error = process.StandardError.ReadToEndAsync(_ct);
        await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(30), _ct);

        (process.ExitCode).ShouldBe(1);
        (await error).Contains("cannot claim the runtime copy", StringComparison.Ordinal).ShouldBeTrue();
        (await output).ShouldBeEmpty();
        (File.Exists(Path.Combine(runtime, RuntimeStaging.Marker))).ShouldBeTrue();
    }

    [Fact]
    public void Stage_LeavesACompleteRuntimeUntouched()
    {
        var destination = RuntimeStaging.Stage(_source, Path.Combine(_runtimes, "1.0.0-abc"));
        File.WriteAllText(Path.Combine(_source, "Piston.dll"), "changed");

        _ = RuntimeStaging.Stage(_source, destination);

        (File.ReadAllText(Path.Combine(destination, "Piston.dll"))).ShouldBe("dll");
    }

    [Fact]
    public void Stage_ReplacesAnIncompleteDestination()
    {
        var destination = Directory.CreateDirectory(Path.Combine(_runtimes, "1.0.0-abc")).FullName;
        File.WriteAllText(Path.Combine(destination, "partial.dll"), "");

        _ = RuntimeStaging.Stage(_source, destination);

        (File.Exists(Path.Combine(destination, "partial.dll"))).ShouldBeFalse();
        (File.Exists(Path.Combine(destination, "Piston.dll"))).ShouldBeTrue();
    }

    [Fact]
    public async Task Stage_ConcurrentStartsAllSucceedWithOneCopy()
    {
        var destination = Path.Combine(_runtimes, "1.0.0-abc");

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => RuntimeStaging.Stage(_source, destination), TestContext.Current.CancellationToken)));

        foreach (var result in results)
{
    (result).ShouldBe(destination);
};
        (Directory.GetDirectories(_runtimes)).ShouldBe([destination]);
        (File.Exists(Path.Combine(destination, "Piston.dll"))).ShouldBeTrue();
    }

    [Fact]
    public async Task Stage_ConcurrentStartsRepairAnIncompleteDestinationOnce()
    {
        var destination = Directory.CreateDirectory(Path.Combine(_runtimes, "1.0.0-abc")).FullName;
        File.WriteAllText(Path.Combine(destination, "partial.dll"), "");

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => RuntimeStaging.Stage(_source, destination), TestContext.Current.CancellationToken)));

        foreach (var result in results)
{
    (result).ShouldBe(destination);
};
        (Directory.GetDirectories(_runtimes)).ShouldBe([destination]);
        (File.Exists(Path.Combine(destination, "partial.dll"))).ShouldBeFalse();
        (File.Exists(Path.Combine(destination, "Piston.dll"))).ShouldBeTrue();
    }

    [Fact]
    public void Stage_ClaimsAnExistingRuntimeSoCleanupKeepsIt()
    {
        var now = DateTime.UtcNow;
        var runtime = StageAged("1.0.0-abc", now - TimeSpan.FromDays(30));

        _ = RuntimeStaging.Stage(_source, runtime);
        RuntimeStaging.Cleanup(_runtimes, "other", now);

        (File.Exists(Path.Combine(runtime, "Piston.dll"))).ShouldBeTrue();
    }

    [Fact]
    public void Run_ReportsUsageAndMissingPayloads()
    {
        var error = new StringWriter();

        (RuntimeStaging.Run(["only-one"], error)).ShouldBe(2);
        (RuntimeStaging.Run([Path.Combine(_root, "missing"), Path.Combine(_runtimes, "x")], error)).ShouldBe(1);
        (error.ToString()).ShouldContain("Piston.dll");
        (RuntimeStaging.Run([_source, Path.Combine(_runtimes, "1.0.0-abc")], error)).ShouldBe(0);
    }

    [Fact]
    public void Cleanup_RemovesOnlyStaleUnusedRuntimes()
    {
        var now = DateTime.UtcNow;
        var current = StageAged("current", now - TimeSpan.FromDays(30));
        var recent = StageAged("recent", now - TimeSpan.FromDays(1));
        var stale = StageAged("stale", now - TimeSpan.FromDays(30));
        var inUse = StageAged("in-use", now - TimeSpan.FromDays(30));
        using var activeLease = RuntimeStaging.AcquireLease(inUse);
        File.SetLastWriteTimeUtc(Path.Combine(inUse, RuntimeStaging.LastUsed), now - TimeSpan.FromDays(30));
        var abandoned = Directory.CreateDirectory(Path.Combine(_runtimes, "x.0123.staging")).FullName;
        Directory.SetLastWriteTimeUtc(abandoned, now - TimeSpan.FromDays(1));
        var inProgress = Directory.CreateDirectory(Path.Combine(_runtimes, "y.4567.staging")).FullName;
        var unmarked = Directory.CreateDirectory(Path.Combine(_runtimes, "unmarked")).FullName;

        RuntimeStaging.Cleanup(_runtimes, Path.GetFileName(current), now);

        (Directory.GetDirectories(_runtimes).Order(StringComparer.Ordinal)).ShouldBe(new[] { current, inProgress, inUse, recent, unmarked }.Order(StringComparer.Ordinal));
        (Directory.Exists(stale)).ShouldBeFalse();
        (Directory.Exists(abandoned)).ShouldBeFalse();
    }

    [Fact]
    public async Task Cleanup_ConcurrentCallsRemoveStaleRuntimes()
    {
        var now = DateTime.UtcNow;
        var stale = Enumerable.Range(0, 32)
            .Select(i => StageAged($"stale-{i}", now - TimeSpan.FromDays(30)))
            .ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanups = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            RuntimeStaging.Cleanup(_runtimes, "current", now);
        }, _ct)).ToArray();

        start.SetResult();
        await Task.WhenAll(cleanups);

        foreach (var path in stale)
{
    (Directory.Exists(path)).ShouldBeFalse();
};
    }

    private string StageAged(string name, DateTime lastUsed)
    {
        var runtime = RuntimeStaging.Stage(_source, Path.Combine(_runtimes, name));
        var file = Path.Combine(runtime, RuntimeStaging.LastUsed);
        File.WriteAllText(file, "");
        File.SetLastWriteTimeUtc(file, lastUsed);
        return runtime;
    }
}
