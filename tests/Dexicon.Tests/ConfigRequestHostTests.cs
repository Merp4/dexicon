using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// Routes for the administrator alone, through the running application: a key cannot decide what it asked, and cannot read
/// or change what a curated corpus is chosen from.
/// </summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed class ConfigRequestHostTests : IDisposable
{
    private const string Password = "a-test-password-for-this-run";

    private readonly string _data = Path.Combine(Path.GetTempPath(), $"dexicon-configrequests-{Guid.NewGuid():N}");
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
    public async Task OnlyTheAdministratorListsAndDecidesConfigurationRequests()
    {
        await using var factory = Start();
        var (admin, asKey) = await SignInAsync(factory, "asks-first", Scopes.ConfigureWithApproval);

        (await asKey.GetAsync("/api/config-requests", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await asKey.PostAsync("/api/config-requests/nothing/approve", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await asKey.PostAsync("/api/config-requests/nothing/reject", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await admin.GetAsync("/api/config-requests", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsync("/api/config-requests/nothing/approve", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.PostAsync("/api/config-requests/nothing/reject", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OnlyTheAdministratorReachesTheSelectionOfACuratedCorpus()
    {
        await using var factory = Start();
        var (admin, asKey) = await SignInAsync(factory, "everything-else", Scopes.Search, Scopes.Ingest, Scopes.Configure, Scopes.Destroy);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            db.Corpora.Add(new Corpus { Id = "plain-id", Name = "plain", CreatedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        // Not a curated corpus and, for the two that name inputs, no corpus called "one": both answer 404.
        const string selection = "/api/corpora/plain/selection";

        (HttpMethod Method, string Path, object? Body)[] routes =
        [
            (HttpMethod.Get, selection, null),
            (HttpMethod.Put, selection, new { inputs = new[] { "one" } }),
            (HttpMethod.Post, $"{selection}/preview", new { inputs = new[] { "one" } }),
            (HttpMethod.Get, $"{selection}/documents?rule=none&suggested=true&order=Furthest", null),
            (HttpMethod.Post, $"{selection}/excerpts", new { paths = new[] { "a.md" } }),
            (HttpMethod.Get, $"{selection}/history?path=a.md", null),
            (HttpMethod.Post, $"{selection}/decisions", new { paths = new[] { "a.md" }, verdict = "include" }),
        ];

        foreach (var (method, path, body) in routes)
        {
            (await SendAsync(asKey)).ShouldBe(HttpStatusCode.Forbidden, $"{method} {path}");
            (await SendAsync(admin)).ShouldBe(HttpStatusCode.NotFound, $"{method} {path}");

            async Task<HttpStatusCode> SendAsync(HttpClient client)
            {
                using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
                using var answer = await client.SendAsync(request, Ct);
                return answer.StatusCode;
            }
        }
    }

    private static async Task<(HttpClient Admin, HttpClient AsKey)> SignInAsync(
        WebApplicationFactory<Program> factory, string name, params string[] scopes)
    {
        var admin = factory.CreateClient();
        var login = await admin.PostAsJsonAsync("/api/session", new { password = Password }, Ct);
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var created = await admin.PostAsJsonAsync("/api/tokens", new { name, scopes }, Ct);
        created.EnsureSuccessStatusCode();
        var secret = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("secret").GetString();
        var asKey = factory.CreateClient();
        asKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return (admin, asKey);
    }
}
