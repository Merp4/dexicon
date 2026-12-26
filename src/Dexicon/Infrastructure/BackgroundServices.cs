using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;

namespace Dexicon.Infrastructure;

/// <summary>The services that work in the background while the app serves.</summary>
internal static class BackgroundServices
{
    /// <summary>
    /// Registers them, except in a build-time tool run (<see cref="Bootstrapper.IsBuildTimeToolRun"/>). The OpenAPI
    /// generator starts the host to read its endpoints, so a registered service starts there too, with no catalogue.
    /// The search log's cleanup logged an error that way and failed the build.
    /// </summary>
    public static IServiceCollection AddBackgroundServices(this IServiceCollection services, bool buildTimeToolRun)
    {
        if (buildTimeToolRun) return services;

        services.AddHostedService<SearchLogWriter>();
        services.AddHostedService<WorkerPool>();
        services.AddHostedService<ScheduledRefreshService>();
        services.AddHostedService<JobHistory>();
        // Reads each chunk set's model canary every few hours (ModelCanary), so a model replaced under a set
        // is reported without waiting for the next pass to find it.
        services.AddHostedService<ModelCanaryService>();
        services.AddHostedService<PathPrefixBackfillService>();
        services.AddHostedService<SparseWeightingBackfillService>();
        return services;
    }
}
