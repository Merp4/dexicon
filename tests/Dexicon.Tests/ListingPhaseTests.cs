using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>What a job reports between one source and the next, when the counts it has read as complete.</summary>
public sealed class ListingPhaseTests
{
    [Fact]
    public async Task TheDiscoverPhaseIsReportedBeforeEachSourceIsListed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await IndexingHarness.StartAsync("first", "second");
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await File.WriteAllTextAsync(Path.Combine(harness.SourceDirectories[0], "a.md"), "# one", ct);
        await File.WriteAllTextAsync(Path.Combine(harness.SourceDirectories[1], "b.md"), "# two", ct);
        var reports = new Recorder();

        await harness.RunIndexAsync(progress: reports, cancel: ct);

        // The first source is finished and the second is not yet counted.
        reports.Seen.ShouldContain(r => r.Phase == "discover" && r.FilesTotal == 1 && r.FilesDone == 1);
        reports.Seen.Last().FilesTotal.ShouldBe(2);
    }

    /// <summary>Records each report as it is made. <see cref="Progress{T}"/> would post them elsewhere.</summary>
    private sealed class Recorder : IProgress<IndexProgress>
    {
        public List<IndexProgress> Seen { get; } = [];

        public void Report(IndexProgress value) => Seen.Add(value);
    }
}
