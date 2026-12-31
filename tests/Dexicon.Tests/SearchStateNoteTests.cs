using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dexicon.Tests;

/// <summary>
/// A search over a corpus whose last pass could not read all of its source still answers, and says so.
/// Said in the result's note, with the date of the last pass that completed, because the results themselves
/// look the same as current ones.
/// </summary>
public sealed class SearchStateNoteTests : IAsyncLifetime
{
    private IndexingHarness _harness = null!;

    public async ValueTask InitializeAsync()
    {
        _harness = await IndexingHarness.StartAsync("notes");
        await _harness.SeedCorpusAsync(SourceKind.Workspace);
        await _harness.WriteFileAsync("plain.md", "one\n\ntwo\n\nthree");
        await _harness.RunIndexAsync();
    }

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    private async Task SetStateAsync(CorpusState state, DateTime? lastIndexed)
    {
        await using var db = _harness.NewContext();
        await db.ChunkSets.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, state).SetProperty(s => s.LastIndexedUtc, lastIndexed));
    }

    private async Task<string?> NoteAsync()
    {
        await using var db = _harness.NewContext();
        var search = new SearchService(new ScopeResolver(db), new NoHits(_harness.Vectors), _harness.Embedder, _harness.Profiles,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<SearchService>.Instance);
        var principal = new Principal("k", "agent", new HashSet<string>(StringComparer.Ordinal) { Scopes.Search });

        var result = await search.SearchAsync(
            principal, new SearchRequest { Query = "one", Mode = SearchMode.Keyword }, TestContext.Current.CancellationToken);
        return result.Note;
    }

    [Fact]
    public async Task ACorpusThatReadItsSourceHasNoNote()
    {
        await SetStateAsync(CorpusState.Ready, new DateTime(2026, 11, 1, 9, 30, 0, DateTimeKind.Utc));

        (await NoteAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task AnUnavailableCorpusSaysSoWithTheDateOfItsLastIndex()
    {
        await SetStateAsync(CorpusState.Unavailable, new DateTime(2026, 10, 12, 9, 30, 0, DateTimeKind.Utc));

        var note = await NoteAsync();

        note.ShouldNotBeNull();
        note.ShouldContain("could not read all of its source on its last pass");
        note.ShouldContain("(last indexed 2026-10-12 09:30Z)");
        note.ShouldContain("'");
    }

    [Fact]
    public async Task AnUnavailableCorpusNeverIndexedSaysNever()
    {
        await SetStateAsync(CorpusState.Unavailable, lastIndexed: null);

        (await NoteAsync()).ShouldNotBeNull().ShouldContain("(last indexed never)");
    }

    [Fact]
    public async Task ADegradedCorpusSaysFilesAreMissing()
    {
        await SetStateAsync(CorpusState.Degraded, new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc));

        var note = await NoteAsync();

        note.ShouldNotBeNull();
        note.ShouldContain("had files that failed to embed on its last pass");
        note.ShouldContain("(last indexed 2026-11-02 08:00Z)");
        note.ShouldNotContain("could not read all of its source");
    }

    // ---- while a job works on the corpus ----------------------------------------------

    private async Task QueueAJobAsync(int filesDone = 0)
    {
        await using var db = _harness.NewContext();
        db.Jobs.Add(new IndexJob
        {
            Id = "job-live",
            CorpusId = IndexingHarness.CorpusId,
            FilesDone = filesDone,
            Kind = JobKind.Refresh,
            State = JobState.Queued,
            QueuedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task SetCoverageAsync(DateTime? covered, DateTime? lastIndexed)
    {
        await using var db = _harness.NewContext();
        await db.ChunkSets.ExecuteUpdateAsync(u => u
            .SetProperty(s => s.SourcesCoveredUtc, covered).SetProperty(s => s.LastIndexedUtc, lastIndexed));
    }

    [Fact]
    public async Task ARefreshWithNothingToIndexHasNoNote()
    {
        await QueueAJobAsync();

        (await NoteAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task ASetNoPassHasFinishedSaysTheResultsAreIncomplete()
    {
        await SetCoverageAsync(covered: null, lastIndexed: null);
        await QueueAJobAsync();

        (await NoteAsync()).ShouldNotBeNull().ShouldContain("is still indexing; results are incomplete.");
    }

    [Fact]
    public async Task ASetLastIndexedByAnEarlierVersionCountsAsIndexed()
    {
        await SetCoverageAsync(covered: null, lastIndexed: DateTime.UtcNow.AddDays(1));
        await QueueAJobAsync();

        (await NoteAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task ASourceAddedSinceTheLastPassMakesTheResultsIncomplete()
    {
        await using (var db = _harness.NewContext())
            await db.Sources.ExecuteUpdateAsync(
                u => u.SetProperty(s => s.CreatedUtc, DateTime.UtcNow.AddMinutes(1)), TestContext.Current.CancellationToken);
        await QueueAJobAsync();

        (await NoteAsync()).ShouldNotBeNull().ShouldContain("is still indexing; results are incomplete.");
    }

    private const string Refreshing = "is being refreshed; files it has not finished indexing can be missing from these results.";

    [Fact]
    public async Task ARefreshThatHasIndexedAFileSaysOthersCanBeMissing()
    {
        await QueueAJobAsync(filesDone: 1);

        var note = (await NoteAsync()).ShouldNotBeNull();

        note.ShouldContain(Refreshing);
        note.ShouldNotContain("results are incomplete");
    }

    [Fact]
    public async Task ARefreshOnItsFirstChangedFileSaysOthersCanBeMissing()
    {
        await using (var db = _harness.NewContext())
            await db.FileChunkStates.ExecuteUpdateAsync(
                u => u.SetProperty(f => f.Status, FileStatus.Pending), TestContext.Current.CancellationToken);
        await QueueAJobAsync();

        (await NoteAsync()).ShouldNotBeNull().ShouldContain(Refreshing);
    }

    [Fact]
    public async Task ARefreshDoesNotHideThatTheLastPassCouldNotReadTheSource()
    {
        await SetStateAsync(CorpusState.Unavailable, new DateTime(2026, 10, 12, 9, 30, 0, DateTimeKind.Utc));
        await QueueAJobAsync();

        (await NoteAsync()).ShouldNotBeNull().ShouldContain("could not read all of its source on its last pass");
    }

    [Fact]
    public async Task ARefreshDoesNotHideThatFilesFailedToEmbed()
    {
        await SetStateAsync(CorpusState.Degraded, new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc));
        await QueueAJobAsync();

        (await NoteAsync()).ShouldNotBeNull().ShouldContain("had files that failed to embed on its last pass");
    }

    [Fact]
    public async Task FilesThatFailedToEmbedAreNamedWhileThePassRunsAgain()
    {
        await SetStateAsync(CorpusState.Degraded, lastIndexed: null);
        await SetCoverageAsync(covered: null, lastIndexed: null);
        await QueueAJobAsync();

        var note = (await NoteAsync()).ShouldNotBeNull();

        note.ShouldContain("results are incomplete");
        note.ShouldContain("had files that failed to embed on its last pass");
    }

    [Fact]
    public async Task ASourceThatWasNeverReadIsNamedWhileThePassRunsAgain()
    {
        await SetStateAsync(CorpusState.Unavailable, lastIndexed: null);
        await SetCoverageAsync(covered: null, lastIndexed: null);
        await QueueAJobAsync();

        var note = (await NoteAsync()).ShouldNotBeNull();

        note.ShouldContain("results are incomplete");
        note.ShouldContain("could not read all of its source on its last pass");
    }

    /// <summary>The harness's store answers no query. This one answers every query with no hits, so the note is what is read.</summary>
    private sealed class NoHits(IVectorStore inner) : IVectorStore
    {
        public string CollectionNameFor(EmbeddingTarget target, int dimensions) => inner.CollectionNameFor(target, dimensions);
        public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpsertAsync(string collection, IReadOnlyList<Chunk> chunks, IReadOnlyList<float[]> vectors, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteFileChunksAsync(string collection, string chunkSetId, string sourceId, string filePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteChunkSetAsync(string collection, string chunkSetId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteOtherSourcesAsync(string collection, string chunkSetId, IReadOnlyCollection<string> sourceIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int>?> CountByFileAsync(string collection, string chunkSetId, string sourceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> PurgeUnsetChunksAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<long> BackfillPathPrefixesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<long> BackfillSparseWeightingAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteCorpusAsync(string collection, string corpusId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SearchHit>> GetFileChunksAsync(string collection, string chunkSetId, string filePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SearchHit>> SimilarAsync(SearchQuery query, SearchHit passage, CancellationToken ct = default) =>
            inner.SimilarAsync(query, passage, ct);
        public Task<SearchResponse> SearchAsync(SearchQuery query, float[]? denseVector, SparseVector sparse, CancellationToken ct = default) =>
            Task.FromResult(new SearchResponse { Hits = [] });
        public Task<(long Points, int Dimensions)> GetStatsAsync(string collection, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> PingAsync(CancellationToken ct = default) => Task.FromResult(true);
    }
}
