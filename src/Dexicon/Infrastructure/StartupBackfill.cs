namespace Dexicon.Infrastructure;

/// <summary>
/// The retry loop of the services that rewrite older points once at start (<see cref="PathPrefixBackfillService"/>,
/// <see cref="SparseWeightingBackfillService"/>). Qdrant is often not up yet when the host starts, so a failed attempt
/// waits <see cref="RetryDelay"/> and tries again, up to <see cref="Attempts"/> times. Cancellation ends the loop
/// without a report.
/// </summary>
internal static class StartupBackfill
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    internal const int Attempts = 10;

    /// <param name="attempt">One try at the whole backfill.</param>
    /// <param name="onRetry">Called with the failure and the attempt number, before waiting, for every failure but the last.</param>
    /// <param name="onFailed">Called with the failure of the last attempt.</param>
    /// <param name="stoppingToken">The host's shutdown token.</param>
    internal static async Task RunAsync(Func<CancellationToken, Task> attempt, Action<Exception, int> onRetry,
        Action<Exception> onFailed, CancellationToken stoppingToken)
    {
        for (var number = 1; number <= Attempts; number++)
        {
            try
            {
                await attempt(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (number == Attempts)
                {
                    onFailed(ex);
                    return;
                }

                onRetry(ex, number);

                try
                {
                    await Task.Delay(RetryDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
