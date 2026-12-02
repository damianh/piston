// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

/// <summary>
/// Drives <see cref="MtpWarmHostPool"/> against <c>Piston.TestProcessHost</c>, which acts as a minimal
/// MTP server when started as a warm host. Each reported test uid is <c>&lt;pid&gt;:&lt;request&gt;</c>.
/// </summary>
public sealed class MtpWarmHostPoolTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _appDirectory = Directory.CreateTempSubdirectory("piston-warm-").FullName;
    private readonly string _appPath;

    public MtpWarmHostPoolTests()
    {
        var source = typeof(TestProcessHost.Program).Assembly.Location;
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + ".*"))
        {
            File.Copy(file, Path.Combine(_appDirectory, Path.GetFileName(file)));
        }

        _appPath = Path.Combine(_appDirectory, Path.GetFileName(source));
    }

    public void Dispose()
    {
        try { Directory.Delete(_appDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task RepeatedRequests_ReuseOneHost()
    {
        await using var pool = new MtpWarmHostPool();

        var discover = await RunAsync(pool, MtpServerSession.DiscoverMethod);
        var run = await RunAsync(pool, MtpServerSession.RunMethod);
        var again = await RunAsync(pool, MtpServerSession.RunMethod);

        (discover.Outcome).ShouldBe(MtpServerSession.Outcome.Completed);
        (again.Outcome).ShouldBe(MtpServerSession.Outcome.Completed);
        (run.Pid).ShouldBe(discover.Pid);
        (again.Pid).ShouldBe(discover.Pid);
        (new[] { discover.Request, run.Request, again.Request }).ShouldBe([1, 2, 3]);
        (pool.Count).ShouldBe(1);
    }

    [Fact]
    public async Task CancelledReusedRequest_RetiresHostWithoutReadingReleasedConnection()
    {
        await using var pool = new MtpWarmHostPool();
        var first = await RunAsync(pool, MtpServerSession.RunMethod);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        await stop.CancelAsync();

        var result = await pool.RunAsync(_appPath, _appDirectory, MtpServerSession.RunMethod, null, _ => { }, stop.Token);

        (result.Outcome).ShouldBe(MtpServerSession.Outcome.Cancelled);
        (pool.Count).ShouldBe(0);
        (HasExited(first.Pid)).ShouldBeTrue();
    }

    [Fact]
    public async Task ChangedOutput_ReplacesTheHost()
    {
        await using var pool = new MtpWarmHostPool();

        var first = await RunAsync(pool, MtpServerSession.RunMethod);
        await File.WriteAllTextAsync(Path.Combine(_appDirectory, "rebuilt.txt"), "x", _ct);
        var second = await RunAsync(pool, MtpServerSession.RunMethod);

        (second.Pid).ShouldNotBe(first.Pid);
        (second.Request).ShouldBe(1);
        (HasExited(first.Pid)).ShouldBeTrue();
    }

    [Fact]
    public async Task RetireBeforeBuild_EndsIdleHostsAndKeepsThePoolReusable()
    {
        await using var pool = new MtpWarmHostPool();
        var first = await RunAsync(pool, MtpServerSession.RunMethod);

        await pool.RetireBeforeBuildAsync();

        (pool.Count).ShouldBe(0);
        (HasExited(first.Pid)).ShouldBeTrue();
        var second = await RunAsync(pool, MtpServerSession.RunMethod);
        (second.Outcome).ShouldBe(MtpServerSession.Outcome.Completed);
        (second.Pid).ShouldNotBe(first.Pid);
        (second.Request).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceEdit_RebuildsLoadedOutputAndRunsTheNewApp(bool selective)
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(_appDirectory, "project")).FullName;
        var project = Path.Combine(projectDirectory, "WarmApp.csproj");
        var solution = Path.Combine(projectDirectory, "Warm.slnx");
        await File.WriteAllTextAsync(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="Piston.TestProcessHost">
                  <HintPath>{System.Security.SecurityElement.Escape(_appPath)}</HintPath>
                </Reference>
              </ItemGroup>
            </Project>
            """, _ct);
        await File.WriteAllTextAsync(solution, """<Solution><Project Path="WarmApp.csproj" /></Solution>""", _ct);
        var source = Path.Combine(projectDirectory, "Program.cs");
        static string Program(string version) => $"""
            System.Console.Error.WriteLine("{version}");
            return await Piston.TestProcessHost.Program.Main(args);
            """;
        await File.WriteAllTextAsync(source, Program("original-build"), _ct);

        await using var pool = new MtpWarmHostPool();
        var build = new BuildService(pool);
        var initial = await build.BuildAsync(solution, _ct);
        (initial.Status == BuildStatus.Succeeded).ShouldBeTrue(string.Join(Environment.NewLine, initial.Errors));
        var app = Path.Combine(projectDirectory, "bin", "Debug", "net11.0", "WarmApp.dll");
        var first = await RunAsync(pool, MtpServerSession.RunMethod, app);
        (string.Join(Environment.NewLine, first.Output)).Contains("original-build", StringComparison.Ordinal).ShouldBeTrue();
        using var firstProcess = Process.GetProcessById(first.Pid);
        // Keep the original process identity even if its PID is reused during the build.
        _ = firstProcess.Handle;

        await File.WriteAllTextAsync(source, Program("edited-build"), _ct);
        var rebuilt = await build.BuildAsync(solution, selective ? [project] : null, _ct);

        (rebuilt.Status == BuildStatus.Succeeded).ShouldBeTrue(string.Join(Environment.NewLine, rebuilt.Errors));
        (firstProcess.HasExited).ShouldBeTrue();
        (pool.Count).ShouldBe(0);
        var second = await RunAsync(pool, MtpServerSession.RunMethod, app);
        (second.Outcome).ShouldBe(MtpServerSession.Outcome.Completed);
        (second.Pid).ShouldNotBe(first.Pid);
        (string.Join(Environment.NewLine, second.Output)).Contains("edited-build", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Dispose_EndsIdleHosts()
    {
        var pool = new MtpWarmHostPool();
        var run = await RunAsync(pool, MtpServerSession.RunMethod);

        await pool.DisposeAsync();

        (pool.Count).ShouldBe(0);
        (HasExited(run.Pid)).ShouldBeTrue();
    }

    [Fact]
    public async Task AfterDispose_RequestsRunCold()
    {
        var pool = new MtpWarmHostPool();
        await pool.DisposeAsync();

        // Without PISTON_WARM_HOST the test host fails before connecting.
        var result = await pool.RunAsync(_appPath, _appDirectory, MtpServerSession.RunMethod, null, _ => { }, _ct);

        (result.Outcome).ShouldBe(MtpServerSession.Outcome.NotStarted);
        (pool.Count).ShouldBe(0);
    }

    [Fact]
    public void OutputFingerprint_ChangesWithTheBuildOutput()
    {
        var before = MtpWarmHostPool.OutputFingerprint(_appPath);
        (MtpWarmHostPool.OutputFingerprint(_appPath)).ShouldBe(before);

        File.SetLastWriteTimeUtc(_appPath, File.GetLastWriteTimeUtc(_appPath).AddSeconds(5));
        var touched = MtpWarmHostPool.OutputFingerprint(_appPath);
        (touched).ShouldNotBe(before);

        File.WriteAllText(Path.Combine(_appDirectory, "extra.dll"), "x");
        (MtpWarmHostPool.OutputFingerprint(_appPath)).ShouldNotBe(touched);
    }

    private async Task<(MtpServerSession.Outcome Outcome, int Pid, int Request, IReadOnlyList<string> Output)> RunAsync(
        MtpWarmHostPool pool, string method, string? appPath = null)
    {
        string? uid = null;
        var result = await pool.RunAsync(appPath ?? _appPath, _appDirectory, method, null,
            nodes => uid = nodes[0].GetProperty("uid").GetString(), _ct).WaitAsync(TimeSpan.FromSeconds(60), _ct);
        (uid is not null).ShouldBeTrue($"{result.Outcome}: {result.Error} {string.Join(" | ", result.Stderr)}");
        var parts = uid.Split(':');
        return (result.Outcome, int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), result.Stderr);
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
