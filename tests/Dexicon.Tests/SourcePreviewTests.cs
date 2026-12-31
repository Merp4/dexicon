using Dexicon.Api;
using Dexicon.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>What a source would index, asked before it is saved.</summary>
public sealed class SourcePreviewTests : IAsyncLifetime
{
    private IndexingHarness _harness = null!;

    public async ValueTask InitializeAsync()
    {
        _harness = await IndexingHarness.StartAsync("notes");
        await _harness.SeedCorpusAsync(SourceKind.Workspace);
    }

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    private void Write(string path, string content = "some text\n")
    {
        var full = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private async Task<ConfigOutcome<SourcePreview>> PreviewAsync(
        AddSourceRequest source, string? replaces = null, TimeSpan? timeLimit = null)
    {
        await using var db = _harness.NewContext();
        var corpus = await db.Corpora.Include(c => c.Sources).SingleAsync(c => c.Id == IndexingHarness.CorpusId,
            TestContext.Current.CancellationToken);
        var previewer = new SourcePreviewer(db, _harness.NewConfiguration(db), _harness.Settings);
        return await previewer.PreviewAsync(corpus, new PreviewSourceRequest(source, replaces),
            TestContext.Current.CancellationToken, timeLimit);
    }

    [Fact]
    public async Task ANewSourceIsPreviewedAndNothingIsSaved()
    {
        Write("lib/a.md");
        Write("lib/sub/b.md");
        Write("lib/c.txt");

        var preview = (await PreviewAsync(new AddSourceRequest("lib", IncludeGlobs: ["*.md"]))).Value!;

        preview.Files.ShouldBe(["a.md", "sub/b.md"]);
        preview.FileCount.ShouldBe(2);
        preview.TotalBytes.ShouldBe(20);
        preview.FileTypes.ShouldBe([new PreviewGroup(".md", 2)]);
        preview.Folders.ShouldBe([new PreviewGroup("", 1), new PreviewGroup("sub", 1)]);
        (preview.Changes.AddedCount, preview.Changes.RemovedCount).ShouldBe((2, 0));

        await using var db = _harness.NewContext();
        (await db.Sources.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        (await db.Jobs.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task AFieldLeftOutFollowsTheCorpusDefault()
    {
        Write("lib/a.md");
        Write("lib/c.txt");
        await using (var db = _harness.NewContext())
        {
            var corpus = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, TestContext.Current.CancellationToken);
            corpus.DefaultExcludeGlobs = "[\"*.txt\"]";
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        (await PreviewAsync(new AddSourceRequest("lib"))).Value!.Files.ShouldBe(["a.md"]);
        (await PreviewAsync(new AddSourceRequest("lib", ExcludeGlobs: []))).Value!.Files.ShouldBe(["a.md", "c.txt"]);
    }

    [Fact]
    public async Task FilesTheWalkWouldSkipAreListedWithTheReason()
    {
        Write("lib/a.md");
        Write("lib/empty.md", "");
        Write("lib/big.md", new string('x', 200));

        var preview = (await PreviewAsync(new AddSourceRequest("lib", MaxFileBytes: 100))).Value!;

        preview.Files.ShouldBe(["a.md"]);
        preview.SkippedCount.ShouldBe(2);
        preview.Skipped.Select(s => s.Path).ShouldBe(["big.md", "empty.md"]);
        preview.Skipped[0].Reason.ShouldContain("over the 100 byte size cap");
        preview.Skipped[1].Reason.ShouldBe("empty file");
    }

    [Fact]
    public async Task ASecondSourceOnTheSameFolderWouldIndexNothing()
    {
        // A source id is a ULID, which sorts by when it was made: the older source keeps the folder.
        Write("lib/a.md");
        await using (var db = _harness.NewContext())
        {
            db.Sources.Add(new Source
            {
                Id = Ulid.NewUlid(DateTimeOffset.UtcNow.AddDays(-1)).ToString(),
                CorpusId = IndexingHarness.CorpusId,
                Kind = SourceKind.Workspace,
                RootPath = "lib",
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var preview = (await PreviewAsync(new AddSourceRequest("lib"))).Value!;

        preview.FileCount.ShouldBe(0);
        preview.OwnedElsewhereCount.ShouldBe(1);
    }

    [Fact]
    public async Task AnEditSaysWhichFilesWouldBeAddedAndRemoved()
    {
        Write("notes/a.md");
        Write("notes/b.txt");
        Write("notes/new.md");
        Write("notes/broken.md");
        await IndexedAsync(
            ("a.md", FileStatus.Indexed, 1), ("b.txt", FileStatus.Indexed, 1),
            // None of these is searchable, so none is listed as removed. A pending or failed file is still to be added.
            ("broken.md", FileStatus.Failed, 0),
            ("too-big.txt", FileStatus.Skipped, 0), ("scan.txt", FileStatus.Empty, 0), ("new.md", FileStatus.Pending, 0));

        var preview = (await PreviewAsync(new AddSourceRequest("notes", IncludeGlobs: ["*.md"]),
            replaces: IndexingHarness.SourceIdFor(0))).Value!;

        preview.Files.ShouldBe(["a.md", "broken.md", "new.md"]);
        preview.Changes.Added.ShouldBe(["broken.md", "new.md"]);
        preview.Changes.Removed.ShouldBe(["b.txt"]);
        (preview.Changes.AddedCount, preview.Changes.RemovedCount).ShouldBe((2, 1));
    }

    [Fact]
    public async Task AFolderInsideAnotherSourceSaysWhichOfItsFilesWouldLeaveTheIndex()
    {
        Write("notes/sub/a.md");
        Write("notes/sub/b.cs");
        await IndexedAsync(
            ("sub/a.md", FileStatus.Indexed, 1), ("sub/b.cs", FileStatus.Indexed, 1),
            ("subsidiary.cs", FileStatus.Indexed, 1));

        var preview = (await PreviewAsync(new AddSourceRequest("notes/sub", IncludeGlobs: ["*.md"]))).Value!;

        preview.Changes.Added.ShouldBeEmpty();
        preview.Changes.Removed.ShouldBe(["b.cs"]);
    }

    [Fact]
    public async Task AnEditCannotPreviewAnotherFolder()
    {
        Write("lib/a.md");

        (await PreviewAsync(new AddSourceRequest("lib"), replaces: IndexingHarness.SourceIdFor(0)))
            .Refusal!.Title.ShouldBe("Not this source's folder");
    }

    [UnprivilegedLinuxFact]
    public async Task AFolderThatCannotBeListedIsRefusedRatherThanPreviewedAsEmpty()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("lib/a.md");
        var folder = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "lib");
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            (await PreviewAsync(new AddSourceRequest("lib"))).Refusal!.Title.ShouldBe("Folder could not be read");
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Indexing keeps the files of a folder it cannot read, so an edit does not remove them.</summary>
    [UnprivilegedLinuxFact]
    public async Task FilesUnderAFolderThatCannotBeReadAreNotListedAsRemoved()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("notes/open.md");
        Write("notes/locked/a.md");
        await IndexedAsync(("open.md", FileStatus.Indexed, 1), ("locked/a.md", FileStatus.Indexed, 1));
        var folder = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "notes", "locked");
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            var preview = (await PreviewAsync(new AddSourceRequest("notes"), replaces: IndexingHarness.SourceIdFor(0))).Value!;

            preview.Changes.RemovedCount.ShouldBe(0);
            preview.Warnings.ShouldContain(w => w.Contains("'locked'"));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Indexing leaves a file with the source above until the new source can read it.</summary>
    [UnprivilegedLinuxFact]
    public async Task FilesANewSourceCannotReadAreNotListedAsLeavingTheSourceAbove()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("notes/lib/b.md");
        Write("notes/lib/locked/a.md");
        await IndexedAsync(("lib/b.md", FileStatus.Indexed, 1), ("lib/locked/a.md", FileStatus.Indexed, 1));
        var folder = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "notes", "lib", "locked");
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            var preview = (await PreviewAsync(new AddSourceRequest("notes/lib"))).Value!;

            preview.Changes.RemovedCount.ShouldBe(0);
            preview.Warnings.ShouldContain(w => w.Contains("'locked'"));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [UnprivilegedLinuxFact]
    public async Task AGitignoreThatCannotBeOpenedIsNamedInTheWarning()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("notes/a.md");
        Write("notes/.gitignore", "*.log\n");
        await IndexedAsync(("a.md", FileStatus.Indexed, 1));
        var rules = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "notes", ".gitignore");
        File.SetUnixFileMode(rules, UnixFileMode.None);
        try
        {
            var preview = (await PreviewAsync(new AddSourceRequest("notes"), replaces: IndexingHarness.SourceIdFor(0))).Value!;

            preview.Changes.RemovedCount.ShouldBe(0);
            preview.Warnings.ShouldContain(w => w.Contains("Could not read '.gitignore'"));
        }
        finally
        {
            File.SetUnixFileMode(rules, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>Catalogue rows for the seeded source, as an indexing run would leave them.</summary>
    private async Task IndexedAsync(params (string Path, FileStatus Status, int Chunks)[] files)
    {
        await using var db = _harness.NewContext();
        foreach (var (path, status, chunks) in files)
        {
            var id = Ulid.NewUlid().ToString();
            db.Files.Add(new IndexedFile { Id = id, SourceId = IndexingHarness.SourceIdFor(0), RelativePath = path });
            db.FileChunkStates.Add(new FileChunkState
            {
                FileId = id,
                ChunkSetId = "set-1",
                Status = status,
                ChunkCount = chunks,
            });
        }

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TheListsAreCutAndTheCountsAreNot()
    {
        for (var i = 0; i < SourcePreviewer.MaxFiles + 5; i++) Write($"lib/{i:d4}.md");

        var preview = (await PreviewAsync(new AddSourceRequest("lib"))).Value!;

        preview.FileCount.ShouldBe(SourcePreviewer.MaxFiles + 5);
        preview.Files.Count.ShouldBe(SourcePreviewer.MaxFiles);
        preview.Files[0].ShouldBe("0000.md");
    }

    [Theory]
    [InlineData("missing", "Folder not found", 400)]
    [InlineData("../outside", "Invalid workspace path", 400)]
    public async Task APathThatCannotBeReadIsRefused(string path, string title, int status)
    {
        var refused = (await PreviewAsync(new AddSourceRequest(path))).Refusal!;

        (refused.Title, refused.Status).ShouldBe((title, status));
    }

    [Fact]
    public async Task ACommitHistorySourceAndAnUnknownSourceAreRefused()
    {
        (await PreviewAsync(new AddSourceRequest("notes", GitHistory: true))).Refusal!.Title.ShouldBe("Not a file source");
        (await PreviewAsync(new AddSourceRequest("notes"), replaces: "nosuch")).Refusal!.Status.ShouldBe(404);
    }

    [Fact]
    public async Task ARequestThatAnAddWouldRefuseIsRefusedTheSameWay() =>
        (await PreviewAsync(new AddSourceRequest("notes", MaxFileBytes: 0))).Refusal!.Title.ShouldBe("Invalid size cap");

    [Fact]
    public async Task AFolderThatTakesTooLongSaysSoAndListsNothing()
    {
        Write("lib/a.md");

        var outcome = await PreviewAsync(new AddSourceRequest("lib"), timeLimit: TimeSpan.Zero);

        outcome.Value.ShouldBeNull();
        (outcome.Refusal!.Title, outcome.Refusal.Status).ShouldBe(("Preview did not finish", 422));
    }
}
