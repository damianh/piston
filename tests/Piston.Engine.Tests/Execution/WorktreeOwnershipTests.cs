// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Xunit;

namespace Piston.Engine.Tests.Execution;

public sealed class WorktreeOwnershipTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"piston-ownership-{Guid.NewGuid():N}");
    private readonly ExecutionCoordinationDirectory _directory;

    public WorktreeOwnershipTests()
    {
        _ = Directory.CreateDirectory(_root);
        _directory = new ExecutionCoordinationDirectory(Path.Combine(_root, "coordination"));
        _directory.EnsureReady();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string CreateWorktree(string name, bool gitFile = false)
    {
        var dir = Path.Combine(_root, name);
        _ = Directory.CreateDirectory(dir);
        if (gitFile)
        {
            File.WriteAllText(Path.Combine(dir, ".git"), "gitdir: /elsewhere/.git/worktrees/" + name);
        }
        else
        {
            _ = Directory.CreateDirectory(Path.Combine(dir, ".git"));
        }

        return dir;
    }

    private static string CreateSolution(string dir, string name = "App.slnx")
    {
        _ = Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "<Solution />");
        return path;
    }

    [Fact]
    public void Identity_UsesNearestGitRoot_ForSolutionsInSubdirectories()
    {
        var worktree = CreateWorktree("wt");
        var top = WorktreeIdentity.FromSolutionPath(CreateSolution(worktree));
        var nested = WorktreeIdentity.FromSolutionPath(CreateSolution(Path.Combine(worktree, "src", "sub"), "Other.sln"));

        (nested).ShouldBe(top);
        (top.RootPath).EndsWith(Path.DirectorySeparatorChar + "wt", StringComparison.Ordinal).ShouldBeTrue();
        (top.Key.Length).ShouldBe(32);
    }

    [Fact]
    public void Identity_RecognizesGitWorktreeFile_AndDistinguishesWorktrees()
    {
        var a = WorktreeIdentity.FromSolutionPath(CreateSolution(CreateWorktree("a", gitFile: true)));
        var b = WorktreeIdentity.FromSolutionPath(CreateSolution(CreateWorktree("b", gitFile: true)));

        (b.Key).ShouldNotBe(a.Key);
        (a.RootPath).EndsWith("a", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void Identity_WindowsExtendedPath_MatchesOrdinaryPathAndOwnership()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var worktree = CreateWorktree("extended", gitFile: true);
        var solution = CreateSolution(worktree);
        var extended = @"\\?\" + solution;
        (WorktreeIdentity.CanonicalizePath(extended)).ShouldBe(WorktreeIdentity.CanonicalizePath(solution));
        (WorktreeIdentity.FromSolutionPath(extended)).ShouldBe(WorktreeIdentity.FromSolutionPath(solution));
        (WorktreeIdentity.FromSolutionPath(@"\\?\" + worktree)).ShouldBe(WorktreeIdentity.FromSolutionPath(worktree));
        (PathNormalizer.GetFullPath(@"\\?\UNC\server\share\repo")).ShouldBe(@"\\server\share\repo");
        (PathNormalizer.GetFullPath(@"\\?\C:\repo\NUL")).ShouldBe(@"\\?\C:\repo\NUL");
        (PathNormalizer.GetFullPath(@"\\?\C:\repo\name.")).ShouldBe(@"\\?\C:\repo\name.");

        using var owner = WorktreeOwnership.Acquire(_directory, solution);
        _ = (() =>
            WorktreeOwnership.Acquire(_directory, extended, contentionRetry: TimeSpan.Zero)).ShouldThrowExactly<WorktreeOwnershipConflictException>();
    }

    [Fact]
    public void Identity_WithoutGit_UsesSolutionDirectory()
    {
        var dir = Path.Combine(_root, "plain", "inner");
        var identity = WorktreeIdentity.FromSolutionPath(CreateSolution(dir));
        (identity.RootPath).EndsWith("inner", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
    }

    [Theory]
    [InlineData("App.sln", false)]
    [InlineData("App.slnx", true)]
    [InlineData("App.slnf", true)]
    public void SolutionDisplayPath_IsRelativeToGitRoot_WithExtension(string name, bool gitFile)
    {
        var worktree = CreateWorktree("display", gitFile);
        var top = CreateSolution(worktree, name);
        var nested = CreateSolution(Path.Combine(worktree, "src", "Sub"), name);
        var identity = WorktreeIdentity.FromSolutionPath(nested);

        (identity.GetSolutionDisplayPath(top)).ShouldBe(name);
        (identity.GetSolutionDisplayPath(nested)).ShouldBe($"src/Sub/{name}");
        if (OperatingSystem.IsWindows())
        {
            (identity.GetSolutionDisplayPath(@"\\?\" + nested)).ShouldBe($"src/Sub/{name}");
        }
    }

    [Fact]
    public void SolutionDisplayPath_WithoutGitOrOutsideRoot_KeepsFullPath()
    {
        var plain = CreateSolution(Path.Combine(_root, "plain-display"));
        (WorktreeIdentity.FromSolutionPath(plain).GetSolutionDisplayPath(plain)).ShouldBe(plain);

        var solution = CreateSolution(CreateWorktree("display-root"));
        var identity = WorktreeIdentity.FromSolutionPath(solution);
        (identity.GetSolutionDisplayPath(plain)).ShouldBe(plain);
        var sibling = CreateSolution(Path.Combine(_root, "display-root-other"));
        (identity.GetSolutionDisplayPath(sibling)).ShouldBe(sibling);
        if (OperatingSystem.IsWindows())
        {
            var otherDrive = Path.GetPathRoot(solution)!.StartsWith("C:", StringComparison.OrdinalIgnoreCase)
                ? @"D:\Other\App.slnx" : @"C:\Other\App.slnx";
            (identity.GetSolutionDisplayPath(otherDrive)).ShouldBe(otherDrive);
        }
    }

    [Fact]
    public void SolutionDisplayPath_PreservesBackslashesInUnixFileNames()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var worktree = CreateWorktree("unix-display");
        var solution = CreateSolution(Path.Combine(worktree, "src"), @"App\Debug.slnx");
        var identity = WorktreeIdentity.FromSolutionPath(solution);

        (identity.GetSolutionDisplayPath(solution)).ShouldBe(@"src/App\Debug.slnx");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsIdentityAndOwnership_MatchBothPathForms(bool longPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var worktreePath = Path.Combine(_root, "windows");
        if (longPath)
        {
            while (worktreePath.Length <= 280)
            {
                worktreePath = Path.Combine(worktreePath, "nested-directory");
            }
        }
        var worktree = CreateWorktree(worktreePath, gitFile: true);
        var solution = CreateSolution(worktree);
        var extended = @"\\?\" + solution;

        (WorktreeIdentity.FromSolutionPath(extended)).ShouldBe(WorktreeIdentity.FromSolutionPath(solution));
        (WorktreeIdentity.CanonicalizePath(extended)).ShouldBe(WorktreeIdentity.CanonicalizePath(solution));
        using var owner = WorktreeOwnership.Acquire(_directory, extended);
        var error = (() =>
            WorktreeOwnership.Acquire(_directory, solution, contentionRetry: TimeSpan.Zero)).ShouldThrowExactly<WorktreeOwnershipConflictException>();
        (error.Worktree).ShouldBe(owner.Worktree);
    }

    [Fact]
    public void Identity_ResolvesSymbolicLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Creating symlinks requires privileges on Windows.
        }

        var worktree = CreateWorktree("real");
        var solution = CreateSolution(Path.Combine(worktree, "src"));
        var link = Path.Combine(_root, "link");
        _ = Directory.CreateSymbolicLink(link, worktree);

        var viaLink = WorktreeIdentity.FromSolutionPath(Path.Combine(link, "src", "App.slnx"));

        (viaLink).ShouldBe(WorktreeIdentity.FromSolutionPath(solution));
        (viaLink.GetSolutionDisplayPath(Path.Combine(link, "src", "App.slnx"))).ShouldBe("src/App.slnx");
    }

    [Fact]
    public void Identity_ResolvesSolutionFileSymbolicLinkOutsideWorktree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var solution = CreateSolution(CreateWorktree("real"));
        var alias = Path.Combine(_root, "alias.slnx");
        _ = File.CreateSymbolicLink(alias, solution);

        (WorktreeIdentity.FromSolutionPath(alias)).ShouldBe(WorktreeIdentity.FromSolutionPath(solution));
        using var owner = WorktreeOwnership.Acquire(_directory, solution);
        _ = (() => WorktreeOwnership.Acquire(_directory, alias)).ShouldThrowExactly<WorktreeOwnershipConflictException>();
    }

    [Fact]
    public void Identity_MacDirectorySpelling_RespectsVolumeCaseSensitivity()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var upper = CreateWorktree("Case");
        var lower = CreateWorktree("case");
        var directories = Directory.GetDirectories(_root).Select(Path.GetFileName).ToList();
        var a = WorktreeIdentity.FromSolutionPath(CreateSolution(upper));
        var b = WorktreeIdentity.FromSolutionPath(CreateSolution(lower));

        if (directories.Contains("Case") && directories.Contains("case"))
        {
            (b.Key).ShouldNotBe(a.Key);
        }
        else
        {
            (b.Key).ShouldBe(a.Key);
        }
    }

    [Fact]
    public void SolutionDisplayPath_MacCanonicalizesEquivalentPathSpellings()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var worktree = CreateWorktree("R\u00e9po");
        var solution = CreateSolution(Path.Combine(worktree, "src"), "App.slnx");
        var identity = WorktreeIdentity.FromSolutionPath(solution);
        (identity.GetSolutionDisplayPath(solution)).ShouldBe("src/App.slnx");

        var alternate = Path.Combine(_root, "Re\u0301po", "src", "App.slnx");
        if (File.Exists(alternate))
        {
            (identity.GetSolutionDisplayPath(alternate)).ShouldBe("src/App.slnx");
        }

        var alternateCase = Path.Combine(_root, "r\u00e9po", "src", "App.slnx");
        if (File.Exists(alternateCase))
        {
            (identity.GetSolutionDisplayPath(alternateCase)).ShouldBe("src/App.slnx");
        }
    }

    [Fact]
    public void ExistingPathSpelling_PreservesCaseDistinctEntries()
    {
        var upper = CreateWorktree("Case");
        var lower = CreateWorktree("case");
        var directories = Directory.GetDirectories(_root);
        var canonicalRoot = WorktreeIdentity.GetExistingPathSpelling(_root);

        (WorktreeIdentity.GetExistingPathSpelling(upper)).ShouldBe(Path.Combine(canonicalRoot, Path.GetFileName(directories.Single(d => string.Equals(d, upper, StringComparison.OrdinalIgnoreCase)
            && (!directories.Contains(upper) || d == upper)))));
        (WorktreeIdentity.GetExistingPathSpelling(lower)).ShouldBe(Path.Combine(canonicalRoot, Path.GetFileName(directories.Single(d => string.Equals(d, lower, StringComparison.OrdinalIgnoreCase)
            && (!directories.Contains(lower) || d == lower)))));
    }

    [Fact]
    public void Identity_MacTraverseOnlyAncestor_DoesNotRequireDirectoryListing()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var parent = Path.Combine(_root, "traverse-only");
        var worktree = CreateWorktree(Path.Combine("traverse-only", "Repo"));
        var solution = CreateSolution(worktree);
        var expected = WorktreeIdentity.FromSolutionPath(solution);
        var canonicalSolution = WorktreeIdentity.CanonicalizePath(solution);
        var missing = Path.Combine(worktree, "missing", "New.slnx");
        var canonicalMissing = WorktreeIdentity.CanonicalizePath(missing);
        var mode = File.GetUnixFileMode(parent);
        try
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            _ = (() => Directory.GetFileSystemEntries(parent)).ShouldThrowExactly<UnauthorizedAccessException>();

            (WorktreeIdentity.FromSolutionPath(solution)).ShouldBe(expected);
            (WorktreeIdentity.CanonicalizePath(solution)).ShouldBe(canonicalSolution);
            (WorktreeIdentity.CanonicalizePath(missing)).ShouldBe(canonicalMissing);
            using var owner = WorktreeOwnership.Acquire(_directory, solution);
            (owner.Worktree).ShouldBe(expected);
        }
        finally
        {
            File.SetUnixFileMode(parent, mode);
        }
    }

    [Fact]
    public void Identity_UnicodeSpelling_FollowsFileSystemEquivalence()
    {
        var composed = CreateWorktree("caf\u00e9");
        var decomposed = Path.Combine(_root, "cafe\u0301");
        var solution = CreateSolution(composed);

        if (Directory.Exists(decomposed))
        {
            (WorktreeIdentity.GetExistingPathSpelling(decomposed)).ShouldBe(WorktreeIdentity.GetExistingPathSpelling(composed));
            (WorktreeIdentity.CanonicalizePath(Path.Combine(decomposed, "App.slnx"))).ShouldBe(WorktreeIdentity.CanonicalizePath(solution));
            (WorktreeIdentity.FromSolutionPath(Path.Combine(decomposed, "App.slnx"))).ShouldBe(WorktreeIdentity.FromSolutionPath(solution));
        }
        else
        {
            _ = CreateWorktree("cafe\u0301");
            var otherSolution = CreateSolution(decomposed);
            (WorktreeIdentity.GetExistingPathSpelling(decomposed)).ShouldNotBe(WorktreeIdentity.GetExistingPathSpelling(composed));
            (WorktreeIdentity.FromSolutionPath(otherSolution).Key).ShouldNotBe(WorktreeIdentity.FromSolutionPath(solution).Key);
        }
    }

    [Fact]
    public void Acquire_RefusesSecondOwnerOfSameWorktree_EvenForAnotherSolution()
    {
        var worktree = CreateWorktree("wt");
        using var owner = WorktreeOwnership.Acquire(_directory, CreateSolution(worktree));

        var ex = (() => WorktreeOwnership.Acquire(_directory, CreateSolution(Path.Combine(worktree, "other"), "Other.sln"))).ShouldThrowExactly<WorktreeOwnershipConflictException>();

        (ex.Worktree).ShouldBe(owner.Worktree);
        (ex.Owner).ShouldNotBeNull();
        (ex.Owner.ProcessId).ShouldBe(Environment.ProcessId);
        (ex.Owner.SolutionPath).ShouldBe(owner.Owner.SolutionPath);
        (ex.Message).Contains(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task Acquire_RetriesBriefly_WhenLockIsReleasedWithinWindow()
    {
        // Models `status`/`stop` probing the lock at the instant a new owner starts.
        var solution = CreateSolution(CreateWorktree("wt"));
        var holder = WorktreeOwnership.Acquire(_directory, solution, "probe");
        var release = Task.Factory.StartNew(
            () =>
            {
                Thread.Sleep(100);
                holder.Dispose();
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        using var owner = WorktreeOwnership.Acquire(_directory, solution, "mcp", TimeSpan.FromSeconds(5));
        await release;
        (owner.Owner.Host).ShouldBe("mcp");
    }

    [Fact]
    public void Acquire_StillConflicts_AfterRetryWindow()
    {
        var solution = CreateSolution(CreateWorktree("wt"));
        using var owner = WorktreeOwnership.Acquire(_directory, solution);

        var started = DateTime.UtcNow;
        _ = (() => WorktreeOwnership.Acquire(_directory, solution, contentionRetry: TimeSpan.FromMilliseconds(150))).ShouldThrowExactly<WorktreeOwnershipConflictException>();
        (DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(140)).ShouldBeTrue();
    }

    [Fact]
    public void Acquire_AllowsDifferentWorktreesConcurrently()
    {
        using var a = WorktreeOwnership.Acquire(_directory, CreateSolution(CreateWorktree("a")));
        using var b = WorktreeOwnership.Acquire(_directory, CreateSolution(CreateWorktree("b")));
        (b.Worktree.Key).ShouldNotBe(a.Worktree.Key);
    }

    [Fact]
    public void Release_AllowsReacquire_AndRemovesOwnerDetails()
    {
        var solution = CreateSolution(CreateWorktree("wt"));
        var first = WorktreeOwnership.Acquire(_directory, solution);
        var infoPath = Path.Combine(_directory.OwnersDirectory, first.Worktree.Key + ".json");
        (File.Exists(infoPath)).ShouldBeTrue();

        first.Dispose();
        first.Dispose();
        (File.Exists(infoPath)).ShouldBeFalse();

        using var second = WorktreeOwnership.Acquire(_directory, solution);
        (second.Worktree).ShouldBe(first.Worktree);
    }

    [Fact]
    public void Acquire_ConflictsWithOwnerInAnotherProcess_AndRecoversAfterItIsKilled()
    {
        var solution = CreateSolution(CreateWorktree("wt"));
        using var holder = LeaseHolderProcess.Start("own", _directory.BaseDirectory, solution);
        (holder.WaitForLine("READY", "ERROR")).ShouldBe("READY");

        var ex = (() => WorktreeOwnership.Acquire(_directory, solution)).ShouldThrowExactly<WorktreeOwnershipConflictException>();
        (ex.Owner?.ProcessId).ShouldBe(holder.ProcessId);

        holder.Kill();

        // The crashed owner left its lock file and details behind; the OS released the lock.
        using var recovered = WorktreeOwnership.Acquire(_directory, solution);
        (recovered.Owner.ProcessId).ShouldBe(Environment.ProcessId);
        (WorktreeOwnership.TryReadInfo(
            Path.Combine(_directory.OwnersDirectory, recovered.Worktree.Key + ".json"))?.ProcessId).ShouldBe(Environment.ProcessId);
    }

    [Fact]
    public void Acquire_InAnotherProcess_FailsWhileOwnedHere()
    {
        var solution = CreateSolution(CreateWorktree("wt"));
        using var owner = WorktreeOwnership.Acquire(_directory, solution);

        using var other = LeaseHolderProcess.Start("own", _directory.BaseDirectory, solution);
        var line = other.WaitForLine("READY", "ERROR");

        (line).StartsWith("ERROR", StringComparison.Ordinal).ShouldBeTrue();
        (line).Contains(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal).ShouldBeTrue();
        (other.WaitForExit()).ShouldBe(2);
    }

    [Fact]
    public void ListOwners_ReportsLiveOwnerWithHost_AndNothingAfterRelease()
    {
        var solution = CreateSolution(CreateWorktree("listed"));
        var owner = WorktreeOwnership.Acquire(_directory, solution, "mcp");

        var record = (WorktreeOwnership.ListOwners(_directory)).ShouldHaveSingleItem();
        (record.Liveness).ShouldBe(OwnershipLiveness.Live);
        (record.Key).ShouldBe(owner.Worktree.Key);
        (record.Owner!.Host).ShouldBe("mcp");
        (record.Owner.ProcessId).ShouldBe(Environment.ProcessId);
        (record.Owner.SolutionPath).ShouldBe(Path.GetFullPath(solution));

        owner.Dispose();
        (WorktreeOwnership.ListOwners(_directory)).ShouldBeEmpty();
    }

    [Fact]
    public void ListOwners_PrunesStaleDetailsAndKeepsTheLock()
    {
        var worktree = WorktreeIdentity.FromSolutionPath(CreateSolution(CreateWorktree("crashed")));
        var owners = Path.Combine(_directory.StateDirectory, "owners");
        File.WriteAllText(Path.Combine(owners, worktree.Key + ".lock"), "");
        File.WriteAllText(Path.Combine(owners, worktree.Key + ".json"),
            $$"""{ "processId": 99999, "solutionPath": "/x/App.slnx", "worktreePath": "/x", "acquiredAt": "2026-01-01T00:00:00+00:00" }""");

        (WorktreeOwnership.ListOwners(_directory)).ShouldBeEmpty();
        (File.Exists(Path.Combine(owners, worktree.Key + ".json"))).ShouldBeFalse();
        (File.Exists(Path.Combine(owners, worktree.Key + ".lock"))).ShouldBeTrue();
        (WorktreeOwnership.ListOwners(_directory)).ShouldBeEmpty();
    }

    [Fact]
    public void ListOwners_PrunesMalformedDetailsAfterOwnerIsKilled()
    {
        var solution = CreateSolution(CreateWorktree("crashed"));
        using var holder = LeaseHolderProcess.Start("own", _directory.BaseDirectory, solution);
        (holder.WaitForLine("READY", "ERROR")).ShouldBe("READY");
        var key = WorktreeIdentity.FromSolutionPath(solution).Key;
        var infoPath = Path.Combine(_directory.OwnersDirectory, key + ".json");
        holder.Kill();
        File.WriteAllText(infoPath, "{ malformed");

        (WorktreeOwnership.ListOwners(_directory, reportErrors: true)).ShouldBeEmpty();
        (File.Exists(infoPath)).ShouldBeFalse();
        using var recovered = WorktreeOwnership.Acquire(_directory, solution);
        ((WorktreeOwnership.ListOwners(_directory)).ShouldHaveSingleItem().Owner).ShouldBe(recovered.Owner);
    }

    [Fact]
    public void ListOwners_ReportsPruningFailureInsteadOfHidingIt()
    {
        var owner = WorktreeOwnership.Acquire(_directory, CreateSolution(CreateWorktree("blocked")));
        var infoPath = Path.Combine(_directory.OwnersDirectory, owner.Worktree.Key + ".json");
        owner.Dispose();
        _ = Directory.CreateDirectory(infoPath);

        var stale = (WorktreeOwnership.ListOwners(_directory)).ShouldHaveSingleItem();
        (stale.Liveness).ShouldBe(OwnershipLiveness.Stale);
        var error = Record.Exception(() => WorktreeOwnership.ListOwners(_directory, reportErrors: true));
        (error is IOException or UnauthorizedAccessException).ShouldBeTrue(error?.ToString());
        (Directory.Exists(infoPath)).ShouldBeTrue();
    }

    [Fact]
    public async Task ListOwners_ConcurrentPruningDoesNotRemoveANewOwnersDetails()
    {
        var solution = CreateSolution(CreateWorktree("racing"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var readers = Enumerable.Range(0, 4).Select(reader => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                _ = WorktreeOwnership.ListOwners(_directory, reportErrors: true);
                await Task.Delay(1, _ct);
            }
        }, _ct)).ToArray();
        try
        {
            for (var i = 0; i < 30; i++)
            {
                using var owner = WorktreeOwnership.Acquire(
                    _directory, solution, contentionRetry: TimeSpan.FromSeconds(5));
                await Task.Delay(1, _ct);
                (WorktreeOwnership.TryReadInfo(
                    Path.Combine(_directory.OwnersDirectory, owner.Worktree.Key + ".json"))).ShouldBe(owner.Owner);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(readers);
        }
        (WorktreeOwnership.ListOwners(_directory)).ShouldBeEmpty();
    }

    [Fact]
    public void ListOwners_EmptyWhenOwnersDirectoryMissing()
    {
        var fresh = new ExecutionCoordinationDirectory(Path.Combine(_root, "never-created"));
        (WorktreeOwnership.ListOwners(fresh)).ShouldBeEmpty();
    }

    [Fact]
    public void Conflict_NamesOwnerHost()
    {
        var solution = CreateSolution(CreateWorktree("hosted"));
        using var owner = WorktreeOwnership.Acquire(_directory, solution, "mcp");
        var ex = (() => WorktreeOwnership.Acquire(_directory, solution)).ShouldThrowExactly<WorktreeOwnershipConflictException>();
        (ex.Owner!.Host).ShouldBe("mcp");
        (ex.Message).ShouldContain("Piston mcp process");
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://loopback:5199")]
    public void Acquire_RecordsOnlyValidatedLocalDashboardUrls(string invalidUrl)
    {
        var solution = CreateSolution(CreateWorktree("dashboard"));
        using var owner = WorktreeOwnership.Acquire(_directory, solution, "daemon", dashboardUrl: "http://localhost:5199/");

        var record = (WorktreeOwnership.ListOwners(_directory)).ShouldHaveSingleItem();
        (record.Owner!.DashboardUrl).ShouldBe("http://localhost:5199");

        var infoPath = Path.Combine(_directory.OwnersDirectory, owner.Worktree.Key + ".json");
        var json = File.ReadAllText(infoPath).Replace(
            "http://localhost:5199", invalidUrl, StringComparison.Ordinal);
        File.WriteAllText(infoPath, json);

        record = (WorktreeOwnership.ListOwners(_directory)).ShouldHaveSingleItem();
        (record.Owner!.DashboardUrl).ShouldBeNull();
        (record.Owner.SolutionPath).ShouldBe(solution);
    }

    [Theory]
    [InlineData("http://localhost:5199")]
    [InlineData("http://127.0.0.1:5199")]
    [InlineData("http://[::1]:5199")]
    public void Acquire_AcceptsLoopbackDashboardUrls(string url)
    {
        var solution = CreateSolution(CreateWorktree("local-url"));
        using var owner = WorktreeOwnership.Acquire(_directory, solution, dashboardUrl: url);

        ((WorktreeOwnership.ListOwners(_directory)).ShouldHaveSingleItem().Owner!.DashboardUrl).ShouldBe(url);
    }

    [Theory]
    [InlineData("https://localhost:5199")]
    [InlineData("http://example.com:5199")]
    [InlineData("http://loopback:5199")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://localhost:5199/admin")]
    public void Acquire_RejectsNonLocalDashboardUrls(string url)
    {
        var solution = CreateSolution(CreateWorktree("invalid-url"));

        _ = (() =>
            WorktreeOwnership.Acquire(_directory, solution, dashboardUrl: url)).ShouldThrowExactly<ArgumentException>();
    }
}
