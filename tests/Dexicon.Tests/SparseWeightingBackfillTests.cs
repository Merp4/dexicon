using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using GrpcSparseVector = Qdrant.Client.Grpc.SparseVector;

namespace Dexicon.Tests;

/// <summary>
/// The payload that records saturated keyword weights: written on every chunk when it is stored, and, for chunks
/// stored before it existed, in place by <see cref="QdrantVectorStore.BackfillSparseWeightingAsync"/>. The store is
/// driven through a fake channel that answers each call from a script and records what it was asked.
/// </summary>
public sealed class SparseWeightingBackfillTests
{
    private const string Collection = "dexicon__ollama__embeddinggemma__768";

    private const string A = "00000000-0000-0000-0000-000000000001";
    private const string B = "00000000-0000-0000-0000-000000000002";
    private const string C = "00000000-0000-0000-0000-000000000003";
    private const string D = "00000000-0000-0000-0000-000000000004";

    private static (QdrantVectorStore Store, ScriptedInvoker Invoker) Store()
    {
        var invoker = new ScriptedInvoker();
        return (new QdrantVectorStore(new QdrantClient(new QdrantGrpcClient(invoker)), NullLogger<QdrantVectorStore>.Instance), invoker);
    }

    private static ListCollectionsResponse Collections(params string[] names)
    {
        var response = new ListCollectionsResponse();
        foreach (var name in names) response.Collections.Add(new CollectionDescription { Name = name });
        return response;
    }

    /// <summary>A point as the scroll returns it, with a sparse vector of these values.</summary>
    private static RetrievedPoint Point(string id, uint[] indices, float[] values)
    {
        var sparse = new GrpcSparseVector();
        sparse.Indices.AddRange(indices);
        sparse.Values.AddRange(values);
        var point = new RetrievedPoint { Id = new PointId { Uuid = id }, Vectors = new VectorsOutput { Vectors = new NamedVectorsOutput() } };
        point.Vectors.Vectors.Vectors["sparse"] = new VectorOutput { Sparse = sparse };
        return point;
    }

    /// <summary>A point of a chunk that had no terms: the scroll returns no vector of that name.</summary>
    private static RetrievedPoint PointWithoutSparse(string id) =>
        new() { Id = new PointId { Uuid = id }, Vectors = new VectorsOutput { Vectors = new NamedVectorsOutput() } };

    private static Func<IMessage, IMessage?> Pages(params ScrollResponse[] pages)
    {
        var queue = new Queue<ScrollResponse>(pages);
        return request => request switch
        {
            ListCollectionsRequest => Collections(Collection, "an-unrelated-collection"),
            ScrollPoints => queue.Count > 0 ? queue.Dequeue() : new ScrollResponse(),
            _ => null,
        };
    }

    private static ScrollResponse Page(PointId? next, params RetrievedPoint[] points)
    {
        var page = new ScrollResponse { NextPageOffset = next };
        page.Result.AddRange(points);
        return page;
    }

    private static bool IsEmptyOnMarker(Condition c) => c.IsEmpty is { Key: "sparse_weighting" };

    [Fact]
    public async Task TheBackfillWritesSaturatedValuesToTheChunksThatHaveCountsAndGuardsTheWriteWithTheUpdateFilter()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, Point(A, [10, 11], [1f, 3f]), Point(B, [12], [12f])));

        var selected = await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        selected.ShouldBe(2);
        var operations = invoker.Of<UpdateBatchPoints>().ShouldHaveSingleItem().Operations;
        operations.Count.ShouldBe(2);

        var vectors = operations[0].UpdateVectors;
        vectors.UpdateFilter.Must.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => IsEmptyOnMarker(c).ShouldBeTrue());
        vectors.Points.Select(p => p.Id.Uuid).ShouldBe([A, B]);
        var first = vectors.Points[0].Vectors.Vectors_.Vectors["sparse"].Sparse;
        first.Indices.ToArray().ShouldBe([10u, 11u]);
        first.Values[0].ShouldBe(1f, 1e-5f);
        first.Values[1].ShouldBe(3f * 2.2f / 4.2f, 1e-5f);
        vectors.Points[1].Vectors.Vectors_.Vectors["sparse"].Sparse.Values.ShouldHaveSingleItem().ShouldBe(2f, 1e-5f);
    }

    [Fact]
    public async Task TheBackfillMarksThePageWithAWriteThatSelectsByIdAndByTheMarkerStillBeingAbsent()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, Point(A, [10], [3f]), PointWithoutSparse(B)));

        await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        var mark = invoker.Of<UpdateBatchPoints>().ShouldHaveSingleItem().Operations[^1].SetPayload;
        mark.Payload["sparse_weighting"].StringValue.ShouldBe("saturated");
        var selector = mark.PointsSelector.Filter;
        selector.ShouldNotBeNull("a list of ids would overwrite a point the indexer wrote since the scroll");
        selector.Must.Count.ShouldBe(2);
        selector.Must.Single(c => c.HasId is not null).HasId.HasId.Select(i => i.Uuid).ShouldBe([A, B]);
        selector.Must.Count(IsEmptyOnMarker).ShouldBe(1);
    }

    [Fact]
    public async Task TheBackfillSendsTheVectorWriteBeforeTheMarker()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, Point(A, [10], [3f])));

        await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        var operations = invoker.Of<UpdateBatchPoints>().ShouldHaveSingleItem().Operations;
        operations.Select(o => o.OperationCase).ShouldBe(
        [
            PointsUpdateOperation.OperationOneofCase.UpdateVectors,
            PointsUpdateOperation.OperationOneofCase.SetPayload,
        ]);
    }

    [Fact]
    public async Task TheBackfillOnlyMarksAChunkWithAValueThatIsNotAWholeNumber()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, Point(A, [10, 11], [1f, 1.375f]), Point(B, [12], [3f])));

        await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        var operations = invoker.Of<UpdateBatchPoints>().ShouldHaveSingleItem().Operations;
        var written = operations.Single(o => o.UpdateVectors is not null).UpdateVectors.Points;
        written.Select(p => p.Id.Uuid).ShouldBe([B], "a chunk saturated by an earlier run is not saturated again");
        operations[^1].SetPayload.PointsSelector.Filter.Must.Single(c => c.HasId is not null).HasId.HasId
            .Select(i => i.Uuid).ShouldBe([A, B]);
    }

    [Fact]
    public async Task TheBackfillOnlyMarksAChunkThatHasNoSparseVector()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, PointWithoutSparse(A)));

        var selected = await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        selected.ShouldBe(1);
        var operations = invoker.Of<UpdateBatchPoints>().ShouldHaveSingleItem().Operations;
        var mark = operations.ShouldHaveSingleItem();
        mark.OperationCase.ShouldBe(PointsUpdateOperation.OperationOneofCase.SetPayload);
        mark.SetPayload.PointsSelector.Filter.Must.Single(c => c.HasId is not null).HasId.HasId.ShouldHaveSingleItem().Uuid.ShouldBe(A);
    }

    [Fact]
    public async Task TheBackfillScrollsTheUnmarkedChunksOfDexiconCollectionsReadingOnlyTheSparseVector()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(new PointId { Uuid = B }, Point(A, [10], [3f])), Page(null, Point(B, [11], [2f])));

        var selected = await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        selected.ShouldBe(2);
        var scrolls = invoker.Of<ScrollPoints>().ToList();
        scrolls.Count.ShouldBe(2);
        scrolls.ShouldAllBe(s => s.CollectionName == Collection);
        scrolls[0].Filter.Must.Any(c => c.Field is { Key: "kind" } && c.Field.Match.Keyword == "chunk").ShouldBeTrue();
        scrolls[0].Filter.Must.Count(IsEmptyOnMarker).ShouldBe(1);
        scrolls[0].WithPayload.Enable.ShouldBeFalse();
        scrolls[0].WithVectors.Include.Names.ShouldBe(["sparse"]);
        scrolls[1].Offset.Uuid.ShouldBe(B);

        invoker.Of<UpdateBatchPoints>().Count().ShouldBe(2, "one write per page");
        invoker.Of<CreateFieldIndexCollection>().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            i => i.CollectionName.ShouldBe(Collection),
            i => i.FieldName.ShouldBe("sparse_weighting"),
            i => i.FieldType.ShouldBe(FieldType.Keyword));
    }

    [Fact]
    public async Task ACollectionWithNothingToDoCostsOneScrollAndNoWrite()
    {
        var (store, invoker) = Store();
        invoker.Respond = request => request is ListCollectionsRequest ? Collections(Collection) : null;

        var selected = await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        selected.ShouldBe(0);
        invoker.Of<ScrollPoints>().Count().ShouldBe(1);
        invoker.Of<UpdateBatchPoints>().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACollectionWhoseIndexCannotBeCreatedStopsTheBackfillWithAnErrorBeforeAnyScroll()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, Point(A, [10], [3f])));
        invoker.FailIndex = index => index.FieldName == "sparse_weighting" ? new RpcException(new Status(StatusCode.Unavailable, "down")) : null;

        await Should.ThrowAsync<InvalidOperationException>(() => store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken));

        invoker.Of<ScrollPoints>().ShouldBeEmpty();
        invoker.Of<UpdateBatchPoints>().ShouldBeEmpty();
    }

    [Fact]
    public async Task AWriteThatQdrantRefusesEndsTheBackfillWithTheErrorAndLeavesLaterPagesUnread()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(new PointId { Uuid = B }, Point(A, [10], [3f])), Page(null, Point(B, [11], [2f])));
        invoker.FailUpdate = _ => new RpcException(new Status(StatusCode.Unavailable, "down"));

        var thrown = await Should.ThrowAsync<RpcException>(() => store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken));

        thrown.StatusCode.ShouldBe(StatusCode.Unavailable);
        invoker.Of<ScrollPoints>().Count().ShouldBe(1, "a page that was not written is not skipped over");
    }

    private static RpcException NotFound() => new(new Status(StatusCode.NotFound, "Not found: No point with id"));

    /// <summary>The scroll pages, and for a retrieve by ids the points of these ids.</summary>
    private static Func<IMessage, IMessage?> PagesAndExisting(string[] existing, params ScrollResponse[] pages)
    {
        var scrolled = Pages(pages);
        return request =>
        {
            if (request is not GetPoints) return scrolled(request);
            var response = new GetResponse();
            response.Result.AddRange(existing.Select(id => new RetrievedPoint { Id = new PointId { Uuid = id } }));
            return response;
        };
    }

    private static HashSet<string> HasIds(PointsUpdateOperation operation) =>
        operation.SetPayload.PointsSelector.Filter.Must.Single(c => c.HasId is not null).HasId.HasId.Select(i => i.Uuid).ToHashSet();

    [Fact]
    public async Task APageSentAgainAfterNotFoundNamesOnlyThePointsThatStillExistWithTheSameValues()
    {
        var (store, invoker) = Store();
        invoker.Respond = PagesAndExisting([A, C], Page(null, Point(A, [10], [3f]), Point(B, [11], [5f]), Point(C, [12], [7f])));
        var sends = 0;
        invoker.FailUpdate = _ => ++sends == 1 ? NotFound() : null;

        var selected = await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        selected.ShouldBe(2, "the point deleted since the scroll is not counted");
        var batches = invoker.Of<UpdateBatchPoints>().ToList();
        batches.Count.ShouldBe(2);
        batches[0].Operations[0].UpdateVectors.Points.Select(p => p.Id.Uuid).ShouldBe([A, B, C]);

        var second = batches[1].Operations;
        second.Select(o => o.OperationCase).ShouldBe(
        [
            PointsUpdateOperation.OperationOneofCase.UpdateVectors,
            PointsUpdateOperation.OperationOneofCase.SetPayload,
        ]);
        second[0].UpdateVectors.Points.Select(p => p.Id.Uuid).ShouldBe([A, C]);
        second[0].UpdateVectors.UpdateFilter.Must.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => IsEmptyOnMarker(c).ShouldBeTrue());
        HasIds(second[1]).ShouldBe([A, C], ignoreOrder: true);
        second[1].SetPayload.PointsSelector.Filter.Must.Count(IsEmptyOnMarker).ShouldBe(1);

        foreach (var id in new[] { A, C })
        {
            var again = second[0].UpdateVectors.Points.Single(p => p.Id.Uuid == id).Vectors.Vectors_.Vectors["sparse"].Sparse;
            var first = batches[0].Operations[0].UpdateVectors.Points.Single(p => p.Id.Uuid == id).Vectors.Vectors_.Vectors["sparse"].Sparse;
            again.Indices.ToArray().ShouldBe(first.Indices.ToArray());
            again.Values.ToArray().ShouldBe(first.Values.ToArray());
        }
        second[0].UpdateVectors.Points[0].Vectors.Vectors_.Vectors["sparse"].Sparse.Values[0].ShouldBe(3f * 2.2f / 4.2f, 1e-5f);

        var get = invoker.Of<GetPoints>().ShouldHaveSingleItem();
        get.CollectionName.ShouldBe(Collection);
        get.Ids.Select(i => i.Uuid).ShouldBe([A, B, C]);
        get.WithPayload.Enable.ShouldBeFalse();
        get.WithVectors.Enable.ShouldBeFalse();
    }

    [Fact]
    public async Task APageWhosePointsAreAllGoneSendsNoSecondBatchAndTheBackfillGoesOnToTheNextPage()
    {
        var (store, invoker) = Store();
        invoker.Respond = PagesAndExisting([B], Page(new PointId { Uuid = C }, Point(A, [10], [3f])), Page(null, Point(B, [11], [2f])));
        var sends = 0;
        invoker.FailUpdate = _ => ++sends == 1 ? NotFound() : null;

        var selected = await store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken);

        selected.ShouldBe(1);
        var batches = invoker.Of<UpdateBatchPoints>().ToList();
        batches.Count.ShouldBe(2, "the first page's failed send and the second page's send, and no send again for the first");
        HasIds(batches[1].Operations[^1]).ShouldBe([B]);
        invoker.Of<GetPoints>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APageThatQdrantKeepsAnsweringNotFoundForIsSentThreeTimesAndThenTheErrorIsThrown()
    {
        var (store, invoker) = Store();
        invoker.Respond = PagesAndExisting([A, B], Page(null, Point(A, [10], [3f]), Point(B, [11], [5f])));
        var updates = 0;
        invoker.FailUpdate = _ => ++updates <= 10 ? NotFound() : null;

        var thrown = await Should.ThrowAsync<RpcException>(() => store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken));

        thrown.StatusCode.ShouldBe(StatusCode.NotFound);
        invoker.Of<UpdateBatchPoints>().Count().ShouldBe(3);
        invoker.Of<GetPoints>().Count().ShouldBe(2, "the ids are read back between sends and not after the last");
    }

    [Fact]
    public async Task ACollectionThatNoLongerExistsFailsTheReadBackOfTheIdsAndTheErrorIsThrown()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, Point(A, [10], [3f])));
        invoker.FailUpdate = _ => NotFound();
        invoker.FailGet = _ => NotFound();

        var thrown = await Should.ThrowAsync<RpcException>(() => store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken));

        thrown.StatusCode.ShouldBe(StatusCode.NotFound);
        invoker.Of<UpdateBatchPoints>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AWriteRefusedForAnotherReasonIsNotReadBackOrSentAgain()
    {
        var (store, invoker) = Store();
        invoker.Respond = Pages(Page(null, Point(A, [10], [3f])));
        invoker.FailUpdate = _ => new RpcException(new Status(StatusCode.Unavailable, "down"));

        await Should.ThrowAsync<RpcException>(() => store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken));

        invoker.Of<UpdateBatchPoints>().ShouldHaveSingleItem();
        invoker.Of<GetPoints>().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASparseVectorReturnedInAnotherFormStopsTheBackfillInsteadOfBeingMarked()
    {
        var (store, invoker) = Store();
        var point = PointWithoutSparse(A);
        point.Vectors.Vectors.Vectors["sparse"] = new VectorOutput { Dense = new DenseVector() };
        invoker.Respond = Pages(Page(null, point));

        await Should.ThrowAsync<InvalidOperationException>(() => store.BackfillSparseWeightingAsync(TestContext.Current.CancellationToken));

        invoker.Of<UpdateBatchPoints>().ShouldBeEmpty();
    }

    private static Chunk ChunkOf(string content) => new()
    {
        CorpusId = "c1",
        ChunkSetId = "s1",
        SourceId = "src1",
        FilePath = "src/a.cs",
        FileHash = "h",
        Content = content,
    };

    [Fact]
    public async Task AChunkIsStoredWithSaturatedTermWeightsAndTheMarker()
    {
        var (store, invoker) = Store();

        await store.UpsertAsync(Collection, [ChunkOf("alpha alpha alpha beta")], [new float[768]], TestContext.Current.CancellationToken);

        var point = invoker.Of<UpsertPoints>().ShouldHaveSingleItem().Points.ShouldHaveSingleItem();
        point.Payload["sparse_weighting"].StringValue.ShouldBe("saturated");
        var sparse = point.Vectors.Vectors_.Vectors["sparse"].Sparse;
        var alpha = sparse.Indices.ToList().IndexOf(SparseEncoder.Hash("alpha"));
        var beta = sparse.Indices.ToList().IndexOf(SparseEncoder.Hash("beta"));
        sparse.Values[alpha].ShouldBe(3f * 2.2f / 4.2f, 1e-5f);
        sparse.Values[beta].ShouldBe(1f, 1e-5f);
    }

    [Fact]
    public async Task AChunkWithNoSparseTermsIsStoredWithTheMarkerAndNoSparseVector()
    {
        var (store, invoker) = Store();

        await store.UpsertAsync(Collection, [ChunkOf("the is of a")], [new float[768]], TestContext.Current.CancellationToken);

        var point = invoker.Of<UpsertPoints>().ShouldHaveSingleItem().Points.ShouldHaveSingleItem();
        point.Payload["sparse_weighting"].StringValue.ShouldBe("saturated");
        point.Vectors.Vectors_.Vectors.ContainsKey("sparse").ShouldBeFalse();
    }
}
