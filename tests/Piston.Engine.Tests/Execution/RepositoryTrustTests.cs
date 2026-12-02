// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Xunit;

namespace Piston.Engine.Tests.Execution;

public sealed class RepositoryTrustTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-trust-{Guid.NewGuid():N}");

    public RepositoryTrustTests() => _ = Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void CloneIdentity_SharesTrustAcrossVerifiedLinkedWorktrees()
    {
        var clone = Path.Combine(_root, "clone");
        var worktree = Path.Combine(_root, "linked");
        var git = Path.Combine(clone, ".git");
        var admin = Path.Combine(git, "worktrees", "linked");
        _ = Directory.CreateDirectory(admin);
        _ = Directory.CreateDirectory(worktree);
        var worktreeGitFile = Path.Combine(worktree, ".git");
        File.WriteAllText(worktreeGitFile, $"gitdir: {Path.GetRelativePath(worktree, admin)}{Environment.NewLine}");
        File.WriteAllText(Path.Combine(admin, "gitdir"), $"{worktreeGitFile}{Environment.NewLine}");
        File.WriteAllText(Path.Combine(admin, "commondir"), $"../..{Environment.NewLine}");

        var mainIdentity = CloneIdentity.FromWorktreePath(clone);
        var linkedIdentity = CloneIdentity.FromWorktreePath(worktree);

        (linkedIdentity).ShouldBe(mainIdentity);
        (mainIdentity.RootPath).ShouldBe(WorktreeIdentity.CanonicalizePath(git));
    }

    [Fact]
    public void CloneIdentity_DoesNotTrustForgedGitFileMetadata()
    {
        var trustedClone = Path.Combine(_root, "trusted");
        var forgedWorktree = Path.Combine(_root, "forged");
        var admin = Path.Combine(trustedClone, ".git", "worktrees", "real");
        _ = Directory.CreateDirectory(admin);
        _ = Directory.CreateDirectory(forgedWorktree);
        var forgedGitFile = Path.Combine(forgedWorktree, ".git");
        File.WriteAllText(forgedGitFile, $"gitdir: {admin}{Environment.NewLine}");
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(_root, "real", ".git"));
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..");

        var identity = CloneIdentity.FromWorktreePath(forgedWorktree);

        (identity.RootPath).ShouldBe(WorktreeIdentity.CanonicalizePath(forgedWorktree));
        (identity.Key).ShouldNotBe(CloneIdentity.FromWorktreePath(trustedClone).Key);
    }

    [Fact]
    public void CloneIdentity_RejectsForgedAdminDirectoryWithMatchingBacklink()
    {
        var trustedClone = Path.Combine(_root, "trusted");
        var trustedGit = Path.Combine(trustedClone, ".git");
        var forgedWorktree = Path.Combine(_root, "forged");
        var forgedAdmin = Path.Combine(forgedWorktree, "admin");
        _ = Directory.CreateDirectory(trustedGit);
        _ = Directory.CreateDirectory(forgedAdmin);
        var forgedGitFile = Path.Combine(forgedWorktree, ".git");
        File.WriteAllText(forgedGitFile, $"gitdir: {forgedAdmin}");
        File.WriteAllText(Path.Combine(forgedAdmin, "gitdir"), forgedGitFile);
        File.WriteAllText(Path.Combine(forgedAdmin, "commondir"), trustedGit);

        var identity = CloneIdentity.FromWorktreePath(forgedWorktree);

        (identity.RootPath).ShouldBe(WorktreeIdentity.CanonicalizePath(forgedWorktree));
        (identity.Key).ShouldNotBe(CloneIdentity.FromWorktreePath(trustedClone).Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CloneIdentity_DoesNotInheritTrustThroughGitMetadataLinks(bool directoryLink)
    {
        var trustedClone = Path.Combine(_root, "trusted");
        var git = Path.Combine(trustedClone, ".git");
        var realWorktree = Path.Combine(_root, "real");
        var forgedWorktree = Path.Combine(_root, "forged");
        var admin = Path.Combine(git, "worktrees", "real");
        _ = Directory.CreateDirectory(admin);
        _ = Directory.CreateDirectory(realWorktree);
        _ = Directory.CreateDirectory(forgedWorktree);
        var realGitFile = Path.Combine(realWorktree, ".git");
        File.WriteAllText(realGitFile, $"gitdir: {admin}");
        File.WriteAllText(Path.Combine(admin, "gitdir"), realGitFile);
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..");

        try
        {
            if (directoryLink)
            {
                _ = Directory.CreateSymbolicLink(Path.Combine(forgedWorktree, ".git"), git);
            }
            else
            {
                _ = File.CreateSymbolicLink(Path.Combine(forgedWorktree, ".git"), realGitFile);
            }
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            Assert.Skip("Creating symbolic links is not permitted on this Windows machine.");
        }

        var identity = CloneIdentity.FromWorktreePath(forgedWorktree);
        (identity.RootPath).ShouldBe(WorktreeIdentity.CanonicalizePath(forgedWorktree));
        (identity.Key).ShouldNotBe(CloneIdentity.FromWorktreePath(trustedClone).Key);
    }

    [Fact]
    public void CloneIdentity_UsesWorktreeRootWhenGitMetadataIsUnavailable()
    {
        var plain = Path.Combine(_root, "plain");
        var malformed = Path.Combine(_root, "malformed");
        _ = Directory.CreateDirectory(plain);
        _ = Directory.CreateDirectory(malformed);
        File.WriteAllText(Path.Combine(malformed, ".git"), "not a gitdir file");

        (CloneIdentity.FromWorktreePath(plain).RootPath).ShouldBe(WorktreeIdentity.CanonicalizePath(plain));
        (CloneIdentity.FromWorktreePath(malformed).RootPath).ShouldBe(WorktreeIdentity.CanonicalizePath(malformed));
    }

    [Fact]
    public void TrustStore_PersistsTrustAndCanRevokeIt()
    {
        var clone = CloneIdentity.FromWorktreePath(_root);
        var path = Path.Combine(_root, "user-data", "repositories.json");
        var store = new RepositoryTrustStore(path);

        (store.IsTrusted(clone)).ShouldBeFalse();
        store.Trust(clone);
        (new RepositoryTrustStore(path).IsTrusted(clone)).ShouldBeTrue();
        ((store.List()).ShouldHaveSingleItem().Path).ShouldBe(clone.RootPath);
        (store.Revoke(clone)).ShouldBeTrue();
        (store.IsTrusted(clone)).ShouldBeFalse();
        (store.Revoke(clone)).ShouldBeFalse();
    }
}
