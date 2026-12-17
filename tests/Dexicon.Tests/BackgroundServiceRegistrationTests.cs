using Dexicon.Core.Search;
using Dexicon.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace Dexicon.Tests;

public class BackgroundServiceRegistrationTests
{
    [Fact]
    public void ABuildTimeToolRunRegistersNoBackgroundService()
    {
        new ServiceCollection().AddBackgroundServices(buildTimeToolRun: true).ShouldBeEmpty();
    }

    [Fact]
    public void AServingRunRegistersEveryBackgroundServiceTheAppDeclares()
    {
        var registered = new ServiceCollection().AddBackgroundServices(buildTimeToolRun: false)
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType!.Name);
        var declared = new[] { typeof(Program).Assembly, typeof(SearchLogWriter).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(IHostedService).IsAssignableFrom(t))
            .Select(t => t.Name)
            .ToList();

        declared.ShouldNotBeEmpty();
        registered.ShouldBe(declared, ignoreOrder: true);
    }
}
