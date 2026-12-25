using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dexicon.Tests;

/// <summary>
/// The promote route: a ready set becomes the only default, a set that no pass has finished or that holds nothing
/// is refused, and an unknown set is not found. Its interleaving with a removal is in <see cref="ChunkSetRemovalRecheckTests"/>.
/// </summary>
[Collection(nameof(AttachmentLockCollection))]
public sealed class PromotingAChunkSetTests
{
    private static readonly RequestContext Admin = new()
    {
        Principal = new Principal("k", "admin", new HashSet<string>(StringComparer.Ordinal) { Scopes.Admin }),
    };

    private static Task<IResult> PromoteAsync(IndexingHarness harness, CatalogDbContext db, string setName) =>
        ChunkSetEndpoints.PromoteAsync(IndexingHarness.CorpusId, setName, Admin, new ScopeResolver(db), db, default);

    [Fact]
    public async Task AReadySetBecomesTheOnlyDefaultAndThePreviousDefaultIsCleared()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 3);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();

        var result = await PromoteAsync(harness, db, "alt-1");

        var promoted = result.ShouldBeOfType<Ok<ChunkSetPromoted>>().Value.ShouldNotBeNull();
        promoted.Promoted.ShouldBe("alt-1");
        await using var check = harness.NewContext();
        (await check.ChunkSets.Where(s => s.IsDefault).Select(s => s.Id).ToListAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(["set-2"]);
    }

    [Fact]
    public async Task ASetThatStillHasFilesToIndexIsRefusedAndTheDefaultStays()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Upload, sets: 2);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        var documents = harness.NewDocumentService(db);
        var stored = await documents.StoreAsync(new MemoryStream("one document"u8.ToArray()), "doc.txt", TestContext.Current.CancellationToken);
        await documents.AttachAsync(await db.Corpora.SingleAsync(cancellationToken: TestContext.Current.CancellationToken), stored.Sha256, "doc.txt", TestContext.Current.CancellationToken);

        var result = await PromoteAsync(harness, db, "alt-1");

        var refused = result.ShouldBeOfType<ProblemHttpResult>();
        refused.StatusCode.ShouldBe(409);
        refused.ProblemDetails.Title.ShouldBe("Chunk set is not ready");
        refused.ProblemDetails.Detail.ShouldNotBeNull().ShouldContain("has 1 still to index");
        await using var check = harness.NewContext();
        (await check.ChunkSets.Where(s => s.IsDefault).Select(s => s.Id).ToListAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(["set-1"]);
    }

    [Fact]
    public async Task ASetWhosePassCouldNotWalkASourceIsRefusedAndTheDefaultStays()
    {
        // The source's .dexiconignore cannot be used, so the pass for the new set writes no state for its files and
        // no row is pending: the set must still not become the default.
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync(".dexiconignore", "[z-a]\n");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        job.Error.ShouldNotBeNull().ShouldContain("was not indexed because");
        await using var db = harness.NewContext();

        var result = await PromoteAsync(harness, db, "alt-1");

        var refused = result.ShouldBeOfType<ProblemHttpResult>();
        refused.StatusCode.ShouldBe(409);
        refused.ProblemDetails.Title.ShouldBe("Chunk set is unavailable");
        await using var check = harness.NewContext();
        (await CoveredAsync(check, "alt-1")).ShouldBeNull();
        (await check.ChunkSets.Where(s => s.IsDefault).Select(s => s.Id).ToListAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(["set-1"]);
    }

    [Fact]
    public async Task ASetWithSomeFailedFilesIsStillPromoted()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.WriteFileAsync("bad.md", IndexingHarness.Prose("bad"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        harness.Embedder = new JobDegradedReasonTests.FailsOn("bad");
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        job.State.ShouldBe(JobState.Degraded);
        await using var db = harness.NewContext();
        (await db.ChunkSets.Where(s => s.Name == "alt-1").Select(s => s.LastIndexedUtc)
            .SingleAsync(TestContext.Current.CancellationToken)).ShouldBeNull("the pass had an embedding failure");

        // Neither a queued refresh nor one that was cancelled before it did anything takes back what the first pass built.
        await harness.RunRefreshTickAsync();
        (await db.Jobs.CountAsync(j => j.State == JobState.Queued, TestContext.Current.CancellationToken)).ShouldBe(1);
        await RunCancelledBeforeAnyFileAsync(harness);

        var result = await PromoteAsync(harness, db, "alt-1");

        result.ShouldBeOfType<Ok<ChunkSetPromoted>>();
    }

    [Fact]
    public async Task ASetWhoseFilesAllFailedIsRefusedAndTheDefaultStays()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("bad.md", IndexingHarness.Prose("bad"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        harness.Embedder = new JobDegradedReasonTests.FailsOn("bad");
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();

        var result = await PromoteAsync(harness, db, "alt-1");

        await ShouldBeRefusedAsync(harness, result, "Chunk set holds no chunks");
    }

    [Fact]
    public async Task ASetWhoseFirstPassHasNotListedItsFilesIsRefused()
    {
        // The profile is looked up for each set before its sources are walked, so no file has a row yet.
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        IResult? during = null;
        var rows = -1;
        harness.Profiles.OnLookup = () =>
        {
            if (during is not null) return;
            using var db = harness.NewContext();
            rows = db.FileChunkStates.Count();
            during = PromoteAsync(harness, db, "alt-1").GetAwaiter().GetResult();
        };

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        rows.ShouldBe(0);
        await ShouldBeRefusedAsync(harness, during.ShouldNotBeNull(), "Chunk set is not ready");

        await using var after = harness.NewContext();
        (await PromoteAsync(harness, after, "alt-1")).ShouldBeOfType<Ok<ChunkSetPromoted>>();
    }

    [Fact]
    public async Task ASetWhoseFirstPassWasCancelledIsRefusedUntilAPassFinishes()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await RunCancelledBeforeAnyFileAsync(harness);
        await using var db = harness.NewContext();
        (await db.FileChunkStates.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);

        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set is not ready");

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        (await PromoteAsync(harness, db, "alt-1")).ShouldBeOfType<Ok<ChunkSetPromoted>>();
    }

    [Fact]
    public async Task APassThatStopsInTheSecondSourceDoesNotCoverTheSet()
    {
        await using var harness = await IndexingHarness.StartAsync("notes", "more");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.WriteFileAsync("two.md", IndexingHarness.Prose("two"), source: 1);
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        using var stop = new CancellationTokenSource();
        harness.Vectors.OnUpsertAsync = (chunks, _, _) =>
        {
            if (chunks[0].ChunkSetId == "set-2" && chunks[0].SourceId == IndexingHarness.SourceIdFor(1)) stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        (await harness.RunIndexAsync(cancel: stop.Token)).State.ShouldBe(JobState.Cancelled);

        await using var db = harness.NewContext();
        (await db.FileChunkStates.CountAsync(s => s.ChunkSetId == "set-2" && s.Status == FileStatus.Indexed,
            TestContext.Current.CancellationToken)).ShouldBe(1, "the first source was indexed");
        (await CoveredAsync(db, "alt-1")).ShouldBeNull();
    }

    [Fact]
    public async Task ASourceAddedDuringThePassIsNotCoveredByIt()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        // At the first write only: a later one would make the source newer than the end of the first set's pass too.
        var added = false;
        harness.Vectors.OnUpsertAsync = async (_, _, ct) =>
        {
            if (added) return;
            added = true;
            await using var other = harness.NewContext();
            await other.Sources.ExecuteUpdateAsync(u => u.SetProperty(s => s.CreatedUtc, DateTime.UtcNow), ct);
        };
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();

        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set is not ready");
    }

    [Fact]
    public async Task ASetNotIndexedSinceASourceWasAddedIsRefusedUntilAPassCoversIt()
    {
        await using var harness = await IndexingHarness.StartAsync("notes", "more");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.WriteFileAsync("two.md", IndexingHarness.Prose("two"), source: 1);
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        await db.Sources.Where(s => s.RootPath == "more").ExecuteUpdateAsync(
            u => u.SetProperty(s => s.CreatedUtc, DateTime.UtcNow), TestContext.Current.CancellationToken);

        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set is not ready");

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        (await PromoteAsync(harness, db, "alt-1")).ShouldBeOfType<Ok<ChunkSetPromoted>>();
    }

    [Fact]
    public async Task ABuiltSetWhoseRebuildFailedToEmbedEveryFileIsRefused()
    {
        // A rebuild deletes a file's vectors before it embeds the file again.
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("bad.md", IndexingHarness.Prose("bad"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        harness.Embedder = new JobDegradedReasonTests.FailsOn("bad");
        await harness.RunIndexAsync(JobKind.Rebuild, cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        (await db.FileChunkStates.SumAsync(s => s.ChunkCount, TestContext.Current.CancellationToken)).ShouldBe(0);

        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set holds no chunks");
    }

    [Fact]
    public async Task AnUploadThatFailsToEmbedAgainCountsNoChunks()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Upload, sets: 2);
        await using var db = harness.NewContext();
        var documents = harness.NewDocumentService(db);
        var stored = await documents.StoreAsync(new MemoryStream("one bad document"u8.ToArray()), "doc.txt", TestContext.Current.CancellationToken);
        await documents.AttachAsync(await db.Corpora.SingleAsync(TestContext.Current.CancellationToken), stored.Sha256, "doc.txt", TestContext.Current.CancellationToken);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        (await db.FileChunkStates.SumAsync(s => s.ChunkCount, TestContext.Current.CancellationToken)).ShouldBeGreaterThan(0);

        harness.Embedder = new JobDegradedReasonTests.FailsOn("bad");
        await harness.RunIndexAsync(JobKind.Rebuild, cancel: TestContext.Current.CancellationToken);

        (await db.FileChunkStates.SumAsync(s => s.ChunkCount, TestContext.Current.CancellationToken)).ShouldBe(0);
        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set holds no chunks");
    }

    [Fact]
    public async Task ASetLastIndexedByAnEarlierVersionIsPromoted()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        await db.ChunkSets.ExecuteUpdateAsync(
            u => u.SetProperty(s => s.SourcesCoveredUtc, (DateTime?)null), TestContext.Current.CancellationToken);

        (await PromoteAsync(harness, db, "alt-1")).ShouldBeOfType<Ok<ChunkSetPromoted>>();
    }

    [Fact]
    public async Task ASetOfACorpusWithNoFilesIsPromotedOnceAPassHasFinished()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();

        (await PromoteAsync(harness, db, "alt-1")).ShouldBeOfType<Ok<ChunkSetPromoted>>();
    }

    [Fact]
    public async Task TheSummaryOfASetGivesTheReasonAPromotionWouldBeRefused()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await using var db = harness.NewContext();

        var refused = (await PromoteAsync(harness, db, "alt-1")).ShouldBeOfType<ProblemHttpResult>();
        (await BlockerAsync(harness)).ShouldNotBeNull().ShouldBe(refused.ProblemDetails.Detail);

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        (await BlockerAsync(harness)).ShouldBeNull();

        await db.Sources.ExecuteUpdateAsync(u => u.SetProperty(s => s.CreatedUtc, DateTime.UtcNow), TestContext.Current.CancellationToken);
        (await BlockerAsync(harness)).ShouldNotBeNull().ShouldContain("since the newest source was added");
    }

    [Fact]
    public async Task AChangeToASetAnswersWithItsContentsAndTheReasonItCannotBePromoted()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        await db.Sources.ExecuteUpdateAsync(u => u.SetProperty(s => s.CreatedUtc, DateTime.UtcNow), TestContext.Current.CancellationToken);

        var result = await ChunkSetEndpoints.UpdateAsync(IndexingHarness.CorpusId, "alt-1", new UpdateChunkSetRequest(Description: "smaller"),
            Admin, new ScopeResolver(db), db, new IndexJobQueue(db, new WorkScheduler(harness.Settings), NullLogger<IndexJobQueue>.Instance), TestContext.Current.CancellationToken);

        var set = result.ShouldBeOfType<Ok<ChunkSetUpdated>>().Value.ShouldNotBeNull().ChunkSet;
        set.FileCount.ShouldBe(1);
        set.ChunkCount.ShouldBeGreaterThan(0);
        set.PromoteBlocker.ShouldBe(await BlockerAsync(harness));
        set.PromoteBlocker.ShouldNotBeNull();
    }

    [Fact]
    public async Task ASetThatIsNotThereIsNotFound()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Upload, sets: 2);
        await using var db = harness.NewContext();

        var result = await PromoteAsync(harness, db, "no-such-set");

        result.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(404);
    }

    private static Task<DateTime?> CoveredAsync(CatalogDbContext db, string setName) =>
        db.ChunkSets.Where(s => s.Name == setName).Select(s => s.SourcesCoveredUtc).SingleAsync(TestContext.Current.CancellationToken);

    private static async Task<string?> BlockerAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        var summary = await CorpusEndpoints.Summarise(db, await db.Corpora.SingleAsync(TestContext.Current.CancellationToken),
            harness.Settings.Value.Indexing, TestContext.Current.CancellationToken);
        return summary.ChunkSets.Single(s => s.Name == "alt-1").PromoteBlocker;
    }

    /// <summary>A pass cancelled at its first profile lookup, which is before any source is walked.</summary>
    private static async Task RunCancelledBeforeAnyFileAsync(IndexingHarness harness)
    {
        using var stop = new CancellationTokenSource();
        harness.Profiles.OnLookup = stop.Cancel;
        try { (await harness.RunIndexAsync(cancel: stop.Token)).State.ShouldBe(JobState.Cancelled); }
        finally { harness.Profiles.OnLookup = null; }
    }

    private static async Task ShouldBeRefusedAsync(IndexingHarness harness, IResult result, string title)
    {
        var refused = result.ShouldBeOfType<ProblemHttpResult>();
        refused.StatusCode.ShouldBe(409);
        refused.ProblemDetails.Title.ShouldBe(title);
        refused.ProblemDetails.Detail.ShouldNotBeNull().ShouldNotContain("  ");
        await using var check = harness.NewContext();
        (await check.ChunkSets.Where(s => s.IsDefault).Select(s => s.Id).ToListAsync(TestContext.Current.CancellationToken))
            .ShouldBe(["set-1"]);
    }
}
