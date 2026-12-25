using Dexicon.Api;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Embedding;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;

namespace Dexicon.Tests;

/// <summary>
/// What the detailed health report says about embeddings.
///
/// Two faults it used to have. It reported the Ollama endpoint whatever the configured
/// provider was, so a deployment defaulting to OpenAI showed the address of a container it
/// never talks to beside a reachability badge for a backend on the other side of the
/// internet. And it reported the default model and its dimensionality as though they
/// described the deployment, when they describe only what the NEXT corpus inherits: every
/// chunk set pins its own model, and the dimensionality is what chooses its Qdrant
/// collection.
///
/// What is worth reporting instead is the inverse — a set whose model the provider no
/// longer has. That set still says `ready` and its vectors are still in Qdrant, but the
/// query cannot be embedded, so it answers nothing and says nothing.
/// </summary>
public sealed class HealthReportTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private CatalogDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();

        _db.Corpora.Add(new Corpus { Id = "c", Name = "books", CreatedUtc = DateTime.UtcNow });
        _db.Corpora.Add(new Corpus { Id = "c2", Name = "theirs", CreatedUtc = DateTime.UtcNow });
        await _db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task AddSet(string id, string name, string model, string provider = "ollama", string corpusId = "c", int dimensions = 0,
        DateTime? created = null)
    {
        _db.ChunkSets.Add(new ChunkSet
        {
            Id = id,
            CorpusId = corpusId,
            Name = name,
            EmbeddingModel = model,
            EmbeddingProvider = provider,
            EmbeddingDimensions = dimensions,
            CollectionName = $"dexicon_{id}",
            BoundaryMode = "blank-line",
            CreatedUtc = created ?? DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
    }

    private static Task<IReadOnlyList<MissingModel>> Missing(
        CatalogDbContext db, IModelCatalog catalog, params string[] corpusIds) =>
        SystemEndpoints.MissingModelsAsync(
            db, catalog, new MemoryCache(new MemoryCacheOptions()),
            corpusIds.Length == 0 ? ["c"] : corpusIds,
            // A fresh scope per call, so one test's cached answer cannot satisfy another's.
            Guid.NewGuid().ToString(), default);

    // ── Which endpoint the report names ──────────────────────────────────────

    [Fact]
    public void AnOllamaProviderReportsTheOllamaEndpoint()
    {
        var opts = Options("ollama", new EmbeddingProviderOptions { Kind = EmbeddingProviderKind.Ollama });

        SystemEndpoints.EndpointOf(new StubFactory(opts), opts, "ollama")
            .ShouldBe("http://dexicon-ollama:11434");
    }

    [Fact]
    public void AProviderWithItsOwnEndpointReportsThatOne()
    {
        var opts = Options("side", new EmbeddingProviderOptions
        { Kind = EmbeddingProviderKind.Ollama, Endpoint = "http://gpu-box:11434" });

        SystemEndpoints.EndpointOf(new StubFactory(opts), opts, "side").ShouldBe("http://gpu-box:11434");
    }

    [Fact]
    public void AHostedProviderDoesNotReportTheOllamaContainer()
    {
        // The bug: an OpenAI default showed http://dexicon-ollama:11434, an address this
        // deployment never calls, next to a badge saying it was reachable.
        var opts = Options("openai", new EmbeddingProviderOptions { Kind = EmbeddingProviderKind.OpenAI });

        var endpoint = SystemEndpoints.EndpointOf(new StubFactory(opts), opts, "openai");

        endpoint.ShouldNotContain("dexicon-ollama");
        endpoint.ShouldBe("https://api.openai.com/v1");
    }

    [Fact]
    public void AnUnconfiguredProviderSaysSoRatherThanInventingAnAddress()
    {
        var opts = Options("ollama", new EmbeddingProviderOptions { Kind = EmbeddingProviderKind.Ollama });

        SystemEndpoints.EndpointOf(new StubFactory(opts, unknown: true), opts, "ghost")
            .ShouldBe("(no such provider)");
    }

    // ── Which models are reported missing ────────────────────────────────────

    [Fact]
    public async Task AModelTheProviderStillHasIsNotReported()
    {
        await AddSet("s1", "default", "embeddinggemma");

        (await Missing(_db, new StubCatalog("embeddinggemma"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task AModelTheProviderNoLongerHasNamesTheSetsThatNeedIt()
    {
        await AddSet("s1", "default", "embeddinggemma");
        await AddSet("s2", "fine", "mxbai-embed-large");

        var missing = await Missing(_db, new StubCatalog("embeddinggemma"));

        var gone = missing.ShouldHaveSingleItem();
        gone.Model.ShouldBe("mxbai-embed-large");
        gone.Provider.ShouldBe("ollama");
        // `corpus:set`, because the fix is per set: rebuild that one, or pull the model back.
        gone.Sets.ShouldBe(["books:fine"]);
    }

    [Fact]
    public async Task TheTagOllamaAddsIsNotMistakenForADifferentModel()
    {
        // Ollama lists "embeddinggemma:latest"; a chunk set records "embeddinggemma".
        // Comparing them raw would report every set in the deployment as broken.
        await AddSet("s1", "default", "embeddinggemma");

        (await Missing(_db, new StubCatalog("embeddinggemma:latest"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnreachableProviderIsNotReportedAsAMissingModel()
    {
        // Unreachable is not missing. The embedding health beside this already says the
        // backend is down; claiming its models are gone too is a second alarm for one
        // fault, and the wrong one to act on.
        await AddSet("s1", "default", "embeddinggemma");

        (await Missing(_db, new StubCatalog(throws: true))).ShouldBeEmpty();
    }

    [Fact]
    public async Task AHostedProviderIsNotChecked()
    {
        // A hosted catalogue is the configured list, not what the backend holds, so a
        // model absent from it may be perfectly valid. A warning that fires on a working
        // deployment costs more than the one it catches.
        await AddSet("s1", "default", "text-embedding-3-small", provider: "openai");

        (await Missing(_db, new StubCatalog("something-else", managed: false))).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACorpusOutsideTheScopeIsNeverNamed()
    {
        // A set names its corpus, and that name is not this caller's to see.
        await AddSet("s1", "default", "gone-model", corpusId: "c2");

        (await Missing(_db, new StubCatalog("embeddinggemma"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task TwoSetsOnOneMissingModelAreReportedOnce()
    {
        await AddSet("s1", "a", "mxbai-embed-large");
        await AddSet("s2", "b", "mxbai-embed-large");

        var gone = (await Missing(_db, new StubCatalog("embeddinggemma"))).ShouldHaveSingleItem();

        gone.Sets.ShouldBe(["books:a", "books:b"]);
    }

    // ── Whether the default model can be used ────────────────────────────────

    private static Task<string?> Check(
        IEmbeddingService embedder, IModelCatalog catalog, IMemoryCache cache, string model = "embeddinggemma") =>
        SystemEndpoints.EmbeddingErrorAsync(
            new EmbeddingTarget("ollama", model), embedder, catalog, cache, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AListableProviderIsCheckedWithoutEmbedding()
    {
        // An embed loads the model, and the report is polled while the web UI is open.
        var embedder = new ProbeCounter();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(embedder, new StubCatalog("embeddinggemma:latest"), cache)).ShouldBeNull();

        embedder.Probes.ShouldBe(0);
    }

    [Fact]
    public async Task AModelTheProviderDoesNotListIsAnError()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var error = await Check(new ProbeCounter(), new StubCatalog("mxbai-embed-large"), cache);

        error.ShouldNotBeNull().ShouldContain("does not list the model 'embeddinggemma'");
    }

    [Fact]
    public async Task AProviderThatDoesNotAnswerIsAnError()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(new ProbeCounter(), new StubCatalog(throws: true), cache)).ShouldBe("connection refused");
    }

    [Fact]
    public async Task AProviderWithNoListIsStillAskedToEmbed()
    {
        var embedder = new ProbeCounter();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(embedder, new StubCatalog(managed: false), cache)).ShouldBeNull();

        embedder.Probes.ShouldBe(1);
    }

    [Fact]
    public async Task AFailedEmbedOfAProviderWithNoListIsAnError()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(new ProbeCounter(fails: true), new StubCatalog(managed: false), cache)).ShouldBe("no key");
    }

    [Fact]
    public async Task TheAnswerIsSharedUntilItExpires()
    {
        var catalog = new StubCatalog(throws: true);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var first = await Check(new ProbeCounter(), catalog, cache);
        var second = await Check(new ProbeCounter(), catalog, cache);

        second.ShouldBe(first);
        catalog.Listings.ShouldBe(1);
    }

    [Fact]
    public async Task ASuccessfulAnswerIsSharedToo()
    {
        var catalog = new StubCatalog("embeddinggemma");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(new ProbeCounter(), catalog, cache)).ShouldBeNull();
        (await Check(new ProbeCounter(), catalog, cache)).ShouldBeNull();

        catalog.Listings.ShouldBe(1);
    }

    [Fact]
    public async Task OneModelsAnswerIsNotReportedForAnother()
    {
        var catalog = new StubCatalog("embeddinggemma");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(new ProbeCounter(), catalog, cache)).ShouldBeNull();
        (await Check(new ProbeCounter(), catalog, cache, model: "absent")).ShouldNotBeNull();
    }

    [Fact]
    public async Task TheDimensionalityComesFromAChunkSetOnTheModel()
    {
        // Inserted oldest first, so a query with no ordering meets the older size before the newer one.
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await AddSet("s1", "older", "embeddinggemma", dimensions: 512, created: start);
        await AddSet("s2", "newer", "embeddinggemma:latest", dimensions: 768, created: start.AddDays(1));
        await AddSet("s3", "unsized", "embeddinggemma", dimensions: 0, created: start.AddDays(2));
        await AddSet("s4", "hosted", "embeddinggemma", provider: "openai", dimensions: 1536, created: start.AddDays(3));
        await AddSet("s5", "other", "mxbai-embed-large", dimensions: 1024, created: start.AddDays(4));

        (await SystemEndpoints.RecordedDimensionsAsync(
            _db, new EmbeddingTarget("ollama", "embeddinggemma"), TestContext.Current.CancellationToken))
            .ShouldBe(768);
    }

    [Fact]
    public async Task AModelNoChunkSetUsesHasNoRecordedDimensionality() =>
        (await SystemEndpoints.RecordedDimensionsAsync(
            _db, new EmbeddingTarget("ollama", "embeddinggemma"), TestContext.Current.CancellationToken))
            .ShouldBe(0);

    [Theory]
    [InlineData("library/embeddinggemma")]
    [InlineData("registry.ollama.ai/library/embeddinggemma:latest")]
    public async Task AQualifiedNameOfAListedModelIsNeitherAnErrorNorMissing(string configured)
    {
        // Ollama accepts these spellings and lists the short one.
        await AddSet("s1", "default", configured, dimensions: 768);
        var catalog = new StubCatalog("embeddinggemma:latest");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(new ProbeCounter(), catalog, cache, model: configured)).ShouldBeNull();
        (await Missing(_db, catalog)).ShouldBeEmpty();
        (await SystemEndpoints.RecordedDimensionsAsync(
            _db, new EmbeddingTarget("ollama", "embeddinggemma"), TestContext.Current.CancellationToken))
            .ShouldBe(768);
    }

    [Fact]
    public async Task AnotherNamespaceIsAnotherModel()
    {
        await AddSet("s1", "default", "org/embeddinggemma");
        var catalog = new StubCatalog("embeddinggemma:latest");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        (await Check(new ProbeCounter(), catalog, cache, model: "org/embeddinggemma")).ShouldNotBeNull();
        (await Missing(_db, catalog)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ASetOnAnUnconfiguredProviderDoesNotStopTheReport()
    {
        await AddSet("s1", "orphan", "embeddinggemma", provider: "removed");
        await AddSet("s2", "default", "mxbai-embed-large");

        var missing = await Missing(_db, new StubCatalog("embeddinggemma") { Unconfigured = "removed" });

        missing.ShouldHaveSingleItem().Sets.ShouldBe(["books:default"]);
    }

    [Fact]
    public async Task AFailedListingIsNotCachedAsNothingMissing()
    {
        await AddSet("s1", "default", "mxbai-embed-large");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Task<IReadOnlyList<MissingModel>> Ask(IModelCatalog catalog) =>
            SystemEndpoints.MissingModelsAsync(
                _db, catalog, cache, ["c"], "one-caller", TestContext.Current.CancellationToken);

        (await Ask(new StubCatalog(throws: true))).ShouldBeEmpty();

        (await Ask(new StubCatalog("embeddinggemma"))).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TheAnswerExpiresAfterOnePollInterval()
    {
        var catalog = new StubCatalog("embeddinggemma");
        var clock = new SettableClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });

        await Check(new ProbeCounter(), catalog, cache);
        clock.UtcNow += TimeSpan.FromSeconds(14);
        await Check(new ProbeCounter(), catalog, cache);
        catalog.Listings.ShouldBe(1);

        clock.UtcNow += TimeSpan.FromSeconds(2);
        await Check(new ProbeCounter(), catalog, cache);
        catalog.Listings.ShouldBe(2);
    }

    [Fact]
    public async Task AFailureAfterTheRequestIsCancelledIsNotAnAnswer()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var catalog = new StubCatalog(throws: true) { BeforeAnswer = cancel.Cancel };
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await Should.ThrowAsync<OperationCanceledException>(() => SystemEndpoints.EmbeddingErrorAsync(
            new EmbeddingTarget("ollama", "embeddinggemma"), new ProbeCounter(), catalog, cache, cancel.Token));

        cache.Count.ShouldBe(0);
    }

    // ── Stubs ────────────────────────────────────────────────────────────────

    private sealed class SettableClock : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    /// <summary>Counts the probes. Every other member throws, so the health check can reach no other call.</summary>
    private sealed class ProbeCounter(bool fails = false) : IEmbeddingService
    {
        public int Probes { get; private set; }

        public Task<int> ProbeDimensionsAsync(EmbeddingTarget target, CancellationToken ct = default)
        {
            Probes++;
            return fails ? throw new EmbeddingUnavailableException("no key") : Task.FromResult(768);
        }

        public int KnownDimensions(EmbeddingTarget target) => 0;

        public Task<int?> CountTokensAsync(EmbeddingTarget target, string text, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<float[]>> EmbedAsync(
            EmbeddingTarget target, EmbedPurpose purpose, IReadOnlyList<string> inputs,
            string? source = null, string? title = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static DexiconOptions Options(string name, EmbeddingProviderOptions provider) =>
        new()
        {
            Embedding = new EmbeddingOptions
            {
                Provider = name,
                Providers = new Dictionary<string, EmbeddingProviderOptions>(StringComparer.OrdinalIgnoreCase)
                { [name] = provider },
            },
        };

    private sealed class StubFactory(DexiconOptions opts, bool unknown = false) : IEmbeddingGeneratorFactory
    {
        public IReadOnlyCollection<string> ProviderNames => opts.Embedding.Providers.Keys;

        public IEmbeddingGenerator<string, Embedding<float>> GeneratorFor(EmbeddingTarget target) =>
            throw new NotSupportedException();

        public EmbeddingProviderOptions Options(string provider) =>
            unknown || !opts.Embedding.Providers.TryGetValue(provider, out var found)
                ? throw new UnknownEmbeddingProviderException(provider, opts.Embedding.Providers.Keys)
                : found;
    }

    private sealed class StubCatalog(string? has = null, bool managed = true, bool throws = false) : IModelCatalog
    {
        public int Listings { get; private set; }

        public Action? BeforeAnswer { get; init; }

        public string? Unconfigured { get; init; }

        public bool IsManaged(string provider) =>
            provider == Unconfigured ? throw new UnknownEmbeddingProviderException(provider, ["ollama"]) : managed;

        public Task<IReadOnlyList<AvailableModel>> ListAsync(string provider, CancellationToken ct = default)
        {
            Listings++;
            BeforeAnswer?.Invoke();
            return throws
                ? throw new EmbeddingUnavailableException("connection refused")
                : Task.FromResult<IReadOnlyList<AvailableModel>>(
                    has is null ? [] : [new AvailableModel(has, 0, null, null)]);
        }

        public IAsyncEnumerable<ModelPullProgress> PullAsync(string provider, string model, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(string provider, string model, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
