// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Richasy.CalligraphyCatelog.Core.Harvesting;
using Richasy.CalligraphyCatelog.Core.Query;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Net;

namespace Richasy.CalligraphyCatelog.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCalligraphyCatalogCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ICatalogStore, SqliteCatalogStore>();
        services.AddSingleton<InMemoryCatalogEngine>();
        services.AddSingleton<IUpstreamImageVerifier, HttpUpstreamImageVerifier>();

        services.AddHttpClient(HarvesterHttpClients.Upstream, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            UseCookies = false,
            AllowAutoRedirect = false,
            MaxResponseDrainSize = 0,
        });

        services.AddSingleton<ICalligraphyHarvester, SeedRecipeHarvester>();
        services.AddSingleton<ICalligraphyHarvester, ClevelandMuseumHarvester>();
        services.AddSingleton<ICalligraphyHarvester, IiifMuseumHarvester>();
        services.AddSingleton<ICalligraphyHarvester, WikimediaCommonsHarvester>();
        services.AddSingleton<CatalogHarvestCoordinator>();
        services.AddHostedService<DailyHarvestBackgroundService>();

        return services;
    }
}
