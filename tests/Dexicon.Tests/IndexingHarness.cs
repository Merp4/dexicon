using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Documents;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;
using Dexicon.Core.Selection;
using Dexicon.Core.Vectors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Dexicon.Tests;

/// <summary>
/// A real <see cref="CorpusIndexer"/> over a temporary workspace, a file-backed catalogue
/// and a vector store that holds its points.
///
/// The indexer's own tests had only ever reached its static helpers, so anything about a
/// whole pass — what it deletes, what it counts — was unreachable. Shared rather than
/// written per test class, because the wiring is what makes those tests expensive and
/// none of it is what any one test is about.
/// </summary>
internal sealed class IndexingHarness : IAsyncDisposable
{
    public const string Model = "nomic-embed-text";
    public const string Collection = $"dexicon__{Model}__768";
    public const string CorpusId = "corpus-1";
    public const string SourceId = "source-1";

    /// <summary>
    /// The ids of the key rows every harness starts with, each reaching every corpus: <c>k</c>, then
    /// <c>k1</c> to <c>k9</c>. Tests build a principal under one of these by hand without issuing a
    /// key, and the resolver takes a principal with no row for a key that reaches nothing. A test
    /// that needs a key restricted to some corpora issues one with its corpus ids.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultKeyIds = ["k", .. Enumerable.Range(1, 9).Select(i => $"k{i}")];

    private readonly string _dataPath;
    private readonly ServiceProvider _services;
    private readonly string[] _sourceRoots;

    /// <summary>Each source's root on disk, in the order they were declared.</summary>
    public IReadOnlyList<string> SourceDirectories { get; }

    /// <summary>The profile every indexing pass of this harness reads.</summary>
    public FixedProfiles Profiles { get; } = new();

    /// <summary>Where the catalogue and the workspace live, for a test that has to reach them.</summary>
    public string DataPath => _dataPath;

    /// <summary>The first source's root. Files written here are what a pass walks.</summary>
    public string SourceDirectory => SourceDirectories[0];

    /// <summary>The id the nth declared source is seeded with.</summary>
    public static string SourceIdFor(int index) => $"source-{index + 1}";

    public RecordingVectorStore Vectors { get; } = new();

    /// <summary>What each pass embeds with. A test that needs embedding to fail replaces it.</summary>
    public IEmbeddingService Embedder { get; set; } = new FixedEmbedder();

    private IndexingHarness(string dataPath, string[] sourceRoots, string[] sourceDirectories,
        ServiceProvider services)
    {
        _dataPath = dataPath;
        _sourceRoots = sourceRoots;
        SourceDirectories = sourceDirectories;
        _services = services;
    }

    /// <summary>
    /// A workspace with one directory per source root. Roots may nest ("outer",
    /// "outer/inner"), which is how a corpus with a more specific source is built.
    /// </summary>
    public static Task<IndexingHarness> StartAsync(params string[] sourceRoots) =>
        StartAsync(null, sourceRoots);

    /// <summary>
    /// A harness whose logging goes to <paramref name="logs"/> as well, for a test that reads what a
    /// component the harness builds says, Entity Framework Core included: the catalogue context is
    /// built from the harness's own service provider, so its warnings land there.
    /// </summary>
    public static Task<IndexingHarness> StartWithLogsAsync(ILoggerProvider logs, params string[] sourceRoots) =>
        StartCoreAsync(null, logs, sourceRoots);

    /// <param name="watcher">
    /// An extra command interceptor on the catalogue, for a test that has to act at a
    /// point inside a pass. Opening a window deliberately is the only way to be in one
    /// from outside, and hoping to land in it is a test that quietly stops testing.
    /// </param>
    public static Task<IndexingHarness> StartAsync(
        IInterceptor? watcher, params string[] sourceRoots) =>
        StartCoreAsync(watcher, null, sourceRoots);

    private static async Task<IndexingHarness> StartCoreAsync(
        IInterceptor? watcher, ILoggerProvider? logs, string[] sourceRoots)
    {
        if (sourceRoots.Length == 0) sourceRoots = ["notes"];

        var dataPath = Path.Combine(Path.GetTempPath(), $"dexicon-indexing-{Guid.NewGuid():N}");
        var workspace = Path.Combine(dataPath, "workspace");
        var sourceDirectories = sourceRoots.Select(r => Path.Combine(workspace, r)).ToArray();
        foreach (var dir in sourceDirectories) Directory.CreateDirectory(dir);

        var options = Options.Create(new DexiconOptions
        {
            Storage = new StorageOptions { DataPath = dataPath },
            Indexing = new IndexingOptions { WorkspaceRoot = workspace },
        });

        // A file rather than :memory:, because the reader gives every file its own scope
        // and so its own connection. An in-memory database is per-connection, so the
        // extraction cache would write into a catalogue nothing else can see.
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            if (logs is not null) b.AddProvider(logs);
        });
        services.AddSingleton(options);
        // The same interceptor the app registers, and for the reason this harness exists:
        // the reader opens a connection per file on several threads, and SQLite's default
        // busy_timeout of 0 turns any overlap into SQLITE_BUSY rather than a short wait.
        // Left off, these tests would diverge from production in the one respect their
        // concurrency is meant to exercise, and fail intermittently.
        services.AddDbContext<CatalogDbContext>(
            o => o.UseSqlite($"Data Source={Path.Combine(dataPath, "catalog.db")};Pooling=False")
                  .AddInterceptors(watcher is null
                      ? [new SqlitePragmas(TimeSpan.FromSeconds(30), NullLogger<SqlitePragmas>.Instance)]
                      : new IInterceptor[]
                      {
                          new SqlitePragmas(TimeSpan.FromSeconds(30), NullLogger<SqlitePragmas>.Instance),
                          watcher,
                      }));
        services.AddSingleton<IndexingLimits>();
        services.AddScoped<ExtractedTextCache>();
        var provider = services.BuildServiceProvider();

        await using (var db = new CatalogDbContext(
            provider.GetRequiredService<DbContextOptions<CatalogDbContext>>()))
            await db.Database.EnsureCreatedAsync();

        var harness = new IndexingHarness(dataPath, sourceRoots, sourceDirectories, provider);
        await harness.SeedKeysAsync();
        return harness;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        try
        {
            // git leaves read-only objects behind, which Directory.Delete will not remove.
            foreach (var file in Directory.EnumerateFiles(_dataPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dataPath, recursive: true);
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// A catalogue context the caller owns and disposes.
    ///
    /// Built from the registered options rather than resolved out of a scope: a scope
    /// created to reach one service and then dropped is never disposed, so it holds
    /// everything it resolved for the rest of the run. The indexer's own internals still
    /// take real scopes from the provider, and they dispose them.
    /// </summary>
    public CatalogDbContext NewContext() =>
        new(_services.GetRequiredService<DbContextOptions<CatalogDbContext>>());

    /// <summary>The options the harness was built with, for a test that calls a tool directly.</summary>
    public IOptions<DexiconOptions> Settings => _services.GetRequiredService<IOptions<DexiconOptions>>();

    /// <summary>
    /// Corpus and source configuration on the harness's catalogue, vector store and
    /// workspace. Its queue is a real one on a scheduler nothing drains, so a queued job is
    /// a row a test can read.
    /// </summary>
    public Dexicon.Api.CorpusConfiguration NewConfiguration(CatalogDbContext db, IVectorStore? vectors = null)
    {
        var options = _services.GetRequiredService<IOptions<DexiconOptions>>();
        var scheduler = new WorkScheduler(options);
        return new Dexicon.Api.CorpusConfiguration(db, vectors ?? Vectors, Embedder, options,
            new IndexJobQueue(db, scheduler, NullLogger<IndexJobQueue>.Instance), new SweepQueue(scheduler),
            NullLogger<Dexicon.Api.CorpusConfiguration>.Instance);
    }

    /// <summary>
    /// The proposal service over one catalogue context, as the app builds it: the removals it runs
    /// share the context, which is what lets a decision and the removal it names be one save.
    /// </summary>
    public Dexicon.Api.ProposalService NewProposals(CatalogDbContext db) =>
        new(db, NewConfiguration(db), new Dexicon.Infrastructure.VectorStoreCleanup(db, Vectors, NullLogger<Dexicon.Infrastructure.VectorStoreCleanup>.Instance),
            NewDocumentService(db), Settings, TimeProvider.System,
            NullLogger<Dexicon.Api.ProposalService>.Instance);

    /// <summary>
    /// One tick of the scheduled refresh over the harness's catalogue, as the hosted service
    /// would run it: every corpus nothing is working on gets a refresh queued.
    /// </summary>
    public async Task RunRefreshTickAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_services.GetRequiredService<IOptions<DexiconOptions>>());
        services.AddSingleton(_services.GetRequiredService<DbContextOptions<CatalogDbContext>>());
        services.AddScoped<CatalogDbContext>(sp =>
            new CatalogDbContext(sp.GetRequiredService<DbContextOptions<CatalogDbContext>>()));
        services.AddSingleton<WorkScheduler>();
        services.AddScoped<IndexJobQueue>();

        await using var provider = services.BuildServiceProvider();
        var refresher = new ScheduledRefreshService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<DexiconOptions>>(),
            NullLogger<ScheduledRefreshService>.Instance);

        await refresher.RunTickAsync(default);
    }

    /// <summary>A curated corpus's part of a refresh, over one catalogue context, as the app builds it.</summary>
    public SelectionPass NewSelectionPass(CatalogDbContext db) =>
        new(db, new SelectionInventory(db), new SelectionRecord(db), new SelectionFiles(Settings), NewTexts(db), NewReader());

    /// <summary>Compares a curated corpus's documents with its description, over one catalogue context.</summary>
    /// <summary>How long a preview waits for the model, when a test needs it shorter than the app's.</summary>
    public TimeSpan PreviewWait { get; set; } = TimeSpan.FromSeconds(30);

    public SelectionCloseness NewCloseness(CatalogDbContext db) =>
        new(db, new SelectionInventory(db), NewTexts(db), Embedder, Profiles, NullLogger<SelectionCloseness>.Instance)
        { PreviewWait = PreviewWait };

    public SelectionTexts NewTexts(CatalogDbContext db) => new(db, new SelectionFiles(Settings), NewReader());

    /// <summary>The API's selection services, over one catalogue context.</summary>
    public SelectionService NewSelectionService(CatalogDbContext db, IndexJobQueue queue) =>
        new(db, new SelectionRequestReader(db), new SelectionInventory(db), new SelectionRecord(db), NewReview(db), queue);

    public SelectionReview NewReview(CatalogDbContext db) =>
        new(db, new SelectionInventory(db), new SelectionRecord(db), NewCloseness(db), NewTexts(db));

    public SelectionPreviewer NewPreviewer(CatalogDbContext db) =>
        new(db, new SelectionRequestReader(db), new SelectionInventory(db), NewTexts(db), NewCloseness(db), new SelectionRecord(db));

    private WorkspaceFileReader NewReader() => new(_services.GetRequiredService<IServiceScopeFactory>(), Settings);

    /// <summary>
    /// Leases over the harness's catalogue. The state is the corpus row, so a hold taken
    /// through one instance is seen by every other.
    /// </summary>
    /// <param name="renew">How often a hold renews, for a test that needs it to notice a loss quickly.</param>
    /// <param name="log">Where the leases log, for a test that reads what they said.</param>
    public CorpusLeases NewLeases(TimeSpan? renew = null, ILogger<CorpusLeases>? log = null) =>
        new(_services.GetRequiredService<IServiceScopeFactory>(),
            log ?? NullLogger<CorpusLeases>.Instance, renew: renew);

    /// <summary>
    /// A document service on the harness's own storage, so blobs land where the indexer
    /// will look for them. Building one from fresh options puts them somewhere else and
    /// the pass then reports every attachment as having no stored text.
    /// </summary>
    public DocumentService NewDocumentService(CatalogDbContext db, ILogger<DocumentService>? log = null) =>
        new(db, _services.GetRequiredService<IOptions<DexiconOptions>>(),
            log ?? NullLogger<DocumentService>.Instance);

    /// <summary>
    /// A corpus that holds a stored document, so that the attach endpoint, which takes only a document that a
    /// corpus the caller reaches holds, can attach it to another corpus. The corpus has no chunk sets.
    /// </summary>
    public async Task HoldElsewhereAsync(string sha256)
    {
        await using var db = NewContext();
        var holder = new Corpus { Id = "holder", Name = "holder", State = CorpusState.Ready, CreatedUtc = DateTime.UtcNow };
        db.Corpora.Add(holder);
        await db.SaveChangesAsync();
        await NewDocumentService(db).AttachAsync(holder, sha256, "held.txt");
    }

    private async Task SeedKeysAsync()
    {
        await using var db = NewContext();
        db.Tokens.AddRange(DefaultKeyIds.Select(id => new ApiToken
        {
            Id = id,
            Name = id,
            TokenHash = [1],
            TokenSalt = [2],
            Scopes = Scopes.Search,
            CreatedUtc = DateTime.UtcNow,
            AllCorpora = true,
        }));
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// One corpus with <paramref name="sets"/> chunk sets, over one source per root the
    /// harness was started with. An upload corpus gets a single source with no root.
    /// </summary>
    public async Task SeedCorpusAsync(SourceKind kind, int sets = 1, string? gitOptions = null)
    {
        await using var db = NewContext();
        var corpus = new Corpus
        {
            Id = CorpusId,
            Name = "notes",
            State = CorpusState.Ready,
            CreatedUtc = DateTime.UtcNow,
        };

        for (var i = 0; i < sets; i++)
            corpus.ChunkSets.Add(new ChunkSet
            {
                Id = $"set-{i + 1}",
                CorpusId = corpus.Id,
                Name = i == 0 ? "default" : $"alt-{i}",
                EmbeddingModel = Model,
                EmbeddingDimensions = 768,
                CollectionName = Collection,
                ChunkSize = 256,
                ChunkOverlap = 0,
                BoundaryMode = "blank-line",
                IsDefault = i == 0,
                State = CorpusState.Ready,
                CreatedUtc = DateTime.UtcNow,
            });

        // A git-history source is rooted like a workspace one: it is a directory in the
        // workspace, and what differs is that its units are commits rather than files.
        if (kind is SourceKind.Workspace or SourceKind.GitHistory)
        {
            for (var i = 0; i < _sourceRoots.Length; i++)
                corpus.Sources.Add(new Source
                {
                    Id = SourceIdFor(i),
                    CorpusId = corpus.Id,
                    Kind = kind,
                    RootPath = _sourceRoots[i],
                    GitOptions = gitOptions,
                    CreatedUtc = DateTime.UtcNow,
                });
        }
        else
        {
            corpus.Sources.Add(new Source
            {
                Id = SourceId,
                CorpusId = corpus.Id,
                Kind = kind,
                RootPath = null,
                CreatedUtc = DateTime.UtcNow,
            });
        }

        db.Corpora.Add(corpus);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Queue a job and run it to completion, as the worker does. <paramref name="readTracking"/>
    /// replaces how a history source's tracking is read, so a test can make it fail.
    /// </summary>
    /// <param name="log">Where the indexer logs, for a test that reads what it said.</param>
    /// <param name="saveRetryDelay">
    /// The wait before the failure save is retried. Zero unless a test says otherwise, so a
    /// run that retries is not slowed by it.
    /// </param>
    /// <param name="beforePass">
    /// Runs once the job row is saved and before the pass starts, so a test can open a window
    /// that covers everything the pass writes, its first claim on the corpus included.
    /// </param>
    /// <param name="leases">
    /// The leases the pass takes the corpus with. A test that has the pass lose its lease
    /// gives it ones that renew often enough to notice within the test.
    /// </param>
    /// <param name="documentsFor">
    /// The document service the pass reads stored text through, built over the pass's own context,
    /// for a test that replaces how an upload is extracted.
    /// </param>
    /// <param name="cancel">The caller's token, for a test that stops the pass the way a caller does.</param>
    public async Task<IndexJob> RunIndexAsync(JobKind kind = JobKind.Refresh,
        Func<GitRepository, string, DateTime, CancellationToken, Task<GitTracking>>? readTracking = null,
        ILogger<CorpusIndexer>? log = null, TimeSpan? saveRetryDelay = null, Action? beforePass = null,
        CorpusLeases? leases = null, Func<CatalogDbContext, DocumentService>? documentsFor = null,
        CancellationToken cancel = default)
    {
        string jobId;
        await using (var db = NewContext())
        {
            var job = new IndexJob
            {
                Id = Ulid.NewUlid().ToString(),
                CorpusId = CorpusId,
                Kind = kind,
                State = JobState.Queued,
                QueuedUtc = DateTime.UtcNow,
            };
            db.Jobs.Add(job);

            // The row has to exist for the pass to run. The token is the pass's, not this setup's.
            await db.SaveChangesAsync(CancellationToken.None);
            jobId = job.Id;
        }

        beforePass?.Invoke();

        var options = _services.GetRequiredService<IOptions<DexiconOptions>>();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();

        await using var runDb = NewContext();
        var indexer = new CorpusIndexer(
            runDb,
            new WorkspaceFileReader(scopes, options),
            NewSelectionPass(runDb),
            NewCloseness(runDb),
            Vectors,
            Embedder,
            Profiles,
            documentsFor?.Invoke(runDb) ?? new DocumentService(runDb, options, NullLogger<DocumentService>.Instance),
            leases ?? new CorpusLeases(scopes, NullLogger<CorpusLeases>.Instance),
            options,
            log ?? NullLogger<CorpusIndexer>.Instance)
        {
            ReadTracking = readTracking ?? GitHistory.TrackingAsync,
            SaveRetryDelay = saveRetryDelay ?? TimeSpan.Zero,
        };

        return await indexer.RunAsync(jobId, null, cancel);
    }

    /// <summary>
    /// Runs two jobs, one after the other, on the one indexer, for a test of what an indexer keeps from
    /// one job to the next. <paramref name="betweenJobs"/> runs after the first.
    /// </summary>
    public async Task<IndexJob> RunTwoJobsOnOneIndexerAsync(
        Func<CatalogDbContext, DocumentService> documentsFor, Action betweenJobs)
    {
        var options = _services.GetRequiredService<IOptions<DexiconOptions>>();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        await using var runDb = NewContext();
        var indexer = new CorpusIndexer(
            runDb,
            new WorkspaceFileReader(scopes, options),
            NewSelectionPass(runDb),
            NewCloseness(runDb),
            Vectors,
            Embedder,
            Profiles,
            documentsFor(runDb),
            new CorpusLeases(scopes, NullLogger<CorpusLeases>.Instance),
            options,
            NullLogger<CorpusIndexer>.Instance)
        {
            SaveRetryDelay = TimeSpan.Zero,
        };

        IndexJob last = null!;
        for (var run = 0; run < 2; run++)
        {
            string jobId;
            await using (var db = NewContext())
            {
                var job = new IndexJob
                {
                    Id = Ulid.NewUlid().ToString(),
                    CorpusId = CorpusId,
                    Kind = JobKind.Refresh,
                    State = JobState.Queued,
                    QueuedUtc = DateTime.UtcNow,
                };
                db.Jobs.Add(job);
                await db.SaveChangesAsync(CancellationToken.None);
                jobId = job.Id;
            }

            last = await indexer.RunAsync(jobId, null, CancellationToken.None);
            if (run == 0) betweenJobs();
        }

        return last;
    }

    /// <summary>
    /// A discovery sweep over the harness's corpus, on its own catalogue connection as
    /// the hosted one would have.
    /// </summary>
    public async Task<SweepResult> SweepAsync(ILogger<CorpusSweeper>? log = null)
    {
        await using var db = NewContext();
        var sweeper = new CorpusSweeper(
            db,
            new CorpusLeases(_services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<CorpusLeases>.Instance),
            _services.GetRequiredService<IOptions<DexiconOptions>>(),
            log ?? NullLogger<CorpusSweeper>.Instance);

        return await sweeper.SweepAsync(CorpusId, CancellationToken.None);
    }

    /// <summary>
    /// One file's row in one chunk set.
    ///
    /// The set has to be named. There is a row per set, so an unfiltered read returns
    /// whichever the provider happens to order first, and an assertion about the set
    /// under test would pass or fail on the other one's state.
    /// </summary>
    public async Task<FileChunkState> StateOfAsync(string relativePath, string chunkSetId = "set-1",
        string? sourceId = null)
    {
        await using var db = NewContext();
        return await db.FileChunkStates
            .Where(s => s.ChunkSetId == chunkSetId
                     && db.Files.Any(f => f.Id == s.FileId
                                       && f.RelativePath == relativePath
                                       && (sourceId == null || f.SourceId == sourceId)))
            .SingleAsync();
    }

    public Task WriteFileAsync(string name, string content, int source = 0) =>
        File.WriteAllTextAsync(Path.Combine(SourceDirectories[source], name), content);

    /// <summary>Enough paragraphs to chunk, without being about anything.</summary>
    public static string Prose(string word) =>
        string.Join("\n\n", Enumerable.Range(1, 12).Select(i => $"Paragraph {i} about {word}."));

    // ---- doubles ----------------------------------------------------------------

    /// <summary>
    /// A vector store that actually holds points, so "the vectors are gone" is a question
    /// about its contents rather than about which methods were called. An assertion on a
    /// call would pass against a delete aimed at the wrong file.
    /// </summary>
    internal sealed class RecordingVectorStore : IVectorStore
    {
        private readonly List<Chunk> _points = [];

        /// <summary>
        /// Points held for a file, optionally within one set or one source. The scoped
        /// form is what distinguishes a delete that respected its filter from one that
        /// reached across sets or sources.
        /// </summary>
        public int CountFor(string filePath, string? chunkSetId = null, string? sourceId = null) =>
            _points.Count(p => p.FilePath == filePath
                            && (chunkSetId is null || p.ChunkSetId == chunkSetId)
                            && (sourceId is null || p.SourceId == sourceId));

        /// <summary>
        /// Make the count come back incomplete, as a facet at its cap does. Absent and
        /// zero are the same shape in that answer, so a caller must not act on it.
        /// </summary>
        public bool CountsAreIncomplete { get; set; }

        /// <summary>Make the count read fail, as an unreachable vector store does.</summary>
        public bool CountsThrow { get; set; }

        /// <summary>
        /// Remove a file's points behind the indexer's back, which is what an
        /// interrupted pass leaves: vectors gone, catalogue row untouched.
        /// </summary>
        public int DropSilently(string filePath, string? chunkSetId = null, string? sourceId = null) =>
            _points.RemoveAll(p => p.FilePath == filePath
                                && (chunkSetId is null || p.ChunkSetId == chunkSetId)
                                && (sourceId is null || p.SourceId == sourceId));

        /// <summary>
        /// An extra point for a file, beyond what the catalogue recorded. The opposite
        /// disagreement to a loss, and one a stale chunk at a high index produces.
        /// </summary>
        public void AddStraySilently(string filePath)
        {
            var existing = _points.First(p => p.FilePath == filePath);
            _points.Add(existing with { ChunkIndex = _points.Max(p => p.ChunkIndex) + 1 });
        }

        /// <summary>
        /// A point under a path the catalogue has no row for, copied from <paramref name="likeFilePath"/>: what a pass
        /// interrupted after writing a file's points and before saving its row leaves.
        /// </summary>
        public void AddOrphanSilently(string likeFilePath, string orphanFilePath)
        {
            var existing = _points.First(p => p.FilePath == likeFilePath);
            _points.Add(existing with { FilePath = orphanFilePath });
        }

        /// <summary>One point of a file, for a partial loss rather than a total one.</summary>
        public void DropOne(string filePath)
        {
            var i = _points.FindIndex(p => p.FilePath == filePath);
            if (i < 0) throw new InvalidOperationException($"no points held for {filePath}");
            _points.RemoveAt(i);
        }

        /// <summary>
        /// Make the next delete abandon the pass the way an interruption does, by
        /// throwing the one exception the per-file catch blocks deliberately do not
        /// handle. A plain exception is caught and turned into a Failed row, which nulls
        /// the hash on its way past and hides whether the row was safe beforehand; only
        /// this reaches the state an interrupted pass actually leaves.
        /// </summary>
        public bool AbandonNextDelete { get; set; }

        /// <summary>Make every delete fail as an unreachable vector store does, not as a cancel.</summary>
        public bool DeletesThrow { get; set; }

        /// <summary>Make the delete of one file's chunks fail, by its path in the source, and no other.</summary>
        public string? DeleteFailsForPath { get; set; }

        /// <summary>Narrows <see cref="DeleteFailsForPath"/> to the files of one source.</summary>
        public string? DeleteFailsForSourceId { get; set; }

        /// <summary>Narrows <see cref="DeleteFailsForPath"/> to the files of one chunk set.</summary>
        public string? DeleteFailsForChunkSetId { get; set; }

        /// <summary>
        /// Runs as any delete reaches the store, before it takes effect. A test holds a delete open
        /// here and acts while the caller is part way through, which is the window a removal has
        /// between the vectors going and the catalogue being saved.
        /// </summary>
        public Func<Task>? OnDeleteAsync { get; set; }

        /// <summary>
        /// Runs after a file's points are deleted and before the delete returns. A test acts here to be
        /// in the window between the vectors going and whatever the caller does next.
        /// </summary>
        public Func<Task>? AfterFileDeleteAsync { get; set; }

        private readonly List<CancellationToken> _deleteTokens = [];

        /// <summary>The token each file delete was given, in the order they arrived.</summary>
        public IReadOnlyList<CancellationToken> DeleteTokens
        {
            get { lock (_deleteTokens) return [.. _deleteTokens]; }
        }

        /// <summary>
        /// Runs as a file delete reaches the store, given its token and the number of deletes so far
        /// (this one included). A test waits on the token here, as a store that does not answer would.
        /// </summary>
        public Func<CancellationToken, int, Task>? OnFileDeleteTokenAsync { get; set; }

        /// <summary>
        /// Runs as a per-file count reaches the store, which is where a pass checks its points against the
        /// catalogue before it writes anything.
        /// </summary>
        public Func<Task>? OnCountAsync { get; set; }

        public async Task<IReadOnlyDictionary<string, int>?> CountByFileAsync(string collection,
            string chunkSetId, string sourceId, CancellationToken ct = default)
        {
            if (OnCountAsync is not null) await OnCountAsync();
            if (CountsThrow) throw new InvalidOperationException("the vector store is unreachable");
            if (CountsAreIncomplete) return null;

            var counts = _points
                .Where(p => p.ChunkSetId == chunkSetId && p.SourceId == sourceId)
                .GroupBy(p => p.FilePath, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            return counts;
        }

        /// <summary>
        /// A path's chunks in one set, across every source that holds it and in chunk order:
        /// the same filter the Qdrant store scrolls with, which carries no source id.
        /// </summary>
        public Task<IReadOnlyList<SearchHit>> GetFileChunksAsync(string collection, string chunkSetId,
            string filePath, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SearchHit>>([.. _points
                .Where(p => p.ChunkSetId == chunkSetId && p.FilePath == filePath)
                .OrderBy(p => p.ChunkIndex)
                .Select(p => new SearchHit
                {
                    CorpusId = p.CorpusId,
                    ChunkSetId = p.ChunkSetId,
                    SourceId = p.SourceId,
                    FilePath = p.FilePath,
                    StartLine = p.StartLine,
                    EndLine = p.EndLine,
                    ChunkIndex = p.ChunkIndex,
                    Content = p.Content,
                    Section = p.Section,
                })]);

        /// <summary>Runs before an upsert takes effect, given what was to be written and the pass's token.</summary>
        public Func<IReadOnlyList<Chunk>, IReadOnlyList<float[]>, CancellationToken, Task>? OnUpsertAsync { get; set; }

        public async Task UpsertAsync(string collection, IReadOnlyList<Chunk> chunks,
            IReadOnlyList<float[]> vectors, CancellationToken ct = default)
        {
            if (OnUpsertAsync is not null) await OnUpsertAsync(chunks, vectors, ct);
            _points.AddRange(chunks);
        }

        public async Task DeleteFileChunksAsync(string collection, string chunkSetId, string sourceId,
            string filePath, CancellationToken ct = default)
        {
            int deletes;
            lock (_deleteTokens)
            {
                _deleteTokens.Add(ct);
                deletes = _deleteTokens.Count;
            }

            if (OnFileDeleteTokenAsync is not null) await OnFileDeleteTokenAsync(ct, deletes);
            if (OnDeleteAsync is not null) await OnDeleteAsync();

            if (AbandonNextDelete)
            {
                AbandonNextDelete = false;
                throw new OperationCanceledException("the pass was interrupted mid-file");
            }

            if (DeletesThrow
                || (DeleteFailsForPath is not null && DeleteFailsForPath == filePath
                    && (DeleteFailsForSourceId is null || DeleteFailsForSourceId == sourceId)
                    && (DeleteFailsForChunkSetId is null || DeleteFailsForChunkSetId == chunkSetId)))
                throw new InvalidOperationException("the vector store is unreachable");

            // The same four-part key Qdrant filters on. Matching on filePath alone would
            // make the test agree with a delete that drops another source's file too.
            _points.RemoveAll(p => p.ChunkSetId == chunkSetId
                                && p.SourceId == sourceId
                                && p.FilePath == filePath);

            if (AfterFileDeleteAsync is not null) await AfterFileDeleteAsync();
        }

        /// <summary>
        /// Runs when a pass reaches the vector store, which is after the job's Running save
        /// and before any file is read. A test opens a window from here, or throws to fail
        /// the pass at a point where it is already recorded as running.
        /// </summary>
        public Action? OnEnsureCollection { get; set; }

        /// <summary>
        /// The same point, given the pass's own token and able to wait on it. A test that has
        /// the pass lose its lease waits here for the token to fire, so the pass is known to be
        /// cancelled by the time it carries on, without a delay standing in for that.
        /// </summary>
        public Func<CancellationToken, Task>? OnEnsureCollectionAsync { get; set; }

        public async Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct = default)
        {
            OnEnsureCollection?.Invoke();
            if (OnEnsureCollectionAsync is not null) await OnEnsureCollectionAsync(ct);
        }

        public string CollectionNameFor(EmbeddingTarget target, int dimensions) => Collection;

        /// <summary>Every point of one chunk set, as the collection-wide delete by set id does.</summary>
        public async Task DeleteChunkSetAsync(string c, string s, CancellationToken ct = default)
        {
            if (OnDeleteAsync is not null) await OnDeleteAsync();
            if (DeletesThrow) throw new InvalidOperationException("the vector store is unreachable");

            _points.RemoveAll(p => p.ChunkSetId == s);
        }

        /// <summary>Every point of one corpus, in every set.</summary>
        public async Task DeleteCorpusAsync(string c, string id, CancellationToken ct = default)
        {
            if (OnDeleteAsync is not null) await OnDeleteAsync();
            if (DeletesThrow) throw new InvalidOperationException("the vector store is unreachable");

            _points.RemoveAll(p => p.CorpusId == id);
        }

        // Not reached by an indexing run. Throwing rather than returning a default, so a
        // change that starts calling one of these is visible instead of silently passing.
        public Task<int> PurgeUnsetChunksAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<long> BackfillPathPrefixesAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<long> BackfillSparseWeightingAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        /// <summary>
        /// Answers a search. Unset, a search throws: an indexing run does not reach one, and a change that starts to
        /// is visible. A test that searches sets it and reads the query the store was given.
        /// </summary>
        public Func<SearchQuery, SearchResponse>? OnSearch { get; set; }

        public Task<SearchResponse> SearchAsync(SearchQuery q, float[]? d, SparseVector s,
            CancellationToken ct = default) =>
            OnSearch is { } answer ? Task.FromResult(answer(q)) : throw new NotSupportedException();
        public Task<(long Points, int Dimensions)> GetStatsAsync(string c, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> PingAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    /// <summary>
    /// Whether an embed call is a model canary check (<see cref="ModelCanary"/>). A pass makes one before
    /// each chunk set's first write, and it is not a document: a test double that counts embedded text,
    /// or acts on the first call, skips it.
    /// </summary>
    internal static bool IsCanary(IReadOnlyList<string> inputs) => inputs is [ModelCanary.Text];

    /// <summary>One vector per input, of the right width. Nothing here is about ranking.</summary>
    internal sealed class FixedEmbedder : IEmbeddingService
    {
        public Task<IReadOnlyList<float[]>> EmbedAsync(EmbeddingTarget target, EmbedPurpose purpose,
            IReadOnlyList<string> inputs, string? source = null, string? title = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<float[]>>(inputs.Select(Vector).ToList());

        // Zeros everywhere but for the canary, which is compared by cosine and has none for a zero vector.
        private static float[] Vector(string text) =>
            text == ModelCanary.Text ? [.. Enumerable.Range(0, 768).Select(i => i == 0 ? 1f : 0f)] : new float[768];

        public Task<int?> CountTokensAsync(EmbeddingTarget t, string text, CancellationToken ct = default) =>
            Task.FromResult<int?>(null);
        public Task<int> ProbeDimensionsAsync(EmbeddingTarget t, CancellationToken ct = default) =>
            Task.FromResult(768);
        public int KnownDimensions(EmbeddingTarget t) => 768;
    }

    /// <summary>
    /// What every model's profile gives, raw until a test sets it. A test that changes it between passes is the
    /// profile being edited, or a release adding a built-in entry.
    /// </summary>
    internal sealed class FixedProfiles : IModelProfiles
    {
        public ModelTemplates Templates { get; set; } = ModelTemplates.Raw;

        /// <summary>How many times a profile was asked for, for a test that checks it is looked up once.</summary>
        public int Lookups { get; private set; }

        /// <summary>Runs when a profile is asked for, before it answers.</summary>
        public Action? OnLookup { get; set; }

        public Task<ModelTemplates> ForAsync(EmbeddingTarget t, CancellationToken ct = default)
        {
            Lookups++;
            OnLookup?.Invoke();
            return Task.FromResult(Templates);
        }

        public ModelTemplates? Suggest(string model) => Templates;
    }
}
