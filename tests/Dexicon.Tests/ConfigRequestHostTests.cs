using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dexicon.Core.Auth;
using Dexicon.Core.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>The configuration request routes through the running application: a key cannot decide what it asked.</summary>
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
        using var admin = factory.CreateClient();
        var login = await admin.PostAsJsonAsync("/api/session", new { password = Password }, Ct);
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var created = await admin.PostAsJsonAsync("/api/tokens",
            new { name = "asks-first", scopes = new[] { Scopes.ConfigureWithApproval } }, Ct);
        created.EnsureSuccessStatusCode();
        var secret = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("secret").GetString();
        using var asKey = factory.CreateClient();
        asKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);

        (await asKey.GetAsync("/api/config-requests", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await asKey.PostAsync("/api/config-requests/nothing/approve", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await asKey.PostAsync("/api/config-requests/nothing/reject", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await asKey.PostAsync("/api/config-requests/nothing/preview", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await admin.GetAsync("/api/config-requests", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsync("/api/config-requests/nothing/approve", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.PostAsync("/api/config-requests/nothing/reject", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.PostAsync("/api/config-requests/nothing/preview", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PreviewingARequestListsItsFilesAndLeavesItWaiting()
    {
        var workspace = Path.Combine(_data, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, "manuals"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "manuals", "a.md"), "# A", Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace, "manuals", "b.log"), "b", Ct);
        Set("DEXICON__INDEXING__WORKSPACEROOT", workspace);
        await using var factory = Start();

        using var admin = factory.CreateClient();
        var login = await admin.PostAsJsonAsync("/api/session", new { password = Password }, Ct);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var created = await admin.PostAsJsonAsync("/api/tokens",
            new { name = "asks-first", scopes = new[] { Scopes.ConfigureWithApproval } }, Ct);
        var secret = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("secret").GetString();

        using var asKey = factory.CreateClient();
        asKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        asKey.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        var call = await asKey.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "configure_corpus",
                arguments = new { corpus = "shelf", create = true, folder = "manuals", exclude = new[] { "*.log" }, reason = "test" },
            },
        }, Ct);
        call.EnsureSuccessStatusCode();

        var waiting = await admin.GetFromJsonAsync<JsonElement>("/api/config-requests", Ct);
        var id = waiting[0].GetProperty("id").GetString();

        var response = await admin.PostAsync($"/api/config-requests/{id}/preview", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var preview = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        preview.GetProperty("files").EnumerateArray().Select(f => f.GetString()).ShouldBe(["a.md"]);

        var after = await admin.GetFromJsonAsync<JsonElement>("/api/config-requests", Ct);
        after.GetArrayLength().ShouldBe(1);


        (await admin.PostAsync($"/api/config-requests/{id}/reject", null, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/config-requests/{id}/preview", null, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
