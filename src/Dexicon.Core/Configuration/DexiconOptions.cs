namespace Dexicon.Core.Configuration;

/// <summary>
/// Root configuration, bound from <c>DEXICON__*</c> environment variables.
/// Every value has a working default. Which workspace the container can see is a property
/// of the bind mount (<c>WORKSPACE_ROOT</c> in <c>.env</c>), not of this tree.
/// </summary>
public sealed class DexiconOptions
{
    public const string SectionName = "Dexicon";

    public QdrantOptions Qdrant { get; init; } = new();
    public OllamaOptions Ollama { get; init; } = new();
    public EmbeddingOptions Embedding { get; init; } = new();
    public IndexingOptions Indexing { get; init; } = new();
    public UploadOptions Upload { get; init; } = new();
    public BootstrapOptions Bootstrap { get; init; } = new();
    public AdminOptions Admin { get; init; } = new();
    public StorageOptions Storage { get; init; } = new();
    public LogOptions Log { get; init; } = new();
    public SearchLogOptions SearchLog { get; init; } = new();
}

public sealed class QdrantOptions
{
    /// <summary>gRPC endpoint. Namespaced service name, never a bare "qdrant"; see docs/09.</summary>
    public string Endpoint { get; init; } = "http://dexicon-qdrant:6334";

    /// <summary>
    /// Qdrant API key. Must not be blank: Qdrant enables auth on the PRESENCE of its
    /// key variable, so an empty string turns auth on with an unmatchable key.
    /// Compose supplies a non-empty default. See docs/09-deployment.md.
    /// </summary>
    public string? ApiKey { get; init; }
}

public sealed class OllamaOptions
{
    public string Endpoint { get; init; } = "http://dexicon-ollama:11434";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
    public int MaxRetries { get; init; } = 2;
}

public sealed class EmbeddingOptions
{
    /// <summary>
    /// The default model for new chunk sets: the one a corpus gets when its creator does
    /// not choose one.
    ///
    /// `embeddinggemma` because it led both retrieval sweeps; see
    /// docs/benchmarks.md. This is the default for new corpora only: an existing chunk
    /// set records its own model and is untouched, which is why changing this costs a
    /// larger first pull and nothing else.
    /// </summary>
    public string Model { get; init; } = "embeddinggemma";

    /// <summary>Which configured provider new chunk sets use by default.</summary>
    public string Provider { get; init; } = "ollama";

    /// <summary>
    /// Embedding requests in flight at once, PER PROVIDER and across every job.
    ///
    /// Per provider because the limit describes an endpoint: one Ollama admitting four
    /// sequences says nothing about what an OpenAI deployment will take. Across every
    /// job because it describes that endpoint and not a caller — this was a semaphore
    /// constructed inside each call, so it bounded one embed and nothing else, and two
    /// corpora indexing at once would have sent twice this number with the setting
    /// reading 4.
    ///
    /// Matched to <c>OLLAMA_NUM_PARALLEL</c> for an Ollama deployment. Measured
    /// A/B/A/B against a running index: 49.8% and 50.4% of the runner's time busy at 1,
    /// against 78.0% and 80.3% at 4.
    /// </summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>Chunks per embedding request.</summary>
    public int BatchSize { get; init; } = 32;

    /// <summary>
    /// The embedding backends this deployment can reach, keyed by the name a chunk set
    /// records. Ollama is configured by default and needs nothing; the rest are opt-in.
    /// </summary>
    public Dictionary<string, EmbeddingProviderOptions> Providers { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ollama"] = new() { Kind = EmbeddingProviderKind.Ollama },
    };
}

public enum EmbeddingProviderKind { Ollama = 0, OpenAI = 1, AzureOpenAI = 2 }

/// <summary>
/// One embedding backend. A chunk set records the provider NAME and the model; the
/// credentials live here, in configuration, and never in the catalogue. A database row
/// that carries an API key cannot be backed up casually.
/// </summary>
public sealed class EmbeddingProviderOptions
{
    public EmbeddingProviderKind Kind { get; init; }

    /// <summary>
    /// The server's address. Ollama defaults to the top-level Ollama setting and Azure requires one. For
    /// OpenAI, leave it unset to use api.openai.com, or give the base URL of an OpenAI-compatible server,
    /// including the version segment (<c>http://host:8080/v1</c>).
    /// </summary>
    public string? Endpoint { get; init; }

    /// <summary>
    /// The name of the environment variable holding the API key, not the key itself.
    ///
    /// Configuration files get committed; environment variables do not. Naming the
    /// variable keeps appsettings.json safe to check in while the secret stays in the
    /// environment, which is the same split .env has used since the first commit.
    /// </summary>
    public string? ApiKeyEnvVar { get; init; }

    /// <summary>
    /// Read directly, for deployments that inject configuration from a secret store and
    /// have no environment to name. Left null by anything that can use
    /// <see cref="ApiKeyEnvVar"/>, and never logged.
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>
    /// Models to offer in the UI for providers that cannot be asked. Ollama reports what
    /// it has pulled; OpenAI's model list is long and mostly not embeddings, so a short
    /// curated list is preferable to a filtered dump; free text still works.
    /// </summary>
    public List<string> Models { get; init; } = [];

    /// <summary>
    /// Whether the provider is unusable without a key. A local OpenAI-compatible server often takes none,
    /// so an OpenAI provider with its own endpoint needs one only when a key or a variable is named.
    /// </summary>
    public bool RequiresApiKey => Kind switch
    {
        EmbeddingProviderKind.AzureOpenAI => true,
        EmbeddingProviderKind.OpenAI => string.IsNullOrWhiteSpace(Endpoint)
            || !string.IsNullOrWhiteSpace(ApiKey)
            || !string.IsNullOrWhiteSpace(ApiKeyEnvVar),
        _ => false,
    };

    /// <summary>The configured key, or the one in the named environment variable. Null when neither has one.</summary>
    public string? ResolveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(ApiKey)) return ApiKey;

        var key = ApiKeyEnvVar is { Length: > 0 } variable ? Environment.GetEnvironmentVariable(variable) : null;
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }
}

public sealed class IndexingOptions
{
    public int MaxFileBytes { get; init; } = 262_144;

    /// <summary>
    /// Size cap for formats that go through an extractor: PDF, EPUB, DOCX, PPTX, HTML and Claude Code transcripts. Separate
    /// from <see cref="MaxFileBytes"/> because a 300-page PDF is normal and a 300 KB source
    /// file is not, and one number cannot mean both.
    ///
    /// 512 MB. It was a hard-coded 64 MB, chosen when PDF extraction copied the whole file
    /// into a growing MemoryStream and then called ToArray() on it, nearly 400 MB of raw
    /// bytes for a 128 MB book before a page was parsed. PdfPig reads a seekable stream, so
    /// that copying is gone and the ceiling with it.
    ///
    /// It is still a cap rather than no cap: extraction holds the TEXT of the document in
    /// memory, and a chunked, embedded index of a very large file is slow rather than
    /// broken. Raise it if you have the memory; a file over it is reported as skipped with
    /// its size and the cap, never silently dropped.
    /// </summary>
    public long DocumentMaxBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>
    /// How long a file may go on reading itself during extraction before it is abandoned.
    /// 0 disables the limit. What the timeout leaves behind depends on the caller: a workspace
    /// file is recorded as failed with the timeout text and tried again on a later refresh; an
    /// uploaded file is listed under <c>failed</c> in the upload response and no document record
    /// is created; a stored document being extracted again after an extractor change keeps its
    /// cached text and is tried again on a later pass.
    ///
    /// Extraction is a synchronous call into PdfPig or the OpenXML readers, none of which
    /// take a cancellation token, so a job's own token cannot interrupt one. Without a
    /// limit a single unreadable file holds the corpus and everything queued behind it: a
    /// truncated 68 MB PDF did exactly that for over two hours, and only a container
    /// restart ended it. <see cref="Extraction.DeadlineStream"/> enforces the budget on
    /// the file's own reads, which is what lets the thread unwind instead of being left
    /// running.
    ///
    /// WHAT IT COVERS. The clock is read between operations on the file, so on its own it bounds a file that keeps
    /// reading, and the parse of HTML, which the clock cancels. PDF, DOCX, PPTX, EPUB and HTML files are read in a
    /// child process (<see cref="Extraction.DocumentExtraction"/>), which is killed 15 seconds after the budget, so
    /// a read that never returns or a long computation between reads ends there. Transcripts and text files are read
    /// in the server's process, where the clock is the only bound.
    ///
    /// 300s is far above anything healthy. The slowest legitimate file measured here is an
    /// intact 84 MB PDF at 13s, and the limit exists for the pathological case rather than
    /// the large one. Raise it if a genuinely enormous document is being rejected; the
    /// failure names the file and the budget.
    /// </summary>
    public int ExtractionTimeoutSeconds { get; init; } = 300;

    /// <summary>
    /// The most memory, in MB, that the process reading one PDF, DOCX, PPTX, EPUB or HTML file may use for its
    /// objects. A file that needs more fails. A workspace file or a stored document is tried again on a later pass;
    /// a new upload is listed under failed and has to be sent again. 0 sets no limit.
    /// </summary>
    public int ExtractionMemoryMb { get; init; } = 2048;

    /// <summary>
    /// Chunk size in tokens for a new corpus, and for a new chunk set with nothing to
    /// inherit from. An existing set stores its own and reads it back, so changing this
    /// migrates nothing and costs no reindex.
    ///
    /// 256, measured. Scored on whether the text handed back contains the answer, rather
    /// than on which file ranked first, 256-token chunks answered 0.527 of 55 questions
    /// against 0.291 for 768 at a 1,500-character budget, converging at 6,000 (0.600
    /// against 0.582). A smaller chunk points at a narrower part of a document and more of
    /// them fit in a caller's budget, and at a tight budget that is most of the difference.
    ///
    /// The retrieval sweep found this before and set it aside twice, because a file split
    /// finer has more chances to land one chunk in the top ten and that flatters a file-rank
    /// metric. It is only flattery if the chunk is what the caller receives; scored on what
    /// the caller reads, it holds. See D-31 and its amendment.
    ///
    /// 256 is the smallest size demonstrated. Below it is untested, and there is a floor
    /// where a chunk carries too little to embed distinctively.
    /// </summary>
    public int ChunkSize { get; init; } = 256;

    /// <summary>
    /// Overlap in tokens, on the same terms as the size above: a new corpus, or a new
    /// chunk set with nothing to inherit from. Held at the same eighth of the chunk size
    /// the previous default was, so this change moves one variable rather than two.
    ///
    /// The same measurement swept overlap and found nothing to gain: at 256 tokens it
    /// scored 0.527 with no overlap against 0.473 with 100, and identically at a wider
    /// budget. That difference is 29 answers against 26 out of 55, which is noise, so this
    /// is not evidence for removing overlap — only that there is no case for carrying more
    /// of it. At 256 tokens the old flat 100 would have been 39% rather than 13%, inflating
    /// the chunk count by about two thirds for no measured return.
    /// </summary>
    public int ChunkOverlap { get; init; } = 32;
    public string BoundaryMode { get; init; } = "language-aware";

    /// <summary>
    /// How many corpora may be indexed at once.
    ///
    /// The queue was one job at a time for the life of the process, so a corpus that
    /// takes hours owned the machine: a 1,834-file library measured 13.7 hours to
    /// refresh, and a sixteen-file corpus queued behind it waited all of that. Nothing
    /// about the work required it. Two jobs on ONE corpus are still excluded, by the
    /// lease rather than by the queue, which is where that exclusion belongs.
    ///
    /// Raising this does not multiply the load on the embedding endpoint or the
    /// filesystem, because those are bounded separately below. It multiplies the number
    /// of catalogue connections and the memory held by in-flight documents, which is
    /// what to watch if you raise it a long way.
    /// </summary>
    public int MaxConcurrentCorpora { get; init; } = 4;

    /// <summary>
    /// How many files may be extracted at once, across every job.
    ///
    /// Extraction is CPU-bound parsing: PdfPig laying out a page, the OpenXML readers
    /// walking a package. The limit is the machine's, not a corpus's, which is why it is
    /// counted across jobs rather than within one. A corpus indexing alone may use all of
    /// it; four indexing together share it. Uploaded files are extracted this many at a time too, in slots of their
    /// own.
    /// </summary>
    public int MaxConcurrentExtractions { get; init; } = 4;

    /// <summary>
    /// Discovery passes at once. Its own limit because a sweep is a walk and a few
    /// hundred rows, and the reason it has a lane at all is that it must not wait behind
    /// indexing (D-32). More than a couple contend for the catalogue's single writer to
    /// finish a two-second job marginally sooner.
    /// </summary>
    public int MaxConcurrentSweeps { get; init; } = 2;

    /// <summary>
    /// Full and rebuild passes at once, held below <see cref="MaxConcurrentCorpora"/> on
    /// purpose: a rebuild re-embeds every file it walks, so several together saturate the
    /// embedding endpoint and slow each other without finishing any sooner. Incremental
    /// passes keep their own slots while one runs.
    /// </summary>
    public int MaxConcurrentRebuilds { get; init; } = 1;

    /// <summary>0 disables automatic refresh; the UI button and MCP tool still work.</summary>
    public int RefreshMinutes { get; init; }

    /// <summary>Root under which every workspace source must resolve. Read-only bind mount.</summary>
    public string WorkspaceRoot { get; init; } = "/workspaces";
}

public sealed class UploadOptions
{
    /// <summary>
    /// The most files one upload request is read for, and the number of files at
    /// <see cref="MaxFileBytes"/> its byte bound allows. A file part past that count is not read.
    /// </summary>
    public const int BatchFiles = 10;

    /// <summary>
    /// The most multipart sections, file parts and form fields together, one upload request is read
    /// for. Only file parts count towards <see cref="BatchFiles"/>, so without this a body of empty
    /// form fields is bounded by <see cref="MaxRequestBytes"/> alone: about 29 million sections at the
    /// default. The web UI sends one <c>files</c> part per file, ten at most, so 100 leaves room for the
    /// fields a script adds beside them.
    /// </summary>
    public const int MaxSections = 100;

    /// <summary>
    /// Added to the request bound for part headers, boundaries and form fields, so a batch of
    /// <see cref="BatchFiles"/> files that each fit the cap is not refused for its framing.
    /// </summary>
    public const long FramingAllowanceBytes = 1_048_576;

    /// <summary>The largest single file stored. Applied while the file is copied.</summary>
    public long MaxFileBytes { get; init; } = 209_715_200;

    /// <summary>
    /// The largest body one upload request may have: <see cref="BatchFiles"/> files at
    /// <see cref="MaxFileBytes"/> plus <see cref="FramingAllowanceBytes"/>. It follows the
    /// per-file cap and has no setting of its own.
    /// </summary>
    public long MaxRequestBytes =>
        MaxFileBytes > (long.MaxValue - FramingAllowanceBytes) / BatchFiles
            ? long.MaxValue
            : MaxFileBytes * BatchFiles + FramingAllowanceBytes;
}

public sealed class BootstrapOptions
{
    /// <summary>
    /// Blank mints nothing; keys are created under Access. Set, it must read
    /// <c>dex_&lt;id&gt;_&lt;secret&gt;</c> and is adopted as a key holding <c>search</c> and <c>ingest</c>.
    /// </summary>
    public string? Token { get; init; }
}

/// <summary>
/// The administrator's credential, which is the only route to the <c>admin</c> scope.
/// </summary>
public sealed class AdminOptions
{
    /// <summary>
    /// Blank generates a password on first run and logs it exactly once. Set, it is applied
    /// on every start, so it is also the way back in after a forgotten one.
    /// </summary>
    public string? Password { get; init; }

    public const int MinSignInWaitSeconds = 1;
    public const int MaxSignInWaitSeconds = 300;

    /// <summary>
    /// Password attempts are checked one at a time. This is how long another attempt waits for its turn before
    /// it is refused. The default is longer than the longest sign-in delay, so with one attempt ahead, a second
    /// tab or a retried request waits rather than being refused. A value outside the range is brought into it.
    /// </summary>
    public int SignInWaitSeconds { get; init; } = 35;
}

/// <summary>
/// Declared as a real section rather than read as a loose configuration key. Compose
/// sets DEXICON__LOG__LEVEL, and a variable the options tree has no home for is a
/// variable nobody can discover.
/// </summary>
public sealed class LogOptions
{
    /// <summary>Trace | Debug | Information | Warning | Error</summary>
    public string Level { get; init; } = "Information";
}

/// <summary>
/// The record of searches that ran, shown on the Search history screen. It holds what callers typed: the context
/// hook, where it is registered, sends each prompt it handles in full, an agent's MCP queries are stored too, and the
/// catalogue, and every backup of it, keeps the text for
/// <see cref="RetentionDays"/> days. See docs/10-security-secrets.md.
/// </summary>
public sealed class SearchLogOptions
{
    /// <summary>False records nothing. Rows already written stay until retention removes them.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// False keeps each search's length, limit, scores and timing and drops its text and the text of its filters. The
    /// Search history screen then cannot say what was asked.
    /// </summary>
    public bool StoreQueryText { get; init; } = true;

    /// <summary>Days a row is kept, counted from the search. 0, or a negative number, keeps every row, and the table then grows without bound.</summary>
    public int RetentionDays { get; init; } = 30;
}

public sealed class StorageOptions
{
    public string DataPath { get; init; } = "/data";
    public string CatalogFileName { get; init; } = "catalog.db";

    /// <summary>
    /// How long SQLite waits for a locked catalogue before giving up, applied as
    /// <c>PRAGMA busy_timeout</c> on every connection.
    ///
    /// 30s because that is the provider's own command timeout, so neither gives up before
    /// the other: below it, SQLite would fail a wait the caller was still prepared to make;
    /// above it, the caller aborts a wait SQLite was still making. It is a ceiling on
    /// waiting rather than a prediction of how long a write takes, which is why it is not
    /// sized against any particular job.
    /// </summary>
    public int BusyTimeoutSeconds { get; init; } = 30;

    public string CatalogPath => Path.Combine(DataPath, CatalogFileName);
    public string BlobRoot => Path.Combine(DataPath, "blobs");
}
