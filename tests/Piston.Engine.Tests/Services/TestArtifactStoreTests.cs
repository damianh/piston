// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestArtifactStoreTests
{
    private const string RunId = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void Retain_CopiesAttachmentAndResolveReturnsOnlyTheRetainedFile()
    {
        var root = CreateTempDirectory();
        try
        {
            var source = Path.Combine(root, "source.txt");
            File.WriteAllText(source, "test artifact");
            var store = new TestArtifactStore(root);

            var retained = Retain(store, RunId,
            [
                new TestAttachment(source, "report.txt"),
                new TestAttachment(Path.GetFileName(source), "relative report.txt"),
            ]);
            var attachments = (retained).ShouldHaveSingleItem().Tests[0].Attachments;
            var attachment = attachments[0];

            (attachment.Retained).ShouldBeTrue();
            (attachment.RunId).ShouldBe(RunId);
            (attachment.Index).ShouldBe(0);
            (File.ReadAllText(store.Resolve(attachment)!)).ShouldBe("test artifact");
            (store.Resolve(attachment with { Path = "../source.txt" })).ShouldBeNull();
            (attachments[1].Retained).ShouldBeTrue();
            (File.ReadAllText(store.Resolve(attachments[1])!)).ShouldBe("test artifact");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Retain_ReportsMissingAndOverLimitAttachments()
    {
        var root = CreateTempDirectory();
        try
        {
            var source = Path.Combine(root, "large.bin");
            using (var file = new FileStream(source, FileMode.CreateNew))
            {
                file.SetLength(TestArtifactStore.MaxFileBytes + 1);
            }

            var attachments = new List<TestAttachment>
            {
                new(Path.Combine(root, "missing.txt")),
                new(source),
            };
            attachments.AddRange(Enumerable.Range(0, TestArtifactStore.MaxAttachmentsPerTest + 1)
                .Select(index =>
                {
                    var path = Path.Combine(root, $"small-{index}.txt");
                    File.WriteAllText(path, "x");
                    return new TestAttachment(path);
                }));

            var retained = Retain(new TestArtifactStore(root), RunId, attachments);
            var results = (retained).ShouldHaveSingleItem().Tests[0].Attachments;

            (results[0].Retained).ShouldBeFalse();
            (results[0].NotRetainedReason).Contains("missing", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
            (results[1].Retained).ShouldBeFalse();
            (results[1].NotRetainedReason).Contains("per-file limit", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
            (results.Count(attachment => attachment.Retained)).ShouldBe(TestArtifactStore.MaxAttachmentsPerTest);
            (results[^1].NotRetainedReason).Contains("Per-test limit", StringComparison.Ordinal).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Prune_RemovesUnreferencedFilesAndRunsAndClearRemovesTheStore()
    {
        var root = CreateTempDirectory();
        try
        {
            var source = Path.Combine(root, "source.txt");
            File.WriteAllText(source, "keep");
            var store = new TestArtifactStore(root);
            var retained = Retain(store, RunId, [new TestAttachment(source)]);
            var attachment = ((retained).ShouldHaveSingleItem().Tests[0].Attachments).ShouldHaveSingleItem();
            var runDirectory = Path.Combine(root, ".piston", "artifacts", RunId);
            var unreferenced = Path.Combine(runDirectory, "9999-unreferenced.txt");
            File.WriteAllText(unreferenced, "remove");
            var obsoleteRun = Path.Combine(root, ".piston", "artifacts", "fedcba9876543210fedcba9876543210");
            _ = Directory.CreateDirectory(obsoleteRun);
            File.WriteAllText(Path.Combine(obsoleteRun, "0000-obsolete.txt"), "remove");

            store.Prune([], retained);

            (File.Exists(store.Resolve(attachment)!)).ShouldBeTrue();
            (File.Exists(unreferenced)).ShouldBeFalse();
            (Directory.Exists(obsoleteRun)).ShouldBeFalse();

            store.Clear();

            (Directory.Exists(Path.Combine(root, ".piston", "artifacts"))).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Retain_MovesHangDumpsInAndKeepsOnlyTheNewest()
    {
        var root = CreateTempDirectory();
        try
        {
            var store = new TestArtifactStore(root);
            var oldRuns = Enumerable.Range(0, TestArtifactStore.MaxHangDumps)
                .Select(i => (RunId: $"{i:D32}", Source: Path.Combine(root, $"old-{i}.dmp")))
                .ToList();
            foreach (var (runId, oldSource) in oldRuns)
            {
                File.WriteAllText(oldSource, "old");
                _ = Retain(store, runId, [new TestAttachment(oldSource, "hang.dmp") { MoveOnRetain = true }]);
            }

            var oldest = Directory.GetFiles(Path.Combine(root, ".piston", "artifacts", oldRuns[0].RunId), "*.dmp").Single();
            File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddHours(-1));
            var source = Path.Combine(root, "new.dmp");
            File.WriteAllBytes(source, new byte[TestArtifactStore.MaxFileBytes + 1]);
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours(-2));

            var retained = Retain(store, RunId, [new TestAttachment(source, "hang.dmp") { MoveOnRetain = true }]);

            var attachment = ((retained).ShouldHaveSingleItem().Tests[0].Attachments).ShouldHaveSingleItem();
            (attachment.Retained).ShouldBeTrue();
            (File.Exists(source)).ShouldBeFalse();
            (File.Exists(store.Resolve(attachment))).ShouldBeTrue();
            (File.Exists(oldest)).ShouldBeFalse();
            (Directory.GetFiles(Path.Combine(root, ".piston", "artifacts"), "*.dmp", SearchOption.AllDirectories).Length).ShouldBe(TestArtifactStore.MaxHangDumps);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IReadOnlyList<TestSuite> Retain(
        TestArtifactStore store,
        string runId,
        IReadOnlyList<TestAttachment> attachments) =>
        store.Retain(runId,
        [
            new TestSuite("Tests",
            [
                new TestResult("Tests.Captures", "Captures", TestStatus.Passed, TimeSpan.Zero, null, null, null, null)
                {
                    Attachments = attachments,
                },
            ], DateTimeOffset.UnixEpoch, TimeSpan.Zero),
        ]);

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"piston-artifacts-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(path);
        return path;
    }
}
