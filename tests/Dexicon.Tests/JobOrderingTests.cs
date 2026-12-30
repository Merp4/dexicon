using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Tests;

/// <summary>
/// The jobs list is how both the UI and an operator answer "what is happening right
/// now". Ordering it on StartedUtc, with nulls coalesced to MaxValue so queued work
/// floats to the top, appeared correct but was not: a job that failed before it ever
/// started also has a null StartedUtc, so two long-dead failures sat permanently above
/// the job that was actually running.
///
/// It is a quiet bug. Nothing errors; the list is simply wrong, and anything that reads
/// the first entry to find "the current job" gets a stale answer with full confidence.
/// </summary>
public sealed class JobOrderingTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private CatalogDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();

        // Jobs belong to a corpus; without one every insert trips the foreign key.
        _db.Corpora.Add(new Corpus
        {
            Id = "c",
            Name = "c",
            CreatedUtc = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    /// <summary>The production query, as <c>GET /api/jobs</c> runs it.</summary>
    private Task<List<IndexJob>> NewestFirst() =>
        _db.Jobs.OrderByDescending(j => j.QueuedUtc).ThenByDescending(j => j.Id).ToListAsync();

    [Fact]
    public async Task ARunningJobOutranksAnOlderFailureThatNeverStarted()
    {
        var t0 = new DateTime(2026, 9, 16, 17, 0, 0, DateTimeKind.Utc);

        // Queued first, failed on restart without ever starting: StartedUtc stays null.
        Add("old-failure", queued: t0, started: null, state: JobState.Failed,
            error: "Interrupted — Dexicon restarted while this job was running.");
        Add("running-now", queued: t0.AddMinutes(10), started: t0.AddMinutes(10), state: JobState.Running);

        var jobs = await NewestFirst();

        jobs[0].Id.ShouldBe("running-now", "the live job must not sit below a dead one");
        jobs[1].Id.ShouldBe("old-failure");
    }

    [Fact]
    public async Task AFreshlyQueuedJobIsListedFirst()
    {
        // The other half: work that has not started yet is the newest thing and belongs
        // at the top, which was the original and correct intent behind the null handling.
        var t0 = new DateTime(2026, 9, 16, 17, 0, 0, DateTimeKind.Utc);

        Add("finished", queued: t0, started: t0, finished: t0.AddMinutes(1), state: JobState.Succeeded);
        Add("running", queued: t0.AddMinutes(5), started: t0.AddMinutes(5), state: JobState.Running);
        Add("queued", queued: t0.AddMinutes(9), started: null, state: JobState.Queued);

        (await NewestFirst()).Select(j => j.Id).ShouldBe(["queued", "running", "finished"]);
    }

    [Fact]
    public async Task JobsQueuedInTheSameInstantFallBackToUlidOrder()
    {
        // SQLite stores sub-second precision, but two enqueues can still land on one
        // tick. The ULID id is monotonic, so the tie-break is still creation order
        // rather than whatever the database happens to return.
        var t = new DateTime(2026, 9, 16, 17, 0, 0, DateTimeKind.Utc);
        Add("01AAAA", queued: t, started: null, state: JobState.Queued);
        Add("01BBBB", queued: t, started: null, state: JobState.Queued);

        (await NewestFirst()).Select(j => j.Id).ShouldBe(["01BBBB", "01AAAA"]);
    }

    /// <summary>
    /// The `activity=true` listing, through the endpoint's own predicate rather than a
    /// copy of it. A copy agrees until somebody edits one, and nobody edits the test.
    /// </summary>
    private async Task<List<IndexJob>> Listed() =>
        await (await JobHistory.ListedAsync(_db.Jobs, _db, TestContext.Current.CancellationToken))
            .OrderByDescending(j => j.QueuedUtc).ThenByDescending(j => j.Id).ToListAsync(TestContext.Current.CancellationToken);

    /// <summary>
    /// A scheduled refresh over an unchanged tree succeeds having done nothing, one per
    /// corpus per interval. Filtering those out in the CLIENT only filters what was
    /// fetched: on a live instance 48 of the last 200 jobs did real work and not one of
    /// them was in the most recent thirty, so a page of thirty was an hour of silence
    /// over the top of everything worth reading.
    /// </summary>
    [Fact]
    public async Task AQuietRefreshIsLeftOutAndEverythingElseIsKept()
    {
        var t0 = new DateTime(2026, 9, 22, 9, 0, 0, DateTimeKind.Utc);

        Add("quiet", queued: t0, started: t0, finished: t0, state: JobState.Succeeded);
        Add("indexed-something", queued: t0.AddMinutes(1), started: t0.AddMinutes(1),
            state: JobState.Succeeded, filesDone: 8);
        // Nothing indexed, but chunks were written: a re-chunk of unchanged files.
        Add("wrote-chunks", queued: t0.AddMinutes(2), started: t0.AddMinutes(2),
            state: JobState.Succeeded, chunksWritten: 51);
        // The three that look quiet on their counters and are the whole point of looking.
        Add("failed", queued: t0.AddMinutes(3), started: null, state: JobState.Failed,
            error: "Interrupted");
        Add("degraded", queued: t0.AddMinutes(4), started: t0.AddMinutes(4), state: JobState.Degraded,
            error: "maxCommits is 0, which is not a usable limit.");
        Add("running", queued: t0.AddMinutes(5), started: t0.AddMinutes(5), state: JobState.Running);
        Add("queued", queued: t0.AddMinutes(6), started: null, state: JobState.Queued);

        var kept = await Listed();

        kept.Select(j => j.Id).ShouldBe(
            ["queued", "running", "degraded", "failed", "wrote-chunks", "indexed-something"]);
        kept.ShouldNotContain(j => j.Id == "quiet");

        // And the unfiltered list still has all of them, so this is a view rather than a
        // deletion: "Show routine refreshes" has to be able to get back to it.
        (await NewestFirst()).Count.ShouldBe(7);
    }

    [Fact]
    public async Task OnlyTheNewestRunIsListedForFilesThatKeepFailing()
    {
        var t0 = new DateTime(2026, 9, 22, 9, 0, 0, DateTimeKind.Utc);
        Add("failures-before", queued: t0, started: t0, state: JobState.Succeeded, filesFailed: 1);
        Add("failures-newest", queued: t0.AddMinutes(10), started: t0, state: JobState.Succeeded, filesFailed: 1);

        (await Listed()).Select(j => j.Id).ShouldBe(["failures-newest"]);

        // Once a newer run has no failure, there is nothing left to report.
        Add("quiet", queued: t0.AddMinutes(20), started: t0, state: JobState.Succeeded);

        (await Listed()).ShouldBeEmpty();
    }

    [Fact]
    public async Task QueuedUtcIsReadBackAsUtc()
    {
        Add("j", queued: DateTime.UtcNow, started: null, state: JobState.Queued);
        _db.ChangeTracker.Clear();

        (await _db.Jobs.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).QueuedUtc.Kind.ShouldBe(DateTimeKind.Utc);
    }

    private void Add(string id, DateTime queued, DateTime? started, JobState state,
        DateTime? finished = null, string? error = null, int filesDone = 0, int chunksWritten = 0, int filesFailed = 0)
    {
        _db.Jobs.Add(new IndexJob
        {
            Id = id,
            CorpusId = "c",
            Kind = JobKind.Refresh,
            State = state,
            QueuedUtc = queued,
            StartedUtc = started,
            FinishedUtc = finished,
            Error = error,
            FilesDone = filesDone,
            ChunksWritten = chunksWritten,
            FilesFailed = filesFailed,
        });
        _db.SaveChanges();
    }
}
