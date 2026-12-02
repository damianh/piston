// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Nodes;
using Piston.Integration;
using Xunit;

namespace Piston.Tests.Integration;

public sealed class HarnessInitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-init-{Guid.NewGuid():N}");
    private readonly InitLocations _locations;

    public HarnessInitTests()
    {
        _locations = new(Path.Combine(_root, "repo"), Path.Combine(_root, "copilot"), Path.Combine(_root, "claude"));
        _ = Directory.CreateDirectory(_locations.RepoDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Copilot", "User")]
    [InlineData("Copilot", "Repo")]
    [InlineData("Claude", "User")]
    [InlineData("Claude", "Repo")]
    public void WithoutWrite_WritesNothing(string harness, string scope)
    {
        var (exitCode, output) = Run(new(Enum.Parse<Harness>(harness), Enum.Parse<InitScope>(scope),
            Write: false, Force: false));

        (exitCode).ShouldBe(0);
        (output).Contains("Dry run: nothing was written.", StringComparison.Ordinal).ShouldBeTrue();
        (Directory.GetFileSystemEntries(_locations.RepoDirectory)).ShouldBe([]);
        (Directory.Exists(_locations.CopilotHome)).ShouldBeFalse();
        (Directory.Exists(_locations.ClaudeHome)).ShouldBeFalse();
    }

    [Fact]
    public void CopilotUser_Write_InstallsEntrySkillAndCanvas_AndKeepsOtherServers()
    {
        var config = Path.Combine(_locations.CopilotHome, "mcp-config.json");
        _ = Directory.CreateDirectory(_locations.CopilotHome);
        File.WriteAllText(config, """{ "mcpServers": { "other": { "type": "local", "command": "x" } }, "extra": 1 }""");

        var (exitCode, _) = Run(new(Harness.Copilot, InitScope.User, Write: true, Force: false));

        (exitCode).ShouldBe(0);
        var root = JsonNode.Parse(File.ReadAllText(config))!;
        ((string?)root["mcpServers"]!["other"]!["command"]).ShouldBe("x");
        ((int?)root["extra"]).ShouldBe(1);
        var piston = root["mcpServers"]!["piston"]!;
        ((string?)piston["type"]).ShouldBe("local");
        ((string?)piston["command"]).ShouldBe("piston");
        (piston["args"]!.AsArray().Select(a => (string?)a)).ShouldBe(["mcp"]);
        (piston["tools"]!.AsArray().Select(a => (string?)a)).ShouldBe(["*"]);
        (File.ReadAllBytes(Path.Combine(_locations.CopilotHome, "skills", "piston", "SKILL.md"))).ShouldBe(HarnessAssets.Skill);
        foreach (var (name, content) in HarnessAssets.CanvasFiles)
        {
            (File.ReadAllBytes(Path.Combine(_locations.CopilotHome, "extensions", "piston-dashboard", name))).ShouldBe(content);
        }
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Repo")]
    public void Copilot_Write_InstallsDeclaredCanvasIcon(string scope)
    {
        var initScope = Enum.Parse<InitScope>(scope);
        var (exitCode, _) = Run(new(Harness.Copilot, initScope, Write: true, Force: false));

        (exitCode).ShouldBe(0);
        var extension = initScope == InitScope.User
            ? Path.Combine(_locations.CopilotHome, "extensions", "piston-dashboard")
            : Path.Combine(_locations.RepoDirectory, ".github", "extensions", "piston-dashboard");
        const string icon = "favicon.png";
        (File.ReadAllText(Path.Combine(extension, "extension.mjs"))).Contains($"icon: \"{icon}\"", StringComparison.Ordinal).ShouldBeTrue();
        (File.ReadAllBytes(Path.Combine(extension, icon))).ShouldBe(File.ReadAllBytes(Path.Combine(RepositoryRoot(), "src", "Piston.Web", "wwwroot", icon)));
    }

    [Fact]
    public void Write_IsIdempotent()
    {
        var options = new InitOptions(Harness.Copilot, InitScope.User, Write: true, Force: false);
        _ = Run(options);
        var before = Snapshot(_locations.CopilotHome);

        var (exitCode, output) = Run(options);

        (exitCode).ShouldBe(0);
        (output).Contains("created", StringComparison.Ordinal).ShouldBeFalse();
        (output).Contains("unchanged", StringComparison.Ordinal).ShouldBeTrue();
        (Snapshot(_locations.CopilotHome)).ShouldBe(before);
    }

    [Fact]
    public void DifferingContent_IsKeptWithoutForce_AndOverwrittenWithForce()
    {
        var skill = Path.Combine(_locations.CopilotHome, "skills", "piston", "SKILL.md");
        var config = Path.Combine(_locations.CopilotHome, "mcp-config.json");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(skill)!);
        File.WriteAllText(skill, "my edits");
        File.WriteAllText(config, """{ "mcpServers": { "piston": { "command": "/opt/piston" } } }""");

        var (exitCode, output) = Run(new(Harness.Copilot, InitScope.User, Write: true, Force: false));

        (exitCode).ShouldBe(1);
        (output).Contains("skipped", StringComparison.Ordinal).ShouldBeTrue();
        (File.ReadAllText(skill)).ShouldBe("my edits");
        ((string?)JsonNode.Parse(File.ReadAllText(config))!["mcpServers"]!["piston"]!["command"]).ShouldBe("/opt/piston");
        (File.Exists(Path.Combine(_locations.CopilotHome, "extensions", "piston-dashboard", "extension.mjs"))).ShouldBeTrue();

        (exitCode, output) = Run(new(Harness.Copilot, InitScope.User, Write: true, Force: true));

        (exitCode).ShouldBe(0);
        (output).Contains("overwritten", StringComparison.Ordinal).ShouldBeTrue();
        (File.ReadAllBytes(skill)).ShouldBe(HarnessAssets.Skill);
        ((string?)JsonNode.Parse(File.ReadAllText(config))!["mcpServers"]!["piston"]!["command"]).ShouldBe("piston");
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{ "playwright": { "command": "npx" } }""")]
    [InlineData("""{ "mcpServers": [] }""")]
    public void InvalidConfig_IsNeverWritten(string content)
    {
        var config = Path.Combine(_locations.RepoDirectory, ".mcp.json");
        File.WriteAllText(config, content);

        var (exitCode, output) = Run(new(Harness.Claude, InitScope.Repo, Write: true, Force: true));

        (exitCode).ShouldBe(1);
        (output).Contains("invalid", StringComparison.Ordinal).ShouldBeTrue();
        (File.ReadAllText(config)).ShouldBe(content);
    }

    [Fact]
    public void McpEntry_UsesDefaultDashboard()
    {
        _ = Run(new(Harness.Claude, InitScope.Repo, Write: true, Force: false));

        var piston = JsonNode.Parse(File.ReadAllText(Path.Combine(_locations.RepoDirectory, ".mcp.json")))!["mcpServers"]!["piston"]!;
        (piston["args"]!.AsArray().Select(a => (string?)a)).ShouldBe(["mcp"]);
    }

    [Fact]
    public void Write_KeepsSymbolicLinksAndFileModes()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Symbolic links and Unix file modes.
        }

        var dotfiles = Directory.CreateDirectory(Path.Combine(_root, "dotfiles")).FullName;
        var real = Path.Combine(dotfiles, "mcp-config.json");
        File.WriteAllText(real, """{ "mcpServers": {} }""");
        File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _ = Directory.CreateDirectory(_locations.CopilotHome);
        var link = Path.Combine(_locations.CopilotHome, "mcp-config.json");
        _ = File.CreateSymbolicLink(link, real);

        var (exitCode, _) = Run(new(Harness.Copilot, InitScope.User, Write: true, Force: false));

        (exitCode).ShouldBe(0);
        (new FileInfo(link).LinkTarget).ShouldBe(real);
        (JsonNode.Parse(File.ReadAllText(real))!["mcpServers"]!["piston"]).ShouldNotBeNull();
        (File.GetUnixFileMode(real)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void ClaudeUser_WritesOnlyTheSkill_AndPrintsTheRegistrationCommand()
    {
        var (exitCode, output) = Run(new(Harness.Claude, InitScope.User, Write: true, Force: false));

        (exitCode).ShouldBe(0);
        (output).Contains("claude mcp add --scope user --transport stdio piston -- piston mcp", StringComparison.Ordinal).ShouldBeTrue();
        (Directory.GetFiles(_root, "*", SearchOption.AllDirectories)).ShouldBe([Path.Combine(_locations.ClaudeHome, "skills", "piston", "SKILL.md")]);
    }

    [Fact]
    public void RepoScope_CopilotAndClaude_ShareOneMcpEntry()
    {
        var (copilotExit, _) = Run(new(Harness.Copilot, InitScope.Repo, Write: true, Force: false));
        var (claudeExit, claudeOutput) = Run(new(Harness.Claude, InitScope.Repo, Write: true, Force: false));

        (copilotExit).ShouldBe(0);
        (claudeExit).ShouldBe(0);
        (claudeOutput).Contains("unchanged", StringComparison.Ordinal).ShouldBeTrue();
        var repo = _locations.RepoDirectory;
        var piston = JsonNode.Parse(File.ReadAllText(Path.Combine(repo, ".mcp.json")))!["mcpServers"]!["piston"]!;
        ((string?)piston["type"]).ShouldBe("stdio");
        (File.Exists(Path.Combine(repo, ".github", "skills", "piston", "SKILL.md"))).ShouldBeTrue();
        (File.Exists(Path.Combine(repo, ".github", "extensions", "piston-dashboard", "extension.mjs"))).ShouldBeTrue();
        (File.Exists(Path.Combine(repo, ".claude", "skills", "piston", "SKILL.md"))).ShouldBeTrue();
        (Directory.Exists(_locations.CopilotHome)).ShouldBeFalse();
        (Directory.Exists(_locations.ClaudeHome)).ShouldBeFalse();
    }

    [Fact]
    public void CanvasAssets_AreTheBundledExtensionsNonTestFiles()
    {
        var extension = Path.Combine(RepositoryRoot(), "src", "Piston", "Integration", "Assets", "canvas");
        var expected = Directory.GetFiles(extension)
            .Where(f => !f.EndsWith(".test.mjs", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal);

        (HarnessAssets.CanvasFiles.Select(f => f.Name)).ShouldBe(expected);
        (HarnessAssets.CanvasFiles).Any(f => f.Name == "extension.mjs").ShouldBeTrue();
        foreach (var (name, content) in HarnessAssets.CanvasFiles)
        {
            (content).ShouldBe(File.ReadAllBytes(Path.Combine(extension, name)));
        }
    }

    [Fact]
    public void Skill_HasFrontmatterNamedPiston()
    {
        var skill = System.Text.Encoding.UTF8.GetString(HarnessAssets.Skill);

        (skill).StartsWith("---", StringComparison.Ordinal).ShouldBeTrue();
        (skill).Contains("name: piston", StringComparison.Ordinal).ShouldBeTrue();
    }

    private (int ExitCode, string Output) Run(InitOptions options)
    {
        using var output = new StringWriter();
        var exitCode = HarnessInit.Run(options, _locations, output);
        TestContext.Current.TestOutputHelper?.WriteLine(output.ToString());
        return (exitCode, output.ToString());
    }

    private static Dictionary<string, string> Snapshot(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => Convert.ToBase64String(File.ReadAllBytes(f)) + File.GetLastWriteTimeUtc(f).Ticks);

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Piston.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not find the repository root (Piston.slnx).");
    }
}
