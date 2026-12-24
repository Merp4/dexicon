using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Microsoft.Extensions.Hosting;

namespace Dexicon.Infrastructure;

/// <summary>
/// Saturates the sparse vectors of the chunks that were written before the <c>sparse_weighting</c> payload existed,
/// once at start (<see cref="SparseEncoder.EncodeDocument"/>), and marks each with that payload. A chunk written now
/// carries the marker and its saturated values from the start. The retry behaviour is that of
/// <see cref="StartupBackfill"/>, with retries logged at debug level and the last failure as a warning.
///
/// The backfill reads the sparse vector of every unmarked chunk, so a start after the upgrade takes time in
/// proportion to the points in the collections; a start with nothing to do costs one index request and one empty
/// scroll per collection. A search that runs before it finishes scores unmarked chunks from raw counts.
/// </summary>
internal sealed class SparseWeightingBackfillService(IVectorStore vectors, ILogger<SparseWeightingBackfillService> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        StartupBackfill.RunAsync(
            async ct =>
            {
                var selected = await vectors.BackfillSparseWeightingAsync(ct);
                if (selected > 0)
                    log.LogInformation("Set the keyword weighting of {Points} point(s) written before it was recorded", selected);
            },
            (ex, attempt) => log.LogDebug(ex,
                "The keyword vectors of older points were not weighted (attempt {Attempt} of {Attempts}); trying again in {Delay}",
                attempt, StartupBackfill.Attempts, StartupBackfill.RetryDelay),
            ex => log.LogWarning(ex,
                "Could not weight the keyword vectors of older points after {Attempts} attempts; points without the "
                + "{Field} marker keep raw term counts, so they can score higher on the keyword side than marked ones, "
                + "until a later start finishes it", StartupBackfill.Attempts, QdrantVectorStore.SparseWeightingField),
            stoppingToken);
}
