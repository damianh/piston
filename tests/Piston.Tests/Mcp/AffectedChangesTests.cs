// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using Piston.Engine;
using Piston.Engine.Models;
using Piston.Mcp.Tools;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class AffectedChangesTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("piston-affected-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(null, null, true, "Working")]
    [InlineData(null, "main", true, "Branch")]
    [InlineData("Branch", null, true, "Branch")]
    [InlineData("range", "a..b", true, "Range")]
    [InlineData("working", "main", true, "Working")]
    [InlineData("1", null, false, "Working")]
    [InlineData("staged", null, false, "Working")]
    public void TryParseBase_AcceptsTheThreeBases(string? text, string? reference, bool valid, string expected)
    {
        (ChangedLines.TryParseBase(text, reference, out var kind)).ShouldBe(valid);
        (kind).ShouldBe(Enum.Parse<ChangeBase>(expected));
    }

    [Fact]
    public async Task Branch_IncludesCommittedUncommittedAndUntrackedChangesSinceTheBranchLeftItsBase()
    {
        var mainSha = await CreateFeatureBranchAsync();

        var changes = await ChangedLines.GetAsync(_root, ChangeBase.Branch, "main", _ct);

        (changes.Basis).ShouldBe(mainSha);
        (Names(changes)).ShouldBe(["Committed.cs", "Uncommitted.cs", "Untracked.cs"]);
        (changes.Files[Path.Combine(_root, "Committed.cs")]).ShouldBe([2]);
        (changes.Warnings).ShouldBeEmpty();
    }

    [Fact]
    public async Task Branch_WithoutARef_UsesTheDefaultBranch()
    {
        var mainSha = await CreateFeatureBranchAsync();

        var changes = await ChangedLines.GetAsync(_root, ChangeBase.Branch, null, _ct);

        (changes.Basis).ShouldBe(mainSha);
    }

    [Fact]
    public async Task Branch_WithoutAMergeBase_ComparesWithTheRefAndWarns()
    {
        _ = await CreateFeatureBranchAsync();
        var orphan = GitOutput("commit-tree", GitOutput("rev-parse", "HEAD^{tree}").Trim(), "-m", "unrelated").Trim();
        Git("branch", "unrelated", orphan);

        var changes = await ChangedLines.GetAsync(_root, ChangeBase.Branch, "unrelated", _ct);

        (changes.Basis).ShouldBe("unrelated");
        ((changes.Warnings).ShouldHaveSingleItem()).Contains("no merge base", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Theory]
    [InlineData("main..feature")]
    [InlineData("main...")]
    [InlineData("feature")]
    public async Task Range_ComparesCommitsOnly(string range)
    {
        _ = await CreateFeatureBranchAsync();

        var changes = await ChangedLines.GetAsync(_root, ChangeBase.Range, range, _ct);

        (changes.Basis).ShouldBe(range);
        (Names(changes)).ShouldBe(["Committed.cs"]);
    }

    [Fact]
    public async Task Range_OfARootCommit_ListsItsFiles()
    {
        _ = await CreateFeatureBranchAsync();

        var changes = await ChangedLines.GetAsync(_root, ChangeBase.Range, "main", _ct);

        (Names(changes)).ShouldBe(["Committed.cs", "Uncommitted.cs"]);
    }

    [Theory]
    [InlineData("Range", null)]
    [InlineData("Range", "main..--output=x")]
    [InlineData("Range", "nope..main")]
    [InlineData("Branch", "nope")]
    public async Task UnknownOrUnsafeRefsFail(string kind, string? reference)
    {
        _ = await CreateFeatureBranchAsync();

        _ = await (() => ChangedLines.GetAsync(_root, Enum.Parse<ChangeBase>(kind), reference, _ct)).ShouldThrowExactlyAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task RunAffectedTests_ReportsTheRunThatTestedTheChanges()
    {
        var engine = Engine();
        var project = Path.Combine(_root, "tests", "Lib.Tests", "Lib.Tests.csproj");
        static TestResult Failed(string name) => new(name, name, TestStatus.Failed, TimeSpan.Zero, null, $"{name} broke", null, null);
        engine.AffectedRun = new AffectedRun(
            new ImpactAnalysisResult([], [project], false, false) { AffectedTestFqns = ["Lib.Tests.A.One"] },
            new TestRunRecord
            {
                RunId = "run-3",
                EngineInstanceId = "engine",
                Sequence = 3,
                Trigger = TestRunTrigger.FileChange,
                Status = TestRunStatus.Completed,
                RequestedAt = DateTimeOffset.UnixEpoch,
                Suites =
                [
                    new TestSuite("Lib.Tests", [Failed("Lib.Tests.A.Old"), Failed("Lib.Tests.A.One")], DateTimeOffset.UnixEpoch, TimeSpan.Zero)
                    {
                        ProjectId = "tests/Lib.Tests/Lib.Tests.csproj",
                    },
                ],
                NewlyFailingTests = [new TestOutcomeReference("tests/Lib.Tests/Lib.Tests.csproj", "Lib.Tests.A.One")],
            },
            Reused: true);
        var tools = new CoverageTools(engine, NullMcpCallRecorder.Instance);

        var json = JsonNode.Parse(await tools.RunAffectedTestsAsync(["src/Lib/Code.cs"], ct: _ct))!;

        (engine.RunAffectedFiles).ShouldBe([Path.Combine(_root, "src", "Lib", "Code.cs")]);
        ((string?)json["scope"]).ShouldBe("tests");
        ((bool)json["reused"]!).ShouldBeTrue();
        var run = json["run"]!;
        ((string?)run["runId"]).ShouldBe("run-3");
        ((string?)run["trigger"]).ShouldBe("FileChange");
        ((string?)run["freshness"]).ShouldBe("Unknown");
        ((int)run["failed"]!).ShouldBe(2);
        ((int)run["newlyFailing"]!).ShouldBe(1);
        var failed = run["failedTests"]!.AsArray();
        (failed.Select(t => (string?)t!["name"])).ShouldBe(["Lib.Tests.A.One", "Lib.Tests.A.Old"]);
        ((bool)failed[0]!["new"]!).ShouldBeTrue();
        ((string?)failed[0]!["message"]).ShouldBe("Lib.Tests.A.One broke");
    }

    [Fact]
    public async Task RunAffectedTests_WhenNothingIsAffected_ReportsNoRun()
    {
        var engine = Engine();
        engine.AffectedRun = new AffectedRun(
            new ImpactAnalysisResult([], [], false, false) { Explanation = "Only docs changed." }, null, Reused: false);
        var tools = new CoverageTools(engine, NullMcpCallRecorder.Instance);

        var json = JsonNode.Parse(await tools.RunAffectedTestsAsync(["README.md"], ct: _ct))!;

        ((string?)json["scope"]).ShouldBe("none");
        (json["run"]).ShouldBeNull();
        ((bool)json["reused"]!).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAffectedTests_WithoutAResultInTime_SaysTheRunContinues()
    {
        var tools = new CoverageTools(Engine(), NullMcpCallRecorder.Instance);

        var ex = await (() =>
            tools.RunAffectedTestsAsync(["src/Lib/Code.cs"], timeoutSeconds: 1, ct: _ct)).ShouldThrowExactlyAsync<McpException>();

        (ex.Message).Contains("No result within 1s", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAffectedTests_RejectsAnUnknownBase()
    {
        var tools = new CoverageTools(Engine(), NullMcpCallRecorder.Instance);

        _ = await (() => tools.RunAffectedTestsAsync(@base: "staged", ct: _ct)).ShouldThrowExactlyAsync<McpException>();
    }

    private StubEngine Engine()
    {
        var engine = new StubEngine();
        engine.State.SolutionPath = Path.Combine(_root, "App.slnx");
        return engine;
    }

    /// <summary>main has Committed.cs and Uncommitted.cs; feature changes Committed.cs's second line, edits Uncommitted.cs
    /// without committing and adds Untracked.cs. Returns main's commit.</summary>
    private async Task<string> CreateFeatureBranchAsync()
    {
        Git("init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(_root, "Committed.cs"), "a\nb\n", _ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "Uncommitted.cs"), "a\n", _ct);
        Git("add", ".");
        Commit();
        var mainSha = GitOutput("rev-parse", "HEAD").Trim();
        Git("checkout", "-q", "-b", "feature");
        await File.WriteAllTextAsync(Path.Combine(_root, "Committed.cs"), "a\nB\n", _ct);
        Git("commit", "-q", "-a", "-m", "change");
        await File.WriteAllTextAsync(Path.Combine(_root, "Uncommitted.cs"), "A\n", _ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "Untracked.cs"), "u\n", _ct);
        return mainSha;
    }

    private void Commit() => Git("commit", "-q", "-m", "commit");

    private List<string> Names(ChangedLinesResult changes) =>
        [.. changes.Files.Keys.Select(f => Path.GetRelativePath(_root, f)).Order(StringComparer.Ordinal)];

    private void Git(params string[] args) => _ = GitOutput(args);

    private string GitOutput(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in (string[])["-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", .. args])
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        (process.ExitCode == 0).ShouldBeTrue(error);
        return output;
    }
}
