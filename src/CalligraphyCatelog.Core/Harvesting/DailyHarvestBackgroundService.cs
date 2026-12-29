// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Core.Query;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Daily polling scheduler powered by <see cref="PeriodicTimer"/> and <see cref="TimeProvider"/>.
/// Loads persisted SQLite state immediately on startup, then performs atomic daily refreshes.
/// </summary>
public sealed class DailyHarvestBackgroundService : BackgroundService
{
    private readonly CatalogHarvestCoordinator _coordinator;
    private readonly InMemoryCatalogEngine _engine;
    private readonly CatalogOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DailyHarvestBackgroundService> _logger;

    public DailyHarvestBackgroundService(
        CatalogHarvestCoordinator coordinator,
        InMemoryCatalogEngine engine,
        IOptions<CatalogOptions> options,
        TimeProvider timeProvider,
        ILogger<DailyHarvestBackgroundService> logger)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _coordinator = coordinator;
        _engine = engine;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _coordinator.InitializeFromStoreAsync(stoppingToken).ConfigureAwait(false);

        if (_options.EnableStartupHarvest || _engine.Current.Entries.Length == 0)
        {
            await RunProtectedHarvestAsync("startup", stoppingToken).ConfigureAwait(false);
        }

        if (!_options.EnableBackgroundHarvest)
        {
            _coordinator.SetNextScheduledHarvestAt(null);
            return;
        }

        var interval = _options.HarvestInterval <= TimeSpan.Zero
            ? TimeSpan.FromDays(1)
            : _options.HarvestInterval;

        using var timer = new PeriodicTimer(interval, _timeProvider);
        _coordinator.SetNextScheduledHarvestAt(_timeProvider.GetUtcNow().Add(interval));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunProtectedHarvestAsync("scheduled-daily", stoppingToken).ConfigureAwait(false);
                _coordinator.SetNextScheduledHarvestAt(_timeProvider.GetUtcNow().Add(interval));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal graceful shutdown.
        }
        finally
        {
            _coordinator.SetNextScheduledHarvestAt(null);
        }
    }

    private async Task RunProtectedHarvestAsync(string reason, CancellationToken stoppingToken)
    {
        try
        {
            await _coordinator.RunHarvestAsync(reason, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Scheduled catalog harvest '{Reason}' failed; existing immutable snapshot remains live.",
                reason);
        }
    }
}
