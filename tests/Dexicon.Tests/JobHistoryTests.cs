using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dexicon.Tests;

/// <summary>
/// The daily cleanup of refreshes that found nothing to do. It may delete only what the Jobs list hides by default, and
/// never the newest job of a corpus, which <c>index_status</c> reports.
/// </summary>
public sealed class JobHistoryTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    private SqliteConnection _connection = null!;
    private ServiceProvider _provider = null!;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _provider = new ServiceCollection()
            .AddDbContext<CatalogDbContext>(o => o.UseSqlite(_connection))
            .BuildServiceProvider();

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.Corpora.Add(new Corpus { Id = "a", Name = "a", CreatedUtc = Now });
        db.Corpora.Add(new Corpus { Id = "b", Name = "b", CreatedUtc = Now });
        // Has no job at all, so its newest is null and must not stop the cleanup.
        db.Corpora.Add(new Corpus { Id = "empty", Name = "empty", CreatedUtc = Now });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static IndexJob Job(string id, double daysOld, string corpus = "a", JobState state = JobState.Succeeded,
        int filesDone = 0, int chunksWritten = 0) => new()
        {
            Id = id,
            CorpusId = corpus,
            Kind = JobKind.Refresh,
            State = state,
            FilesDone = filesDone,
            ChunksWritten = chunksWritten,
            FilesSkipped = 12,
            QueuedUtc = Now.AddDays(-daysOld),
        };

    private async Task SeedAsync(params IndexJob[] jobs)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        db.Jobs.AddRange(jobs);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<List<string>> LeftAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        return await db.Jobs.OrderBy(j => j.Id).Select(j => j.Id).ToListAsync(TestContext.Current.CancellationToken);
    }

    private Task<int> PruneAsync(int batchSize = 1_000) =>
        new JobHistory(_provider.GetRequiredService<IServiceScopeFactory>(), new FixedClock(Now), NullLogger<JobHistory>.Instance)
        {
            BatchSize = batchSize,
        }.PruneAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task OnlyOldJobsThatDidNothingAreDeleted()
    {
        await SeedAsync(
            Job("quiet-old", 8),
            Job("indexed-old", 60, filesDone: 3),
            Job("wrote-chunks-old", 60, chunksWritten: 5),
            Job("failed-old", 60, state: JobState.Failed),
            Job("degraded-old", 60, state: JobState.Degraded),
            Job("cancelled-old", 60, state: JobState.Cancelled),
            Job("queued-old", 60, state: JobState.Queued),
            Job("running-old", 60, state: JobState.Running),
            Job("quiet-recent", 6),
            Job("newest", 0));

        (await PruneAsync()).ShouldBe(1);

        (await LeftAsync()).ShouldBe([
            "cancelled-old", "degraded-old", "failed-old", "indexed-old", "newest", "queued-old", "quiet-recent",
            "running-old", "wrote-chunks-old",
        ]);
    }

    [Fact]
    public async Task TheNewestJobOfEachCorpusIsKeptHoweverOldItIs()
    {
        await SeedAsync(
            Job("a1", 90), Job("a2", 80),
            // Queued in the same instant: the id decides, as it does for index_status.
            Job("b1", 90, "b"), Job("b2", 70, "b"), Job("b3", 70, "b"));

        (await PruneAsync()).ShouldBe(3);

        (await LeftAsync()).ShouldBe(["a2", "b3"]);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task EveryExpiredJobIsDeletedWhereverTheLastBatchEnds(int expired)
    {
        await SeedAsync([.. Enumerable.Range(0, expired).Select(i => Job($"old-{i}", 30 + i)), Job("newest", 0)]);

        (await PruneAsync(batchSize: 3)).ShouldBe(expired);

        (await LeftAsync()).ShouldBe(["newest"]);
    }

    [Fact]
    public async Task ACatalogueThatCannotBeReadDoesNotStopTheHost()
    {
        var history = new JobHistory(new RefusingScopes(), new FixedClock(Now), NullLogger<JobHistory>.Instance);

        (await history.PruneAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private sealed class RefusingScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("the catalogue is locked");
    }
}
