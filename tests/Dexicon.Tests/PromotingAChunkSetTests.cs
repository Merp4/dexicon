using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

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
        await using var db = harness.NewContext();
        var documents = harness.NewDocumentService(db);
        var stored = await documents.StoreAsync(new MemoryStream("one document"u8.ToArray()), "doc.txt", TestContext.Current.CancellationToken);
        await documents.AttachAsync(await db.Corpora.SingleAsync(cancellationToken: TestContext.Current.CancellationToken), stored.Sha256, "doc.txt", TestContext.Current.CancellationToken);

        var result = await PromoteAsync(harness, db, "alt-1");

        var refused = result.ShouldBeOfType<ProblemHttpResult>();
        refused.StatusCode.ShouldBe(409);
        refused.ProblemDetails.Title.ShouldBe("Chunk set is not ready");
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

    [Theory]
    [InlineData(JobState.Queued, false)]
    [InlineData(JobState.Running, false)]
    [InlineData(JobState.Failed, false)]
    [InlineData(JobState.Cancelled, false)]
    [InlineData(JobState.Degraded, true)]
    [InlineData(JobState.Succeeded, true)]
    public async Task ASetWithNoCleanPassIsJudgedByItsLatestJob(JobState latest, bool promoted)
    {
        // The files that were indexed have rows and none is pending, as between two sources of a first pass.
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        await ForgetCleanPassAsync(db);
        var finished = latest is JobState.Queued or JobState.Running ? null : job.FinishedUtc;
        await db.Jobs.ExecuteUpdateAsync(u => u.SetProperty(j => j.State, latest).SetProperty(j => j.FinishedUtc, finished),
            TestContext.Current.CancellationToken);

        var result = await PromoteAsync(harness, db, "alt-1");

        if (promoted) result.ShouldBeOfType<Ok<ChunkSetPromoted>>();
        else await ShouldBeRefusedAsync(harness, result, "Chunk set is not ready");
    }

    [Fact]
    public async Task ACancelledPassAfterOneWithFailuresIsRefused()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        var first = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        var second = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        await ForgetCleanPassAsync(db);
        await db.Jobs.Where(j => j.Id == first.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Degraded), TestContext.Current.CancellationToken);
        await db.Jobs.Where(j => j.Id == second.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Cancelled), TestContext.Current.CancellationToken);

        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set is not ready");
    }

    [Fact]
    public async Task AJobThatDoesNotCoverTheSetDoesNotCount()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        await ForgetCleanPassAsync(db);

        // A whole-corpus job queued before the set was created.
        await db.ChunkSets.Where(s => s.Name == "alt-1").ExecuteUpdateAsync(
            u => u.SetProperty(s => s.CreatedUtc, job.QueuedUtc.AddSeconds(1)), TestContext.Current.CancellationToken);
        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set is not ready");

        // A job for the other set of the corpus.
        await db.ChunkSets.ExecuteUpdateAsync(
            u => u.SetProperty(s => s.CreatedUtc, job.QueuedUtc.AddSeconds(-1)), TestContext.Current.CancellationToken);
        await db.Jobs.ExecuteUpdateAsync(u => u.SetProperty(j => j.ChunkSetId, "set-1"), TestContext.Current.CancellationToken);
        await ShouldBeRefusedAsync(harness, await PromoteAsync(harness, db, "alt-1"), "Chunk set is not ready");

        // The set's own job.
        await db.Jobs.ExecuteUpdateAsync(u => u.SetProperty(j => j.ChunkSetId, "set-2"), TestContext.Current.CancellationToken);
        (await PromoteAsync(harness, db, "alt-1")).ShouldBeOfType<Ok<ChunkSetPromoted>>();
    }

    [Fact]
    public async Task ACompleteSetIsPromotedWhileARefreshOfTheCorpusIsQueued()
    {
        // Promoting the previous set again is how a promotion is undone, so a routine refresh does not block it.
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("one.md", IndexingHarness.Prose("one"));
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await harness.RunRefreshTickAsync();
        await using var db = harness.NewContext();
        (await db.Jobs.CountAsync(j => j.State == JobState.Queued, TestContext.Current.CancellationToken)).ShouldBe(1);

        (await PromoteAsync(harness, db, "alt-1")).ShouldBeOfType<Ok<ChunkSetPromoted>>();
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

    /// <summary>What the rows of a set say when no pass over it has finished without an embedding failure.</summary>
    private static Task<int> ForgetCleanPassAsync(CatalogDbContext db) =>
        db.ChunkSets.ExecuteUpdateAsync(
            u => u.SetProperty(s => s.LastIndexedUtc, (DateTime?)null).SetProperty(s => s.State, CorpusState.Degraded),
            TestContext.Current.CancellationToken);

    private static async Task ShouldBeRefusedAsync(IndexingHarness harness, IResult result, string title)
    {
        var refused = result.ShouldBeOfType<ProblemHttpResult>();
        refused.StatusCode.ShouldBe(409);
        refused.ProblemDetails.Title.ShouldBe(title);
        await using var check = harness.NewContext();
        (await check.ChunkSets.Where(s => s.IsDefault).Select(s => s.Id).ToListAsync(TestContext.Current.CancellationToken))
            .ShouldBe(["set-1"]);
    }
}
