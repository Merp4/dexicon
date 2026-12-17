using System.Collections.Concurrent;
using Dexicon.Core.Configuration;
using Dexicon.Core.Embedding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Dexicon.Tests;

/// <summary>
/// A listing against a provider that accepts the request and never answers. <c>/healthz</c> lists on its polls, and
/// the Ollama client has no timeout of its own.
/// </summary>
public sealed class ModelListTimeoutTests
{
    [Fact]
    public async Task AListingWithNoAnswerFailsAfterTheTimeout()
    {
        await using var ollama = await SilentOllamaAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = Catalog(ollama, cache, TimeSpan.FromMilliseconds(200));

        // The limit fails the test, rather than hanging it, if the listing loses its timeout.
        var error = await Should.ThrowAsync<EmbeddingUnavailableException>(() =>
            catalog.ListAsync("ollama", TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        error.Message.ShouldContain("no answer within 0.2 s");
    }

    [Fact]
    public async Task ACancelledListingIsNotReportedAsAProviderFailure()
    {
        await using var ollama = await SilentOllamaAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = Catalog(ollama, cache, TimeSpan.FromMinutes(1));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Should.ThrowAsync<OperationCanceledException>(() =>
            catalog.ListAsync("ollama", cancel.Token)
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AFailureAfterACancelIsReportedAsTheCancel()
    {
        // An address the client cannot be built from, so the listing fails with something other than a cancel.
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = new ModelCatalog(new OneOllama("not an address"), Options.Create(new DexiconOptions()), cache,
            NullLogger<ModelCatalog>.Instance);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => catalog.ListAsync("ollama", cancel.Token));
    }

    [Fact]
    public async Task ListingsShareOneConnection()
    {
        // The catalogue is created per request and /healthz lists on its polls. A client for each would open a
        // connection each time and leave it open.
        var connections = new ConcurrentBag<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var ollama = builder.Build();
        ollama.MapGet("/api/tags", (HttpContext http) =>
        {
            connections.Add(http.Connection.Id);
            return Results.Json(new { models = Array.Empty<object>() });
        });
        await ollama.StartAsync(TestContext.Current.CancellationToken);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        for (var i = 0; i < 3; i++)
            await Catalog(ollama, cache, TimeSpan.FromSeconds(30)).ListAsync("ollama", TestContext.Current.CancellationToken);

        connections.Count.ShouldBe(3);
        connections.Distinct().ShouldHaveSingleItem();
    }

    private static ModelCatalog Catalog(WebApplication ollama, IMemoryCache cache, TimeSpan timeout) =>
        new(new OneOllama(ollama.Urls.First()), Options.Create(new DexiconOptions()), cache,
            NullLogger<ModelCatalog>.Instance, timeout);

    private static async Task<WebApplication> SilentOllamaAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var ollama = builder.Build();
        ollama.MapGet("/api/tags", async (HttpContext http) =>
        {
            try { await Task.Delay(Timeout.Infinite, http.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        await ollama.StartAsync(TestContext.Current.CancellationToken);
        return ollama;
    }

    private sealed class OneOllama(string endpoint) : IEmbeddingGeneratorFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>> GeneratorFor(EmbeddingTarget target) =>
            throw new NotSupportedException();

        public IReadOnlyCollection<string> ProviderNames => ["ollama"];

        public EmbeddingProviderOptions Options(string provider) =>
            new() { Kind = EmbeddingProviderKind.Ollama, Endpoint = endpoint };
    }
}
