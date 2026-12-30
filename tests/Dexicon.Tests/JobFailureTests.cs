using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>Which files a job could not index, recorded with the job.</summary>
public sealed class JobFailureTests
{
    private static async Task<(IndexingHarness Harness, SwitchableEmbedder Embedder)> StartAsync(int sets = 1)
    {
        var harness = await IndexingHarness.StartAsync();
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets);
        var embedder = new SwitchableEmbedder();
        harness.Embedder = embedder;
        return (harness, embedder);
    }

    private static Task WriteAsync(IndexingHarness harness, string name) =>
        File.WriteAllTextAsync(Path.Combine(harness.SourceDirectory, name), IndexingHarness.Prose("alpha"),
            TestContext.Current.CancellationToken);

    private static async Task<List<JobFailure>> FailuresAsync(IndexingHarness harness, string jobId)
    {
        await using var db = harness.NewContext();
        return await db.JobFailures.Where(f => f.JobId == jobId).OrderBy(f => f.Path).ThenBy(f => f.ChunkSet)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EachFailedFileIsRecordedWithItsChunkSetAndReason()
    {
        var (harness, embedder) = await StartAsync(sets: 2);
        await using var _ = harness;
        await WriteAsync(harness, "note.md");

        embedder.Down = true;
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        var failures = await FailuresAsync(harness, job.Id);
        failures.Count.ShouldBe(job.FilesFailed);
        failures.Select(f => f.Path).Distinct().ShouldBe(["note.md"]);
        failures.Select(f => f.ChunkSet).Distinct().Count().ShouldBe(2);
        failures.ShouldAllBe(f => f.Reason.StartsWith("embedding failed:"));
    }

    [Fact]
    public async Task ALaterRunThatSucceedsLeavesTheEarlierRunsRecordInPlace()
    {
        var (harness, embedder) = await StartAsync();
        await using var _ = harness;
        await WriteAsync(harness, "note.md");

        embedder.Down = true;
        var first = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        embedder.Down = false;
        var second = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        (await FailuresAsync(harness, first.Id)).ShouldHaveSingleItem().Path.ShouldBe("note.md");
        (await FailuresAsync(harness, second.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AJobRecordsNoMoreThanItsLimitAndStillCountsEveryFailure()
    {
        var (harness, embedder) = await StartAsync();
        await using var _ = harness;
        for (var i = 0; i < JobFailure.MaxPerJob + 5; i++) await WriteAsync(harness, $"note-{i:000}.md");

        embedder.Down = true;
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.FilesFailed.ShouldBe(JobFailure.MaxPerJob + 5);
        (await FailuresAsync(harness, job.Id)).Count.ShouldBe(JobFailure.MaxPerJob);
    }

    [Fact]
    public async Task DeletingAJobDeletesItsRecord()
    {
        var (harness, embedder) = await StartAsync();
        await using var _ = harness;
        await WriteAsync(harness, "note.md");
        embedder.Down = true;
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        (await FailuresAsync(harness, job.Id)).ShouldNotBeEmpty();

        // As the job history cleanup deletes: in the database, with no rows loaded.
        await using (var db = harness.NewContext())
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        (await FailuresAsync(harness, job.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ADocumentDetachedAfterItFailedLeavesTheRecordAsItLeavesTheCount()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Upload);
        var file = await AttachAsync(harness);
        harness.Embedder = new FailingEmbedder(async _ =>
        {
            await using var other = harness.NewContext();
            (await harness.NewDocumentService(other).DetachAsync(IndexingHarness.CorpusId, file.Id, CancellationToken.None))
                .ShouldBeTrue();
        });

        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.FilesFailed.ShouldBe(0);
        job.FilesSkipped.ShouldBe(1);
        (await FailuresAsync(harness, job.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailureNotYetSavedIsKeptWhenTheJobLosesItsLease()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Upload);
        await AttachAsync(harness);
        harness.Embedder = new FailingEmbedder(async ct =>
        {
            await using (var db = harness.NewContext())
                await db.Corpora.ExecuteUpdateAsync(u => u
                    .SetProperty(c => c.HeldBy, "someone-else")
                    .SetProperty(c => c.HeldUntilUtc, DateTime.UtcNow.AddMinutes(5)), CancellationToken.None);

            // The renewal that finds the lease gone cancels this token. Bounded, so a renewal that never comes
            // fails the test instead of hanging it.
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(10), ct));
        });

        var job = await harness.RunIndexAsync(leases: harness.NewLeases(renew: TimeSpan.FromMilliseconds(50)),
            cancel: TestContext.Current.CancellationToken);

        // Degraded, not failed, would mean the lease was never lost.
        job.State.ShouldBe(JobState.Failed);
        job.FilesFailed.ShouldBe(1);
        (await FailuresAsync(harness, job.Id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ADetachedUploadTakesNoOtherSourcesRecordAtItsPath()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await WriteAsync(harness, "one.txt");
        // An upload source after the folder, holding a document at the folder file's path.
        await using (var db = harness.NewContext())
        {
            db.Sources.Add(new Source { Id = "uploads", CorpusId = IndexingHarness.CorpusId, Kind = SourceKind.Upload });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var file = await AttachAsync(harness);
        var calls = 0;
        harness.Embedder = new FailingEmbedder(async _ =>
        {
            // The folder's file is embedded first, and the upload is detached while it is the one being embedded.
            if (++calls != 2) return;
            await using var other = harness.NewContext();
            (await harness.NewDocumentService(other).DetachAsync(IndexingHarness.CorpusId, file.Id, CancellationToken.None))
                .ShouldBeTrue();
        });

        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.FilesSkipped.ShouldBe(1, "the upload failed and was then dropped");
        job.FilesFailed.ShouldBe(1);
        (await FailuresAsync(harness, job.Id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TwoFailuresThatReadTheSameAreBothReturned()
    {
        var (harness, embedder) = await StartAsync();
        await using var _ = harness;
        await WriteAsync(harness, "note.md");
        embedder.Down = true;
        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        await using var db = harness.NewContext();
        var first = await db.JobFailures.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        // As a second source with a file at the same path records.
        db.JobFailures.Add(new JobFailure { JobId = job.Id, ChunkSet = first.ChunkSet, Path = first.Path, Reason = first.Reason });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var admin = new RequestContext
        {
            Principal = new Principal("k", "admin", new HashSet<string>(StringComparer.Ordinal) { Scopes.Search, Scopes.Admin }),
        };

        var result = await SystemEndpoints.JobFailuresAsync(
            job.Id, admin, new ScopeResolver(db), db, TestContext.Current.CancellationToken);

        ((IValueHttpResult)result).Value.ShouldBeAssignableTo<IReadOnlyList<JobFailureSummary>>()!.Count.ShouldBe(2);
    }

    private static async Task<IndexedFile> AttachAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        var documents = harness.NewDocumentService(db);
        var corpus = await db.Corpora.SingleAsync(TestContext.Current.CancellationToken);
        var blob = await documents.StoreAsync(new MemoryStream("a document"u8.ToArray()), "one.txt",
            ct: TestContext.Current.CancellationToken);
        return await documents.AttachAsync(corpus, blob.Sha256, "one.txt", ct: TestContext.Current.CancellationToken);
    }

    /// <summary>Runs <paramref name="first"/> on the first document it is given, then fails that document.</summary>
    private sealed class FailingEmbedder(Func<CancellationToken, Task> first) : IEmbeddingService
    {
        private readonly IndexingHarness.FixedEmbedder _inner = new();

        public async Task<IReadOnlyList<float[]>> EmbedAsync(EmbeddingTarget target, EmbedPurpose purpose,
            IReadOnlyList<string> inputs, string? source = null, string? title = null, CancellationToken ct = default)
        {
            // A pass checks the model's canary before it writes.
            if (IndexingHarness.IsCanary(inputs)) return await _inner.EmbedAsync(target, purpose, inputs, source, title, ct);

            await first(ct);
            throw new EmbeddingUnavailableException("the embedding service is down");
        }

        public Task<int?> CountTokensAsync(EmbeddingTarget t, string text, CancellationToken ct = default) =>
            _inner.CountTokensAsync(t, text, ct);
        public Task<int> ProbeDimensionsAsync(EmbeddingTarget t, CancellationToken ct = default) =>
            _inner.ProbeDimensionsAsync(t, ct);
        public int KnownDimensions(EmbeddingTarget t) => _inner.KnownDimensions(t);
    }

    /// <summary>Refuses when told the service is down.</summary>
    private sealed class SwitchableEmbedder : IEmbeddingService
    {
        private readonly IndexingHarness.FixedEmbedder _inner = new();

        public bool Down { get; set; }

        public Task<IReadOnlyList<float[]>> EmbedAsync(EmbeddingTarget target, EmbedPurpose purpose,
            IReadOnlyList<string> inputs, string? source = null, string? title = null, CancellationToken ct = default) =>
            Down ? throw new EmbeddingUnavailableException("the embedding service is down")
                 : _inner.EmbedAsync(target, purpose, inputs, source, title, ct);

        public Task<int?> CountTokensAsync(EmbeddingTarget t, string text, CancellationToken ct = default) =>
            _inner.CountTokensAsync(t, text, ct);
        public Task<int> ProbeDimensionsAsync(EmbeddingTarget t, CancellationToken ct = default) =>
            _inner.ProbeDimensionsAsync(t, ct);
        public int KnownDimensions(EmbeddingTarget t) => _inner.KnownDimensions(t);
    }
}
