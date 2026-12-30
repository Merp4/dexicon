using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// Every endpoint the application maps, called with a key that holds no scope. Authentication is required for every
/// path that is not on the anonymous list, and each handler then checks the scope itself; a handler without that check
/// is open to any key.
/// </summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed partial class EndpointScopeHostTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), $"dexicon-scopes-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _saved = [];
    private readonly TextWriter _console = Console.Out;

    /// <summary>Routes that any signed-in caller may use, and why.</summary>
    private static readonly string[] NeedNoScope =
    [
        // The published contract. It describes the endpoints and holds no data.
        "GET /openapi/{documentName}.json",
        // The MCP transport. Each tool checks its own scope.
        "POST /mcp",
        // Answers 404 for a name under /openapi/ that is not published.
        "GET /openapi/{rest}",
        "POST /openapi/{rest}",
    ];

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
            catch (IOException)
            {
                // The server records a key's last use without waiting for it, so the catalogue can still be open. A
                // temp folder left behind is not a failure of the test.
                return;
            }
        }
    }

    [Fact]
    public async Task EveryEndpointRefusesAKeyWithNoScope()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_data);
        Set("DEXICON__STORAGE__DATAPATH", _data);
        Set("DEXICON__QDRANT__ENDPOINT", "http://127.0.0.1:1");
        Set("DEXICON__OLLAMA__ENDPOINT", "http://127.0.0.1:1");
        Set("DEXICON__OLLAMA__MAXRETRIES", "0");
        Set("DEXICON__INDEXING__REFRESHMINUTES", "0");
        Set("DEXICON__ADMIN__PASSWORD", "a-test-password-for-this-run");

        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        string presented;
        using (var scope = factory.Services.CreateScope())
        {
            var tokens = scope.ServiceProvider.GetRequiredService<TokenService>();
            presented = (await tokens.CreateAsync("no-scope", [], null, ct: ct)).Issued.Presented;
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", presented);

        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            // A route mapped without a method answers any, so it is called with a read and a write.
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET", "POST"])
                .Select(method => (Method: method, Pattern: Normalised(endpoint))))
            .Where(route => !DexiconAuthMiddleware.IsAnonymous(Filled(route.Pattern)))
            .Where(route => !NeedNoScope.Contains($"{route.Method} {route.Pattern}"))
            .Distinct()
            .ToList();

        // A route table read as empty would pass every check below.
        routes.Count.ShouldBeGreaterThan(30);

        var open = new List<string>();
        foreach (var (method, pattern) in routes)
        {
            // A required query parameter that is missing is refused by the framework before the handler runs.
            var query = pattern.EndsWith("/file", StringComparison.Ordinal) ? "?path=x" : "";
            using var request = new HttpRequestMessage(new HttpMethod(method), Filled(pattern) + query);
            request.Content = Body(method, pattern);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.Forbidden)
                open.Add($"{method} {pattern} -> {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}");
        }

        open.ShouldBeEmpty("each handler checks a scope before it does anything else");
    }

    private static string Normalised(RouteEndpoint endpoint)
    {
        var text = "/" + endpoint.RoutePattern.RawText!.TrimStart('/');
        text = text.Length > 1 ? text.TrimEnd('/') : text;
        return Constraint().Replace(text, "{$1}");
    }

    private static string Filled(string pattern) =>
        Parameter().Replace(pattern.Replace("{documentName}", "integration", StringComparison.Ordinal), "x");

    /// <summary>A body the endpoint can bind, so that the refusal comes from the handler.</summary>
    private static HttpContent? Body(string method, string pattern)
    {
        if (method is "GET" or "HEAD" or "DELETE") return null;
        if (pattern.EndsWith("/documents", StringComparison.Ordinal))
            return new MultipartFormDataContent { { new ByteArrayContent("x"u8.ToArray()), "files", "x.txt" } };
        return new StringContent("{}", Encoding.UTF8, "application/json");
    }

    [GeneratedRegex(@"\{\*{0,2}(\w+)[^{}]*(?:\{[^{}]*\}[^{}]*)*\}")]
    private static partial Regex Constraint();

    [GeneratedRegex(@"\{\w+\}")]
    private static partial Regex Parameter();
}
