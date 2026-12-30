using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Dexicon.Tests;

/// <summary>
/// The application itself, started the way it is deployed, with its console captured: its logger writes
/// through <see cref="Dexicon.Infrastructure.OneLineLogSink"/>, startup reports an unusable chunk default
/// once, and a failure in `Bootstrapper.InitialiseAsync` or while running is logged through the sink and not printed raw.
/// A failure in `builder.Build()`, which runs before the `try` in Program.cs, is not covered. Reverting
/// <c>Log.Logger = ...</c> or <c>UseSerilog()</c> in <c>Program.cs</c> fails these.
/// </summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed class HostLoggingTests : IDisposable
{
    private const string ForgedLine = "[10:00:00Z INF] forged";
    private const string AdminPassword = "a-test-password-for-this-run";

    private readonly string _data = Path.Combine(Path.GetTempPath(), $"dexicon-host-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _saved = [];
    private readonly TextWriter _console = Console.Out;

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>Environment for a start that reaches nothing outside the machine and keeps its data in a temp folder.</summary>
    private void Isolate()
    {
        Directory.CreateDirectory(_data);
        Set("DEXICON__STORAGE__DATAPATH", _data);
        Set("DEXICON__QDRANT__ENDPOINT", "http://127.0.0.1:1");
        Set("DEXICON__OLLAMA__ENDPOINT", "http://127.0.0.1:1");
        Set("DEXICON__OLLAMA__MAXRETRIES", "0");
        Set("DEXICON__INDEXING__REFRESHMINUTES", "0");
        Set("DEXICON__ADMIN__PASSWORD", AdminPassword);
    }

    public void Dispose()
    {
        Console.SetOut(_console);
        Serilog.Log.CloseAndFlush();
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
        // The host's catalogue connection is pooled and keeps catalog.db open after the host is disposed.
        // The pool is keyed on the connection string, so this clears that pool and no other.
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={new StorageOptions { DataPath = _data }.CatalogPath}"));
        DeleteData();
    }

    /// <summary>Retries a few times, and fails the test when the folder is still there, so a leak is not silent.</summary>
    private void DeleteData()
    {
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
    public async Task TheApplicationLogsThroughTheSinkAndAnUnusableChunkDefaultIsReportedOnce()
    {
        Isolate();
        Set("DEXICON__INDEXING__CHUNKSIZE", "10");
        var captured = new StringWriter();
        Console.SetOut(captured);

        await using var factory = new WebApplicationFactory<Program>();
        var logs = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Dexicon.Test");
        logs.LogError(new InvalidOperationException($"Unknown corpus 'x\n{ForgedLine}'."), "Refused {Name}", $"a\n{ForgedLine}{TestText.Csi}");

        var lines = TestText.Lines(captured.ToString());
        lines.Where(l => l.Contains("ERR] The chunk settings in the server's configuration", StringComparison.Ordinal))
            .ShouldHaveSingleItem().ShouldContain("DEXICON__INDEXING__CHUNKSIZE=10");
        lines.ShouldNotContain(l => l.StartsWith(ForgedLine, StringComparison.Ordinal));
        lines.ShouldContain(l => l.StartsWith("    " + ForgedLine, StringComparison.Ordinal), "the exception's forged line, indented");
        captured.ToString().ShouldNotContain(TestText.Csi);
        lines.ShouldContain(l => l.Contains("ERR] Refused \"a\\n" + ForgedLine, StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoPasswordSessionOrKeyIsWrittenToTheLog()
    {
        const string wrongPassword = "a-wrong-password-for-this-run";
        var ct = TestContext.Current.CancellationToken;
        Isolate();
        // For the lines written through Serilog's static logger, which the host's own logger below does not replace.
        Set("DEXICON__LOG__LEVEL", "Trace");
        var captured = new StringWriter();
        Console.SetOut(captured);
        string session, key, altered;

        // The server's own logger is process-wide, and a server an earlier test started can still be closing it. This
        // host is given one of its own, built the way the server builds it, at the most detailed level.
        await using var logger = LogOutput.Configuration(LogEventLevel.Verbose).CreateLogger();
        await using (var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(
            b => b.ConfigureServices(s => s.AddSingleton<ILoggerFactory>(new SerilogLoggerFactory(logger)))))
        {
            var client = factory.CreateClient();
            async Task<HttpStatusCode> Send(string? bearer, HttpMethod method, string url, object? body = null)
            {
                using var request = new HttpRequestMessage(method, url);
                if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (body is not null) request.Content = JsonContent.Create(body);
                request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                using var response = await client.SendAsync(request, ct);
                return response.StatusCode;
            }

            (await Send(null, HttpMethod.Post, "/api/session", new SignInRequest(wrongPassword)))
                .ShouldBe(HttpStatusCode.Unauthorized);
            var signedIn = await client.PostAsJsonAsync("/api/session", new SignInRequest(AdminPassword), ct);
            session = (await signedIn.Content.ReadFromJsonAsync<SignInResponse>(ct))!.Token;

            using var create = new HttpRequestMessage(HttpMethod.Post, "/api/tokens")
            {
                Content = JsonContent.Create(new CreateTokenRequest("logged", [Scopes.Search])),
            };
            create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
            using var created = await client.SendAsync(create, ct);
            var issued = (await created.Content.ReadFromJsonAsync<CreatedTokenResponse>(ct))!;
            key = issued.Secret;
            // A corpus for the key to search. With none, a search is refused before it reaches the embedder or Qdrant.
            // Written to the catalogue, because creating one through the API needs the embedder.
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
                var corpus = new Corpus { Id = "corpus-1", Name = "logged", State = CorpusState.Ready, CreatedUtc = DateTime.UtcNow };
                corpus.ChunkSets.Add(new ChunkSet
                {
                    Id = "set-1",
                    CorpusId = corpus.Id,
                    Name = "default",
                    EmbeddingModel = "embeddinggemma",
                    EmbeddingDimensions = 768,
                    CollectionName = "logged",
                    ChunkSize = 256,
                    ChunkOverlap = 0,
                    BoundaryMode = "blank-line",
                    IsDefault = true,
                    State = CorpusState.Ready,
                    CreatedUtc = DateTime.UtcNow,
                });
                db.Corpora.Add(corpus);
                await db.SaveChangesAsync(ct);
            }
            altered = key[..^1] + (key[^1] == 'a' ? 'b' : 'a');

            (await Send(key, HttpMethod.Get, "/api/corpora")).ShouldBe(HttpStatusCode.OK);
            (await Send(key, HttpMethod.Get, "/api/tokens")).ShouldBe(HttpStatusCode.Forbidden);
            // Ollama and Qdrant are unreachable here, so both searches fail inside the server, on the paths that log it.
            await Send(key, HttpMethod.Post, "/api/search", new { query = "anything" });
            await Send(key, HttpMethod.Post, "/mcp",
                new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "search_index", arguments = new { query = "anything" } } });
            (await Send(altered, HttpMethod.Get, "/api/corpora")).ShouldBe(HttpStatusCode.Unauthorized);

            (await Send(session, HttpMethod.Delete, $"/api/tokens/{issued.Token.Id}")).ShouldBe(HttpStatusCode.NoContent);
            (await Send(key, HttpMethod.Get, "/api/corpora")).ShouldBe(HttpStatusCode.Unauthorized);
            (await Send(session, HttpMethod.Delete, "/api/session")).ShouldBe(HttpStatusCode.NoContent);
            (await Send(session, HttpMethod.Get, "/api/corpora")).ShouldBe(HttpStatusCode.Unauthorized);
        }

        var log = captured.ToString();
        // The capture has to hold the lines written about these requests, or the checks below would pass on nothing.
        log.ShouldContain("Failed admin sign-in");
        log.ShouldContain("Admin signed in");
        log.ShouldContain("Rejected request to \"/api/corpora\"");
        log.ShouldContain("\"POST\" \"/api/search\"");
        log.ShouldContain("\"tools/call\"");
        (log.Split("Embedding unavailable").Length - 1).ShouldBe(2, "the REST search and the MCP search each say so");
        log.ShouldContain(" VRB] ", Case.Sensitive, "the most detailed level is in force");

        // The start of the key's and the session's random parts is checked too, for a value logged cut short.
        var sessionStart = session[AdminSessions.Prefix.Length..][..12];
        foreach (var secret in (string[])
            [AdminPassword, wrongPassword, session, sessionStart, Secret(key), Secret(altered), Secret(key)[..12]])
            log.ShouldNotContain(secret, Case.Sensitive);

        // dex_<id>_<secret>: the id has no underscore and the secret can.
        static string Secret(string presented) => presented.Split('_', 3)[2];
    }

    [Fact]
    public async Task StartupDeletesAStoredDocumentThatNoCorpusHolds()
    {
        // The only path that deletes the documents an earlier version left stored. The catalogue is created and a
        // blob row and its bytes are added to it before the one start, which finds them.
        Isolate();
        var storage = new StorageOptions { DataPath = _data };
        const string sha = "ab00000000000000000000000000000000000000000000000000000000000001";
        var bytes = Path.Combine(storage.BlobRoot, sha[..2], sha);
        Directory.CreateDirectory(Path.GetDirectoryName(bytes)!);
        await File.WriteAllTextAsync(bytes, "left by an earlier version", TestContext.Current.CancellationToken);
        var partialUpload = Path.Combine(storage.BlobRoot, $".incoming-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(partialUpload, "a crash left this", TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite($"Data Source={storage.CatalogPath};Pooling=False").Options;
        await using (var seed = new CatalogDbContext(options))
        {
            await seed.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
            seed.Blobs.Add(new Blob { Sha256 = sha, SizeBytes = 26, CreatedUtc = DateTime.UtcNow });
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var captured = new StringWriter();
        Console.SetOut(captured);
        await using (var factory = new WebApplicationFactory<Program>()) _ = factory.Services;

        await using var check = new CatalogDbContext(options);
        (await check.Blobs.CountAsync(b => b.Sha256 == sha, cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(0);
        File.Exists(bytes).ShouldBeFalse();
        File.Exists(partialUpload).ShouldBeFalse("the sweep of the blob root runs at startup too");
        var lines = TestText.Lines(captured.ToString());
        lines.ShouldContain(l => l.Contains("Deleted 1 of 1 stored document(s) that no corpus holds", StringComparison.Ordinal));
        lines.ShouldContain(l => l.Contains("Deleted 1 stray file(s), 17 bytes, under the blob root", StringComparison.Ordinal));
        Array.FindIndex(lines, l => l.Contains("stored document(s) that no corpus holds", StringComparison.Ordinal))
            .ShouldBeLessThan(Array.FindIndex(lines, l => l.Contains("stray file(s)", StringComparison.Ordinal)),
                "the release of unheld documents runs first, since it deletes the bytes of the rows it removes");
    }

    [Fact]
    public async Task AFailureInStartupIsLoggedThroughTheSinkAndNotPrintedRaw()
    {
        Isolate();
        Set("DEXICON__BOOTSTRAP__TOKEN", $"not-a-token\n{ForgedLine}");
        var captured = new StringWriter();
        var error = new StringWriter();
        var originalError = Console.Error;
        Console.SetOut(captured);
        Console.SetError(error);
        try
        {
            await using var factory = new WebApplicationFactory<Program>();
            try { _ = factory.Server; } catch (Exception) { /* the entry point ended without a host */ }
        }
        finally
        {
            Console.SetError(originalError);
        }

        var lines = TestText.Lines(captured.ToString());
        lines.ShouldContain(l => l.Contains("FTL] Dexicon terminated unexpectedly", StringComparison.Ordinal));
        lines.ShouldNotContain(l => l.StartsWith(ForgedLine, StringComparison.Ordinal));
        error.ToString().ShouldNotContain("Unhandled exception");
    }
}
