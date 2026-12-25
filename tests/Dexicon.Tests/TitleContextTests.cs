using System.Diagnostics;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>What a template with <c>{title}</c> writes, and what a set without titles makes of it (D-60).</summary>
public sealed class TitledTemplateTests
{
    private static readonly ModelTemplates Titled =
        new("title: {title} | text: {text}", "task: search result | query: {text}", TemplateOrigin.BuiltIn);

    /// <summary>What the built-in entry was before it had a place for a title. Every set indexed until then holds it.</summary>
    private static readonly ModelTemplates Before =
        new("title: none | text: {text}", "task: search result | query: {text}", TemplateOrigin.BuiltIn);

    [Fact]
    public void ATitleGoesIntoTheDocumentTemplate() =>
        Titled.Apply(EmbedPurpose.Document, "body", "src/a.cs").ShouldBe("title: src/a.cs | text: body");

    [Fact]
    public void WithoutATitleTheWordNoneIsWritten() =>
        Titled.Apply(EmbedPurpose.Document, "body").ShouldBe(Before.Apply(EmbedPurpose.Document, "body"));

    [Fact]
    public void AQueryTakesNoTitle() =>
        Titled.Apply(EmbedPurpose.Query, "words", "src/a.cs").ShouldBe("task: search result | query: words");

    [Fact]
    public void APlaceholderInATitleOrInTheTextIsNotExpanded() =>
        Titled.Apply(EmbedPurpose.Document, "uses {title} and {text}", "notes/{text}.md")
            .ShouldBe("title: notes/{text}.md | text: uses {title} and {text}");

    [Fact]
    public void ASetWithoutTitlesKeepsTheTemplateAndTheFingerprintItHad()
    {
        // The fingerprint is part of every stored file's hash, so another value re-embeds every existing corpus.
        var off = Titled.WithTitles(false);

        off.Document.ShouldBe(Before.Document);
        off.Fingerprint.ShouldBe(Before.Fingerprint);
        Titled.WithTitles(true).Fingerprint.ShouldNotBe(Before.Fingerprint);
    }

    [Theory]
    [InlineData("embeddinggemma")]
    [InlineData("embeddinggemma-2")]
    public void TheBuiltInEntryWithTitlesOffIsTheOneExistingSetsWereEmbeddedWith(string model)
    {
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var builtIn = new ModelProfiles(null!, cache).Suggest(model).ShouldNotBeNull();

        builtIn.TakesTitle.ShouldBeTrue();
        builtIn.WithTitles(false).ShouldBe(Before);
    }

    [Fact]
    public void ATemplateWithNoPlaceForATitleIsTheSameEitherWay()
    {
        var plain = new ModelTemplates("search_document: {text}", "search_query: {text}", TemplateOrigin.BuiltIn);

        plain.WithTitles(true).ShouldBe(plain);
        plain.WithTitles(false).ShouldBe(plain);
        plain.Apply(EmbedPurpose.Document, "body", "src/a.cs").ShouldBe("search_document: body");
    }

    [Fact]
    public void ThePlaceForATitleIsNotAChangeOfFraming()
    {
        ModelFraming.Differs(Before.Document, Titled).ShouldBeFalse();
        ModelFraming.Differs("{text}", Titled).ShouldBeTrue();
    }
}

public sealed class DocumentTitleTests
{
    [Theory]
    [InlineData("src/Dexicon.Core/Search/SearchService.cs", "src/Dexicon.Core/Search/SearchService.cs")]
    [InlineData("README.md", "README.md")]
    [InlineData("shelf/Designing Things.pdf", "Designing Things")]
    [InlineData("Report v1.2.docx", "Report v1.2")]
    [InlineData("shelf.v2/book.epub", "book")]
    [InlineData("shelf/.pdf", ".pdf")]
    [InlineData("odd\nname.txt", "odd name.txt")]
    public void ADocumentIsTitledByItsNameAndAnyOtherFileByItsPath(string path, string title) =>
        DocumentTitle.For(path).ShouldBe(title);

    [Fact]
    public void ALongPathKeepsItsEnd()
    {
        var title = DocumentTitle.For(new string('d', 300) + "/file.cs");

        title.Length.ShouldBe(DocumentTitle.MaxLength);
        title.ShouldEndWith("/file.cs");
    }

    [Fact]
    public void ALongPathIsNotCutInsideACharacter()
    {
        // U+1F600 is two UTF-16 units; the cut at 200 from the end falls between them.
        var path = "a/" + "\U0001F600" + new string('d', DocumentTitle.MaxLength - 1);
        char.IsLowSurrogate(path[^DocumentTitle.MaxLength]).ShouldBeTrue();

        DocumentTitle.For(path).ShouldBe(new string('d', DocumentTitle.MaxLength - 1));
    }
}

/// <summary>The indexer's part: which text is embedded under which title, and which files a change re-embeds.</summary>
public sealed class TitleContextIndexingTests
{
    private static readonly ModelTemplates Titled =
        new("title: {title} | text: {text}", "task: search result | query: {text}", TemplateOrigin.BuiltIn);

    private static async Task<(IndexingHarness Harness, TitleRecorder Embedder)> StartAsync(
        SourceKind kind = SourceKind.Workspace, bool? titles = true, ModelTemplates? templates = null)
    {
        var harness = await IndexingHarness.StartAsync("notes");
        if (kind == SourceKind.GitHistory) Commit(harness.SourceDirectory);
        if (kind == SourceKind.Workspace)
        {
            Directory.CreateDirectory(Path.Combine(harness.SourceDirectory, "sub"));
            await harness.WriteFileAsync("sub/one.txt", IndexingHarness.Prose("first"));
        }

        await harness.SeedCorpusAsync(kind);
        await SetTitlesAsync(harness, titles);

        var embedder = new TitleRecorder();
        harness.Embedder = embedder;
        harness.Profiles.Templates = templates ?? Titled;
        return (harness, embedder);
    }

    private static async Task SetTitlesAsync(IndexingHarness harness, bool? titles)
    {
        await using var db = harness.NewContext();
        await db.ChunkSets.ExecuteUpdateAsync(u => u.SetProperty(s => s.TitleContext, titles));
    }

    private static void Commit(string repo)
    {
        foreach (var args in new string[][]
                 {
                     ["init", "--initial-branch=main"],
                     ["-c", "user.email=test@example.invalid", "-c", "user.name=Test", "-c", "commit.gpgsign=false",
                         "commit", "--allow-empty", "-m", "the first change"],
                 })
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = repo, UseShellExecute = false };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var git = Process.Start(info)!;
            git.WaitForExit();
            git.ExitCode.ShouldBe(0);
        }
    }

    [Fact]
    public async Task AFilesChunksAreEmbeddedUnderItsPath()
    {
        var (harness, embedder) = await StartAsync();
        await using var _ = harness;

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        embedder.Titles.ShouldNotBeEmpty();
        embedder.Titles.ShouldAllBe(t => t == "sub/one.txt");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task ASetWithTitlesOffOrMadeBeforeTheOptionEmbedsWithoutThem(bool? titles)
    {
        var (harness, embedder) = await StartAsync(titles: titles);
        await using var _ = harness;

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        embedder.Titles.ShouldNotBeEmpty();
        embedder.Titles.ShouldAllBe(t => t == null);
    }

    [Fact]
    public async Task AnUploadIsEmbeddedUnderItsTitle()
    {
        var (harness, embedder) = await StartAsync(SourceKind.Upload);
        await using var _ = harness;
        await using (var db = harness.NewContext())
        {
            var documents = harness.NewDocumentService(db);
            var stored = await documents.StoreAsync(
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(IndexingHarness.Prose("uploaded"))), "doc.txt",
                TestContext.Current.CancellationToken);
            await documents.AttachAsync(await db.Corpora.SingleAsync(TestContext.Current.CancellationToken), stored.Sha256,
                "doc.txt", TestContext.Current.CancellationToken);
        }

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        embedder.Titles.ShouldNotBeEmpty();
        embedder.Titles.ShouldAllBe(t => t == "doc.txt");
    }

    [Fact]
    public async Task ACommitHasNoTitleAndIsNotEmbeddedAgainWhenTitlesAreTurnedOn()
    {
        var (harness, embedder) = await StartAsync(SourceKind.GitHistory, titles: null);
        await using var _ = harness;
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        embedder.Titles.ShouldNotBeEmpty();
        embedder.Titles.Clear();
        await SetTitlesAsync(harness, true);

        var second = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        second.FilesSkipped.ShouldBe(1);
        embedder.Titles.ShouldBeEmpty();

        await harness.RunIndexAsync(JobKind.Full, cancel: TestContext.Current.CancellationToken);
        embedder.Titles.ShouldNotBeEmpty("a full pass embeds every commit");
        embedder.Titles.ShouldAllBe(t => t == null);
    }

    [Fact]
    public async Task ARefreshAfterTitlesAreTurnedOnEmbedsEveryFileAgainAndReportsNoChangeOfFraming()
    {
        var (harness, embedder) = await StartAsync(titles: null);
        await using var _ = harness;
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        embedder.Titles.Clear();

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        embedder.Titles.ShouldBeEmpty("nothing changed");

        await SetTitlesAsync(harness, true);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        embedder.Titles.ShouldNotBeEmpty();
        embedder.Titles.ShouldAllBe(t => t == "sub/one.txt");

        await using var db = harness.NewContext();
        (await db.ChunkSets.SingleAsync(TestContext.Current.CancellationToken)).FramingRecorded.ShouldBe("title: none | text: {text}");
        (await SystemEndpoints.ChangedFramingsAsync(
            db, harness.Profiles, [IndexingHarness.CorpusId], TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefreshAfterTitlesAreTurnedOnReadsNothingAgainForAModelThatTakesNone()
    {
        var (harness, embedder) = await StartAsync(titles: null,
            templates: new ModelTemplates("search_document: {text}", "search_query: {text}", TemplateOrigin.BuiltIn));
        await using var _ = harness;
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        embedder.Titles.Clear();
        await SetTitlesAsync(harness, true);

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        embedder.Titles.ShouldBeEmpty();
    }

    /// <summary>Keeps the title of every embed call but the model canary's.</summary>
    private sealed class TitleRecorder : IEmbeddingService
    {
        private readonly IndexingHarness.FixedEmbedder _inner = new();

        public List<string?> Titles { get; } = [];

        public Task<IReadOnlyList<float[]>> EmbedAsync(EmbeddingTarget target, EmbedPurpose purpose,
            IReadOnlyList<string> inputs, string? source = null, string? title = null, CancellationToken ct = default)
        {
            if (!IndexingHarness.IsCanary(inputs)) lock (Titles) Titles.Add(title);
            return _inner.EmbedAsync(target, purpose, inputs, source, title, ct);
        }

        public Task<int?> CountTokensAsync(EmbeddingTarget target, string text, CancellationToken ct = default) =>
            _inner.CountTokensAsync(target, text, ct);

        public Task<int> ProbeDimensionsAsync(EmbeddingTarget target, CancellationToken ct = default) =>
            _inner.ProbeDimensionsAsync(target, ct);

        public int KnownDimensions(EmbeddingTarget target) => _inner.KnownDimensions(target);
    }
}

/// <summary>What the setting is for a new corpus and a new set, and what changing it queues.</summary>
public sealed class TitleContextSettingTests : IAsyncLifetime
{
    private IndexingHarness _harness = null!;

    public async ValueTask InitializeAsync()
    {
        _harness = await IndexingHarness.StartAsync("notes");
        await _harness.SeedCorpusAsync(SourceKind.Workspace);
    }

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    private static RequestContext AsAdmin() => new()
    {
        Principal = new Principal("k", "admin", new HashSet<string>(StringComparer.Ordinal) { Scopes.Admin }),
    };

    private IndexJobQueue Queue(CatalogDbContext db) =>
        new(db, new WorkScheduler(_harness.Settings), NullLogger<IndexJobQueue>.Instance);

    private async Task StoreAsync(bool? titles)
    {
        await using var db = _harness.NewContext();
        await db.ChunkSets.ExecuteUpdateAsync(u => u.SetProperty(s => s.TitleContext, titles));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ANewCorpusHasTitlesOnUnlessTheRequestSaysOff(bool? sent, bool stored)
    {
        await using var db = _harness.NewContext();

        var made = await _harness.NewConfiguration(db).CreateCorpusAsync(
            new CreateCorpusRequest("papers", TitleContext: sent), TestContext.Current.CancellationToken);

        made.Value.ShouldNotBeNull().ChunkSets.ShouldHaveSingleItem().TitleContext.ShouldBe(stored);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(null, false, false)]
    [InlineData(false, true, true)]
    public async Task ANewSetTakesTheRequestThenTheDefaultSetThenOn(bool? inherited, bool? sent, bool expected)
    {
        await StoreAsync(inherited);
        await using var db = _harness.NewContext();

        var result = await ChunkSetEndpoints.CreateAsync(IndexingHarness.CorpusId,
            new CreateChunkSetRequest("second", TitleContext: sent), AsAdmin(), new ScopeResolver(db), db, _harness.Vectors,
            _harness.Embedder, Queue(db), _harness.Settings, TestContext.Current.CancellationToken);

        result.ShouldBeOfType<Accepted<ChunkSetCreated>>().Value.ShouldNotBeNull().ChunkSet.TitleContext.ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(null, false, false)]
    [InlineData(true, true, false)]
    [InlineData(null, null, false)]
    public async Task ARefreshIsQueuedWhenTitlesAreTurnedOnOrOff(bool? stored, bool? sent, bool queued)
    {
        await StoreAsync(stored);
        await using var db = _harness.NewContext();

        var result = await ChunkSetEndpoints.UpdateAsync(IndexingHarness.CorpusId, "default",
            new UpdateChunkSetRequest(TitleContext: sent), AsAdmin(), new ScopeResolver(db), db, Queue(db), TestContext.Current.CancellationToken);

        var updated = result.ShouldBeOfType<Ok<ChunkSetUpdated>>().Value.ShouldNotBeNull();
        updated.ChunkSet.TitleContext.ShouldBe(sent ?? stored);
        (updated.RechunkJob?.Kind).ShouldBe(queued ? "refresh" : null);
    }
}
