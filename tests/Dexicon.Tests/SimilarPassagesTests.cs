using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Search;
using Dexicon.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dexicon.Tests;

/// <summary>The passages closest to one passage of an indexed file.</summary>
public sealed class SimilarPassagesTests : IAsyncLifetime
{
    private IndexingHarness _harness = null!;
    private SearchQuery? _asked;

    public async ValueTask InitializeAsync()
    {
        _harness = await IndexingHarness.StartAsync("similar");
        await _harness.SeedCorpusAsync(SourceKind.Workspace);
        await _harness.WriteFileAsync("runbook.md", "Restore the previous image and start the service.");
        await _harness.WriteFileAsync("runbook-copy.md", "Restore the previous image and start the service.");
        await _harness.WriteFileAsync("rollback.md", "Go back to the image that last worked.");
        await _harness.WriteFileAsync("recipes.md", "Fold the egg whites in last.");
        await _harness.RunIndexAsync();

        // Every chunk but those of the passage's own file, the closest first in the order named here.
        _harness.Vectors.OnSimilar = (query, _) =>
        {
            _asked = query;
            return
            [
                Scored("recipes.md", 0.20f),
                Scored("runbook-copy.md", 1.0f),
                Scored("rollback.md", 0.80f),
            ];
        };
    }

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    private SearchHit Scored(string file, float score)
    {
        var chunk = _harness.Vectors.GetFileChunksAsync(IndexingHarness.Collection, "set-1", file)
            .GetAwaiter().GetResult()[0];
        return new SearchHit
        {
            CorpusId = chunk.CorpusId,
            ChunkSetId = chunk.ChunkSetId,
            SourceId = chunk.SourceId,
            FilePath = chunk.FilePath,
            StartLine = chunk.StartLine,
            EndLine = chunk.EndLine,
            ChunkIndex = chunk.ChunkIndex,
            Content = chunk.Content,
            Score = score,
        };
    }

    private static Principal Reader { get; } =
        new("k", "agent", new HashSet<string>(StringComparer.Ordinal) { Scopes.Search, Scopes.Admin });

    private async Task<SimilarResult> SimilarAsync(SimilarRequest request, Principal? principal = null)
    {
        await using var db = _harness.NewContext();
        var search = new SearchService(new ScopeResolver(db), _harness.Vectors, _harness.Embedder, _harness.Profiles,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<SearchService>.Instance);
        return await search.SimilarAsync(principal ?? Reader, request, TestContext.Current.CancellationToken);
    }

    private static SimilarRequest OfRunbook => new() { Corpus = "notes", FilePath = "runbook.md", Line = 1 };

    [Fact]
    public async Task TheClosestPassagesOfOtherFilesComeBackClosestFirst()
    {
        var result = await SimilarAsync(OfRunbook);

        result.Passage.FilePath.ShouldBe("runbook.md");
        result.Hits.Select(h => h.FilePath).ShouldBe(["rollback.md", "recipes.md"]);
        result.Hits[0].CorpusName.ShouldBe("notes");
    }

    [Fact]
    public async Task ACopyOfThePassageIsListedOnItAndTakesNoPlace()
    {
        var result = await SimilarAsync(OfRunbook with { Limit = 1 });

        result.Passage.SameTextAt.ShouldNotBeNull().Select(c => c.FilePath).ShouldBe(["runbook-copy.md"]);
        result.Hits.Select(h => h.FilePath).ShouldBe(["rollback.md"]);
    }

    [Fact]
    public async Task TheStoreIsAskedWithinThePassagesSetForMoreThanTheLimit()
    {
        await SimilarAsync(OfRunbook with { Limit = 3 });

        var asked = _asked.ShouldNotBeNull();
        asked.CollectionName.ShouldBe(IndexingHarness.Collection);
        asked.ChunkSetIds.ShouldBe(["set-1"]);
        asked.CorpusIds.ShouldBe([IndexingHarness.CorpusId]);
        asked.Limit.ShouldBe(120);
    }

    [Fact]
    public async Task AChunkIndexNamesThePassage()
    {
        var result = await SimilarAsync(OfRunbook with { Line = null, ChunkIndex = 0 });

        result.Passage.ChunkIndex.ShouldBe(0);
    }

    [Theory]
    [InlineData("runbook.md", 900)]
    [InlineData("missing.md", 1)]
    public async Task APlaceWithNoPassageIsRefused(string file, int line)
    {
        await Should.ThrowAsync<PassageNotFoundException>(() => SimilarAsync(OfRunbook with { FilePath = file, Line = line }));
    }

    [Fact]
    public async Task AKeyThatCannotReachTheCorpusIsRefused()
    {
        var stranger = new Principal("none", "stranger", new HashSet<string>(StringComparer.Ordinal) { Scopes.Search });

        await Should.ThrowAsync<ScopeResolutionException>(() => SimilarAsync(OfRunbook, stranger));
    }

    [Fact]
    public async Task ACorpusOnAnotherEmbeddingModelIsNotSearchedAndTheNoteSaysSo()
    {
        await using (var db = _harness.NewContext())
        {
            var set = await db.ChunkSets.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            var other = new Corpus { Id = "other", Name = "papers", State = CorpusState.Ready, CreatedUtc = DateTime.UtcNow };
            other.ChunkSets.Add(new ChunkSet
            {
                Id = "set-other",
                CorpusId = other.Id,
                Name = "default",
                EmbeddingModel = "another-model",
                EmbeddingDimensions = 384,
                CollectionName = "another-collection",
                ChunkSize = set.ChunkSize,
                ChunkOverlap = set.ChunkOverlap,
                BoundaryMode = set.BoundaryMode,
                IsDefault = true,
                State = CorpusState.Ready,
                CreatedUtc = DateTime.UtcNow,
            });
            db.Corpora.Add(other);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await SimilarAsync(OfRunbook);

        _asked.ShouldNotBeNull().CorpusIds.ShouldBe([IndexingHarness.CorpusId]);
        result.Note.ShouldNotBeNull().ShouldContain("use another embedding model: papers.");
    }

    [Fact]
    public async Task TheAgentToolNamesThePassageItsCopiesAndEachSimilarity()
    {
        var text = DexiconTools.Render(await SimilarAsync(OfRunbook));

        text.ShouldStartWith("2 passages of other files similar to runbook.md:1 (corpus: notes)\n");
        text.ShouldContain("Same text also in: runbook-copy.md:1");
        text.ShouldContain("1. rollback.md:1  · similarity 0.80\n   Go back to the image that last worked.");
    }
}
