using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Dexicon.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dexicon.Core.Indexing;

/// <summary>
/// Deletes old job rows that recorded no indexing, at start and then daily.
///
/// A scheduled refresh adds a row per corpus per interval, and on an unchanged corpus the run indexes nothing. A job that
/// succeeded, indexed no file and wrote no chunk is deleted <see cref="QuietDays"/> days after it was queued, whatever
/// started it. The row does not count removed files, so a run that only removed files is deleted too. Every other job is
/// kept, and so is the newest job of each corpus, which <c>index_status</c> reports.
/// </summary>
public sealed class JobHistory(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<JobHistory> logger) : BackgroundService
{
    /// <summary>
    /// The jobs that did work, failed, or have not finished. The cleanup deletes by the negation of this rule and keeps
    /// each corpus's newest job, so a job that <see cref="ListedAsync"/> returns is never deleted while it is listed.
    ///
    /// Not-succeeded comes first: a failed job and a degraded one have the same zero counters as a refresh that found
    /// nothing to do.
    /// </summary>
    public static readonly Expression<Func<IndexJob, bool>> DidSomething =
        j => j.State != JobState.Succeeded || j.FilesDone > 0 || j.ChunksWritten > 0;

    private static readonly Expression<Func<IndexJob, bool>> DidNothing =
        Expression.Lambda<Func<IndexJob, bool>>(Expression.Not(DidSomething.Body), DidSomething.Parameters);

    /// <summary>
    /// What <c>GET /api/jobs?activity=true</c> lists: the jobs that <see cref="DidSomething"/>, and each corpus's newest
    /// job when it has files it could not index. A broken file fails again on every refresh, so listing every such job
    /// would fill the list with copies of one failure.
    /// </summary>
    public static async Task<IQueryable<IndexJob>> ListedAsync(IQueryable<IndexJob> jobs, CatalogDbContext db,
        CancellationToken ct)
    {
        var newest = await NewestPerCorpusAsync(db, ct);
        Expression<Func<IndexJob, bool>> newestWithFailures = j => j.FilesFailed > 0 && newest.Contains(j.Id);

        // One WHERE rather than a UNION, so the database can still stop at the caller's limit.
        var either = Expression.OrElse(DidSomething.Body,
            ReplacingExpressionVisitor.Replace(newestWithFailures.Parameters[0], DidSomething.Parameters[0], newestWithFailures.Body));
        return jobs.Where(Expression.Lambda<Func<IndexJob, bool>>(either, DidSomething.Parameters));
    }

    private static Task<List<string?>> NewestPerCorpusAsync(CatalogDbContext db, CancellationToken ct) =>
        db.Corpora
            .Select(c => c.Jobs.OrderByDescending(j => j.QueuedUtc).ThenByDescending(j => j.Id)
                .Select(j => (string?)j.Id).FirstOrDefault())
            .ToListAsync(ct);

    /// <summary>Days a job that did nothing is kept, counted from when it was queued.</summary>
    internal const int QuietDays = 7;

    /// <summary>
    /// Rows per delete. SQLite has one writer, so each statement is kept short and an index job can write between two.
    /// </summary>
    internal int BatchSize { get; init; } = 1_000;

    [SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", MessageId = "WaitForNextTickAsync", Justification =
        "Prunes, then waits a day on the host's stopping token. A wait cancelled at shutdown loses nothing: the next start "
        + "prunes again.")]
    [SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", MessageId = "PruneAsync", Justification =
        "The next prune runs a day later on the same stopping token; cancelling it skips only that prune.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
            do
            {
                await PruneAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Deletes the jobs past <see cref="QuietDays"/> that did nothing, and returns how many it deleted.</summary>
    [SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", MessageId = "ExecuteDeleteAsync", Justification =
        "Each batch is a complete delete. A cancelled one leaves rows that the next prune deletes.")]
    internal async Task<int> PruneAsync(CancellationToken ct)
    {
        var removed = 0;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-QuietDays);

            // Read once. A correlated test for a newer job in the delete reads a corpus's history again for each row.
            var newest = await NewestPerCorpusAsync(db, ct);

            // Listed once, then deleted by id. A delete that selects its own batch reads the history again for each one.
            var expired = await db.Jobs.Where(DidNothing).Where(j => j.QueuedUtc < cutoff && !newest.Contains(j.Id))
                .Select(j => j.Id).ToListAsync(ct);

            foreach (var batch in expired.Chunk(BatchSize))
                removed += await db.Jobs.Where(j => batch.Contains(j.Id)).ExecuteDeleteAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job history cleanup stopped after deleting {Rows} jobs; it will try again tomorrow", removed);
            return removed;
        }

        if (removed > 0)
            logger.LogInformation("Job history cleanup deleted {Rows} jobs older than {Days} days that indexed nothing",
                removed, QuietDays);
        return removed;
    }
}
