// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class SourceFingerprinterTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"piston-fp-{Guid.NewGuid():N}");
    private readonly string _root;

    public SourceFingerprinterTests()
    {
        _root = Path.Combine(_parent, "repo");
        _ = Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "App.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "src", "Code.cs"), "class Code { }");
    }

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); } catch { /* best effort */ }
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void Compute_IsDeterministic()
    {
        var a = SourceFingerprinter.Compute(_root);
        var b = SourceFingerprinter.Compute(_root);

        (b).ShouldBe(a);
        (a.Algorithm).ShouldBe(SourceFingerprinter.Algorithm);
        (a.FileCount).ShouldBe(2);
        (a.Value.Length).ShouldBe(64);
    }

    [Fact]
    public void Compute_KnownVector()
    {
        // Pins the algorithm: fingerprints are reported to clients and persisted, so changes need a new version.
        var dir = Path.Combine(_parent, "vector");
        _ = Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "a.txt"), "A");
        File.WriteAllText(Path.Combine(dir, "src", "b.cs"), "B");

        var fp = SourceFingerprinter.Compute(dir);

        const string expected = "47a023661287f6ce3402c175f1b8adf87ecde9245e70d0dda884a87b0e3ee16a";
        (fp.Value).ShouldBe(expected);
    }

    [Fact]
    public void Compute_EmbeddedNulsCannotImpersonateFileBoundaries()
    {
        var dir = Path.Combine(_parent, "nul-vector");
        _ = Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a"), "X\0b\0Y");
        var single = SourceFingerprinter.Compute(dir);
        File.WriteAllText(Path.Combine(dir, "a"), "X");
        File.WriteAllText(Path.Combine(dir, "b"), "Y");

        (SourceFingerprinter.Compute(dir).Value).ShouldNotBe(single.Value);
    }

    [Fact]
    public void Compute_ChangesWhenContentChanges()
    {
        var before = SourceFingerprinter.Compute(_root);
        Write("src/Code.cs", "class Code { int x; }");

        (SourceFingerprinter.Compute(_root).Value).ShouldNotBe(before.Value);
    }

    [Fact]
    public void Compute_ChangesWhenFileIsRenamed()
    {
        var before = SourceFingerprinter.Compute(_root);
        File.Move(Path.Combine(_root, "src", "Code.cs"), Path.Combine(_root, "src", "Other.cs"));

        (SourceFingerprinter.Compute(_root).Value).ShouldNotBe(before.Value);
    }

    [Theory]
    [InlineData("bin/Debug/App.dll")]
    [InlineData("src/obj/project.assets.json")]
    [InlineData("TestResults/run.trx")]
    [InlineData(".piston/piston.db")]
    [InlineData(".git/HEAD")]
    public void Compute_IgnoresGeneratedAndToolDirectories(string relative)
    {
        var before = SourceFingerprinter.Compute(_root);
        Write(relative, "generated");

        (SourceFingerprinter.Compute(_root)).ShouldBe(before);
    }

    [Fact]
    public void Compute_IncludesNearestAncestorBuildInputs()
    {
        var before = SourceFingerprinter.Compute(_root);
        File.WriteAllText(Path.Combine(_parent, "global.json"), """{ "sdk": { "version": "10.0.100" } }""");

        var withGlobalJson = SourceFingerprinter.Compute(_root);
        (withGlobalJson.Value).ShouldNotBe(before.Value);
        (withGlobalJson.FileCount).ShouldBe(before.FileCount + 1);

        File.WriteAllText(Path.Combine(_parent, "global.json"), """{ "sdk": { "version": "10.0.200" } }""");
        (SourceFingerprinter.Compute(_root).Value).ShouldNotBe(withGlobalJson.Value);
    }

    private SourceInputScope ProjectScope(params string[] declared) => SourceInputScope.ForProjects(
        Path.Combine(_root, "App.slnx"),
        [Path.Combine(_root, "src", "Lib", "Lib.csproj")],
        declared.Select(relative => Path.Combine(_root, relative)));

    [Fact]
    public void ComputeProjectClosure_IdentifiesEvaluatedScopeEvenWhenItsFilesAreAbsent()
    {
        var solution = Path.Combine(_root, "App.slnx");
        var project = Path.Combine(_root, "src", "Lib", "Lib.csproj");
        var dependency = Path.Combine(_root, "src", "Dependency", "Dependency.csproj");
        var missingInput = Path.Combine(_root, "shared", "missing.txt");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(dependency)!);
        var original = SourceInputScope.ForProjectClosure(solution, [project], []);
        var changedInput = SourceInputScope.ForProjectClosure(solution, [project], [missingInput]);
        var changedClosure = SourceInputScope.ForProjectClosure(solution, [project, dependency], []);

        var originalFingerprint = SourceFingerprinter.Compute(original);
        var inputFingerprint = SourceFingerprinter.Compute(changedInput);
        var closureFingerprint = SourceFingerprinter.Compute(changedClosure);

        (inputFingerprint.FileCount).ShouldBe(originalFingerprint.FileCount);
        (closureFingerprint.FileCount).ShouldBe(originalFingerprint.FileCount);
        (inputFingerprint).ShouldNotBe(originalFingerprint);
        (closureFingerprint).ShouldNotBe(originalFingerprint);
        (SourceFingerprinter.Compute(original)).ShouldBe(originalFingerprint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ComputeProjectScope_CompletesWithAPendingStdinRead(bool gitRepository)
    {
        if (gitRepository)
        {
            GitTestRepository.Init(_root, "*.tmp");
        }
        Write("src/Lib/Lib.csproj", "<Project />");
        Write("src/Lib/Code.cs", "class Lib { }");
        Write("src/Lib/cache.tmp", "ignored only in a git repository");
        var expected = SourceFingerprinter.Compute(ProjectScope()).Value;
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(ExecutionLeaseHolder.Program).Assembly.Location);
        start.ArgumentList.Add("fingerprint");
        start.ArgumentList.Add(Path.Combine(_root, "App.slnx"));
        start.ArgumentList.Add(Path.Combine(_root, "src", "Lib", "Lib.csproj"));
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(_ct);
        var error = process.StandardError.ReadToEndAsync(_ct);
        try
        {
            // Leave stdin open without sending data: Git must not inherit the blocked protocol reader.
            await Task.WhenAll(process.WaitForExitAsync(_ct), output, error)
                .WaitAsync(TimeSpan.FromSeconds(10), _ct);
            (process.ExitCode == 0).ShouldBeTrue(await error);
            ((await output).Trim()).ShouldBe(expected);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(_ct).WaitAsync(TimeSpan.FromSeconds(5), _ct);
            }
        }
    }

    [Fact]
    public void ComputeProjectScope_HashesProjectInputsButNotOtherFilesOrGitIgnoredFiles()
    {
        GitTestRepository.Init(_root, "*.tmp");
        Write("src/Lib/Lib.csproj", "<Project />");
        Write("src/Lib/Code.cs", "class Lib { }");
        Write("src/Lib/Declared.tmp", "declared");
        Write("testdata/input.json", "{}");
        var scope = ProjectScope("testdata/input.json", "src/Lib/Declared.tmp");

        var before = SourceFingerprinter.Compute(scope);
        (before.Algorithm).ShouldBe(SourceInputScope.ProjectsAlgorithm);

        // Runtime files outside projects, and git-ignored files in them, are not inputs.
        Write(".compat-storage/spool/entry.bin", "runtime");
        Write("testdata/output.json", "{}");
        Write("src/Lib/cache.tmp", "runtime");
        (SourceFingerprinter.Compute(scope)).ShouldBe(before);

        foreach (var input in new[]
                 {
                     "src/Lib/Code.cs", "src/Lib/Declared.tmp", "testdata/input.json", "App.slnx",
                     "src/Directory.Build.props", ".gitignore",
                 })
        {
            var previous = SourceFingerprinter.Compute(scope);
            Write(input, Guid.NewGuid().ToString());
            (SourceFingerprinter.Compute(scope).Value).ShouldNotBe(previous.Value);
        }
    }

    [Fact]
    public void ProjectScope_CoversIgnoreRulesAndDirectoriesOnTheWayToProjects()
    {
        var scope = ProjectScope();

        (scope.Covers(Path.Combine(_root, ".gitignore"))).ShouldBeTrue();
        (scope.Covers(Path.Combine(_root, "src", ".gitignore"))).ShouldBeTrue();
        (scope.Covers(Path.Combine(_root, "src"))).ShouldBeTrue();
        (scope.Covers(Path.Combine(_root, "testdata"))).ShouldBeFalse();
        (scope.Covers(Path.Combine(_root, "testdata", ".gitignore"))).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComputeProjectScope_SymlinkedSolutionDirectory_RespectsRepositoryGitIgnore(bool ancestorLink)
    {
        GitTestRepository.Init(_root, "*.tmp");
        Write("src/App/App.slnx", "<Solution />");
        Write("src/App/Lib/Lib.csproj", "<Project />");
        Write("src/App/Lib/Code.cs", "class Lib { }");
        Write("src/App/Lib/cache.tmp", "ignored");

        string linkedSolutionDirectory;
        try
        {
            if (ancestorLink)
            {
                var link = Path.Combine(_parent, "src-link");
                _ = Directory.CreateSymbolicLink(link, Path.Combine(_root, "src"));
                linkedSolutionDirectory = Path.Combine(link, "App");
            }
            else
            {
                var link = Path.Combine(_parent, "app-link");
                _ = Directory.CreateSymbolicLink(link, Path.Combine(_root, "src", "App"));
                linkedSolutionDirectory = link;
            }
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            Assert.Skip("Creating symbolic links is not permitted on this Windows machine.");
            return;
        }

        var listed = GitWorkTree.ListFiles(linkedSolutionDirectory, ["Lib"]);
        (listed).ShouldNotBeNull();
        (listed).ShouldContain("Lib/Lib.csproj");
        (listed).ShouldContain("Lib/Code.cs");
        (listed).ShouldNotContain("Lib/cache.tmp");

        var ignored = GitWorkTree.FindIgnored(linkedSolutionDirectory, ["Lib/Code.cs", "Lib/cache.tmp"]);
        (ignored).ShouldNotBeNull();
        (ignored).ShouldContain("Lib/cache.tmp");
        (ignored).ShouldNotContain("Lib/Code.cs");

        var scope = SourceInputScope.ForProjects(
            Path.Combine(linkedSolutionDirectory, "App.slnx"),
            [Path.Combine(linkedSolutionDirectory, "Lib", "Lib.csproj")],
            []);
        var before = SourceFingerprinter.Compute(scope);

        File.WriteAllText(Path.Combine(linkedSolutionDirectory, "Lib", "cache.tmp"), "still ignored");
        (SourceFingerprinter.Compute(scope)).ShouldBe(before);

        File.WriteAllText(Path.Combine(linkedSolutionDirectory, "Lib", "Code.cs"), "class Lib { int x; }");
        (SourceFingerprinter.Compute(scope).Value).ShouldNotBe(before.Value);
    }

    [Fact]
    public void ComputeProjectScope_WithoutGit_HashesEveryProjectFile()
    {
        Write("src/Lib/Lib.csproj", "<Project />");
        var scope = ProjectScope();
        var before = SourceFingerprinter.Compute(scope);

        Write("src/Lib/cache.tmp", "runtime");
        (SourceFingerprinter.Compute(scope).Value).ShouldNotBe(before.Value);

        Write("src/Lib/obj/project.assets.json", "{}");
        Write("outside/file.txt", "runtime");
        (SourceFingerprinter.Compute(scope).FileCount).ShouldBe(before.FileCount + 1);
    }

    [Fact]
    public void ComputeDirectoryScope_IsTheDirectoryFingerprint() =>
        (SourceFingerprinter.Compute(SourceInputScope.ForDirectory(_root))).ShouldBe(SourceFingerprinter.Compute(_root));

    [Fact]
    public void ShadowCoverageDirectories_AreExcludedEvenOutsideBin()
    {
        Write("src/Lib/Lib.csproj", "<Project />");
        var scope = ProjectScope();
        var dirBaseline = SourceFingerprinter.Compute(_root);
        var scopeBaseline = SourceFingerprinter.Compute(scope);

        Write("out/Debug/.piston-cov-net10.0-0/Generated.cs", "class Ignored { }");
        Write("src/Lib/.piston-cov-custom/Shadow.dll", "binary");

        (SourceFingerprinter.Compute(_root)).ShouldBe(dirBaseline);
        (SourceFingerprinter.Compute(scope)).ShouldBe(scopeBaseline);
        (SourceFingerprinter.CoversPath(_root, Path.Combine(_root, "out", "Debug", ".piston-cov-net10.0-0", "Generated.cs"))).ShouldBeFalse();
    }
}
