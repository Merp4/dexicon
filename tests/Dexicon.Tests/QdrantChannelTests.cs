using System.Net;
using System.Net.Sockets;
using Dexicon.Core.Configuration;
using Dexicon.Core.Vectors;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Dexicon.Tests;

/// <summary>The channel the store builds from its configured endpoint, and what disposing the store closes.</summary>
public sealed class QdrantChannelTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static QdrantVectorStore StoreAt(string scheme, TcpListener listener) => new(
        Options.Create(new DexiconOptions
        {
            Qdrant = new QdrantOptions { Endpoint = $"{scheme}://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}" },
        }),
        NullLogger<QdrantVectorStore>.Instance);

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    /// <summary>A TLS connection opens with a handshake record; plain HTTP/2 opens with the text "PRI".</summary>
    [Theory]
    [InlineData("http", (byte)'P')]
    [InlineData("https", (byte)0x16)]
    public async Task TheSchemeOfTheEndpointDecidesWhetherTheChannelUsesTls(string scheme, byte firstByte)
    {
        using var listener = Listen();
        using var store = StoreAt(scheme, listener);
        using var cancel = new CancellationTokenSource();

        var call = store.DeleteFileChunksAsync("c", "set", "source", "a.md", cancel.Token);
        using var client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken)
            .AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
        var read = new byte[1];
        await client.GetStream().ReadExactlyAsync(read, TestContext.Current.CancellationToken)
            .AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
        await cancel.CancelAsync();

        read[0].ShouldBe(firstByte);
        await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
    }

    [Fact]
    public async Task ADisposedStoreHasClosedItsChannel()
    {
        using var listener = Listen();
        var store = StoreAt("http", listener);

        store.Dispose();

        await Should.ThrowAsync<ObjectDisposedException>(() =>
            store.DeleteFileChunksAsync("c", "set", "source", "a.md", TestContext.Current.CancellationToken)
                .WaitAsync(Limit));
    }
}
