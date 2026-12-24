using Dexicon.Core.Vectors;
using Microsoft.Extensions.Hosting;

namespace Dexicon.Infrastructure;

/// <summary>
/// Gives the chunks that were written before the <c>path_prefixes</c> payload existed their value, once at start,
/// so that a <c>pathPrefix</c> filter means the same for every chunk. Until a chunk has it, the filter matches that
/// chunk by the words of the value, as it always did, and nothing is lost in the meantime.
///
/// Qdrant is often not up yet when the host starts, so a failed attempt waits a minute and tries again
/// (<see cref="StartupBackfill"/>). This service logs the retries at debug level and the last failure as a warning;
/// when Qdrant is up and refuses to create the index, the store also logs a warning on every attempt. A start with
/// nothing to do costs one index request and one empty scroll per collection.
/// </summary>
internal sealed class PathPrefixBackfillService(IVectorStore vectors, ILogger<PathPrefixBackfillService> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        StartupBackfill.RunAsync(
            async ct =>
            {
                var updated = await vectors.BackfillPathPrefixesAsync(ct);
                if (updated > 0)
                    log.LogInformation("Set the path prefixes of {Points} point(s) written before they were stored", updated);
            },
            (ex, attempt) => log.LogDebug(ex,
                "The path prefixes of older points were not set (attempt {Attempt} of {Attempts}); trying again in {Delay}",
                attempt, StartupBackfill.Attempts, StartupBackfill.RetryDelay),
            ex => log.LogWarning(ex,
                "Could not set the path prefixes of older points after {Attempts} attempts; a pathPrefix filter "
                + "matches them by the words of its value until a later start finishes it", StartupBackfill.Attempts),
            stoppingToken);
}
