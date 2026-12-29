// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;

namespace Richasy.CalligraphyCatelog.Core.Storage;

/// <summary>
/// Persistent catalog store backed by SQLite (WAL + FTS5 + composite indexes).
/// </summary>
public interface ICatalogStore
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task<bool> CheckHealthAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredWorkRecord>> LoadActiveWorksAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<HarvesterHealthInfo>> LoadHarvesterStatusesAsync(CancellationToken cancellationToken);

    Task<DateTimeOffset?> GetLastHarvestedAtAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> SearchWorkIdsFtsAsync(string query, int limit, CancellationToken cancellationToken);

    Task<HarvestCommitResult> CommitHarvestAsync(
        IReadOnlyList<HarvesterExecutionSummary> harvesterRuns,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);
}
