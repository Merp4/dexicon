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
        preview.Changes.ShouldBeNull();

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
        await using (var db = _harness.NewContext())
        {
            foreach (var (id, path, status) in new[]
                     {
                         ("f1", "a.md", FileStatus.Indexed), ("f2", "b.txt", FileStatus.Indexed),
                         ("f3", "too-big.txt", FileStatus.Skipped),
                     })
            {
                db.Files.Add(new IndexedFile { Id = id, SourceId = IndexingHarness.SourceIdFor(0), RelativePath = path });
                db.FileChunkStates.Add(new FileChunkState { FileId = id, ChunkSetId = "set-1", Status = status });
            }

            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var preview = (await PreviewAsync(new AddSourceRequest("notes", IncludeGlobs: ["*.md"]),
            replaces: IndexingHarness.SourceIdFor(0))).Value!;

        preview.Files.ShouldBe(["a.md", "new.md"]);
        preview.Changes!.Added.ShouldBe(["new.md"]);
        preview.Changes.Removed.ShouldBe(["b.txt"]);
        (preview.Changes.AddedCount, preview.Changes.RemovedCount).ShouldBe((1, 1));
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
