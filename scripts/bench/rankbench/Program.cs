// Ranking experiments over a scratch copy of a Qdrant collection. See rankbench.csproj and README.md.
//
//   check-sparse <setId> <n>        re-encode n chunks (EncodeDocument for chunks marked sparse_weighting=saturated, Encode
//                                   for the others) and compare with the stored sparse vectors; exit 1 on any difference
//                                   or when nothing was compared
//   check-dense <setId> <n>         re-embed n chunks with the set's document framing and compare with the stored vectors;
//                                   exit 1 on any chunk below cosine 0.9999 or when nothing was compared
//   build-sat [k1]                  WRITES `sparse_sat`: each stored sparse vector with its counts saturated, tf(k1+1)/(tf+k1).
//                                   Points marked saturated, or whose stored values are already saturated, are skipped and
//                                   counted, so `sparse_sat` is only meaningful on a collection whose `sparse` holds raw counts;
//                                   exit 1 when nothing was written
//   build-title <setId>...          WRITES `dense_title`: each chunk of the sets embedded with a title in the framing; exit 1
//                                   when more than 1% of the chunks written fell back to the stored vector, or when the sets
//                                   hold no chunk. The 1% counts this run only: a chunk that fell back in an interrupted run
//                                   already has `dense_title` and is skipped. The exact count over a set is the chunks whose
//                                   `dense_title` equals `dense`
//   run <arm> <queries> <out> <k>   search each query and write the k distinct results with their windows. Arms: base, prod,
//                                   sat, title, sattitle, symbol. RANKBENCH_EXACT does not apply to `prod`, which searches
//                                   through the store's own request
//   backfill-sparse                 WRITES: runs the store's sparse weighting backfill over the collection (rewrites `sparse`
//                                   and sets the `sparse_weighting` payload), timed
//   compare-sparse                  compare every chunk's `sparse` with its `sparse_sat`, and count unmarked chunks
//
// Environment: RANKBENCH_QDRANT_REST, RANKBENCH_QDRANT_GRPC, RANKBENCH_OLLAMA, RANKBENCH_COLLECTION, and RANKBENCH_EXACT=1
// for exact search in the arms other than `prod`.
//
// Input layout for `run` and the Python scripts next to this file (each takes the directory as its first argument):
//   queries.jsonl   one JSON object per line: id, corpus, query, corpusIds, setIds (the last two are read by `run`)
//   runs/<arm>.jsonl  the output of `run <arm>`, and of rerank.py for the `rerank` arm
//   pool.jsonl      written by pool.py
//   corpora.json    maps each corpus name in queries.jsonl to a description of the corpus, shown to the grader
//   judge/          the batches written by pool.py, rebatch.py and second.py, and the grades-*.json files the grader writes
// README.md describes the scripts.
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dexicon.Core.Configuration;
using Dexicon.Core.Extraction;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

var rest = Environment.GetEnvironmentVariable("RANKBENCH_QDRANT_REST") ?? "http://localhost:26333";
var grpc = Environment.GetEnvironmentVariable("RANKBENCH_QDRANT_GRPC") ?? "http://localhost:26334";
var ollama = Environment.GetEnvironmentVariable("RANKBENCH_OLLAMA") ?? "http://localhost:21434";
var collection = Environment.GetEnvironmentVariable("RANKBENCH_COLLECTION") ?? "dexicon__ollama__embeddinggemma__768";
const string Model = "embeddinggemma:latest";
const string DocumentTemplate = "title: {title} | text: {text}";
const string QueryTemplate = "task: search result | query: {text}";
const int MaxCharsPerHit = 1500;
// The text of the 400 Ollama returns for an input over the model's context length when `truncate` is false.
const string ContextLengthRefusal = "exceeds the context length";
const double MaxFallbackShare = 0.01;   // build-title fails when more than this share of the chunks written kept the stored vector
const double DenseSameCosine = 0.9999;  // check-dense counts a chunk below this cosine as different
const float SymbolWeight = 0.25f;   // registered before scoring

if (rest.Contains(":6333", StringComparison.Ordinal) || grpc.Contains(":6334", StringComparison.Ordinal))
    throw new InvalidOperationException("Refusing the default Qdrant ports: point this tool at a scratch copy only.");

var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
var json = new JsonSerializerOptions { WriteIndented = false };

const string Usage = "usage: see the comment at the top of Program.cs";
string[] arms = ["base", "prod", "sat", "title", "sattitle", "symbol"];
var invariant = System.Globalization.CultureInfo.InvariantCulture;

switch (args.ElementAtOrDefault(0))
{
    case "check-sparse" when args.Length == 3: return await CheckSparse(args[1], int.Parse(args[2], invariant));
    case "check-dense" when args.Length == 3: return await CheckDense(args[1], int.Parse(args[2], invariant));
    case "build-sat" when args.Length <= 2: return await BuildSat(args.Length > 1 ? float.Parse(args[1], invariant) : 1.2f);
    case "build-title" when args.Length >= 2: return await BuildTitle(args[1..]);
    case "run" when args.Length == 5: return await Run(args[1], args[2], args[3], int.Parse(args[4], invariant));
    case "backfill-sparse": await BackfillSparse(); return 0;
    case "compare-sparse": return await CompareSparse();
    default: Console.Error.WriteLine(Usage); return 2;
}

// ---------------------------------------------------------------- Qdrant REST

// Retried, with the reason printed: creating a named vector holds the collection for about a minute, and a request
// meanwhile gets a 408 or a dropped connection. Six attempts, then the error stands.
async Task<JsonNode> Post(string path, JsonNode body, HttpMethod? method = null)
{
    for (var attempt = 1; ; attempt++)
    {
        try { return await PostOnce(path, body, method); }
        catch (Exception ex) when (attempt < 6 && ex is HttpRequestException or TaskCanceledException
            or RetryableStatus)
        {
            Console.Error.WriteLine($"{path}: attempt {attempt} failed ({ex.Message[..Math.Min(ex.Message.Length, 120)]}); retrying");
            await Task.Delay(TimeSpan.FromSeconds(10 * attempt));
        }
    }
}

async Task<JsonNode> PostOnce(string path, JsonNode body, HttpMethod? method)
{
    using var req = new HttpRequestMessage(method ?? HttpMethod.Post, $"{rest}/collections/{collection}{path}")
    {
        Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
    };
    using var res = await http.SendAsync(req);
    var text = await res.Content.ReadAsStringAsync();
    if ((int)res.StatusCode is 408 or >= 500) throw new RetryableStatus($"{path}: {(int)res.StatusCode} {text}");
    if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"{path}: {(int)res.StatusCode} {text}");
    return JsonNode.Parse(text)!["result"]!;
}

async IAsyncEnumerable<JsonNode> Scroll(JsonNode? filter, JsonArray payload, JsonArray vectors, int page = 500)
{
    JsonNode? offset = null;
    do
    {
        var body = new JsonObject
        {
            ["limit"] = page,
            ["with_payload"] = payload.DeepClone(),
            ["with_vector"] = vectors.DeepClone(),
        };
        if (filter is not null) body["filter"] = filter.DeepClone();
        if (offset is not null) body["offset"] = offset.DeepClone();
        var result = await Post("/points/scroll", body);
        foreach (var p in result["points"]!.AsArray()) yield return p!;
        offset = result["next_page_offset"];
    } while (offset is not null && offset.GetValueKind() != JsonValueKind.Null);
}

JsonObject SetFilter(params string[] setIds) => new()
{
    ["must"] = new JsonArray(
        new JsonObject { ["key"] = "kind", ["match"] = new JsonObject { ["value"] = "chunk" } },
        new JsonObject { ["key"] = "chunk_set_id", ["match"] = new JsonObject { ["any"] = new JsonArray(setIds.Select(s => (JsonNode)s!).ToArray()) } }),
};

async Task EnsureVector(string name, JsonObject config)
{
    var info = await http.GetFromJsonAsync<JsonNode>($"{rest}/collections/{collection}");
    var p = info!["result"]!["config"]!["params"]!;
    if (p["vectors"]?[name] is not null || p["sparse_vectors"]?[name] is not null) return;
    await Post($"/vectors/{name}", config, HttpMethod.Put);
}

async Task UpdateVectors(List<JsonObject> points)
{
    if (points.Count == 0) return;
    await Post("/points/vectors?wait=true", new JsonObject { ["points"] = new JsonArray([.. points]) }, HttpMethod.Put);
    points.Clear();
}

// ---------------------------------------------------------------- Ollama

async Task<float[][]> Embed(IReadOnlyList<string> inputs)
{
    var body = new JsonObject
    {
        ["model"] = Model,
        ["input"] = new JsonArray(inputs.Select(i => (JsonNode)i!).ToArray()),
        ["truncate"] = false,
    };
    using var res = await http.PostAsync($"{ollama}/api/embed",
        new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
    var text = await res.Content.ReadAsStringAsync();
    if (!res.IsSuccessStatusCode)
    {
        if ((int)res.StatusCode == 400 && text.Contains(ContextLengthRefusal, StringComparison.Ordinal)) throw new EmbedRefused(text);
        throw new InvalidOperationException($"Ollama /api/embed: {(int)res.StatusCode} {text}");
    }
    return [.. JsonNode.Parse(text)!["embeddings"]!.AsArray().Select(e => e!.AsArray().Select(v => (float)v!).ToArray())];
}

static double Cosine(float[] a, float[] b)
{
    double d = 0, x = 0, y = 0;
    for (var i = 0; i < a.Length; i++) { d += a[i] * b[i]; x += a[i] * a[i]; y += b[i] * b[i]; }
    return d / Math.Sqrt(x * y);
}

static string Frame(string template, string text, string title = "none") =>
    template.Replace("{title}", title, StringComparison.Ordinal).Replace("{text}", text, StringComparison.Ordinal);

// ---------------------------------------------------------------- checks

// The store writes EncodeDocument (saturated counts) for a chunk and marks it `sparse_weighting: saturated`; a chunk without
// the mark holds raw counts, which Encode produces. Exit code 1 unless at least one chunk was compared and all were identical.
async Task<int> CheckSparse(string setId, int n)
{
    long compared = 0, same = 0, markedCompared = 0, markedSame = 0, unmarkedCompared = 0, unmarkedSame = 0, shown = 0;
    await foreach (var p in Scroll(SetFilter(setId), ["content", "sparse_weighting"], ["sparse"], Math.Clamp(n, 1, 500)))
    {
        if (compared >= n) break;
        compared++;
        var marked = (string?)p["payload"]!["sparse_weighting"] == QdrantVectorStore.SparseWeightingSaturated;
        var content = (string)p["payload"]!["content"]!;
        var mine = marked ? SparseEncoder.EncodeDocument(content) : SparseEncoder.Encode(content);
        var expected = new Dictionary<long, float>();
        for (var i = 0; i < mine.Indices.Length; i++) expected[mine.Indices[i]] = mine.Values[i];
        var stored = Pairs(p["vector"]?["sparse"]);
        var identical = stored.Count == expected.Count && stored.All(kv => expected.TryGetValue(kv.Key, out var v) && v == kv.Value);
        if (marked) { markedCompared++; if (identical) markedSame++; }
        else { unmarkedCompared++; if (identical) unmarkedSame++; }
        if (identical) same++;
        else if (shown++ < 3) Console.WriteLine($"differs: {p["id"]} ({(marked ? "marked" : "unmarked")}) stored {stored.Count} terms, encoded {expected.Count}");
    }
    Console.WriteLine($"sparse: {same} of {compared} identical; marked saturated {markedSame} of {markedCompared}, unmarked {unmarkedSame} of {unmarkedCompared}");
    if (compared > 0 && (markedCompared == 0 || unmarkedCompared == 0))
        Console.Error.WriteLine($"sparse: the sample holds only {(markedCompared == 0 ? "unmarked" : "marked")} chunks; the other weighting was not checked");
    return compared > 0 && same == compared ? 0 : 1;
}

// Exit code 1 unless at least one chunk was compared and every cosine is at least DenseSameCosine.
async Task<int> CheckDense(string setId, int n)
{
    var points = new List<JsonNode>();
    await foreach (var p in Scroll(SetFilter(setId), ["content"], ["dense"], Math.Clamp(n, 1, 500)))
    {
        if (points.Count >= n) break;
        points.Add(p);
    }
    if (points.Count == 0) { Console.WriteLine("dense: no chunk compared"); return 1; }
    var sw = Stopwatch.StartNew();
    var vectors = await Embed([.. points.Select(p => Frame(DocumentTemplate, (string)p["payload"]!["content"]!))]);
    if (vectors.Length != points.Count) throw new InvalidOperationException($"Ollama returned {vectors.Length} embeddings for {points.Count} inputs.");
    var chars = points.Sum(p => ((string)p["payload"]!["content"]!).Length);
    var cos = points.Select((p, i) => Cosine(p["vector"]!["dense"]!.AsArray().Select(v => (float)v!).ToArray(), vectors[i])).ToList();
    var below = cos.Count(c => !(c >= DenseSameCosine));
    Console.WriteLine($"dense: n={cos.Count} min={cos.Min():F6} mean={cos.Average():F6}, {below} below {DenseSameCosine}; {points.Count} chunks, {chars:N0} chars in {sw.Elapsed.TotalSeconds:F1}s");
    return below == 0 ? 0 : 1;
}

// ---------------------------------------------------------------- variant vectors

async Task<int> BuildSat(float k1)
{
    await EnsureVector("sparse_sat", new JsonObject { ["sparse"] = new JsonObject { ["modifier"] = "idf" } });
    var batch = new List<JsonObject>();
    long done = 0, skipped = 0, alreadySaturated = 0;
    var sw = Stopwatch.StartNew();
    await foreach (var p in Scroll(null, ["sparse_weighting"], ["sparse"], 1000))
    {
        var s = p["vector"]?["sparse"];
        if (s is null || s["indices"]!.AsArray().Count == 0) { skipped++; continue; }
        var stored = new SparseVector(
            [.. s["indices"]!.AsArray().Select(v => (uint)v!)],
            [.. s["values"]!.AsArray().Select(v => (float)v!)]);
        if ((string?)p["payload"]?["sparse_weighting"] == QdrantVectorStore.SparseWeightingSaturated || SparseEncoder.IsSaturated(stored))
        {
            alreadySaturated++;
            continue;
        }
        var values = stored.Values.Select(tf => tf * (k1 + 1) / (tf + k1));
        batch.Add(new JsonObject
        {
            ["id"] = p["id"]!.DeepClone(),
            ["vector"] = new JsonObject
            {
                ["sparse_sat"] = new JsonObject
                {
                    ["indices"] = s["indices"]!.DeepClone(),
                    ["values"] = new JsonArray(values.Select(v => (JsonNode)v!).ToArray()),
                },
            },
        });
        if (batch.Count >= 1000) await UpdateVectors(batch);
        if (++done % 50_000 == 0) Console.WriteLine($"{done:N0} in {sw.Elapsed.TotalMinutes:F1} min");
    }
    await UpdateVectors(batch);
    Console.WriteLine($"sparse_sat: {done:N0} written, {skipped:N0} without a sparse vector, {alreadySaturated:N0} already saturated and skipped, k1={k1}");
    if (done == 0)
    {
        Console.Error.WriteLine("sparse_sat: nothing written; the collection holds no raw counts");
        return 1;
    }
    return 0;
}

async Task<int> BuildTitle(string[] setIds)
{
    if (setIds.Length == 0) { Console.Error.WriteLine("build-title needs at least one set id"); return 2; }
    await EnsureVector("dense_title", new JsonObject { ["dense"] = new JsonObject { ["size"] = 768, ["distance"] = "Cosine" } });

    // A history chunk's title is its commit's subject, read from the commit's first `message` chunk.
    var subjects = new Dictionary<string, string>(StringComparer.Ordinal);
    var message = SetFilter(setIds);
    message["must"]!.AsArray().Add(new JsonObject { ["key"] = "chunk_index", ["match"] = new JsonObject { ["value"] = 0 } });
    await foreach (var p in Scroll(message, ["file_path", "content", "chunk_set_id"], [], 1000))
    {
        var path = (string)p["payload"]!["file_path"]!;
        if (!IsHistory(path)) continue;
        var subject = Subject((string)p["payload"]!["content"]!);
        if (subject is not null) subjects[$"{p["payload"]!["chunk_set_id"]}\u0000{path}"] = subject;
    }
    Console.WriteLine($"subjects: {subjects.Count:N0}");

    long done = 0, fellBack = 0, already = 0, reported = 0;
    var sw = Stopwatch.StartNew();
    var pending = new List<JsonNode>();
    Task writing = Task.CompletedTask;

    async Task<float[][]> EmbedBatch(List<JsonNode> batch)
    {
        var texts = batch.Select(p => Frame(DocumentTemplate, (string)p["payload"]!["content"]!, Title(p, subjects))).ToList();
        try { return await Embed(texts); }
        catch (EmbedRefused)
        {
            var vectors = new float[texts.Count][];
            for (var i = 0; i < texts.Count; i++)
            {
                try { vectors[i] = (await Embed([texts[i]]))[0]; }
                catch (EmbedRefused)
                {
                    // Over the model's context with the title added: keep the chunk's stored vector, and count it.
                    vectors[i] = batch[i]["vector"]!["dense"]!.AsArray().Select(v => (float)v!).ToArray();
                    Interlocked.Increment(ref fellBack);
                }
            }
            return vectors;
        }
    }

    // Three batches of 32 at once: the live Ollama runs four in parallel, and one is left for live traffic. The write
    // of one round overlaps the embedding of the next.
    async Task Flush()
    {
        if (pending.Count == 0) return;
        var batches = pending.Chunk(32).Select(c => c.ToList()).ToList();
        var vectors = await Task.WhenAll(batches.Select(EmbedBatch));
        var round = new List<JsonObject>();
        for (var b = 0; b < batches.Count; b++)
            for (var i = 0; i < batches[b].Count; i++)
                round.Add(new JsonObject
                {
                    ["id"] = batches[b][i]["id"]!.DeepClone(),
                    ["vector"] = new JsonObject { ["dense_title"] = new JsonArray(vectors[b][i].Select(v => (JsonNode)v!).ToArray()) },
                });
        done += pending.Count;
        pending.Clear();
        await writing;
        writing = UpdateVectors(round);
        if (done - reported >= 5_000) { reported = done; Console.WriteLine($"{done:N0} in {sw.Elapsed.TotalMinutes:F1} min"); }
    }

    await foreach (var p in Scroll(SetFilter(setIds), ["content", "file_path", "chunk_set_id"], ["dense", "dense_title"], 480))
    {
        if (p["vector"]?["dense_title"] is not null) { already++; continue; }
        pending.Add(p);
        if (pending.Count >= 96) await Flush();
    }
    await Flush();
    await writing;
    Console.WriteLine($"dense_title: {done:N0} written, {already:N0} already had one, {fellBack:N0} kept the stored vector; {sw.Elapsed.TotalMinutes:F1} min");
    if (done == 0 && already == 0)
    {
        Console.Error.WriteLine("dense_title: the sets hold no chunk");
        return 1;
    }
    if (fellBack > done * MaxFallbackShare)
    {
        Console.Error.WriteLine($"dense_title: {fellBack:N0} of {done:N0} chunks written kept the stored vector, over {MaxFallbackShare:P0}");
        return 1;
    }
    return 0;
}

static bool IsHistory(string path) =>
    path.StartsWith("commits/", StringComparison.Ordinal) || path.StartsWith("stashes/", StringComparison.Ordinal);

static string? Subject(string content)
{
    var lines = content.Split('\n');
    var i = Array.FindIndex(lines, l => l.Length == 0);
    if (i < 0) return null;
    return lines.Skip(i + 1).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
}

static string Title(JsonNode p, Dictionary<string, string> subjects)
{
    var path = (string)p["payload"]!["file_path"]!;
    if (IsHistory(path))
        return subjects.TryGetValue($"{p["payload"]!["chunk_set_id"]}\u0000{path}", out var s) ? s : path;
    if (ExtractorRegistry.For(path) is not null)
    {
        var name = path[(path.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
        var dot = name.LastIndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? name[..dot] : name;
    }
    return path;
}

// ---------------------------------------------------------------- search

async Task<int> Run(string arm, string queriesPath, string outPath, int k)
{
    if (!arms.Contains(arm, StringComparer.Ordinal))
    {
        Console.Error.WriteLine($"unknown arm {arm}; arms: {string.Join(", ", arms)}");
        return 2;
    }
    var lines = File.ReadLines(queriesPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
    if (lines.Count == 0)
    {
        Console.Error.WriteLine($"{queriesPath} holds no queries");
        return 1;
    }
    using var store = new QdrantVectorStore(
        Options.Create(new DexiconOptions { Qdrant = new QdrantOptions { Endpoint = grpc } }),
        NullLogger<QdrantVectorStore>.Instance);
    await using var output = new StreamWriter(outPath);
    var n = 0;
    foreach (var line in lines)
    {
        var q = JsonNode.Parse(line)!;
        var text = (string)q["query"]!;
        var corpusIds = q["corpusIds"]!.AsArray().Select(v => (string)v!).ToList();
        var setIds = q["setIds"]!.AsArray().Select(v => (string)v!).ToList();
        var dense = (await Embed([Frame(QueryTemplate, text)]))[0];
        var sparse = SparseEncoder.Encode(text);
        var fetch = Math.Min(k * 16, 400);

        IReadOnlyList<SearchHit> hits = arm switch
        {
            "prod" => (await store.SearchAsync(new SearchQuery
            {
                Text = text,
                CorpusIds = corpusIds,
                ChunkSetIds = setIds,
                CollectionName = collection,
                Mode = SearchMode.Hybrid,
                Limit = fetch,
            }, dense, sparse)).Hits,
            "base" => await Hybrid(text, dense, sparse, corpusIds, setIds, fetch, "dense", "sparse", null),
            "sat" => await Hybrid(text, dense, sparse, corpusIds, setIds, fetch, "dense", "sparse_sat", null),
            "title" => await Hybrid(text, dense, sparse, corpusIds, setIds, fetch, "dense_title", "sparse", null),
            "sattitle" => await Hybrid(text, dense, sparse, corpusIds, setIds, fetch, "dense_title", "sparse_sat", null),
            "symbol" => await Hybrid(text, dense, sparse, corpusIds, setIds, fetch, "dense", "sparse", Identifiers(text)),
            _ => throw new ArgumentException($"unknown arm {arm}"),
        };

        var ranked = SearchPresentation.DistinctByTitle(hits.OrderByDescending(h => h.Score), k);
        var results = new JsonArray();
        var rank = 0;
        foreach (var h in ranked)
            results.Add(new JsonObject
            {
                ["rank"] = ++rank,
                ["score"] = h.Score,
                ["corpusId"] = h.CorpusId,
                ["filePath"] = h.FilePath,
                ["chunkIndex"] = h.ChunkIndex,
                ["startLine"] = h.StartLine,
                ["endLine"] = h.EndLine,
                ["section"] = h.Section,
                ["window"] = SearchPresentation.Window(h.Content, text, MaxCharsPerHit),
            });
        await output.WriteLineAsync(new JsonObject { ["id"] = q["id"]!.DeepClone(), ["arm"] = arm, ["hits"] = results }.ToJsonString(json));
        if (++n % 25 == 0) Console.WriteLine($"{arm}: {n}");
    }
    Console.WriteLine($"{arm}: {n} queries");
    return 0;
}

// The production hybrid query (QdrantVectorStore.SearchAsync), over REST so a vector name can change and a formula can
// wrap it. `run base` must return what `run prod` does before any other arm is believed.
async Task<IReadOnlyList<SearchHit>> Hybrid(string text, float[] dense, SparseVector sparse, List<string> corpusIds,
    List<string> setIds, int limit, string denseName, string sparseName, IReadOnlyList<string>? identifiers)
{
    var filter = new JsonObject
    {
        ["must"] = new JsonArray(
            new JsonObject { ["key"] = "kind", ["match"] = new JsonObject { ["value"] = "chunk" } },
            new JsonObject { ["key"] = "corpus_id", ["match"] = new JsonObject { ["any"] = new JsonArray(corpusIds.Select(s => (JsonNode)s!).ToArray()) } },
            new JsonObject { ["key"] = "chunk_set_id", ["match"] = new JsonObject { ["any"] = new JsonArray(setIds.Select(s => (JsonNode)s!).ToArray()) } }),
    };
    var prefetchLimit = Math.Min(limit * 4, 800);
    var prefetch = new JsonArray(new JsonObject
    {
        ["query"] = new JsonArray(dense.Select(v => (JsonNode)v!).ToArray()),
        ["using"] = denseName,
        ["limit"] = prefetchLimit,
        ["filter"] = filter.DeepClone(),
        ["params"] = Params(),
    });
    if (!sparse.IsEmpty)
        prefetch.Add(new JsonObject
        {
            ["query"] = new JsonObject
            {
                ["indices"] = new JsonArray(sparse.Indices.Select(v => (JsonNode)v!).ToArray()),
                ["values"] = new JsonArray(sparse.Values.Select(v => (JsonNode)v!).ToArray()),
            },
            ["using"] = sparseName,
            ["limit"] = prefetchLimit,
            ["filter"] = filter.DeepClone(),
            ["params"] = Params(),
        });

    var fused = new JsonObject
    {
        ["prefetch"] = prefetch,
        ["query"] = new JsonObject { ["fusion"] = "dbsf" },
        ["filter"] = filter.DeepClone(),
        ["limit"] = limit,
    };
    JsonObject body;
    if (identifiers is { Count: > 0 })
    {
        // The fused score plus a fixed amount for a chunk whose `symbols` payload holds an identifier the query names.
        body = new JsonObject
        {
            ["prefetch"] = new JsonArray(fused),
            ["query"] = new JsonObject
            {
                ["formula"] = new JsonObject
                {
                    ["sum"] = new JsonArray("$score", new JsonObject
                    {
                        ["mult"] = new JsonArray(SymbolWeight, new JsonObject
                        {
                            ["key"] = "symbols",
                            ["match"] = new JsonObject { ["any"] = new JsonArray(identifiers.Select(s => (JsonNode)s!).ToArray()) },
                        }),
                    }),
                },
            },
            ["limit"] = limit,
        };
    }
    else body = fused;
    body["with_payload"] = true;

    var result = await Post("/points/query", body);
    return [.. result["points"]!.AsArray().Select(p => ToHit(p!))];
}

// Exact search for the arms (RANKBENCH_EXACT=1), so a ranking does not depend on which segments the optimizer has
// indexed yet; `base` without it is the arm compared with `prod` on a settled collection. The `prod` arm searches through
// the store's own request and ignores the variable.
JsonObject Params() => new() { ["exact"] = Environment.GetEnvironmentVariable("RANKBENCH_EXACT") == "1" };

static SearchHit ToHit(JsonNode p)
{
    var pl = p["payload"]!;
    return new SearchHit
    {
        CorpusId = (string?)pl["corpus_id"] ?? "",
        SourceId = (string?)pl["source_id"],
        FilePath = (string?)pl["file_path"] ?? "",
        Language = (string?)pl["language"],
        StartLine = (int?)pl["start_line"] ?? 0,
        EndLine = (int?)pl["end_line"] ?? 0,
        ChunkIndex = (int?)pl["chunk_index"] ?? 0,
        Page = (int?)pl["page"],
        Section = (string?)pl["section"],
        Symbols = pl["symbols"]?.AsArray().Select(s => (string)s!).ToList() ?? [],
        Content = (string?)pl["content"] ?? "",
        Score = (float)p["score"]!,
    };
}

// Registered before scoring: a token is an identifier when it is a word of 4 or more characters that has an underscore,
// a digit, or a capital letter after its first character (`DistinctByTitle`, `max_file_bytes`, `M375`); a dotted or
// `::` name contributes each part.
static IReadOnlyList<string> Identifiers(string query) =>
    [.. Regex.Matches(query, "[A-Za-z_][A-Za-z0-9_]*")
        .Select(m => m.Value)
        .Where(t => t.Length >= 4 && (t.Contains('_', StringComparison.Ordinal) || t.Any(char.IsAsciiDigit) || t.Skip(1).Any(char.IsAsciiLetterUpper)))
        .Distinct(StringComparer.Ordinal)];



// ---------------------------------------------------------------- the sparse weighting backfill

async Task BackfillSparse()
{
    using var store = new QdrantVectorStore(
        Options.Create(new DexiconOptions { Qdrant = new QdrantOptions { Endpoint = grpc } }),
        NullLogger<QdrantVectorStore>.Instance);
    var sw = Stopwatch.StartNew();
    var selected = await store.BackfillSparseWeightingAsync();
    Console.WriteLine($"backfill: {selected:N0} point(s) selected in {sw.Elapsed.TotalMinutes:F1} min");
}

// Exit code 1 unless every chunk is marked and its `sparse` equals `sparse_sat` value for value, so that the backfill
// is shown to produce exactly the vectors the `sat` arm was measured on.
async Task<int> CompareSparse()
{
    long same = 0, differ = 0, unmarked = 0, neither = 0, shown = 0;
    var chunks = new JsonObject
    {
        ["must"] = new JsonArray(new JsonObject { ["key"] = "kind", ["match"] = new JsonObject { ["value"] = "chunk" } }),
    };
    await foreach (var p in Scroll(chunks, ["sparse_weighting"], ["sparse", "sparse_sat"], 1000))
    {
        if ((string?)p["payload"]?["sparse_weighting"] != "saturated") unmarked++;
        var a = Pairs(p["vector"]?["sparse"]);
        var b = Pairs(p["vector"]?["sparse_sat"]);
        if (a.Count == 0 && b.Count == 0) { neither++; continue; }
        if (a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value)) { same++; continue; }
        differ++;
        if (shown++ < 5) Console.WriteLine($"differs: {p["id"]} ({a.Count} against {b.Count} terms)");
    }
    Console.WriteLine($"compare: {same:N0} equal, {differ:N0} different, {neither:N0} without either vector, {unmarked:N0} unmarked");
    return differ == 0 && unmarked == 0 && same > 0 ? 0 : 1;
}

static Dictionary<long, float> Pairs(JsonNode? sparse)
{
    var pairs = new Dictionary<long, float>();
    if (sparse is null) return pairs;
    var indices = sparse["indices"]!.AsArray();
    var values = sparse["values"]!.AsArray();
    for (var i = 0; i < indices.Count; i++) pairs[(long)indices[i]!] = (float)values[i]!;
    return pairs;
}

sealed class EmbedRefused(string message) : Exception(message);
sealed class RetryableStatus(string message) : Exception(message);
