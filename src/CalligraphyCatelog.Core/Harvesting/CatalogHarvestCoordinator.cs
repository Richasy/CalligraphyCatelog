// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core.Query;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Orchestrates fault-isolated harvesting across all <see cref="ICalligraphyHarvester"/> providers,
/// commits updates transactionally to SQLite, and atomically swaps the lock-free <see cref="CatalogSnapshot"/>.
/// </summary>
public sealed class CatalogHarvestCoordinator : IDisposable
{
    private readonly ICatalogStore _store;
    private readonly InMemoryCatalogEngine _engine;
    private readonly ICalligraphyHarvester[] _harvesters;
    private readonly IUpstreamImageVerifier _verifier;
    private readonly CatalogOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CatalogHarvestCoordinator> _logger;
    private readonly SemaphoreSlim _harvestGate = new(1, 1);

    private IReadOnlyList<HarvesterHealthInfo> _harvesterStatuses = [];
    private long _lastHarvestedUtcTicks = long.MinValue;
    private long _nextScheduledUtcTicks = long.MinValue;
    private bool _disposed;

    public CatalogHarvestCoordinator(
        ICatalogStore store,
        InMemoryCatalogEngine engine,
        IEnumerable<ICalligraphyHarvester> harvesters,
        IUpstreamImageVerifier verifier,
        IOptions<CatalogOptions> options,
        TimeProvider timeProvider,
        ILogger<CatalogHarvestCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(harvesters);
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _engine = engine;
        _harvesters = harvesters.OrderByDescending(h => h.Priority).ThenBy(h => h.Name, StringComparer.Ordinal).ToArray();
        _verifier = verifier;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public void SetNextScheduledHarvestAt(DateTimeOffset? nextRun)
    {
        Interlocked.Exchange(ref _nextScheduledUtcTicks, nextRun?.UtcTicks ?? long.MinValue);
    }

    /// <summary>
    /// Initializes SQLite schema and loads any previously persisted valid catalog immediately
    /// so read endpoints can serve requests without waiting for network harvesting.
    /// </summary>
    public async Task InitializeFromStoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var activeWorks = await _store.LoadActiveWorksAsync(cancellationToken).ConfigureAwait(false);
        var statuses = await _store.LoadHarvesterStatusesAsync(cancellationToken).ConfigureAwait(false);
        var lastHarvested = await _store.GetLastHarvestedAtAsync(cancellationToken).ConfigureAwait(false);

        var snapshotTimestamp = lastHarvested ?? _timeProvider.GetUtcNow();
        var hasPersistedSnapshot = activeWorks.Count > 0 || lastHarvested.HasValue;
        if (hasPersistedSnapshot)
        {
            _engine.Swap(activeWorks, _options.CatalogName, _options.CatalogDescription, snapshotTimestamp);
        }

        Volatile.Write(ref _harvesterStatuses, MergeRegisteredStatuses(statuses));
        Interlocked.Exchange(ref _lastHarvestedUtcTicks, lastHarvested?.UtcTicks ?? long.MinValue);

        _logger.LogInformation(
            "Initialized catalog from SQLite (warmSnapshotReady={Ready}, version={Version}, activeWorks={WorkCount}).",
            hasPersistedSnapshot,
            _engine.Current.SnapshotVersion,
            activeWorks.Count);
    }

    /// <summary>
    /// Executes all registered harvesters with per-provider and per-item fault isolation,
    /// persists transactional results into SQLite, and atomically swaps the in-memory read snapshot.
    /// </summary>
    public async Task<HarvestTriggerResponse> RunHarvestAsync(string triggerReason, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _harvestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var startedAt = _timeProvider.GetUtcNow();
            var totalStopwatch = Stopwatch.StartNew();
            _logger.LogInformation(
                "Starting calligraphy catalog harvest (reason={Reason}, harvesters={Count}).",
                triggerReason,
                _harvesters.Length);

            var context = new HarvesterContext
            {
                HarvestTimestamp = startedAt,
                VerifyUpstream = _options.VerifyUpstreamOnHarvest,
                UserAgent = _options.UserAgent,
                Verifier = _verifier,
            };

            var runs = new List<HarvesterExecutionSummary>(_harvesters.Length);
            var totalHarvested = 0;
            var totalSkipped = 0;

            foreach (var harvester in _harvesters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var summary = await ExecuteSingleHarvesterAsync(harvester, context, cancellationToken).ConfigureAwait(false);
                runs.Add(summary);
                totalHarvested += summary.ItemCount;
                totalSkipped += summary.SkippedCount;
            }

            var completedAt = _timeProvider.GetUtcNow();
            var commit = await _store.CommitHarvestAsync(runs, startedAt, completedAt, cancellationToken).ConfigureAwait(false);

            var degradedCount = runs.Count(r => !r.Succeeded || r.TransientFailureCount > 0);
            var overallStatus = degradedCount == 0
                ? "succeeded"
                : runs.All(r => !r.Succeeded) ? "failed" : "partial";

            // Never promote a completely failed cold-start harvest into a healthy, publicly cacheable empty snapshot.
            CatalogSnapshot currentSnapshot;
            if (overallStatus == "failed" && !_engine.IsReady)
            {
                currentSnapshot = _engine.Current;
            }
            else
            {
                currentSnapshot = _engine.Swap(
                    commit.ActiveWorks,
                    _options.CatalogName,
                    _options.CatalogDescription,
                    completedAt);
                Interlocked.Exchange(ref _lastHarvestedUtcTicks, completedAt.UtcTicks);
            }

            Volatile.Write(ref _harvesterStatuses, MergeRegisteredStatuses(commit.HarvesterStatuses));
            totalStopwatch.Stop();

            _logger.LogInformation(
                "Completed catalog harvest (status={Status}, ready={Ready}, snapshot={Version}, activeWorks={Active}, harvested={Harvested}, skipped={Skipped}, durationMs={DurationMs}).",
                overallStatus,
                _engine.IsReady,
                currentSnapshot.SnapshotVersion,
                currentSnapshot.Entries.Length,
                totalHarvested,
                totalSkipped,
                totalStopwatch.ElapsedMilliseconds);

            return new HarvestTriggerResponse
            {
                Status = overallStatus,
                SnapshotVersion = currentSnapshot.SnapshotVersion,
                TotalWorks = currentSnapshot.Entries.Length,
                HarvestedWorks = totalHarvested,
                SkippedItems = totalSkipped,
                DurationMs = totalStopwatch.ElapsedMilliseconds,
                CompletedAt = completedAt.ToString("O", CultureInfo.InvariantCulture),
            };
        }
        finally
        {
            _harvestGate.Release();
        }
    }

    public CatalogStatusResponse GetStatus()
    {
        var snapshot = _engine.Current;
        var lastTicks = Interlocked.Read(ref _lastHarvestedUtcTicks);
        var nextTicks = Interlocked.Read(ref _nextScheduledUtcTicks);
        DateTimeOffset? lastHarvested = lastTicks == long.MinValue ? null : new DateTimeOffset(lastTicks, TimeSpan.Zero);
        DateTimeOffset? nextScheduled = nextTicks == long.MinValue ? null : new DateTimeOffset(nextTicks, TimeSpan.Zero);
        var statuses = Volatile.Read(ref _harvesterStatuses);

        return new CatalogStatusResponse
        {
            Service = "Richasy.CalligraphyCatelog",
            ProtocolVersion = CopybookCatalogDocument.CurrentCatalogVersion,
            SnapshotVersion = snapshot.SnapshotVersion,
            LastHarvestedAt = lastHarvested?.ToString("O", CultureInfo.InvariantCulture),
            NextScheduledHarvestAt = nextScheduled?.ToString("O", CultureInfo.InvariantCulture),
            TotalWorks = snapshot.Entries.Length,
            L1CharacterWorks = snapshot.L1CharacterCount,
            L0PageWorks = snapshot.L0PageCount,
            DirectDownloadWorks = snapshot.DirectDownloadCount,
            LocalFileMatchWorks = snapshot.LocalFileMatchCount,
            Harvesters = statuses,
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _harvestGate.Dispose();
    }

    private async Task<HarvesterExecutionSummary> ExecuteSingleHarvesterAsync(
        ICalligraphyHarvester harvester,
        HarvesterContext context,
        CancellationToken cancellationToken)
    {
        var attemptedAt = _timeProvider.GetUtcNow();
        var sw = Stopwatch.StartNew();

        try
        {
            var result = await harvester.HarvestAsync(context, cancellationToken).ConfigureAwait(false);
            var validRecords = new List<StoredWorkRecord>(result.Candidates.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var skipped = result.SkippedCount;

            foreach (var candidate in result.Candidates)
            {
                try
                {
                    // Defense-in-depth validation: no harvester can bypass protocol, compliance, coverUrl, or size budgets.
                    RecipeValidator.ValidateRecipe(candidate.Recipe);
                    var validatedCoverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(
                        candidate.CoverUrl,
                        candidate.Recipe.AcquisitionMode,
                        candidate.Recipe.Id);
                    if (!seenIds.Add(candidate.Recipe.Id))
                    {
                        skipped++;
                        _logger.LogWarning(
                            "Harvester '{Harvester}' produced duplicate work id '{WorkId}'; skipping duplicate.",
                            harvester.Name,
                            candidate.Recipe.Id);
                        continue;
                    }

                    var recipeUtf8 = JsonSerializer.SerializeToUtf8Bytes(candidate.Recipe, CatalogJsonContext.Default.CopybookRecipeDocument);
                    RecipeValidator.ValidateSerializedRecipeBudgets(candidate.Recipe, recipeUtf8.Length);
                    var recipeJson = Encoding.UTF8.GetString(recipeUtf8);
                    var contentHash = ComputeSha256Hex(recipeUtf8);

                    validRecords.Add(new StoredWorkRecord
                    {
                        Id = candidate.Recipe.Id,
                        Recipe = candidate.Recipe,
                        RecipeJson = recipeJson,
                        ContentHash = contentHash,
                        SourceProvider = harvester.Name,
                        SourceKey = candidate.SourceKey,
                        Priority = harvester.Priority,
                        EstimatedDownloadBytes = candidate.EstimatedDownloadBytes,
                        CoverUrl = validatedCoverUrl,
                        VerifiedAt = candidate.VerifiedAt,
                        UpdatedAt = attemptedAt,
                    });
                }
                catch (InvalidDataException ex)
                {
                    skipped++;
                    _logger.LogWarning(
                        ex,
                        "Harvester '{Harvester}' candidate '{WorkId}' failed final compliance/recipe validation.",
                        harvester.Name,
                        candidate.Recipe.Id);
                }
            }

            sw.Stop();
            var succeededAt = _timeProvider.GetUtcNow();
            return new HarvesterExecutionSummary
            {
                Name = harvester.Name,
                Description = harvester.Description,
                Priority = harvester.Priority,
                Succeeded = true,
                AttemptedAt = attemptedAt,
                SucceededAt = succeededAt,
                ItemCount = validRecords.Count,
                SkippedCount = skipped,
                TransientFailureCount = result.TransientFailedWorkIds.Count,
                DurationMs = sw.ElapsedMilliseconds,
                ErrorMessage = null,
                Items = validRecords,
                PreservedOnTransientFailureIds = result.TransientFailedWorkIds,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(
                ex,
                "Harvester '{Harvester}' failed; preserving its previously verified SQLite partition.",
                harvester.Name);
            return new HarvesterExecutionSummary
            {
                Name = harvester.Name,
                Description = harvester.Description,
                Priority = harvester.Priority,
                Succeeded = false,
                AttemptedAt = attemptedAt,
                SucceededAt = null,
                ItemCount = 0,
                SkippedCount = 0,
                DurationMs = sw.ElapsedMilliseconds,
                ErrorMessage = SanitizePublicErrorMessage(ex),
                Items = [],
            };
        }
    }

    /// <summary>
    /// Converts harvester exceptions into safe public diagnostic labels without leaking filesystem paths or internal details.
    /// </summary>
    private static string SanitizePublicErrorMessage(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "source_configuration_unavailable",
        HttpRequestException httpEx when httpEx.StatusCode is { } code => $"upstream_http_{(int)code}",
        HttpRequestException => "upstream_request_failed",
        TaskCanceledException or TimeoutException => "upstream_timeout",
        IOException => "upstream_transport_interrupted",
        JsonException or InvalidDataException => "upstream_invalid_payload",
        _ => "harvester_execution_failed",
    };

    private List<HarvesterHealthInfo> MergeRegisteredStatuses(IReadOnlyList<HarvesterHealthInfo> persisted)
    {
        var byName = persisted.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var list = new List<HarvesterHealthInfo>(_harvesters.Length);
        foreach (var harvester in _harvesters)
        {
            if (byName.TryGetValue(harvester.Name, out var existing))
            {
                list.Add(existing);
            }
            else
            {
                list.Add(new HarvesterHealthInfo
                {
                    Name = harvester.Name,
                    Description = harvester.Description,
                    Priority = harvester.Priority,
                    Status = "pending",
                    ItemCount = 0,
                    SkippedCount = 0,
                    LastDurationMs = 0,
                });
            }
        }

        return list;
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> utf8Bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8Bytes, hash);
        return Convert.ToHexStringLower(hash);
    }
}
