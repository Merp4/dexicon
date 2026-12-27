using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Catalog;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Tests;

/// <summary>
/// Refreshing a curated corpus: which documents of its inputs end up in its index, and what is recorded about each.
/// The inputs are catalogue rows over real files, since a selection reads an input's catalogue and never walks it.
/// </summary>
public sealed class CuratedCorpusTests : IAsyncDisposable
{
    private readonly List<IndexingHarness> _started = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var harness in _started) await harness.DisposeAsync();
    }

    /// <summary>Two inputs, "one" over shelf/a and "two" over shelf/b, and a curated corpus over both.</summary>
    private async Task<IndexingHarness> StartAsync(params SelectionRule[] rules)
    {
        var harness = await IndexingHarness.StartAsync("shelf/a", "shelf/b");
        _started.Add(harness);
        await harness.SeedCorpusAsync(SourceKind.Selection);

        await using var db = harness.NewContext();
        foreach (var (id, root) in new[] { ("one", "shelf/a"), ("two", "shelf/b") })
            db.Corpora.Add(new Corpus
            {
                Id = id,
                Name = id,
                CreatedUtc = DateTime.UtcNow,
                Sources = [new Source { Id = $"{id}-files", CorpusId = id, RootPath = root, CreatedUtc = DateTime.UtcNow }],
            });
        db.Selections.Add(new SelectionSettings
        {
            SourceId = IndexingHarness.SourceId,
            Rules = SelectionRules.Store(rules),
            Inputs =
            [
                new SelectionInput { SourceId = IndexingHarness.SourceId, CorpusId = "one" },
                new SelectionInput { SourceId = IndexingHarness.SourceId, CorpusId = "two" },
            ],
        });
        await db.SaveChangesAsync();
        return harness;
    }

    private static async Task AddFileAsync(IndexingHarness harness, string source, string name, string text)
    {
        var folder = harness.SourceDirectories[source == "one" ? 0 : 1];
        await File.WriteAllTextAsync(Path.Combine(folder, name), text);

        await using var db = harness.NewContext();
        db.Files.Add(new IndexedFile
        {
            Id = $"{source}/{name}",
            SourceId = $"{source}-files",
            RelativePath = name,
            SizeBytes = text.Length,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Records that the input has read a file with this text.</summary>
    private static async Task SetReadAsync(IndexingHarness harness, string fileId, string text, DateTime? readUtc = null)
    {
        await using var db = harness.NewContext();
        var source = await db.Files.Where(f => f.Id == fileId).Select(f => f.Source!.CorpusId).SingleAsync();
        db.ChunkSets.Add(new ChunkSet
        {
            Id = $"{source}-set",
            CorpusId = source,
            Name = "default",
            EmbeddingModel = IndexingHarness.Model,
            EmbeddingDimensions = 768,
            CollectionName = "other",
            ChunkSize = 256,
            BoundaryMode = "blank-line",
            IsDefault = true,
            CreatedUtc = DateTime.UtcNow,
        });
        db.FileChunkStates.Add(new FileChunkState
        {
            FileId = fileId,
            ChunkSetId = $"{source}-set",
            Status = FileStatus.Indexed,
            IndexedUtc = readUtc ?? DateTime.UtcNow,
            SourceSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
        });
        await db.SaveChangesAsync();
    }

    private static async Task DecideAsync(IndexingHarness harness, string path, Verdict? verdict)
    {
        await using var db = harness.NewContext();
        await new SelectionRecord(db).AppendAsync(
            [new SelectionDecision
            {
                SourceId = IndexingHarness.SourceId, Path = path, Verdict = verdict,
                Method = DecisionMethods.Person, DecidedUtc = DateTime.UtcNow,
            }], default);
    }

    private static async Task ChangeRulesAsync(IndexingHarness harness, params SelectionRule[] rules)
    {
        await using var db = harness.NewContext();
        var settings = await db.Selections.SingleAsync();
        settings.Rules = SelectionRules.Store(rules);
        settings.RulesVersion++;
        await db.SaveChangesAsync();
    }

    private static async Task<string[]> IndexedAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        return await db.FileChunkStates
            .Where(s => s.File!.SourceId == IndexingHarness.SourceId && s.Status == FileStatus.Indexed)
            .Select(s => s.File!.RelativePath).OrderBy(p => p).ToArrayAsync();
    }

    private static Task<IndexJob> RefreshAsync(IndexingHarness harness) => harness.RunIndexAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<int> EntriesAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        return await db.SelectionDecisions.CountAsync();
    }

    private static readonly SelectionRule IncludeAll = new(Verdict.Include);

    [Fact]
    public async Task IncludedDocumentsAreIndexedUnderTheirWorkspacePath()
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Include, TitleContains: ["query"]));
        await AddFileAsync(harness, "one", "query.md", "Plans and joins");
        await AddFileAsync(harness, "two", "query.md", "A different book of the same name");
        await AddFileAsync(harness, "two", "other.md", "Something else");

        var job = await RefreshAsync(harness);

        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(["shelf/a/query.md", "shelf/b/query.md"], await IndexedAsync(harness));
        Assert.True(harness.Vectors.CountFor("shelf/a/query.md") > 0);
        Assert.Equal(0, harness.Vectors.CountFor("shelf/b/other.md"));
        Assert.Equal(3, await EntriesAsync(harness));
    }

    [Fact]
    public async Task ARuleOnTheTextReadsTheDocument()
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Include, TextPattern: @"\bjoins?\b"));
        await AddFileAsync(harness, "one", "a.md", "Plans and joins");
        await AddFileAsync(harness, "one", "b.md", "Joinery for beginners");

        await RefreshAsync(harness);

        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));

        await using var db = harness.NewContext();
        Assert.All(await db.SelectionDecisions.ToListAsync(Ct), d => Assert.NotNull(d.Sha256));
    }

    [Fact]
    public async Task ARefreshWithNothingNewRecordsNothing()
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Include, TextContains: ["joins"]));
        await AddFileAsync(harness, "one", "a.md", "Plans and joins");
        await RefreshAsync(harness);
        var before = await EntriesAsync(harness);

        await RefreshAsync(harness);

        Assert.Equal(1, before);
        Assert.Equal(before, await EntriesAsync(harness));
    }

    [Fact]
    public async Task APersonOutranksTheRulesUntilTheyWithdraw()
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Include, Paths: ["shelf/a/**"]));
        await AddFileAsync(harness, "one", "a.md", "In by rule");
        await AddFileAsync(harness, "two", "b.md", "Out by rule");
        await DecideAsync(harness, "shelf/a/a.md", Verdict.Exclude);
        await DecideAsync(harness, "shelf/b/b.md", Verdict.Include);

        await RefreshAsync(harness);
        Assert.Equal(["shelf/b/b.md"], await IndexedAsync(harness));

        // Editing the rules runs them again and does not undo what the person decided.
        await ChangeRulesAsync(harness, IncludeAll);
        await RefreshAsync(harness);
        Assert.Equal(["shelf/b/b.md"], await IndexedAsync(harness));

        await DecideAsync(harness, "shelf/a/a.md", null);
        await RefreshAsync(harness);
        Assert.Equal(["shelf/a/a.md", "shelf/b/b.md"], await IndexedAsync(harness));
    }

    [Theory]
    [InlineData(Verdict.Review)]
    [InlineData(Verdict.NeedsPerson)]
    public async Task ADocumentThatIsWaitingIsNotIndexed(Verdict waiting)
    {
        var harness = await StartAsync(new SelectionRule(waiting));
        await AddFileAsync(harness, "one", "a.md", "Text");

        await RefreshAsync(harness);

        Assert.Empty(await IndexedAsync(harness));
    }

    [Fact]
    public async Task ADocumentLeftOutLeavesTheIndex()
    {
        var harness = await StartAsync(IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "Text");
        await RefreshAsync(harness);
        Assert.True(harness.Vectors.CountFor("shelf/a/a.md") > 0);

        await ChangeRulesAsync(harness, new SelectionRule(Verdict.Exclude));
        await RefreshAsync(harness);

        Assert.Empty(await IndexedAsync(harness));
        Assert.Equal(0, harness.Vectors.CountFor("shelf/a/a.md"));
    }

    [Fact]
    public async Task AnInputBeingRebuiltKeepsItsDocuments()
    {
        var harness = await StartAsync(IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "Text");
        await RefreshAsync(harness);

        await using (var db = harness.NewContext())
        {
            db.ChunkSets.Add(new ChunkSet
            {
                Id = "one-set",
                CorpusId = "one",
                Name = "default",
                EmbeddingModel = "m",
                EmbeddingDimensions = 768,
                CollectionName = "c",
                BoundaryMode = "blank-line",
                IsDefault = true,
                CreatedUtc = DateTime.UtcNow,
            });
            db.FileChunkStates.Add(new FileChunkState { FileId = "one/a.md", ChunkSetId = "one-set", Status = FileStatus.Pending });
            await db.SaveChangesAsync(Ct);
        }

        await RefreshAsync(harness);

        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));
    }

    [Fact]
    public async Task AMissingFolderRemovesNothing()
    {
        var harness = await StartAsync(IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "Text");
        await AddFileAsync(harness, "two", "b.md", "Text");
        await RefreshAsync(harness);

        Directory.Move(harness.SourceDirectories[0], harness.SourceDirectories[0] + "-away");
        var job = await RefreshAsync(harness);

        Assert.Contains("shelf/a", job.Error);
        Assert.Equal(["shelf/a/a.md", "shelf/b/b.md"], await IndexedAsync(harness));
        Assert.True(harness.Vectors.CountFor("shelf/a/a.md") > 0);
    }

    /// <summary>The input's own source is the workspace root, which is there when the folder is not.</summary>
    [Fact]
    public async Task AMissingFolderBehindAnotherCuratedCorpusRemovesNothing()
    {
        var harness = await StartAsync(IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "Text");
        await using (var db = harness.NewContext())
        {
            await db.Sources.Where(s => s.Id == "one-files").ExecuteUpdateAsync(
                s => s.SetProperty(x => x.Kind, SourceKind.Selection).SetProperty(x => x.RootPath, ""), Ct);
            await db.Files.Where(f => f.Id == "one/a.md").ExecuteUpdateAsync(
                f => f.SetProperty(x => x.RelativePath, "shelf/a/a.md"), Ct);
        }

        await RefreshAsync(harness);
        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));

        Directory.Move(harness.SourceDirectories[0], harness.SourceDirectories[0] + "-away");
        var job = await RefreshAsync(harness);

        Assert.Contains("shelf/a", job.Error);
        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));
    }

    /// <summary>The text of an .html file is in the catalogue as the input read it, and that of an .md file is not.</summary>
    [Theory]
    [InlineData("a.md")]
    [InlineData("a.html")]
    public async Task AFileThatChangedBeforeItsInputReadItIsJudgedAsItIsNow(string name)
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Exclude, TextContains: ["private"]), IncludeAll);
        await AddFileAsync(harness, "one", name, "Open text");
        await SetReadAsync(harness, $"one/{name}", "Open text");
        await RefreshAsync(harness);
        Assert.Equal([$"shelf/a/{name}"], await IndexedAsync(harness));

        var file = Path.Combine(harness.SourceDirectories[0], name);
        await File.WriteAllTextAsync(file, "Now private text", Ct);
        var job = await RefreshAsync(harness);
        Assert.Equal((1, 1), (job.FilesTotal, job.FilesSkipped));
        Assert.Empty(await IndexedAsync(harness));
        Assert.Equal(0, harness.Vectors.CountFor($"shelf/a/{name}"));
        Assert.Equal(2, await EntriesAsync(harness));

        // Until the input reads the file, each refresh judges it and records nothing new.
        await RefreshAsync(harness);
        Assert.Empty(await IndexedAsync(harness));
        Assert.Equal(2, await EntriesAsync(harness));

        await File.WriteAllTextAsync(file, "Open text", Ct);
        await RefreshAsync(harness);
        Assert.Equal([$"shelf/a/{name}"], await IndexedAsync(harness));
    }

    /// <summary>"one" comes first by id and its reading is older.</summary>
    [Fact]
    public async Task TheNewestReadingOfAFileInTwoInputsIsTheOneUsed()
    {
        var harness = await StartAsync(IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "New text");
        await using (var db = harness.NewContext())
        {
            db.Sources.Add(new Source { Id = "two-all", CorpusId = "two", RootPath = "shelf", CreatedUtc = DateTime.UtcNow });
            db.Files.Add(new IndexedFile { Id = "again", SourceId = "two-all", RelativePath = "a/a.md", SizeBytes = 8 });
            await db.SaveChangesAsync(Ct);
        }

        await SetReadAsync(harness, "one/a.md", "Old text", DateTime.UtcNow.AddHours(-1));
        await SetReadAsync(harness, "again", "New text");

        await using var read = harness.NewContext();
        var document = Assert.Single(await new SelectionInventory(read).ListAsync(IndexingHarness.SourceId, Ct));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("New text"u8)), document.Sha256);
    }

    [Fact]
    public async Task APersonsVerdictHoldsWhenTheFileChangesBeforeItsInputReadsIt()
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Exclude, TextContains: ["private"]), IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "Open text");
        await SetReadAsync(harness, "one/a.md", "Open text");
        await DecideAsync(harness, "shelf/a/a.md", Verdict.Include);
        await RefreshAsync(harness);

        await File.WriteAllTextAsync(Path.Combine(harness.SourceDirectories[0], "a.md"), "Now private text", Ct);
        await RefreshAsync(harness);

        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));

        await DecideAsync(harness, "shelf/a/a.md", verdict: null);
        await RefreshAsync(harness);
        Assert.Empty(await IndexedAsync(harness));
    }

    [Fact]
    public async Task ADocumentItsInputNoLongerHoldsLeavesAndItsRecordStays()
    {
        var harness = await StartAsync(IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "Text");
        await RefreshAsync(harness);

        await using (var db = harness.NewContext())
            await db.Files.Where(f => f.Id == "one/a.md").ExecuteDeleteAsync(Ct);
        await RefreshAsync(harness);

        Assert.Empty(await IndexedAsync(harness));
        Assert.Equal(1, await EntriesAsync(harness));
    }

    [Fact]
    public async Task AFileInTwoInputsIsOneDocument()
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Include, Inputs: ["two"]));
        await AddFileAsync(harness, "one", "a.md", "Text");
        await using (var db = harness.NewContext())
        {
            db.Sources.Add(new Source { Id = "two-all", CorpusId = "two", RootPath = "shelf", CreatedUtc = DateTime.UtcNow });
            db.Files.Add(new IndexedFile { Id = "again", SourceId = "two-all", RelativePath = "a/a.md", SizeBytes = 4 });
            await db.SaveChangesAsync(Ct);
        }

        await RefreshAsync(harness);

        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));
        Assert.Equal(1, await EntriesAsync(harness));
    }

    [Fact]
    public async Task ADocumentThatAnotherInputAlsoGainsIsJudgedAgain()
    {
        var harness = await StartAsync(new SelectionRule(Verdict.Include, Inputs: ["two"]));
        await AddFileAsync(harness, "one", "a.md", "Text");
        await RefreshAsync(harness);
        Assert.Empty(await IndexedAsync(harness));

        await using (var db = harness.NewContext())
        {
            db.Sources.Add(new Source { Id = "two-all", CorpusId = "two", RootPath = "shelf", CreatedUtc = DateTime.UtcNow });
            db.Files.Add(new IndexedFile { Id = "again", SourceId = "two-all", RelativePath = "a/a.md", SizeBytes = 4 });
            await db.SaveChangesAsync(Ct);
        }

        await RefreshAsync(harness);

        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));
    }

    [Fact]
    public async Task RulesThatCannotBeReadRemoveNothing()
    {
        var harness = await StartAsync(IncludeAll);
        await AddFileAsync(harness, "one", "a.md", "Text");
        await RefreshAsync(harness);

        await using (var db = harness.NewContext())
            await db.Selections.ExecuteUpdateAsync(s => s.SetProperty(x => x.Rules, "{"), Ct);
        var job = await RefreshAsync(harness);

        Assert.Equal(JobState.Failed, job.State);
        Assert.Equal(["shelf/a/a.md"], await IndexedAsync(harness));
    }

    [Fact]
    public async Task AnInputCorpusCannotBeDeletedWhileItIsRead()
    {
        var harness = await StartAsync(IncludeAll);

        await using var db = harness.NewContext();
        db.Corpora.Remove(await db.Corpora.SingleAsync(c => c.Id == "one", Ct));

        await Assert.ThrowsAnyAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }
}
