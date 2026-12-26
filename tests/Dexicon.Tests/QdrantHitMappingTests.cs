using Dexicon.Core.Vectors;
using Microsoft.Extensions.Logging.Abstractions;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace Dexicon.Tests;

/// <summary>The ids a stored chunk's payload gives the hit made from it, which search and context look its corpus and set up by.</summary>
public sealed class QdrantHitMappingTests
{
    [Fact]
    public async Task AHitCarriesTheCorpusAndTheSetOfItsPayload()
    {
        var point = new RetrievedPoint();
        point.Payload.Add("corpus_id", "corpus-1");
        point.Payload.Add("chunk_set_id", "set-2");
        point.Payload.Add("file_path", "a.md");
        var page = new ScrollResponse();
        page.Result.Add(point);
        var invoker = new ScriptedInvoker
        {
            Respond = request => request switch
            {
                CollectionExistsRequest => new CollectionExistsResponse { Result = new CollectionExists { Exists = true } },
                ScrollPoints => page,
                _ => null,
            },
        };
        var store = new QdrantVectorStore(new QdrantClient(new QdrantGrpcClient(invoker)), NullLogger<QdrantVectorStore>.Instance);

        var hits = await store.GetFileChunksAsync("collection", "set-2", "a.md", TestContext.Current.CancellationToken);

        var hit = hits.ShouldHaveSingleItem();
        hit.CorpusId.ShouldBe("corpus-1");
        hit.ChunkSetId.ShouldBe("set-2");
    }
}
