using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// The health report and the model endpoints on the application started the way it is deployed, against a stand-in for
/// Ollama. The unit tests call the helpers; this is the handlers' use of them.
/// </summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed class HealthHostTests : IDisposable
{
    private const string Password = "a-test-password-for-this-run";

    private readonly string _data = Path.Combine(Path.GetTempPath(), $"dexicon-host-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _saved = [];
    private readonly TextWriter _console = Console.Out;
    private int _embeds;

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        Console.SetOut(_console);
        Serilog.Log.CloseAndFlush();
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
        // The host's catalogue connection is pooled and keeps catalog.db open after the host is disposed.
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={new StorageOptions { DataPath = _data }.CatalogPath}"));

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(_data)) Directory.Delete(_data, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }

    [Fact]
    public async Task HealthMakesNoEmbedAndReportsTheRecordedDimensions()
    {
        await using var ollama = await OllamaAsync("embeddinggemma:latest");
        await SeedAsync(ollama.Urls.First(), setModel: "embeddinggemma");
        await using var factory = new WebApplicationFactory<Program>();
        using var client = await AdminAsync(factory);
        var before = Volatile.Read(ref _embeds);

        var embedding = (await GetAsync(client, "/healthz")).GetProperty("ollama");

        Volatile.Read(ref _embeds).ShouldBe(before);
        embedding.GetProperty("reachable").GetBoolean().ShouldBeTrue();
        embedding.GetProperty("dimensions").GetInt32().ShouldBe(768);
    }

    [Fact]
    public async Task HealthReportsTheRunningVersion()
    {
        await using var ollama = await OllamaAsync("embeddinggemma:latest");
        await SeedAsync(ollama.Urls.First(), setModel: "embeddinggemma");
        await using var factory = new WebApplicationFactory<Program>();
        using var client = await AdminAsync(factory);

        (await GetAsync(client, "/healthz")).GetProperty("version").GetString().ShouldBe(ThisAssembly.Version);
    }

    [Fact]
    public async Task HealthReportsADefaultModelTheProviderDoesNotList()
    {
        await using var ollama = await OllamaAsync("mxbai-embed-large:latest");
        await SeedAsync(ollama.Urls.First(), setModel: "embeddinggemma");
        await using var factory = new WebApplicationFactory<Program>();
        using var client = await AdminAsync(factory);

        var embedding = (await GetAsync(client, "/healthz")).GetProperty("ollama");

        embedding.GetProperty("reachable").GetBoolean().ShouldBeFalse();
        embedding.GetProperty("error").GetString()!.ShouldContain("does not list the model");
    }

    [Fact]
    public async Task AModelASetNamesWithItsNamespaceIsListedAsInUseAndCannotBeDeleted()
    {
        await using var ollama = await OllamaAsync("mxbai-embed-large:latest");
        await SeedAsync(ollama.Urls.First(), setModel: "library/mxbai-embed-large");
        await using var factory = new WebApplicationFactory<Program>();
        using var client = await AdminAsync(factory);

        var listed = (await GetAsync(client, "/api/embedding-models")).GetProperty("models").EnumerateArray().Single();
        listed.GetProperty("inUse").GetBoolean().ShouldBeTrue();

        await ShouldRefuseAsync(client, "mxbai-embed-large:latest", HttpStatusCode.Conflict, "Model is in use");
    }

    [Fact]
    public async Task AConfiguredDefaultWrittenWithItsNamespaceCannotBeDeleted()
    {
        await using var ollama = await OllamaAsync("nomic-embed-text:latest");
        Set("DEXICON__EMBEDDING__MODEL", "library/nomic-embed-text");
        await SeedAsync(ollama.Urls.First(), setModel: "embeddinggemma");
        await using var factory = new WebApplicationFactory<Program>();
        using var client = await AdminAsync(factory);

        await ShouldRefuseAsync(
            client, "nomic-embed-text:latest", HttpStatusCode.Conflict, "Model is the configured default");
    }

    [Fact]
    public async Task AnUnconfiguredProviderIsNotAServerError()
    {
        await using var ollama = await OllamaAsync("embeddinggemma:latest");
        await SeedAsync(ollama.Urls.First(), setModel: "embeddinggemma", setProvider: "removed");
        await using var factory = new WebApplicationFactory<Program>();
        using var client = await AdminAsync(factory);

        (await GetAsync(client, "/healthz")).GetProperty("status").GetString().ShouldNotBeNull();
        await ShouldRefuseAsync(
            client, "some-model?provider=removed", HttpStatusCode.BadRequest, "Unknown embedding provider");
    }

    /// <summary>A stand-in for Ollama that lists one model and refuses every embed, counting them.</summary>
    private async Task<WebApplication> OllamaAsync(string listed)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var ollama = builder.Build();
        ollama.MapGet("/api/tags", () => Results.Json(new { models = new[] { new { name = listed } } }));
        // Refused, so the start-up probe caches no dimensionality and a probe from the handler would reach here.
        ollama.MapPost("/api/embed", () =>
        {
            Interlocked.Increment(ref _embeds);
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        });
        await ollama.StartAsync(TestContext.Current.CancellationToken);
        return ollama;
    }

    /// <summary>A client signed in as the administrator.</summary>
    private static async Task<HttpClient> AdminAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/session", new { password = Password }, TestContext.Current.CancellationToken);
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    private static async Task ShouldRefuseAsync(HttpClient client, string model, HttpStatusCode status, string title)
    {
        using var response = await client.DeleteAsync($"/api/embedding-models/{model}", TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(status);
        (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("title").GetString().ShouldBe(title);
    }

    /// <summary>A temp data folder, and a catalogue with one chunk set on the default model.</summary>
    private async Task SeedAsync(string ollama, string setModel, string setProvider = "ollama")
    {
        Directory.CreateDirectory(_data);
        Set("DEXICON__STORAGE__DATAPATH", _data);
        Set("DEXICON__QDRANT__ENDPOINT", "http://127.0.0.1:1");
        Set("DEXICON__OLLAMA__ENDPOINT", ollama);
        Set("DEXICON__OLLAMA__MAXRETRIES", "0");
        Set("DEXICON__INDEXING__REFRESHMINUTES", "0");
        Set("DEXICON__ADMIN__PASSWORD", Password);

        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite($"Data Source={new StorageOptions { DataPath = _data }.CatalogPath};Pooling=False").Options;
        await using var db = new CatalogDbContext(options);
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);

        db.Corpora.Add(new Corpus { Id = "c", Name = "books", CreatedUtc = DateTime.UtcNow });
        db.ChunkSets.Add(new ChunkSet
        {
            Id = "s",
            CorpusId = "c",
            Name = "default",
            EmbeddingModel = setModel,
            EmbeddingProvider = setProvider,
            EmbeddingDimensions = 768,
            CollectionName = "dexicon_s",
            BoundaryMode = "blank-line",
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
