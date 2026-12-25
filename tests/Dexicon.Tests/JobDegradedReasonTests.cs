using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// A job keeps one error string, and every reason a pass degraded has to be in it. Each
/// source that could not be reached wrote its reason there and the next one replaced it,
/// and an embedding failure at the end of the pass replaced whatever was left.
/// </summary>
public sealed class JobDegradedReasonTests
{
    [Fact]
    public async Task AnUnreachableSourceIsNotHiddenByAnEmbeddingFailure()
    {
        await using var harness = await IndexingHarness.StartAsync("gone", "here");
        await harness.WriteFileAsync("ok.txt", IndexingHarness.Prose("fine"), source: 1);
        await harness.WriteFileAsync("bad.txt", IndexingHarness.Prose("unembeddable"), source: 1);
        Directory.Delete(harness.SourceDirectories[0]);
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        harness.Embedder = new FailsOn("unembeddable");

        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.State.ShouldBe(JobState.Degraded);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("'gone' is not available");
        job.Error.ShouldContain("could not be embedded");

        // The source that needs someone to look at a mount outranks files that are retried
        // on their own next run.
        await using var db = harness.NewContext();
        (await db.Corpora.FirstAsync(cancellationToken: TestContext.Current.CancellationToken)).State.ShouldBe(CorpusState.Unavailable);
    }

    [Fact]
    public async Task TwoUnreachableSourcesAreBothReported()
    {
        await using var harness = await IndexingHarness.StartAsync("first", "second");
        Directory.Delete(harness.SourceDirectories[0]);
        Directory.Delete(harness.SourceDirectories[1]);
        await harness.SeedCorpusAsync(SourceKind.Workspace);

        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("'first' is not available");
        job.Error.ShouldContain("'second' is not available");
    }

    [Fact]
    public async Task AReasonIsReportedOnceHoweverManySetsMetIt()
    {
        // Each chunk set is its own pass over the sources, so the same source is found
        // missing once per set.
        await using var harness = await IndexingHarness.StartAsync("gone");
        Directory.Delete(harness.SourceDirectory);
        await harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);

        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.Error.ShouldNotBeNull();
        job.Error.Split("'gone' is not available").Length.ShouldBe(2);
    }

    [Fact]
    public async Task APassThatFailsAfterAnUnreachableSourceStillReportsIt()
    {
        await using var harness = await IndexingHarness.StartAsync("gone");
        Directory.Delete(harness.SourceDirectory);
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await AddSourceOfUnknownKindAsync(harness);

        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.State.ShouldBe(JobState.Failed);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("'gone' is not available");
        job.Error.ShouldContain("does not know how to index");

        await using var check = harness.NewContext();
        (await check.Corpora.FirstAsync(cancellationToken: TestContext.Current.CancellationToken)).State.ShouldBe(CorpusState.Unavailable);
    }

    [Fact]
    public async Task APassThatFailsAfterAnEmbeddingFailureStillReportsIt()
    {
        // The embedding reason is otherwise only added once the pass completes.
        await using var harness = await IndexingHarness.StartAsync("here");
        await harness.WriteFileAsync("bad.txt", IndexingHarness.Prose("unembeddable"));
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await AddSourceOfUnknownKindAsync(harness);
        harness.Embedder = new FailsOn("unembeddable");

        var job = await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        job.State.ShouldBe(JobState.Failed);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("could not be embedded");
        job.Error.ShouldContain("does not know how to index");
    }

    /// <summary>
    /// A source whose kind the pass does not know, which throws out of the source loop: the
    /// failure the switch in RunAsync refuses to swallow. Sources are taken by id, and this
    /// one's sorts after the harness's.
    /// </summary>
    private static async Task AddSourceOfUnknownKindAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        db.Sources.Add(new Source
        {
            Id = "source-9",
            CorpusId = IndexingHarness.CorpusId,
            Kind = (SourceKind)99,
            RootPath = "other",
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Fails to embed text that holds the marker, and embeds any other.</summary>
    internal sealed class FailsOn(string marker) : IEmbeddingService
    {
        private readonly IndexingHarness.FixedEmbedder _inner = new();

        public Task<IReadOnlyList<float[]>> EmbedAsync(EmbeddingTarget target, EmbedPurpose purpose,
            IReadOnlyList<string> inputs, string? source = null, string? title = null, CancellationToken ct = default) =>
            inputs.Any(i => i.Contains(marker, StringComparison.Ordinal))
                ? throw new EmbeddingUnavailableException($"refused input containing '{marker}'")
                : _inner.EmbedAsync(target, purpose, inputs, source, title, ct);

        public Task<int?> CountTokensAsync(EmbeddingTarget t, string text, CancellationToken ct = default) =>
            _inner.CountTokensAsync(t, text, ct);
        public Task<int> ProbeDimensionsAsync(EmbeddingTarget t, CancellationToken ct = default) =>
            _inner.ProbeDimensionsAsync(t, ct);
        public int KnownDimensions(EmbeddingTarget t) => _inner.KnownDimensions(t);
    }
}
