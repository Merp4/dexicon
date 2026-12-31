using System.Net;
using System.Net.Sockets;
using System.Text;
using Dexicon.Core.Configuration;
using Dexicon.Core.Embedding;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Dexicon.Tests;

/// <summary>An OpenAI provider pointed at an OpenAI-compatible server.</summary>
public sealed class OpenAiEndpointTests
{
    [Fact]
    public async Task RequestsGoToTheConfiguredEndpointWithoutAKey()
    {
        var (request, vector) = await EmbedThroughStubAsync(endpoint => new()
        {
            Kind = EmbeddingProviderKind.OpenAI,
            Endpoint = endpoint,
        });

        request.ShouldStartWith("POST /v1/embeddings ");
        request.ShouldContain("Authorization: Bearer none");
        request.ShouldContain("\"model\":\"local-model\"");
        vector.ShouldBe([1f, 2f]);
    }

    [Fact]
    public async Task AConfiguredKeyIsSentToTheEndpoint()
    {
        var (request, _) = await EmbedThroughStubAsync(endpoint => new()
        {
            Kind = EmbeddingProviderKind.OpenAI,
            Endpoint = endpoint,
            ApiKey = "stub-key",
        });

        request.ShouldContain("Authorization: Bearer stub-key");
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("", null, true)]
    [InlineData("http://host/v1", null, false)]
    [InlineData("http://host/v1", "", false)]
    [InlineData("http://host/v1", "DEXICON_TEST_UNSET_VARIABLE", true)]
    public void OpenAiNeedsAKeyUnlessItsOwnEndpointNamesNone(string? endpoint, string? variable, bool required)
    {
        var options = new EmbeddingProviderOptions
        {
            Kind = EmbeddingProviderKind.OpenAI,
            Endpoint = endpoint,
            ApiKeyEnvVar = variable,
        };

        options.RequiresApiKey.ShouldBe(required);
    }

    [Fact]
    public void ANamedVariableThatIsUnsetFailsRatherThanSendingNoKey()
    {
        using var factory = Factory(new()
        {
            Kind = EmbeddingProviderKind.OpenAI,
            Endpoint = "http://127.0.0.1:1/v1",
            ApiKeyEnvVar = "DEXICON_TEST_UNSET_VARIABLE",
        });

        Should.Throw<EmbeddingUnavailableException>(
                () => factory.GeneratorFor(new EmbeddingTarget("local", "local-model")))
            .Message.ShouldContain("DEXICON_TEST_UNSET_VARIABLE");
    }

    [Fact]
    public void AnEndpointWithoutASchemeSaysSo()
    {
        using var factory = Factory(new() { Kind = EmbeddingProviderKind.OpenAI, Endpoint = "localhost:8080/v1" });

        Should.Throw<EmbeddingUnavailableException>(
                () => factory.GeneratorFor(new EmbeddingTarget("local", "local-model")))
            .Message.ShouldContain("http");
    }

    private static EmbeddingGeneratorFactory Factory(EmbeddingProviderOptions provider) =>
        new(Options.Create(new DexiconOptions
        {
            Embedding = new EmbeddingOptions
            {
                Providers = new(StringComparer.OrdinalIgnoreCase) { ["local"] = provider },
            },
        }), NullLogger<EmbeddingGeneratorFactory>.Instance);

    /// <summary>Answers one embeddings request on a loopback port and returns what arrived.</summary>
    private static async Task<(string Request, float[] Vector)> EmbedThroughStubAsync(
        Func<string, EmbeddingProviderOptions> provider)
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var served = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            await using var stream = client.GetStream();
            var received = new StringBuilder();
            var buffer = new byte[4096];
            while (!received.ToString().Contains("\"model\"", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read == 0) break;
                received.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }

            // Two floats, 1 and 2, little-endian in base64: the encoding the SDK asks for.
            const string body = """{"object":"list","model":"local-model","data":[{"object":"embedding","index":0,"embedding":"AACAPwAAAEA="}],"usage":{"prompt_tokens":1,"total_tokens":1}}""";
            var response = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n"
                + $"Content-Length: {body.Length}\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
            return received.ToString();
        }, ct);

        using var factory = Factory(provider($"http://127.0.0.1:{port}/v1"));
        var result = await factory.GeneratorFor(new EmbeddingTarget("local", "local-model"))
            .GenerateAsync(["hello"], new EmbeddingGenerationOptions { ModelId = "local-model" }, ct);

        return (await served, result[0].Vector.ToArray());
    }
}
