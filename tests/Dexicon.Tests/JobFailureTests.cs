using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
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
