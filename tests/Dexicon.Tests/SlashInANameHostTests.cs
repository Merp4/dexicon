using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>Names that hold a slash, sent percent-encoded in a path to the running application.</summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed class SlashInANameHostTests : IDisposable
{
    private const string Password = "a-test-password-for-this-run";

    private readonly string _data = Path.Combine(Path.GetTempPath(), $"dexicon-slashnames-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _saved = [];
    private readonly TextWriter _console = Console.Out;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private WebApplicationFactory<Program> Start()
    {
        Directory.CreateDirectory(_data);
        Set("DEXICON__STORAGE__DATAPATH", _data);
        Set("DEXICON__QDRANT__ENDPOINT", "http://127.0.0.1:1");
        Set("DEXICON__OLLAMA__ENDPOINT", "http://127.0.0.1:1");
        Set("DEXICON__OLLAMA__MAXRETRIES", "0");
        Set("DEXICON__INDEXING__REFRESHMINUTES", "0");
        Set("DEXICON__ADMIN__PASSWORD", Password);
        return new WebApplicationFactory<Program>();
    }

    public void Dispose()
    {
        Console.SetOut(_console);
        Serilog.Log.CloseAndFlush();
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={new StorageOptions { DataPath = _data }.CatalogPath}"));

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(_data)) Directory.Delete(_data, recursive: true);
                break;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }

    [Fact]
    public async Task ACorpusAndAChunkSetWithASlashInTheirNamesAreFoundByName()
    {
        await using var factory = Start();
        using var admin = factory.CreateClient();
        var login = await admin.PostAsJsonAsync("/api/session", new { password = Password }, Ct);
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var corpus = new Corpus { Id = "c-slash", Name = "team/docs" };
            corpus.ChunkSets.Add(new ChunkSet
            {
                Id = "s-slash",
                CorpusId = "c-slash",
                BoundaryMode = "code",
                Name = "fine/small",
                IsDefault = true,
                EmbeddingProvider = "ollama",
                EmbeddingModel = "m",
                EmbeddingDimensions = 8,
                CollectionName = "c",
            });
            db.Corpora.Add(corpus);
            await db.SaveChangesAsync(Ct);
        }

        foreach (var name in new[] { "team%2Fdocs", "team%2fdocs", "c-slash" })
        {
            var read = await admin.GetAsync($"/api/corpora/{name}", Ct);
            read.StatusCode.ShouldBe(HttpStatusCode.OK, name);
            (await read.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString().ShouldBe("team/docs");
        }

        var changed = await admin.PatchAsJsonAsync("/api/corpora/team%2Fdocs/chunk-sets/fine%2Fsmall", new { description = "changed" }, Ct);

        changed.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var check = factory.Services.CreateAsyncScope();
        (await check.ServiceProvider.GetRequiredService<CatalogDbContext>().ChunkSets.SingleAsync(s => s.Id == "s-slash", Ct))
            .Description.ShouldBe("changed");
    }
}
