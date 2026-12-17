using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Vectors;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Dexicon.Tests;

/// <summary>
/// What a caller sees when it cancels a call to Qdrant. The store is built as the app builds it, over a real
/// gRPC channel, because a fake invoker throws whatever a test tells it to.
/// </summary>
public sealed class QdrantCancellationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static QdrantVectorStore StoreAt(int port, string? apiKey = null) => new(
        Options.Create(new DexiconOptions
        {
            Qdrant = new QdrantOptions { Endpoint = $"http://127.0.0.1:{port}", ApiKey = apiKey },
        }),
        NullLogger<QdrantVectorStore>.Instance);

    /// <summary>A server that accepts a connection and never answers, so a call stays in flight.</summary>
    private sealed class SilentServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _clients = [];
        private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SilentServer()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public Task Connected => _connected.Task.WaitAsync(Limit);

        public QdrantVectorStore Store() => StoreAt(((IPEndPoint)_listener.LocalEndpoint).Port);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    lock (_clients) _clients.Add(client);
                    _connected.TrySetResult();
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Disposed, which ends the loop.
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            lock (_clients) _clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task ACallCancelledInFlightThrowsOperationCanceledExceptionForTheCallersToken()
    {
        using var server = new SilentServer();
        using var store = server.Store();
        using var cancel = new CancellationTokenSource();

        var call = store.DeleteFileChunksAsync("c", "set", "source", "a.md", cancel.Token);
        await server.Connected;
        await cancel.CancelAsync();

        var thrown = await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        thrown.CancellationToken.ShouldBe(cancel.Token);
    }

    [Fact]
    public async Task ACallMadeWithACancelledTokenThrowsOperationCanceledException()
    {
        using var server = new SilentServer();
        using var store = server.Store();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            store.DeleteFileChunksAsync("c", "set", "source", "a.md", new CancellationToken(canceled: true))
                .WaitAsync(Limit));
    }

    [Theory]
    [InlineData(StatusCode.Cancelled)]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Unavailable)]
    public async Task AStatusTheServerSentIsStillAnRpcExceptionAndTheCallCarriesTheApiKey(StatusCode status)
    {
        string? apiKey = null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        await using var app = builder.Build();
        app.Run(http =>
        {
            apiKey = http.Request.Headers["api-key"];
            // A response of headers alone, which is how gRPC answers a call with no message.
            http.Response.ContentType = "application/grpc";
            http.Response.Headers["grpc-status"] = ((int)status).ToString(CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var store = StoreAt(new Uri(app.Urls.Single()).Port, "secret");

        var thrown = await Should.ThrowAsync<RpcException>(() =>
            store.DeleteFileChunksAsync("c", "set", "source", "a.md", TestContext.Current.CancellationToken)
                .WaitAsync(Limit));

        thrown.StatusCode.ShouldBe(status);
        apiKey.ShouldBe("secret");
    }

    [Fact]
    public async Task AnotherStatusArrivingAfterTheTokenIsCancelledIsStillAnRpcException()
    {
        using var cancel = new CancellationTokenSource();
        var context = new ClientInterceptorContext<string, string>(
            new Method<string, string>(MethodType.Unary, "s", "m", Marshallers.StringMarshaller, Marshallers.StringMarshaller),
            null, new CallOptions(cancellationToken: cancel.Token));

        // A server that fails as the caller cancels: the token is cancelled and the status is not Cancelled.
        var call = new QdrantCancellationInterceptor().AsyncUnaryCall("request", context, (_, _) =>
        {
            cancel.Cancel();
            return new AsyncUnaryCall<string>(
                Task.FromException<string>(new RpcException(new Status(StatusCode.Unavailable, "down"))),
                Task.FromResult(new Metadata()), () => new Status(StatusCode.Unavailable, "down"),
                () => [], () => { });
        });

        var thrown = await Should.ThrowAsync<RpcException>(() => call.ResponseAsync);
        thrown.StatusCode.ShouldBe(StatusCode.Unavailable);
    }

    [Fact]
    public async Task AJobCancelledDuringAVectorStoreCallIsRecordedAsCancelled()
    {
        using var server = new SilentServer();
        using var store = server.Store();
        using var cancel = new CancellationTokenSource();
        await using var harness = await IndexingHarness.StartAsync();
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await harness.WriteFileAsync("a.md", IndexingHarness.Prose("alpha"));
        harness.Vectors.OnEnsureCollectionAsync = ct => store.EnsureCollectionAsync(IndexingHarness.Collection, 768, ct);

        var run = harness.RunIndexAsync(cancel: cancel.Token);
        await server.Connected;
        await cancel.CancelAsync();
        var job = await run.WaitAsync(Limit, TestContext.Current.CancellationToken);

        job.State.ShouldBe(JobState.Cancelled, job.Error);
    }

    [Fact]
    public async Task AFileWhoseUpsertIsCancelledIsNotRecordedAsFailed()
    {
        using var server = new SilentServer();
        using var store = server.Store();
        using var cancel = new CancellationTokenSource();
        await using var harness = await IndexingHarness.StartAsync();
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await harness.WriteFileAsync("a.md", IndexingHarness.Prose("alpha"));
        harness.Vectors.OnUpsertAsync = (chunks, vectors, ct) =>
            store.UpsertAsync(IndexingHarness.Collection, chunks, vectors, ct);

        var run = harness.RunIndexAsync(cancel: cancel.Token);
        await server.Connected;
        await cancel.CancelAsync();
        var job = await run.WaitAsync(Limit, TestContext.Current.CancellationToken);

        job.State.ShouldBe(JobState.Cancelled, job.Error);
        job.FilesFailed.ShouldBe(0);
        await using var db = harness.NewContext();
        (await db.FileChunkStates.CountAsync(s => s.Status == FileStatus.Failed, TestContext.Current.CancellationToken))
            .ShouldBe(0);
    }
}
