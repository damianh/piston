// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Xunit;

namespace Piston.Engine.Tests.Execution;

public sealed class ExecutionConfigurationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-exec-config-{Guid.NewGuid():N}");

    public ExecutionConfigurationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string WriteFile(string json)
    {
        var path = Path.Combine(_root, "budget.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Lock_ReadOnlyFileOnWindows_IsAnAccessError_NotContention()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = WriteFile("{}");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            _ = (() => ExclusiveFileLock.TryAcquire(path, FileMode.Open)).ShouldThrowExactly<UnauthorizedAccessException>();
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void EnsureReady_TightensExistingUnixDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = new ExecutionCoordinationDirectory(Path.Combine(_root, "coordination"));
        var paths = new[] { dir.BaseDirectory, dir.StateDirectory, dir.OwnersDirectory, dir.ResourceQueueDirectory, dir.ResourceLeasesDirectory };
        foreach (var path in paths)
        {
            _ = Directory.CreateDirectory(path);
            File.SetUnixFileMode(path, (UnixFileMode)511);
        }

        dir.EnsureReady();

        foreach (var path in paths)
        {
            (File.GetUnixFileMode(path)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Directory_RelativePath_IsRejected() => _ = (() => new ExecutionCoordinationDirectory("relative/dir")).ShouldThrowExactly<ExecutionCoordinationException>();

    [Fact]
    public void ResolveDefault_UsesAbsoluteEnvironmentOverride()
    {
        var dir = ExecutionCoordinationDirectory.ResolveDefault(
            name => name == ExecutionCoordinationDirectory.EnvironmentVariable ? _root : null,
            () => throw new InvalidOperationException("must not be used"));
        (dir.BaseDirectory).ShouldBe(Path.GetFullPath(_root));
    }

    [Fact]
    public void ResolveDefault_RelativeEnvironmentOverride_IsExplicitError()
    {
        var ex = (() => ExecutionCoordinationDirectory.ResolveDefault(
            _ => "relative", () => _root)).ShouldThrowExactly<ExecutionCoordinationException>();
        (ex.Message).Contains(ExecutionCoordinationDirectory.EnvironmentVariable, StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void ResolveDefault_UsesPerUserLocalApplicationData()
    {
        var dir = ExecutionCoordinationDirectory.ResolveDefault(_ => null, () => _root);
        (dir.BaseDirectory).ShouldBe(Path.Combine(_root, "Piston", "execution"));
    }

    [Fact]
    public void ResolveDefault_WithoutLocalApplicationData_IsExplicitError()
    {
        var ex = (() => ExecutionCoordinationDirectory.ResolveDefault(_ => null, () => "")).ShouldThrowExactly<ExecutionCoordinationException>();
        (ex.Message).Contains(ExecutionCoordinationDirectory.EnvironmentVariable, StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void EnsureReady_CreatesUserOnlyDirectories()
    {
        var dir = new ExecutionCoordinationDirectory(Path.Combine(_root, "coordination"));
        dir.EnsureReady();
        dir.EnsureReady();

        (Directory.Exists(dir.ResourceQueueDirectory)).ShouldBeTrue();
        (Directory.Exists(dir.ResourceLeasesDirectory)).ShouldBeTrue();
        (Directory.Exists(dir.OwnersDirectory)).ShouldBeTrue();
        (Directory.GetFiles(dir.StateDirectory, "lock-probe-*")).ShouldBeEmpty();
        if (!OperatingSystem.IsWindows())
        {
            var expected = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            (File.GetUnixFileMode(dir.BaseDirectory)).ShouldBe(expected);
            (File.GetUnixFileMode(dir.ResourceQueueDirectory)).ShouldBe(expected);
        }
    }

    [Fact]
    public void EnsureReady_FailsExplicitly_WhenFileLockingIsDisabled()
    {
        // Windows sharing modes cannot be disabled by this switch; it only affects Unix advisory locks.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = Path.Combine(_root, "coordination");
        using var probe = LeaseHolderProcess.Start(
            new Dictionary<string, string> { ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1" }, "probe", dir);

        var line = probe.WaitForLine("OK", "ERROR");

        (line).StartsWith("ERROR", StringComparison.Ordinal).ShouldBeTrue();
        (line).Contains("not enforced", StringComparison.Ordinal).ShouldBeTrue();
        (probe.WaitForExit()).ShouldBe(2);
    }

    [Fact]
    public void EnsureReady_SucceedsInAnotherProcess_WithLockingEnabled()
    {
        using var probe = LeaseHolderProcess.Start("probe", Path.Combine(_root, "coordination"));
        (probe.WaitForLine("OK", "ERROR")).ShouldBe("OK");
        (probe.WaitForExit()).ShouldBe(0);
    }
}
