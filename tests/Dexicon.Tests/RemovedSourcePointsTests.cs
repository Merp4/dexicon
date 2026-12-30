using Dexicon.Core.Catalog;
using Dexicon.Core.Vectors;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// Points written for a source while it was being removed. No source holds the file, so no comparison of files with
/// points reaches them, and search returned them until the chunk set or the corpus was removed.
/// </summary>
public sealed class RemovedSourcePointsTests
{
    [Fact]
    public async Task APassDeletesThePointsOfARemovedSource()
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await harness.WriteFileAsync("kept.md", "A paragraph that stays in the index.");
        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        var held = harness.Vectors.CountFor("kept.md", sourceId: IndexingHarness.SourceId);
        held.ShouldBeGreaterThan(0);
        harness.Vectors.AddPointOfRemovedSource("kept.md", "source-removed");

        await harness.RunIndexAsync(cancel: TestContext.Current.CancellationToken);

        harness.Vectors.CountFor("kept.md", sourceId: "source-removed").ShouldBe(0);
        harness.Vectors.CountFor("kept.md", sourceId: IndexingHarness.SourceId).ShouldBe(held);
    }

    [Fact]
    public void OnlyPointsThatNameAnotherSourceAreMatched()
    {
        var filter = QdrantVectorStore.OtherSourcesFilter("set-1", ["source-a", "source-b"]);

        filter.Must.ShouldHaveSingleItem().Field.Key.ShouldBe("chunk_set_id");
        filter.MustNot.Count.ShouldBe(2);
        // A point with no source_id is not another source's.
        filter.MustNot[0].IsEmpty.Key.ShouldBe("source_id");
        filter.MustNot[1].Field.Match.Keywords.Strings.ShouldBe(["source-a", "source-b"]);
    }
}
