using System.Text;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Documents;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Dexicon.Infrastructure;
using Dexicon.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace Dexicon.Tests;

/// <summary>
/// What the rest of the server does with a curated corpus, whose one source is a selection and not a folder.
/// </summary>
[Collection(nameof(AttachmentLockCollection))]
public sealed class CuratedCorpusSourceKindTests : IAsyncLifetime
{
    private IndexingHarness _harness = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The curated corpus "notes", which takes documents from "one" and "two".</summary>
    public async ValueTask InitializeAsync()
    {
        _harness = await IndexingHarness.StartAsync("shelf/a", "shelf/b");
        await _harness.SeedCorpusAsync(SourceKind.Selection);

        await using var db = _harness.NewContext();
        (await db.Sources.SingleAsync()).RootPath = "";
        foreach (var (id, root) in new[] { ("one", "shelf/a"), ("two", "shelf/b") })
        {
            var corpus = new Corpus
            {
                Id = id,
                Name = id,
                CreatedUtc = DateTime.UtcNow,
                Sources = [new Source { Id = $"{id}-files", CorpusId = id, RootPath = root, CreatedUtc = DateTime.UtcNow }],
            };
            corpus.ChunkSets.Add(new ChunkSet
            {
                Id = $"{id}-set",
                CorpusId = id,
                Name = "default",
                EmbeddingModel = IndexingHarness.Model,
                EmbeddingDimensions = 768,
                CollectionName = IndexingHarness.Collection,
                ChunkSize = 256,
                BoundaryMode = "blank-line",
                IsDefault = true,
                CreatedUtc = DateTime.UtcNow,
            });
            db.Corpora.Add(corpus);
        }

        db.Selections.Add(new SelectionSettings
        {
            SourceId = IndexingHarness.SourceId,
            Inputs = [new SelectionInput { SourceId = IndexingHarness.SourceId, CorpusId = "one" }],
        });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    private static RequestContext Admin => new()
    {
        Principal = new Principal("admin", "admin", new HashSet<string>(StringComparer.Ordinal)
        {
            Scopes.Admin, Scopes.Search, Scopes.Ingest, Scopes.Configure,
        }),
    };

    private static Task<Corpus> CorpusAsync(CatalogDbContext db, string id = IndexingHarness.CorpusId) =>
        db.Corpora.SingleAsync(c => c.Id == id, Ct);

    private IndexJobQueue Queue(CatalogDbContext db) =>
        new(db, new WorkScheduler(_harness.Settings), NullLogger<IndexJobQueue>.Instance);

    [Fact]
    public async Task ASweepDoesNotWalkTheWorkspaceForASelection()
    {
        await File.WriteAllTextAsync(Path.Combine(_harness.SourceDirectories[0], "a.txt"), "text", Ct);

        await _harness.SweepAsync();

        await using var db = _harness.NewContext();
        (await db.Files.CountAsync(f => f.SourceId == IndexingHarness.SourceId, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task AConfigurationFileLeavesACuratedCorpusOutAndSaysSo()
    {
        await using var db = _harness.NewContext();

        var file = await ConfigEndpoints.BuildAsync(db, DateTime.UtcNow, "test", Ct);

        file.Corpora.Select(c => c.Name).ShouldBe(["one", "two"]);
        file.Omitted.ShouldContain("Curated corpus 'notes' and its decisions are not in this file.");

        var importer = new ConfigImporter(db, _harness.NewConfiguration(db), NullLogger<ConfigImporter>.Instance);
        var result = await importer.RunAsync(file, apply: true, Ct);
        result.Items.ShouldNotContain(i => i.Outcome == "refused" || i.Outcome == "failed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImportChangesNothingInACuratedCorpus(bool apply)
    {
        var unset = new ExportedFilters(null, null, null, null);
        ExportedChunkSet Set(string name, bool isDefault) => new(
            name, null, "ollama", IndexingHarness.Model, 256, 0, "blank-line", null, false, false, false, isDefault);
        var file = new ConfigExport(ConfigEndpoints.FormatName, ConfigEndpoints.FormatVersion, DateTime.UtcNow, "test",
            [new ExportedCorpus("notes", "from the file", unset,
                [new ExportedSource("workspace", "shelf/a", unset, null)], [Set("default", true), Set("extra", false)])],
            [], [], []);

        await using var db = _harness.NewContext();
        var importer = new ConfigImporter(db, _harness.NewConfiguration(db), NullLogger<ConfigImporter>.Instance);
        var result = await importer.RunAsync(file, apply, Ct);

        var item = result.Items.Single(i => i.Name == "notes");
        (item.Kind, item.Outcome).ShouldBe(("corpus", "refused"));
        item.Detail.ShouldNotBeNull().ShouldContain("curated");
        result.Items.ShouldNotContain(i => i.Kind == "source" || i.Kind == "chunk set");

        await using var after = _harness.NewContext();
        (await CorpusAsync(after)).Description.ShouldBeNull();
        (await after.ChunkSets.CountAsync(s => s.CorpusId == IndexingHarness.CorpusId, Ct)).ShouldBe(1);
        (await after.Sources.CountAsync(s => s.CorpusId == IndexingHarness.CorpusId, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task ACuratedCorpusRefusesSourceChanges()
    {
        await using var db = _harness.NewContext();
        var config = _harness.NewConfiguration(db);
        var corpus = await CorpusAsync(db);
        var deleted = false;
        _harness.Vectors.OnDeleteAsync = () => { deleted = true; return Task.CompletedTask; };

        ConfigRefusal?[] refusals =
        [
            (await config.AddSourceAsync(corpus, new AddSourceRequest("shelf/a"), Ct)).Refusal,
            (await config.UpdateSourceAsync(corpus, IndexingHarness.SourceId, new UpdateSourceRequest(UseGitignore: false), Ct)).Refusal,
            (await config.RemoveSourceAsync(corpus, IndexingHarness.SourceId, Ct)).Refusal,
        ];

        foreach (var refusal in refusals)
        {
            refusal.ShouldNotBeNull().Status.ShouldBe(409);
            refusal.Detail.ShouldContain("is curated");
        }

        deleted.ShouldBeFalse();
        (await db.Sources.CountAsync(s => s.CorpusId == IndexingHarness.CorpusId, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task AFolderIsRefusedWhenTheCorpusBecomesCuratedWhileTheRequestWaits()
    {
        await using var db = _harness.NewContext();
        db.Corpora.Add(new Corpus { Id = "empty", Name = "empty", CreatedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        var corpus = await CorpusAsync(db, "empty");

        await CorpusConfiguration.Naming.WaitAsync(Ct);
        Task<ConfigOutcome<SourceAdded>> adding;
        try
        {
            adding = _harness.NewConfiguration(db).AddSourceAsync(corpus, new AddSourceRequest("shelf/b"), Ct);
            await using var other = _harness.NewContext();
            other.Sources.Add(new Source { Id = "picks", CorpusId = "empty", Kind = SourceKind.Selection, RootPath = "", CreatedUtc = DateTime.UtcNow });
            await other.SaveChangesAsync(Ct);
        }
        finally
        {
            CorpusConfiguration.Naming.Release();
        }

        (await adding).Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        (await db.Sources.CountAsync(s => s.CorpusId == "empty", Ct)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACuratedCorpusRefusesNewDefaultFilters(bool checkOnly)
    {
        await using var db = _harness.NewContext();
        var config = _harness.NewConfiguration(db);
        var corpus = await CorpusAsync(db);

        var filters = await config.UpdateCorpusAsync(corpus,
            new UpdateCorpusRequest(Defaults: new CorpusDefaults(null, 1024, null, null)), Ct, checkOnly: checkOnly);
        var description = await config.UpdateCorpusAsync(corpus,
            new UpdateCorpusRequest(Description: "joins", Defaults: new CorpusDefaults(null, null, null, null)), Ct,
            checkOnly: checkOnly);

        filters.Refusal.ShouldNotBeNull().Detail.ShouldContain("curated");
        description.Refusal.ShouldBeNull();
        corpus.DefaultMaxFileBytes.ShouldBeNull();
    }

    [Fact]
    public async Task ACorpusThatASelectionUsesCannotBeRemovedUntilTheCuratedCorpusIs()
    {
        await using var db = _harness.NewContext();
        var config = _harness.NewConfiguration(db);
        var deleted = false;
        _harness.Vectors.OnDeleteAsync = () => { deleted = true; return Task.CompletedTask; };

        var refused = await config.RemoveCorpusAsync(await CorpusAsync(db, "one"), Ct);

        refused.Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        refused.Refusal.Detail.ShouldContain("'notes'");
        deleted.ShouldBeFalse();

        (await config.RemoveCorpusAsync(await CorpusAsync(db), Ct)).Refusal.ShouldBeNull();
        (await config.RemoveCorpusAsync(await CorpusAsync(db, "one"), Ct)).Refusal.ShouldBeNull();
        (await db.Corpora.Select(c => c.Id).ToListAsync(Ct)).ShouldBe(["two"]);
    }

    [Fact]
    public async Task ASelectionAddedDuringARemovalStopsItAndQueuesAReindex()
    {
        await using var db = _harness.NewContext();
        _harness.Vectors.OnDeleteAsync = async () =>
        {
            await using var other = _harness.NewContext();
            other.SelectionInputs.Add(new SelectionInput { SourceId = IndexingHarness.SourceId, CorpusId = "two" });
            await other.SaveChangesAsync(Ct);
        };

        var refused = await _harness.NewConfiguration(db).RemoveCorpusAsync(await CorpusAsync(db, "two"), Ct);

        refused.Refusal.ShouldNotBeNull().Detail.ShouldContain("reindex was queued");
        (await db.Corpora.AnyAsync(c => c.Id == "two", Ct)).ShouldBeTrue();
        (await db.Jobs.AnyAsync(j => j.CorpusId == "two" && j.Kind == JobKind.Full, Ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task AnUploadToACuratedCorpusIsRefusedBeforeTheBodyIsRead()
    {
        await using var db = _harness.NewContext();
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.ContentType = "multipart/form-data; boundary=b";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(
            "--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n" +
            "Content-Type: text/plain\r\n\r\nhello\r\n--b--\r\n"));
        http.Request.Body = body;

        var result = await DocumentEndpoints.UploadAsync("notes", http.Request, Admin, new ScopeResolver(db),
            _harness.NewDocumentService(db), Queue(db), _harness.Settings, Ct);

        ((IStatusCodeHttpResult)result).StatusCode.ShouldBe(409);
        body.Position.ShouldBe(0);
        (await db.Blobs.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task AStoredDocumentCannotBeAttachedToACuratedCorpus()
    {
        await using var db = _harness.NewContext();
        var documents = _harness.NewDocumentService(db);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var stored = await documents.StoreAsync(content, "a.txt", Ct);
        await documents.AttachAsync(await CorpusAsync(db, "one"), stored.Sha256, "a.txt", Ct);

        var result = await DocumentEndpoints.AttachAsync("notes", new AttachDocumentRequest(stored.Sha256), Admin,
            new ScopeResolver(db), documents, db, Queue(db), Ct);

        ((IStatusCodeHttpResult)result).StatusCode.ShouldBe(409);
        await Should.ThrowAsync<CuratedCorpusException>(async () =>
            await documents.AttachAsync(await CorpusAsync(db), stored.Sha256, "a.txt", Ct));
        (await db.Sources.CountAsync(s => s.CorpusId == IndexingHarness.CorpusId, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task AProposalToRemoveASelectionIsRefused()
    {
        await using var db = _harness.NewContext();

        var asked = await _harness.NewProposals(db).ProposeAsync(Admin.Principal!, await CorpusAsync(db),
            ProposalKind.Source, IndexingHarness.SourceId, "no longer needed", Ct);

        asked.Refusal.ShouldNotBeNull().Detail.ShouldContain("is curated");
    }

    [Fact]
    public async Task TheConfigureToolsDoNotTreatASelectionAsAFolder()
    {
        await using var db = _harness.NewContext();

        var folders = await ConfigureTools.ListFoldersAsync(
            Admin, new ScopeResolver(db), db, _harness.Settings, null, Ct);
        var shelf = await ConfigureTools.ListFoldersAsync(
            Admin, new ScopeResolver(db), db, _harness.Settings, "shelf", Ct);
        var change = await Should.ThrowAsync<McpException>(() => ConfigureTools.ConfigureSourceAsync(
            Admin, new ScopeResolver(db), db, _harness.NewConfiguration(db), _harness.Settings, NullLoggerFactory.Instance,
            "notes", "shelf/a", "files", create: true, include: null, exclude: null, gitignore: null, maxFileKb: null,
            history: null, reset: null, ct: Ct));

        shelf.ShouldContain("one (files)");
        folders.ShouldNotContain("notes");
        change.Message.ShouldContain("is curated");
    }

    [Fact]
    public async Task TheStatusToolDescribesASelection()
    {
        await using var db = _harness.NewContext();

        var status = await DexiconTools.IndexStatusAsync(Admin, new ScopeResolver(db), db, _harness.Settings, "notes", Ct);

        status.ShouldContain("selection from other corpora: 0 files");
    }

    [Fact]
    public async Task ASearchHitFromACuratedCorpusNamesNoSourceFolder()
    {
        _harness.Vectors.OnSearch = q => new SearchResponse
        {
            Mode = q.Mode,
            Hits =
            [
                new SearchHit
                {
                    CorpusId = IndexingHarness.CorpusId, SourceId = IndexingHarness.SourceId,
                    FilePath = "shelf/b/two.md", StartLine = 1, EndLine = 2, Content = "two", Score = 0.9f,
                },
                new SearchHit
                {
                    CorpusId = "one", SourceId = "one-files",
                    FilePath = "one.md", StartLine = 1, EndLine = 2, Content = "one", Score = 0.8f,
                },
            ],
        };
        await using var db = _harness.NewContext();
        var search = new SearchService(new ScopeResolver(db), _harness.Vectors, _harness.Embedder, _harness.Profiles,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<SearchService>.Instance);

        var result = await search.SearchAsync(
            Admin.Principal!, new SearchRequest { Query = "number", Corpus = ["notes", "one"] }, Ct);
        var passage = ContextAssembler.Assemble(
            [.. result.Hits.Select(h => new ContextCandidate(h, [h]))], maxChars: 8_000, lineNumbers: false);

        foreach (var text in new[] { DexiconTools.Render(result), passage.Text })
        {
            text.ShouldContain("in shelf/a");
            text.ShouldNotContain("in /");
        }

        // The path is still read as one from the workspace root, which is how the same file from "one" is recognised.
        result.Hits.Single(h => h.SourceId == IndexingHarness.SourceId).SourceRoot.ShouldBe("");
    }

    [Fact]
    public async Task ASourceFilterThatMatchesNothingDoesNotListASelectionAsAFolder()
    {
        await using var db = _harness.NewContext();

        var error = await Should.ThrowAsync<ScopeResolutionException>(
            () => new ScopeResolver(db).SourceIdsAsync([IndexingHarness.CorpusId], "shelf/a", Ct));

        error.Message.ShouldContain("only curated or uploaded documents");
        error.VisibleNames.ShouldBeEmpty();
    }
}
