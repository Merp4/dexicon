using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Documents;
using Dexicon.Core.Search;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dexicon.Tests;

/// <summary>
/// A search over two chunk sets of one corpus, such as <c>notes</c> and <c>notes:alt-1</c>, which the corpus picker
/// offers side by side. Each hit is named for the set it came from, and its neighbours are read from that set.
/// </summary>
public sealed class TwoSetsOfOneCorpusSearchTests : IAsyncLifetime
{
    private static readonly Principal Reader = new("k", "agent", new HashSet<string>(StringComparer.Ordinal) { Scopes.Search });
    private static readonly string[] BothSets = ["notes", "notes:alt-1"];

    private IndexingHarness _harness = null!;

    public async ValueTask InitializeAsync()
    {
        _harness = await IndexingHarness.StartAsync("notes");
        await _harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await _harness.Vectors.UpsertAsync(IndexingHarness.Collection,
            [Stored("set-1", 0), Stored("set-1", 1), Stored("set-2", 0), Stored("set-2", 1)], [], TestContext.Current.CancellationToken);
        _harness.Vectors.OnSearch = q => new SearchResponse { Hits = [Found("set-1", 0.9f), Found("set-2", 0.8f)], Mode = q.Mode };
    }

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    [Fact]
    public async Task EachHitIsNamedForTheSetItCameFrom()
    {
        await using var db = _harness.NewContext();

        var result = await NewSearch(db).SearchAsync(Reader, new SearchRequest { Query = "text", Corpus = BothSets, DistinctTitles = false },
            TestContext.Current.CancellationToken);

        result.Hits.Select(h => h.CorpusName).ShouldBe(BothSets);
        result.Scope.Select(s => s.Name).ShouldBe(BothSets);
    }

    [Fact]
    public async Task ContextReadsTheNeighboursOfAHitFromItsOwnSet()
    {
        await using var db = _harness.NewContext();
        var context = new ContextService(NewSearch(db), new ScopeResolver(db), _harness.Vectors, new DocumentReader(db));

        var result = await context.BuildAsync(Reader,
            new ContextRequest { Query = "text", Corpus = BothSets, Neighbours = 1 }, TestContext.Current.CancellationToken);

        result.Context.ShouldContain("set-1 chunk 1");
        result.Context.ShouldContain("set-2 chunk 1");
    }

    [Fact]
    public async Task ContextReadsOneFileFoundInBothSetsFromEach()
    {
        const string shared = "shared.md";
        await _harness.Vectors.UpsertAsync(IndexingHarness.Collection,
            [Stored("set-1", 0, shared), Stored("set-1", 1, shared), Stored("set-2", 0, shared), Stored("set-2", 1, shared)], [],
            TestContext.Current.CancellationToken);
        _harness.Vectors.OnSearch = q => new SearchResponse
        {
            Hits = [Found("set-1", 0.9f, shared), Found("set-2", 0.8f, shared)],
            Mode = q.Mode,
        };
        await using var db = _harness.NewContext();
        var context = new ContextService(NewSearch(db), new ScopeResolver(db), _harness.Vectors, new DocumentReader(db));

        var result = await context.BuildAsync(Reader,
            new ContextRequest { Query = "text", Corpus = BothSets, Neighbours = 1, DistinctTitles = false }, TestContext.Current.CancellationToken);

        result.Context.ShouldContain("set-1 chunk 1");
        result.Context.ShouldContain("set-2 chunk 1");
    }

    private SearchService NewSearch(CatalogDbContext db) =>
        new(new ScopeResolver(db), _harness.Vectors, _harness.Embedder, _harness.Profiles,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<SearchService>.Instance);

    // A file of its own per set: the same document found in both sets is one result.
    private static string PathIn(string set) => $"{set}.md";

    private static Chunk Stored(string set, int index, string? path = null) => new()
    {
        CorpusId = IndexingHarness.CorpusId,
        ChunkSetId = set,
        SourceId = IndexingHarness.SourceId,
        FilePath = path ?? PathIn(set),
        FileHash = "h",
        ChunkIndex = index,
        StartLine = index + 1,
        EndLine = index + 1,
        Content = $"{set} chunk {index}",
    };

    private static SearchHit Found(string set, float score, string? path = null) => new()
    {
        CorpusId = IndexingHarness.CorpusId,
        ChunkSetId = set,
        SourceId = IndexingHarness.SourceId,
        FilePath = path ?? PathIn(set),
        ChunkIndex = 0,
        StartLine = 1,
        EndLine = 1,
        Content = $"{set} chunk 0",
        Score = score,
    };
}
