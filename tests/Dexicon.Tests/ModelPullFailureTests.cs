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
/// A pull that does not succeed is an <see cref="EmbeddingUnavailableException"/>, which the pull
/// endpoint sends to the caller as an error event. Anything else thrown there ends the response early.
/// </summary>
public sealed class ModelPullFailureTests
{
    [Fact]
    public async Task AnErrorOllamaReportsPartWayIsThrownAsUnavailableWithItsWords()
    {
        await using var ollama = await StandInAsync(
            "{\"status\":\"pulling manifest\"}\n{\"error\":\"pull model manifest: file does not exist\"}\n");

        var (statuses, failure) = await PullAsync(ollama.Urls.First());

        statuses.ShouldBe(["pulling manifest"]);
        var unavailable = failure.ShouldBeOfType<EmbeddingUnavailableException>();
        unavailable.Message.ShouldContain("pull model manifest: file does not exist");
        unavailable.Message.ShouldContain("some-model");
    }

    [Fact]
    public async Task AnOllamaThatCannotBeReachedIsThrownAsUnavailable()
    {
        var ollama = await StandInAsync("");
        var endpoint = ollama.Urls.First();
        await ollama.DisposeAsync();

        var (statuses, failure) = await PullAsync(endpoint);

        statuses.ShouldBeEmpty();
        failure.ShouldBeOfType<EmbeddingUnavailableException>();
    }

    [Fact]
    public async Task AStreamThatEndsBeforeSuccessIsNotACompletedPull()
    {
        await using var ollama = await StandInAsync("{\"status\":\"pulling manifest\"}\n");

        var (statuses, failure) = await PullAsync(ollama.Urls.First());

        statuses.ShouldBe(["pulling manifest"]);
        failure.ShouldBeOfType<EmbeddingUnavailableException>();
    }

    [Fact]
    public async Task APullThatReportsSuccessThrowsNothing()
    {
        await using var ollama = await StandInAsync("{\"status\":\"pulling manifest\"}\n{\"status\":\"success\"}\n");

        var (statuses, failure) = await PullAsync(ollama.Urls.First());

        statuses.ShouldBe(["pulling manifest", "success"]);
        failure.ShouldBeNull();
    }

    /// <summary>Answers <c>/api/pull</c> with the given lines and closes the response.</summary>
    private static async Task<WebApplication> StandInAsync(string lines)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/api/pull", async (HttpContext http) => await http.Response.WriteAsync(lines));
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task<(List<string> Statuses, Exception? Failure)> PullAsync(string endpoint)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = new ModelCatalog(new OneOllama(endpoint), Options.Create(new DexiconOptions()), cache,
            NullLogger<ModelCatalog>.Instance);
        var statuses = new List<string>();

        try
        {
            await foreach (var progress in catalog.PullAsync("ollama", "some-model", TestContext.Current.CancellationToken))
                statuses.Add(progress.Status);
            return (statuses, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (statuses, ex);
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
