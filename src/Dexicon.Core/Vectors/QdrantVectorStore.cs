using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Configuration;
using Dexicon.Core.Embedding;
using Dexicon.Core.Search;
using Google.Protobuf.Collections;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using GrpcStatusCode = Grpc.Core.StatusCode;
using QdrantVectors = Qdrant.Client.Grpc.Vectors;
using RpcException = Grpc.Core.RpcException;
using SearchResponse = Dexicon.Core.Search.SearchResponse;
// Qdrant's generated gRPC types collide by name with ours. Alias rather than
// fully-qualify at every use site, so the domain names stay readable.
using SparseVector = Dexicon.Core.Search.SparseVector;

namespace Dexicon.Core.Vectors;

public interface IVectorStore
{
    /// <summary>
    /// The collection a target's vectors live in. Encodes provider, model AND
    /// dimensionality, so a mismatch is structurally impossible rather than merely
    /// checked: a set pinned to a model can only ever address that model's collection.
    /// </summary>
    string CollectionNameFor(EmbeddingTarget target, int dimensions);
    Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct = default);
    Task UpsertAsync(string collection, IReadOnlyList<Chunk> chunks, IReadOnlyList<float[]> vectors, CancellationToken ct = default);
    /// <summary>
    /// Drop one file's chunks, within one source.
    ///
    /// <paramref name="sourceId"/> is not optional and not decoration. A chunk's
    /// file_path is relative to its source root, not to the corpus: a corpus with sources
    /// `AI/` and `Philosophy/` that both contain "Installation Guide.pdf" writes two sets of
    /// chunks with the same file_path and the same chunk_set_id. Deleting on that pair
    /// alone removes both, and an incremental refresh only rewrites the one whose file
    /// changed. The other silently disappears from the index until a full reindex.
    /// </summary>
    Task DeleteFileChunksAsync(string collection, string chunkSetId, string sourceId, string filePath,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes the points of one chunk set whose source is none of <paramref name="sourceIds"/>: what a pass that
    /// was running while a source was removed wrote for it. A point with no source_id is left.
    /// </summary>
    Task DeleteOtherSourcesAsync(string collection, string chunkSetId, IReadOnlyCollection<string> sourceIds,
        CancellationToken ct = default);

    /// <summary>Drop one chunk set's vectors, leaving the rest of the corpus alone.</summary>
    Task DeleteChunkSetAsync(string collection, string chunkSetId, CancellationToken ct = default);

    /// <summary>
    /// How many points each of one source's files holds in one set, in a single call.
    ///
    /// The catalogue's <c>ChunkCount</c> and this are two records of the same fact,
    /// written at different moments, and nothing else compares them. A file absent from
    /// the result holds no points.
    /// </summary>
    /// <returns>
    /// Null when the answer would be incomplete, which is NOT the same as empty: a
    /// truncated result makes every file beyond the cutoff look like it holds nothing,
    /// and a caller acting on that would re-embed a whole corpus.
    /// </returns>
    Task<IReadOnlyDictionary<string, int>?> CountByFileAsync(string collection, string chunkSetId,
        string sourceId, CancellationToken ct = default);

    /// <summary>
    /// Delete points written before chunk sets existed, which carry no chunk_set_id and
    /// therefore match no query. Returns how many collections were touched.
    /// </summary>
    Task<int> PurgeUnsetChunksAsync(CancellationToken ct = default);

    /// <summary>
    /// Give every chunk written before <c>path_prefixes</c> existed its value, in place: only that field is
    /// written, so no vector is read or embedded again. Safe to run again and with a pass indexing, because it
    /// selects the chunks that still have none and a chunk written now carries its own. Returns how many points
    /// it updated; throws when a collection's index on the field cannot be created or Qdrant refuses a write, so
    /// that a caller can try again (a point that a pass deleted since the scroll answers NotFound for its whole
    /// batch, and the next run no longer lists it).
    /// </summary>
    Task<long> BackfillPathPrefixesAsync(CancellationToken ct = default);

    /// <summary>
    /// Saturate the sparse vector of every chunk written before <c>sparse_weighting</c> existed, and mark it, in place:
    /// only the sparse vector and the marker are written, so no dense vector is read or embedded again. Both writes of a
    /// page are conditional on the marker still being absent, so a chunk that the indexer wrote since the scroll is left
    /// as it is. A chunk whose sparse values are not all whole numbers was saturated by an earlier run that stopped
    /// between its two writes, and is only marked. When Qdrant answers NotFound for a page because the indexer deleted
    /// one of its points since the scroll, the page's ids are read back and the page is sent again for the points that
    /// remain, with the same values, up to three sends in all. Returns how many points it selected and wrote, not counting
    /// one that was deleted in between; throws when a collection's index on the field cannot be created or Qdrant refuses
    /// a write, so that a caller can try again.
    /// </summary>
    Task<long> BackfillSparseWeightingAsync(CancellationToken ct = default);
    Task DeleteCorpusAsync(string collection, string corpusId, CancellationToken ct = default);

    /// <summary>
    /// Every chunk of one file, in file order. A FILTER, not a search: reconstructing a
    /// file is a lookup, and letting relevance decide which parts of it come back returns
    /// a plausible-looking file with holes in it.
    ///
    /// Returns the whole file even when the caller wants a window of it. A range condition
    /// on start_line would narrow the scroll, but it needs a payload index to be worth
    /// anything, and one file's chunks are bounded and partition-local already. Worth
    /// revisiting if a profile ever says so; not worth guessing at now.
    /// </summary>
    Task<IReadOnlyList<SearchHit>> GetFileChunksAsync(string collection, string chunkSetId, string filePath,
        CancellationToken ct = default);
    Task<SearchResponse> SearchAsync(SearchQuery query, float[]? denseVector, SparseVector sparse, CancellationToken ct = default);

    /// <summary>
    /// The chunks whose dense vectors are closest to that of <paramref name="passage"/>, within the filter of
    /// <paramref name="query"/> and outside the passage's own file, the closest first. Scored by cosine similarity.
    /// Nothing is embedded.
    /// </summary>
    Task<IReadOnlyList<SearchHit>> SimilarAsync(SearchQuery query, SearchHit passage, CancellationToken ct = default);
    Task<(long Points, int Dimensions)> GetStatsAsync(string collection, CancellationToken ct = default);
    Task<bool> PingAsync(CancellationToken ct = default);
}

public sealed class QdrantVectorStore : IVectorStore, IDisposable
{
    public const string DenseVector = "dense";
    public const string SparseVectorName = "sparse";

    /// <summary>
    /// The payload field that records how a chunk's sparse vector was weighted, a keyword index on one string. A chunk
    /// without it holds raw term counts.
    /// </summary>
    public const string SparseWeightingField = "sparse_weighting";

    /// <summary>The value of <see cref="SparseWeightingField"/>: counts saturated by <see cref="SparseEncoder.Saturate"/>.</summary>
    public const string SparseWeightingSaturated = "saturated";

    private readonly QdrantClient _client;
    // Null under a client the caller made, which the caller's side disposes of.
    private readonly QdrantChannel? _channel;
    private readonly ILogger<QdrantVectorStore> _log;
    // Concurrent, not a HashSet: the fast path below reads this without taking the lock
    // the slow path writes under. That was safe while one job indexed at a time and is
    // not now several do — a read racing an Add is undefined, not merely stale.
    private readonly ConcurrentDictionary<string, byte> _ensured = new(StringComparer.Ordinal);
    // A collection whose payload index creation failed is not in `_ensured`; this holds the time before
    // which it is not tried again, so a persistent failure costs one attempt a minute and not one per call.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _indexRetryAt = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private readonly TimeProvider _time;

    /// <summary>How long after a failed payload index creation the collection's indexes are tried again.</summary>
    internal static readonly TimeSpan IndexRetryDelay = TimeSpan.FromMinutes(1);

    public QdrantVectorStore(IOptions<DexiconOptions> options, ILogger<QdrantVectorStore> log)
    {
        _log = log;
        _time = TimeProvider.System;
        var uri = new Uri(options.Value.Qdrant.Endpoint);
        var address = new UriBuilder(uri.Scheme == "https" ? "https" : "http", uri.Host,
            uri.Port > 0 ? uri.Port : 6334).Uri;
        // Built here rather than by QdrantClient, so that the interceptor can wrap the channel's calls.
        _channel = QdrantChannel.ForAddress(address, new ClientConfiguration { ApiKey = options.Value.Qdrant.ApiKey });
        _client = new QdrantClient(new QdrantGrpcClient(
            _channel.CreateCallInvoker().Intercept(new QdrantCancellationInterceptor())));
    }

    /// <summary>
    /// The store over a client the caller made, so that a test can put a fake gRPC invoker under it, and
    /// over a clock the test can move.
    /// </summary>
    internal QdrantVectorStore(QdrantClient client, ILogger<QdrantVectorStore> log, TimeProvider? time = null)
    {
        _client = client;
        _log = log;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// <c>dexicon__{provider}__{model}__{dims}</c>. Encoding the model and dimensionality in the name
    /// makes a mismatch structurally impossible: a corpus pinned to a model can only ever
    /// address that model's collection. See docs/03-data-model.md.
    /// </summary>
    public void Dispose()
    {
        _client.Dispose();
        _channel?.Dispose();
        _ensureLock.Dispose();
    }

    public string CollectionNameFor(EmbeddingTarget target, int dimensions) =>
        // The provider is in the name because two providers can serve a model of the same
        // name, and those are different vectors. Leaving it out would have let an OpenAI
        // set and a local set share a collection, each writing into the other's space.
        //
        // CanonicalModel, not Model: Ollama lists `embeddinggemma:latest` and a config file
        // says `embeddinggemma`. Slugged raw those became `embeddinggemma-latest__768` and
        // `embeddinggemma__768`: two collections for one model, holding vectors from the
        // same vector space, neither aware of the other. A corpus created from the UI's
        // model picker (which offers the provider's tagged names) would not share a
        // collection with one created from the configured default. This Qdrant has both,
        // left over from before it was noticed.
        //
        // A chunk set stores its collection name, so existing sets keep the name they were
        // built with and nothing moves underneath them; only new sets are affected.
        $"dexicon__{Slug(target.Provider)}__{Slug(target.CanonicalModel)}__{dimensions}";

    private static string Slug(string value)
    {
        var chars = new StringBuilder(value.Length);
        foreach (var ch in value.ToLowerInvariant())
            chars.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return string.Join('-', chars.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try { await _client.ListCollectionsAsync(ct); return true; }
        catch (Exception ex) { _log.LogWarning(ex, "Qdrant ping failed"); return false; }
    }

    public async Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct = default)
    {
        if (_ensured.ContainsKey(collection)) return;
        if (IndexRetryPending(collection)) return;

        // One creator at a time, because two jobs starting together on a corpus's first
        // index would otherwise both find the collection absent and both create it.
        await _ensureLock.WaitAsync(ct);
        try
        {
            if (_ensured.ContainsKey(collection)) return;
            // The collection exists and the caller before this one has just failed to index it.
            if (IndexRetryPending(collection)) return;

            if (!await _client.CollectionExistsAsync(collection, ct))
            {
                await _client.CreateCollectionAsync(
                    collection,
                    vectorsConfig: new VectorParamsMap
                    {
                        Map = { [DenseVector] = new VectorParams { Size = (ulong)dimensions, Distance = Distance.Cosine } }
                    },
                    sparseVectorsConfig: new SparseVectorConfig
                    {
                        // Qdrant applies the IDF component, so we push term frequencies
                        // (saturated for a document, raw for a query) and never maintain
                        // corpus statistics ourselves.
                        Map = { [SparseVectorName] = new SparseVectorParams { Modifier = Modifier.Idf } }
                    },
                    // m=0 disables the global HNSW graph; payload_m builds one per corpus.
                    // A query without a corpus filter therefore has no index to traverse.
                    hnswConfig: new HnswConfigDiff { M = 0, PayloadM = 16 },
                    cancellationToken: ct);

                _log.LogInformation("Created collection {Collection} ({Dimensions}d, m=0 payload_m=16)",
                    collection, dimensions);
            }

            var created = true;
            created &= await EnsureIndexAsync(collection, "corpus_id", PayloadSchemaType.Keyword,
                new PayloadIndexParams { KeywordIndexParams = new KeywordIndexParams { IsTenant = true } }, ct);
            created &= await EnsureIndexAsync(collection, "kind", PayloadSchemaType.Keyword, null, ct);
            created &= await EnsureIndexAsync(collection, "file_path", PayloadSchemaType.Keyword, null, ct);
            // The folders above each chunk's path: what a path filter matches by equality.
            created &= await EnsureIndexAsync(collection, PathPrefixes.Field, PayloadSchemaType.Keyword, null, ct);
            created &= await EnsureIndexAsync(collection, "language", PayloadSchemaType.Keyword, null, ct);
            // How a chunk's sparse vector was weighted: the start-up backfill selects on its absence.
            created &= await EnsureIndexAsync(collection, SparseWeightingField, PayloadSchemaType.Keyword, null, ct);
            created &= await EnsureIndexAsync(collection, "symbols", PayloadSchemaType.Keyword, null, ct);
            created &= await EnsureIndexAsync(collection, "section", PayloadSchemaType.Keyword, null, ct);
            created &= await EnsureIndexAsync(collection, "source_id", PayloadSchemaType.Keyword, null, ct);
            // Every per-file operation filters on this - delete, file lookup, and the
            // per-file counts below - and it was the one term in those filters without
            // an index, so each of them narrowed on source_id and then walked the rest.
            created &= await EnsureIndexAsync(collection, "chunk_set_id", PayloadSchemaType.Keyword, null, ct);

            if (created)
            {
                _ensured[collection] = 0;
                _indexRetryAt.TryRemove(collection, out _);
            }
            else
            {
                // The collection works without the missing index (a filter on the field scans instead), so
                // the caller goes on. It is not remembered as set up: the next call after the delay tries
                // the indexes again, and does not wait for a restart to do it.
                _indexRetryAt[collection] = _time.GetUtcNow() + IndexRetryDelay;
            }
        }
        finally { _ensureLock.Release(); }
    }

    /// <summary>True while a failed payload index creation on this collection is waiting out its delay.</summary>
    private bool IndexRetryPending(string collection) =>
        _indexRetryAt.TryGetValue(collection, out var at) && _time.GetUtcNow() < at;

    /// <summary>
    /// Create one payload index. Qdrant answers creating an index that is already there with success
    /// (measured on v1.20.1, including for a changed schema), so a failure here is a real one: Qdrant
    /// unreachable, a timeout, a refusal. It is logged as a warning and returned, not thrown.
    /// </summary>
    private async Task<bool> EnsureIndexAsync(string collection, string field, PayloadSchemaType type,
        PayloadIndexParams? indexParams, CancellationToken ct)
    {
        try
        {
            await _client.CreatePayloadIndexAsync(collection, field, type, indexParams, cancellationToken: ct);
            return true;
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // By the token and not by the type: a call can fail with another exception as its caller
            // cancels it, and that is not an index that could not be created.
            throw new OperationCanceledException("Payload index creation was cancelled.", ex, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "Payload index {Field} on {Collection} was not created. Searches that filter on it return the same results, " +
                "more slowly; creation is tried again after {Delay}",
                field, collection, IndexRetryDelay);
            return false;
        }
    }

    public async Task UpsertAsync(string collection, IReadOnlyList<Chunk> chunks,
        IReadOnlyList<float[]> vectors, CancellationToken ct = default)
    {
        if (chunks.Count == 0) return;
        if (chunks.Count != vectors.Count)
            throw new ArgumentException($"chunk/vector count mismatch: {chunks.Count} vs {vectors.Count}");

        var points = new List<PointStruct>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            var sparse = SparseEncoder.EncodeDocument(c.TextToEmbed);

            var named = new NamedVectors();
            named.Vectors[DenseVector] = vectors[i];
            // (values, indices) converts implicitly to a sparse Vector. The older
            // Vector.Data/Vector.Indices pair is obsolete in Qdrant.Client 1.19.
            if (!sparse.IsEmpty) named.Vectors[SparseVectorName] = (sparse.Values, sparse.Indices);

            var p = new PointStruct
            {
                // Keyed on the SET, not the corpus: two sets hold the same file at the
                // same chunk index, and a corpus-keyed id would make them overwrite each
                // other, without error, and only for the file paths they share.
                Id = new PointId { Uuid = DeterministicId(c.ChunkSetId, c.SourceId, c.FilePath, c.ChunkIndex) },
                Vectors = new QdrantVectors { Vectors_ = named },
            };
            p.Payload.Add("kind", "chunk");
            // On every chunk, whether or not it has sparse terms: the backfill selects on its absence.
            p.Payload.Add(SparseWeightingField, SparseWeightingSaturated);
            p.Payload.Add("corpus_id", c.CorpusId);
            p.Payload.Add("chunk_set_id", c.ChunkSetId);
            p.Payload.Add("source_id", c.SourceId);
            p.Payload.Add("file_path", c.FilePath);
            p.Payload.Add(PathPrefixes.Field, PathPrefixes.Of(c.FilePath));
            p.Payload.Add("file_hash", c.FileHash);
            p.Payload.Add("start_line", c.StartLine);
            p.Payload.Add("end_line", c.EndLine);
            p.Payload.Add("chunk_index", c.ChunkIndex);
            p.Payload.Add("content", c.Content);
            p.Payload.Add("indexed_utc", DateTime.UtcNow.ToString("O"));
            if (c.MediaType is { } mt) p.Payload.Add("media_type", mt);
            if (c.Language is { } lang) p.Payload.Add("language", lang);
            if (c.Section is { } sec) p.Payload.Add("section", sec);
            if (c.Page is { } page) p.Payload.Add("page", page);
            if (c.Symbols.Count > 0) p.Payload.Add("symbols", c.Symbols.ToArray());

            points.Add(p);
        }

        await _client.UpsertAsync(collection, points, cancellationToken: ct);
    }

    /// <summary>
    /// UUIDv5-style deterministic id over set + SOURCE + path + index, so re-indexing an
    /// unchanged file is idempotent and a changed file's stale chunks are addressable
    /// without a scroll.
    ///
    /// The source is part of the identity because a file_path is relative to its source
    /// root, not to the corpus. Without it, two sources of one corpus holding the same
    /// filename derive the SAME id for every chunk, and the second source's upsert
    /// overwrites the first: one book's vectors gone, both files still listed as indexed
    /// in the catalogue, and nothing reporting a problem. That is less visible than the
    /// delete filter this mirrors, since deletion at least left the
    /// rows consistent, whereas this left the catalogue claiming content the index does
    /// not have.
    ///
    /// Changing this changes every id. Existing points keep their old ones and are not
    /// rewritten by an incremental refresh, which skips unchanged files, so a corpus with
    /// more than one source needs `POST /api/corpora/{name}/reindex?full=true` once. The
    /// stale points are removed by that reindex, because deletion filters on the payload
    /// rather than on the id.
    /// </summary>
    internal static string DeterministicId(string chunkSetId, string sourceId, string filePath, int chunkIndex)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{chunkSetId}|{sourceId}|{filePath}|{chunkIndex}"));
        var guid = new byte[16];
        Array.Copy(bytes, guid, 16);
        guid[6] = (byte)((guid[6] & 0x0F) | 0x50); // version 5
        guid[8] = (byte)((guid[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(guid).ToString();
    }

    // Debug and not Information: a source removal calls this once per file in each chunk set.
    public Task DeleteFileChunksAsync(string collection, string chunkSetId, string sourceId, string filePath,
        CancellationToken ct = default)
        => DeleteWhereAsync(collection, FileChunksFilter(chunkSetId, sourceId, filePath),
            $"file {filePath} of chunk set {chunkSetId}", LogLevel.Debug, ct);

    public Task DeleteOtherSourcesAsync(string collection, string chunkSetId, IReadOnlyCollection<string> sourceIds,
        CancellationToken ct = default)
        => DeleteWhereAsync(collection, OtherSourcesFilter(chunkSetId, sourceIds),
            $"removed sources of chunk set {chunkSetId}", LogLevel.Debug, ct);

    /// <summary>The points of one chunk set that name a source outside <paramref name="sourceIds"/>.</summary>
    internal static Filter OtherSourcesFilter(string chunkSetId, IReadOnlyCollection<string> sourceIds)
    {
        var filter = new Filter();
        filter.Must.Add(Keyword("chunk_set_id", chunkSetId));
        filter.MustNot.Add(new Condition { IsEmpty = new IsEmptyCondition { Key = "source_id" } });
        if (sourceIds.Count > 0)
        {
            var live = new RepeatedStrings();
            live.Strings.AddRange(sourceIds);
            filter.MustNot.Add(new Condition
            {
                Field = new FieldCondition { Key = "source_id", Match = new Match { Keywords = live } },
            });
        }

        return filter;
    }

    /// <summary>
    /// Deletes the points that match a filter. A collection that does not exist holds none, so the delete has
    /// nothing to do and is not a failure: Qdrant answers NotFound for it, and that stopped a corpus, a source or a
    /// chunk set from being removed once its collection was gone (a Qdrant volume lost or replaced, or a catalogue
    /// restored beside an empty Qdrant), while the catalogue still named it. Any other failure is thrown.
    /// </summary>
    private async Task DeleteWhereAsync(string collection, Filter filter, string what, LogLevel whenMissing,
        CancellationToken ct)
    {
        try
        {
            await _client.DeleteAsync(collection, filter, cancellationToken: ct);
        }
        catch (RpcException ex) when (ex.StatusCode == GrpcStatusCode.NotFound)
        {
            _log.Log(whenMissing, "Collection {Collection} does not exist, so there are no points of {What} to delete",
                collection, what);
        }
    }

    /// <summary>
    /// Distinct file_path values one facet call will report. Above this the answer is
    /// refused rather than truncated, because a short result is indistinguishable from
    /// files that hold no points. The largest source measured here has 27,002 files.
    /// </summary>
    private const int FacetLimit = 250_000;

    public async Task<IReadOnlyDictionary<string, int>?> CountByFileAsync(string collection,
        string chunkSetId, string sourceId, CancellationToken ct = default)
    {
        var filter = new Filter();
        filter.Must.Add(Keyword("chunk_set_id", chunkSetId));
        filter.Must.Add(Keyword("source_id", sourceId));

        // exact, because the caller re-embeds on a disagreement: an approximate count
        // would send healthy files back through the model.
        var response = await _client.FacetAsync(collection, "file_path", filter,
            limit: FacetLimit, exact: true, cancellationToken: ct);
        var hits = response.Hits;

        if (hits.Count >= FacetLimit)
        {
            _log.LogWarning(
                "Facet on {Collection} returned {Count} file paths, at the {Limit} cap: "
                + "the answer is incomplete, so no count comparison is made",
                collection, hits.Count, FacetLimit);
            return null;
        }

        var counts = new Dictionary<string, int>(hits.Count, StringComparer.Ordinal);
        foreach (var hit in hits) counts[hit.Value.StringValue] = (int)hit.Count;
        return counts;
    }

    /// <summary>
    /// The filter that decides which points are one file's.
    ///
    /// Extracted so that the term which makes it correct, source_id, can be asserted
    /// without a running Qdrant. source_id has been written into every point's payload and
    /// indexed as a keyword since chunk sets landed; it was simply never filtered on.
    /// </summary>
    internal static Filter FileChunksFilter(string chunkSetId, string? sourceId, string filePath)
    {
        var filter = new Filter();
        filter.Must.Add(Keyword("chunk_set_id", chunkSetId));
        if (sourceId is not null) filter.Must.Add(Keyword("source_id", sourceId));
        filter.Must.Add(Keyword("file_path", filePath));
        return filter;
    }

    public Task DeleteChunkSetAsync(string collection, string chunkSetId, CancellationToken ct = default)
    {
        var filter = new Filter();
        filter.Must.Add(Keyword("chunk_set_id", chunkSetId));
        return DeleteWhereAsync(collection, filter, $"chunk set {chunkSetId}", LogLevel.Information, ct);
    }

    public async Task<int> PurgeUnsetChunksAsync(CancellationToken ct = default)
    {
        // Points from before chunk sets are unreachable, not merely stale: the search
        // filter requires a chunk_set_id and their ids were derived from the corpus, so a
        // re-index writes NEW points beside them rather than replacing them. Left alone
        // they would sit in the index forever, costing memory and matching nothing.
        var collections = await _client.ListCollectionsAsync(ct);
        var touched = 0;

        foreach (var collection in collections.Where(c => c.StartsWith("dexicon__", StringComparison.Ordinal)))
        {
            var filter = new Filter();
            filter.Must.Add(Keyword("kind", "chunk"));
            filter.Must.Add(new Condition { IsEmpty = new IsEmptyCondition { Key = "chunk_set_id" } });

            await _client.DeleteAsync(collection, filter, cancellationToken: ct);
            touched++;
        }

        return touched;
    }

    /// <summary>Points read and written per round of <see cref="BackfillPathPrefixesAsync"/>.</summary>
    private const uint BackfillPage = 1000;

    public async Task<long> BackfillPathPrefixesAsync(CancellationToken ct = default)
    {
        long updated = 0;
        var collections = await _client.ListCollectionsAsync(ct);

        foreach (var collection in collections.Where(c => c.StartsWith("dexicon__", StringComparison.Ordinal)))
        {
            // The index first. The scroll below selects on the field being empty, and without an index on it that is a
            // walk of every point of the collection on every page.
            if (!await EnsureIndexAsync(collection, PathPrefixes.Field, PayloadSchemaType.Keyword, null, ct))
                throw new InvalidOperationException($"The index on {PathPrefixes.Field} of {collection} could not be created.");

            var filter = new Filter();
            filter.Must.Add(Keyword("kind", "chunk"));
            filter.Must.Add(new Condition { IsEmpty = new IsEmptyCondition { Key = PathPrefixes.Field } });
            var selector = new WithPayloadSelector { Include = new PayloadIncludeSelector { Fields = { "file_path" } } };

            long inCollection = 0;
            PointId? offset = null;
            while (true)
            {
                var page = await _client.ScrollAsync(collection, filter, limit: BackfillPage, offset: offset,
                    payloadSelector: selector, vectorsSelector: false, cancellationToken: ct);
                if (page.Result.Count == 0) break;

                // One write per file of the page: the chunks of a file share their value.
                var operations = new List<PointsUpdateOperation>();
                foreach (var file in page.Result.GroupBy(p => p.Payload.TryGetValue("file_path", out var v) ? v.StringValue : ""))
                {
                    var prefixes = PathPrefixes.Of(file.Key);
                    if (prefixes.Length == 0) continue;

                    var set = new PointsUpdateOperation.Types.SetPayload { PointsSelector = new PointsSelector { Points = new PointsIdsList() } };
                    set.Payload.Add(PathPrefixes.Field, prefixes);
                    foreach (var point in file) set.PointsSelector.Points.Ids.Add(point.Id);
                    operations.Add(new PointsUpdateOperation { SetPayload = set });
                    inCollection += file.Count();
                }

                if (operations.Count > 0) await _client.UpdateBatchAsync(collection, operations, cancellationToken: ct);

                if (page.NextPageOffset is null) break;
                offset = page.NextPageOffset;
            }

            if (inCollection > 0)
                _log.LogInformation("Set {Field} on {Points} point(s) of {Collection}", PathPrefixes.Field, inCollection, collection);
            updated += inCollection;
        }

        return updated;
    }

    /// <summary>
    /// Points read and written per round of <see cref="BackfillSparseWeightingAsync"/>. Smaller than
    /// <see cref="BackfillPage"/> because each point carries its sparse vector, which is an array per term.
    /// </summary>
    private const uint SparseBackfillPage = 256;

    /// <summary>
    /// Times a page is sent, the first send included, while Qdrant answers NotFound because a point of it was deleted
    /// since the scroll. The exception of the last one is thrown.
    /// </summary>
    private const int SparseBackfillSends = 3;

    public async Task<long> BackfillSparseWeightingAsync(CancellationToken ct = default)
    {
        long selected = 0;
        var collections = await _client.ListCollectionsAsync(ct);

        foreach (var collection in collections.Where(c => c.StartsWith("dexicon__", StringComparison.Ordinal)))
        {
            // The index first: the scroll and both write filters select on the field being empty.
            if (!await EnsureIndexAsync(collection, SparseWeightingField, PayloadSchemaType.Keyword, null, ct))
                throw new InvalidOperationException($"The index on {SparseWeightingField} of {collection} could not be created.");

            var filter = new Filter();
            filter.Must.Add(Keyword("kind", "chunk"));
            filter.Must.Add(Unmarked());
            var vectorSelector = new WithVectorsSelector { Include = new VectorsSelector { Names = { SparseVectorName } } };

            long inCollection = 0, saturated = 0;
            PointId? offset = null;
            while (true)
            {
                var page = await _client.ScrollAsync(collection, filter, limit: SparseBackfillPage, offset: offset,
                    payloadSelector: false, vectorsSelector: vectorSelector, cancellationToken: ct);
                if (page.Result.Count == 0) break;

                // The values are computed once from the scrolled counts, so that a send that has to be repeated for
                // fewer points writes the same values.
                var entries = new List<(PointId Id, SparseVector? Saturated)>(page.Result.Count);
                foreach (var point in page.Result)
                    entries.Add((point.Id, SparseCountsOf(point)));

                for (var send = 1; entries.Count > 0; send++)
                {
                    try
                    {
                        await _client.UpdateBatchAsync(collection, SparseWeightingOperations(entries), cancellationToken: ct);
                        break;
                    }
                    catch (RpcException ex) when (ex.StatusCode == GrpcStatusCode.NotFound && send < SparseBackfillSends)
                    {
                        // A point of the page was deleted since the scroll (the indexer replaced its file's chunks).
                        // Qdrant refuses the whole batch, having rewritten the other points of the page (measured on
                        // 1.21) and not set the marker. Writing the same values to a point again changes nothing, so the points
                        // that remain are sent again with those values.
                        var remaining = await _client.RetrieveAsync(collection, [.. entries.Select(e => e.Id)],
                            withPayload: false, withVectors: false, cancellationToken: ct);
                        var present = remaining.Select(p => p.Id).ToHashSet();
                        entries.RemoveAll(e => !present.Contains(e.Id));
                        _log.LogDebug("Sending the sparse weighting of a page of {Collection} again for the {Points} point(s) that still exist (send {Send} failed with NotFound)",
                            collection, entries.Count, send);
                    }
                }

                inCollection += entries.Count;
                saturated += entries.Count(e => e.Saturated is not null);

                if (page.NextPageOffset is null) break;
                offset = page.NextPageOffset;
            }

            if (inCollection > 0)
                _log.LogInformation("Marked {Field} on {Points} point(s) of {Collection}, saturating the sparse vector of {Saturated}",
                    SparseWeightingField, inCollection, collection, saturated);
            selected += inCollection;
        }

        return selected;
    }

    /// <summary>
    /// The two writes for a page of the sparse weighting backfill: the saturated vectors, then the marker. The vectors
    /// go first. A run that stops between the two leaves points with saturated values and no marker, which the next run
    /// recognises by their fractional values and only marks. Both writes apply only to points still without the marker.
    /// </summary>
    private static List<PointsUpdateOperation> SparseWeightingOperations(IReadOnlyList<(PointId Id, SparseVector? Saturated)> entries)
    {
        var rewrite = new PointsUpdateOperation.Types.UpdateVectors { UpdateFilter = new Filter { Must = { Unmarked() } } };
        var ids = new HasIdCondition();
        foreach (var (id, saturated) in entries)
        {
            ids.HasId.Add(id);
            if (saturated is not { } values) continue;

            var named = new NamedVectors();
            named.Vectors[SparseVectorName] = (values.Values, values.Indices);
            rewrite.Points.Add(new PointVectors { Id = id, Vectors = new QdrantVectors { Vectors_ = named } });
        }

        var operations = new List<PointsUpdateOperation>();
        if (rewrite.Points.Count > 0) operations.Add(new PointsUpdateOperation { UpdateVectors = rewrite });

        var mark = new Filter();
        mark.Must.Add(new Condition { HasId = ids });
        mark.Must.Add(Unmarked());
        var set = new PointsUpdateOperation.Types.SetPayload { PointsSelector = new PointsSelector { Filter = mark } };
        set.Payload.Add(SparseWeightingField, SparseWeightingSaturated);
        operations.Add(new PointsUpdateOperation { SetPayload = set });
        return operations;
    }

    /// <summary>A chunk that carries no <see cref="SparseWeightingField"/>.</summary>
    private static Condition Unmarked() => new() { IsEmpty = new IsEmptyCondition { Key = SparseWeightingField } };

    /// <summary>
    /// The saturated values to write for a point read by the backfill, or null when it needs none: it has no sparse
    /// vector, or a value that is not a whole number, which a raw count never is (see <see cref="SparseEncoder.IsSaturated"/>).
    /// </summary>
    private static SparseVector? SparseCountsOf(RetrievedPoint point)
    {
        if (point.Vectors?.Vectors?.Vectors is not { } map || !map.TryGetValue(SparseVectorName, out var vector)) return null;
        if (vector.VectorCase != VectorOutput.VectorOneofCase.Sparse)
            throw new InvalidOperationException($"Point {point.Id} returned its {SparseVectorName} vector in a form other than a sparse vector.");

        var counts = new SparseVector([.. vector.Sparse.Indices], [.. vector.Sparse.Values]);
        return counts.IsEmpty || SparseEncoder.IsSaturated(counts) ? null : SparseEncoder.Saturate(counts);
    }

    public Task DeleteCorpusAsync(string collection, string corpusId, CancellationToken ct = default)
    {
        var filter = new Filter();
        filter.Must.Add(Keyword("corpus_id", corpusId));
        return DeleteWhereAsync(collection, filter, $"corpus {corpusId}", LogLevel.Information, ct);
    }

    public async Task<IReadOnlyList<SearchHit>> GetFileChunksAsync(string collection, string chunkSetId,
        string filePath, CancellationToken ct = default)
    {
        if (!await _client.CollectionExistsAsync(collection, ct)) return [];

        var filter = new Filter();
        filter.Must.Add(Keyword("chunk_set_id", chunkSetId));
        filter.Must.Add(Keyword("kind", "chunk"));
        filter.Must.Add(Keyword("file_path", filePath));

        var hits = new List<SearchHit>();
        PointId? offset = null;

        while (true)
        {
            var page = await _client.ScrollAsync(collection, filter, limit: 1000, offset: offset,
                vectorsSelector: false, cancellationToken: ct);

            foreach (var p in page.Result) hits.Add(ToHit(p.Payload, 0f));

            if (page.Result.Count < 1000 || page.NextPageOffset is null) break;
            offset = page.NextPageOffset;
        }

        // Chunk index, not start line: slices of one over-long line share a line number.
        return [.. hits.OrderBy(h => h.ChunkIndex)];
    }

    public async Task<(long Points, int Dimensions)> GetStatsAsync(string collection, CancellationToken ct = default)
    {
        if (!await _client.CollectionExistsAsync(collection, ct)) return (0, 0);
        var info = await _client.GetCollectionInfoAsync(collection, ct);
        var dims = info.Config?.Params?.VectorsConfig?.ParamsMap?.Map is { } map &&
                   map.TryGetValue(DenseVector, out var vp)
            ? (int)vp.Size
            : 0;
        return ((long)info.PointsCount, dims);
    }

    public async Task<SearchResponse> SearchAsync(SearchQuery query, float[]? denseVector, SparseVector sparse,
        CancellationToken ct = default)
    {
        // The repository-level guard. Not a belt-and-braces check: with hnsw m=0 an
        // unfiltered query is also a full scan, so this catches a scope bug before it
        // becomes both a leak and an outage.
        if (query.CorpusIds.Count == 0) throw new UnscopedQueryException(nameof(SearchAsync));

        var sw = Stopwatch.StartNew();
        var filter = BuildFilter(query);
        // 50 was the API's cap on what a CALLER may ask for, applied again here to an
        // internal number that is deliberately larger. Search over-fetches so that
        // collapsing duplicate documents can promote the next distinct one, and this
        // silently threw that away: asking for ten distinct titles returned 6.5 on a
        // corpus at 2,065 tokens and 3.7 on the same corpus at 1,365, because the finer
        // chunking put more chunks of one book into the same 50 candidates.
        //
        // The caller's limit is still clamped, where a caller's input belongs: the search
        // endpoint and the MCP tool both bound it to 50 before it ever reaches here.
        var limit = (ulong)Math.Clamp(query.Limit, 1, 500);
        var prefetchLimit = (ulong)Math.Min(query.Limit * 4, 800);

        var mode = query.Mode;
        var degradedReason = (string?)null;

        // No dense vector means the embedding service was unavailable. Keyword still
        // works, so degrade to it and SAY SO rather than returning a thin hybrid.
        if (denseVector is null && mode is SearchMode.Hybrid or SearchMode.Semantic)
        {
            degradedReason = "the embedding service is unavailable, so only keyword results are shown";
            mode = SearchMode.Keyword;
        }

        if (mode == SearchMode.Keyword && sparse.IsEmpty)
            return new SearchResponse
            {
                Hits = [],
                Mode = mode,
                Degraded = degradedReason is not null,
                DegradedReason = degradedReason,
                TookMs = sw.ElapsedMilliseconds,
            };

        IReadOnlyList<ScoredPoint> points;
        switch (mode)
        {
            case SearchMode.Semantic:
                points = await _client.QueryAsync(query.CollectionName, query: denseVector!, usingVector: DenseVector,
                    filter: filter, limit: limit, payloadSelector: true, cancellationToken: ct);
                break;

            case SearchMode.Keyword:
                points = await _client.QueryAsync(query.CollectionName, query: (sparse.Values, sparse.Indices),
                    usingVector: SparseVectorName, filter: filter, limit: limit, payloadSelector: true,
                    cancellationToken: ct);
                break;

            default:
                var prefetch = new List<PrefetchQuery>
                {
                    new() { Query = denseVector!, Using = DenseVector, Limit = prefetchLimit, Filter = filter },
                };
                if (!sparse.IsEmpty)
                    prefetch.Add(new PrefetchQuery
                    {
                        Query = (sparse.Values, sparse.Indices),
                        Using = SparseVectorName,
                        Limit = prefetchLimit,
                        Filter = filter,
                    });

                // Server-side DISTRIBUTION-BASED score fusion, not reciprocal rank fusion.
                //
                // RRF scores by position within each list and has no weight to set, which
                // reads as a virtue until the two lists differ in quality. A lexical match
                // at rank 3 of the sparse list then counts for as much as a semantic match
                // at rank 3 of the dense one, however much worse it is: a question about
                // event-driven architecture came back with a chapter on C# delegates,
                // because the word "event" is in all of them.
                //
                // DBSF normalises each list's SCORES before combining, so a weak lexical
                // match contributes in proportion to how weak it is. Measured over one
                // corpus of 96 books and this repository's own documentation:
                //
                //                                  RRF    DBSF   semantic only
                //   conceptual, precision@3        0.62   0.88   0.92
                //   verbatim passage, found        0.94   0.97   1.00
                //   exact identifier, MRR          0.69   0.70   0.46
                //
                // Better on all three, and the last row is why hybrid exists at all:
                // semantic search cannot find DEXICON__INDEXING__DOCUMENTMAXBYTES.
                //
                // Narrowing the sparse prefetch was tried first and changed nothing, which
                // located the problem: the noise is at the TOP of the lexical list, not in
                // its tail, so truncating it removes the wrong candidates.
                points = await _client.QueryAsync(query.CollectionName, query: Fusion.Dbsf, prefetch: prefetch,
                    filter: filter, limit: limit, payloadSelector: true, cancellationToken: ct);
                break;
        }

        return new SearchResponse
        {
            Hits = points.Select(p => ToHit(p.Payload, p.Score)).ToList(),
            Mode = mode,
            Degraded = degradedReason is not null,
            DegradedReason = degradedReason,
            TookMs = sw.ElapsedMilliseconds,
        };
    }

    public async Task<IReadOnlyList<SearchHit>> SimilarAsync(SearchQuery query, SearchHit passage,
        CancellationToken ct = default)
    {
        if (query.CorpusIds.Count == 0) throw new UnscopedQueryException(nameof(SimilarAsync));

        var id = new PointId
        {
            Uuid = DeterministicId(passage.ChunkSetId, passage.SourceId ?? string.Empty, passage.FilePath, passage.ChunkIndex),
        };

        try
        {
            var points = await _client.QueryAsync(query.CollectionName, query: id, usingVector: DenseVector,
                filter: SimilarFilter(query, passage), limit: (ulong)Math.Clamp(query.Limit, 1, 500), payloadSelector: true,
                cancellationToken: ct);
            return [.. points.Select(p => ToHit(p.Payload, p.Score))];
        }
        // A refresh replaced the file's chunks after they were read.
        catch (RpcException ex) when (ex.StatusCode == GrpcStatusCode.NotFound)
        {
            throw new PassageNotFoundException("That passage is no longer in the index. Search again.");
        }
    }

    /// <summary>
    /// The search filter without the passage's own file. It is left out here and not from the results, because its other
    /// chunks are often the closest, and would use up the limit.
    /// </summary>
    internal static Filter SimilarFilter(SearchQuery query, SearchHit passage)
    {
        var own = new Filter();
        own.Must.Add(Keyword("file_path", passage.FilePath));
        if (passage.SourceId is { } source) own.Must.Add(Keyword("source_id", source));

        var filter = BuildFilter(query);
        filter.MustNot.Add(new Condition { Filter = own });
        return filter;
    }

    internal static Filter BuildFilter(SearchQuery q)
    {
        var f = new Filter();
        f.Must.Add(Keyword("kind", "chunk"));

        // corpus_id first: it is the is_tenant key, so it selects the partition. The set
        // filter then narrows within it, which is why chunk_set_id does not need to be a
        // tenant key of its own.
        var corpora = new Match { Keywords = new RepeatedStrings() };
        corpora.Keywords.Strings.AddRange(q.CorpusIds);
        f.Must.Add(new Condition { Field = new FieldCondition { Key = "corpus_id", Match = corpora } });

        if (q.ChunkSetIds.Count > 0)
        {
            var sets = new Match { Keywords = new RepeatedStrings() };
            sets.Keywords.Strings.AddRange(q.ChunkSetIds);
            f.Must.Add(new Condition { Field = new FieldCondition { Key = "chunk_set_id", Match = sets } });
        }

        if (q.SourceIds is { Count: > 0 })
        {
            var sources = new Match { Keywords = new RepeatedStrings() };
            sources.Keywords.Strings.AddRange(q.SourceIds);
            f.Must.Add(new Condition { Field = new FieldCondition { Key = "source_id", Match = sources } });
        }

        if (q.Languages.Count > 0)
        {
            var languages = new Match { Keywords = new RepeatedStrings() };
            languages.Keywords.Strings.AddRange(q.Languages);
            f.Must.Add(new Condition { Field = new FieldCondition { Key = "language", Match = languages } });
        }

        if (!string.IsNullOrWhiteSpace(q.Symbol)) f.Must.Add(Keyword("symbols", q.Symbol));
        if (!string.IsNullOrWhiteSpace(q.Section)) f.Must.Add(Keyword("section", q.Section));
        if (PathPrefixes.Normalise(q.PathPrefix) is { } prefix)
            f.Must.Add(UnderPath(prefix, q.PathPrefix!.Trim()));

        // The chunk text is the only place the order of words is kept: the sparse vector is a
        // bag of terms. `content` has no payload index and this adds none, so Qdrant tokenises
        // the text of each chunk the query reaches (docs/05-search.md has what that costs).
        if (!string.IsNullOrWhiteSpace(q.Phrase))
            f.Must.Add(new Condition
            {
                Field = new FieldCondition
                {
                    Key = "content",
                    Match = new Match { Phrase = q.Phrase },
                },
            });

        return f;
    }

    private static Condition Keyword(string key, string value) =>
        new() { Field = new FieldCondition { Key = key, Match = new Match { Keyword = value } } };

    /// <summary>
    /// The chunks under a path: those whose <c>path_prefixes</c> holds it, which is a folder above the chunk's file
    /// or the file itself. A chunk written before that field existed carries none until
    /// <see cref="BackfillPathPrefixesAsync"/> reaches it, and until then it is matched the way every chunk was:
    /// by the words of the value on <c>file_path</c>, so a search never loses a file to the migration.
    /// </summary>
    private static Condition UnderPath(string normalised, string asGiven)
    {
        var notYetWritten = new Filter();
        notYetWritten.Must.Add(new Condition { IsEmpty = new IsEmptyCondition { Key = PathPrefixes.Field } });
        notYetWritten.Must.Add(new Condition
        {
            Field = new FieldCondition { Key = "file_path", Match = new Match { Text = asGiven } },
        });

        var either = new Filter();
        either.Should.Add(Keyword(PathPrefixes.Field, normalised));
        either.Should.Add(new Condition { Filter = notYetWritten });
        return new Condition { Filter = either };
    }

    /// <summary>
    /// Payload and score separately, because chunks arrive two ways: scored, from a
    /// search, and unscored, from a filtered scroll that reconstructs a whole file.
    /// </summary>
    private static SearchHit ToHit(MapField<string, Value> payload, float score)
    {
        string? Str(string k) => payload.TryGetValue(k, out var v) ? v.StringValue : null;
        int Int(string k) => payload.TryGetValue(k, out var v) ? (int)v.IntegerValue : 0;

        return new SearchHit
        {
            CorpusId = Str("corpus_id") ?? "",
            ChunkSetId = Str("chunk_set_id") ?? "",
            SourceId = Str("source_id"),
            FilePath = Str("file_path") ?? "",
            Language = Str("language"),
            StartLine = Int("start_line"),
            EndLine = Int("end_line"),
            ChunkIndex = Int("chunk_index"),
            Page = payload.TryGetValue("page", out var pg) ? (int)pg.IntegerValue : null,
            Section = Str("section"),
            Symbols = payload.TryGetValue("symbols", out var sym) && sym.ListValue is not null
                ? sym.ListValue.Values.Select(v => v.StringValue).ToList()
                : [],
            Content = Str("content") ?? "",
            Score = score,
        };
    }
}
