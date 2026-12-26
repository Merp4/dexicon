using System.Net;
using System.Net.Http.Json;
using Dexicon.Core.Auth;
using Dexicon.Core.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// The sign-in delay at the endpoint. It is served before the password is checked, so attempts sent together
/// would all wait the same delay and all be checked unless only one is judged at a time.
/// </summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed class SignInThrottleHost : IDisposable
{
    private const string Password = "a-test-password-for-this-run";

    private readonly string _data = Path.Combine(Path.GetTempPath(), $"dexicon-host-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _saved = [];
    private readonly TextWriter _console = Console.Out;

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
        Set("DEXICON__ADMIN__SIGNINWAITSECONDS", "1");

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
    public async Task OfWrongPasswordsSentTogetherOneIsCheckedAndTheRestAreRefused()
    {
        await using var factory = Start();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var throttle = factory.Services.GetRequiredService<LoginThrottle>();

        // Five failures put the delay at 8 s, so a request that reaches the server several seconds after
        // the first still finds the turn taken.
        for (var i = 0; i < 5; i++) throttle.RecordFailure();

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(n =>
            client.PostAsJsonAsync("/api/session", new { password = $"wrong-{n}" }, ct)));

        answers.Count(a => a.StatusCode == HttpStatusCode.Unauthorized).ShouldBe(1);
        var refused = answers.Where(a => a.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        refused.Count.ShouldBe(5);
        refused.ShouldAllBe(a => a.Headers.RetryAfter != null);
        throttle.Failures.ShouldBe(6, "a refused attempt is not judged, so it is not a failure");

        // The turn was released, so the operator signs in once it is free.
        throttle.Reset();
        var login = await client.PostAsJsonAsync("/api/session", new { password = Password }, ct);
        login.StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
