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

public sealed class ModelPullCancellationTests
{
    [Fact]
    public async Task ACancelledPullThrowsInsteadOfEndingLikeACompletedOne()
    {
        // A stand-in for Ollama: one progress line, then nothing until the caller goes away.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var ollama = builder.Build();
        ollama.MapPost("/api/pull", async (HttpContext http) =>
        {
            await http.Response.WriteAsync("{\"status\":\"pulling manifest\"}\n");
            await http.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.Infinite, http.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        await ollama.StartAsync(TestContext.Current.CancellationToken);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = new ModelCatalog(new OneOllama(ollama.Urls.First()), Options.Create(new DexiconOptions()), cache,
            NullLogger<ModelCatalog>.Instance);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var pull = catalog.PullAsync("ollama", "some-model", cancel.Token).GetAsyncEnumerator(cancel.Token);
        await using (pull)
        {
            (await pull.MoveNextAsync()).ShouldBeTrue();
            var next = pull.MoveNextAsync();
            await cancel.CancelAsync();

            // The limit fails the test, rather than hanging it, if a cancel no longer interrupts the read.
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await next.AsTask().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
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
