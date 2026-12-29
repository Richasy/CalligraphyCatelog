// Copyright (c) Richasy. All rights reserved.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Storage;

/// <summary>
/// SQLite catalog store configured with WAL journaling, composite facet indexes, FTS5 full-text index,
/// and per-harvester fault-isolated partitioning so a single upstream failure never evicts valid works.
/// </summary>
public sealed class SqliteCatalogStore : ICatalogStore, IDisposable
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly ILogger<SqliteCatalogStore> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SqliteCatalogStore(IOptions<CatalogOptions> options, ILogger<SqliteCatalogStore> logger)
        : this(options.Value.DatabasePath, logger)
    {
    }

    public SqliteCatalogStore(string databasePath, ILogger<SqliteCatalogStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(logger);

        _databasePath = Path.GetFullPath(databasePath);
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 10,
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS harvester_items (
                    source_provider TEXT NOT NULL,
                    work_id TEXT NOT NULL,
                    source_key TEXT NOT NULL,
                    priority INTEGER NOT NULL,
                    content_hash TEXT NOT NULL,
                    estimated_download_bytes INTEGER NULL,
                    cover_url TEXT NULL,
                    recipe_json TEXT NOT NULL,
                    verified_at TEXT NULL,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (source_provider, work_id)
                );

                CREATE INDEX IF NOT EXISTS idx_harvester_items_work_priority
                    ON harvester_items (work_id, priority DESC);

                CREATE TABLE IF NOT EXISTS works (
                    id TEXT NOT NULL PRIMARY KEY,
                    title TEXT NOT NULL,
                    original_title TEXT NULL,
                    author TEXT NULL,
                    dynasty TEXT NULL,
                    script TEXT NULL,
                    medium TEXT NULL,
                    collection TEXT NULL,
                    description TEXT NULL,
                    index_level TEXT NOT NULL,
                    char_count INTEGER NULL,
                    page_count INTEGER NOT NULL,
                    acquisition_mode TEXT NOT NULL,
                    license TEXT NOT NULL,
                    estimated_download_bytes INTEGER NULL,
                    cover_url TEXT NULL,
                    source_provider TEXT NOT NULL,
                    source_key TEXT NOT NULL,
                    priority INTEGER NOT NULL,
                    content_hash TEXT NOT NULL,
                    recipe_json TEXT NOT NULL,
                    verified_at TEXT NULL,
                    updated_at TEXT NOT NULL,
                    is_active INTEGER NOT NULL DEFAULT 1
                );

                CREATE INDEX IF NOT EXISTS idx_works_active_facets
                    ON works (is_active, dynasty, author, script, index_level, license, acquisition_mode);

                CREATE INDEX IF NOT EXISTS idx_works_active_updated
                    ON works (is_active, updated_at DESC, id ASC);

                CREATE INDEX IF NOT EXISTS idx_works_source
                    ON works (source_provider, source_key);

                CREATE VIRTUAL TABLE IF NOT EXISTS works_fts USING fts5(
                    work_id UNINDEXED,
                    title,
                    original_title,
                    author,
                    dynasty,
                    script,
                    collection,
                    description,
                    tokenize = 'unicode61'
                );

                CREATE TABLE IF NOT EXISTS harvester_status (
                    name TEXT NOT NULL PRIMARY KEY,
                    description TEXT NOT NULL,
                    priority INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    last_attempted_at TEXT NULL,
                    last_succeeded_at TEXT NULL,
                    item_count INTEGER NOT NULL DEFAULT 0,
                    skipped_count INTEGER NOT NULL DEFAULT 0,
                    last_duration_ms INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT NULL
                );

                CREATE TABLE IF NOT EXISTS harvest_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    started_at TEXT NOT NULL,
                    completed_at TEXT NOT NULL,
                    status TEXT NOT NULL,
                    total_active_works INTEGER NOT NULL,
                    harvested_items INTEGER NOT NULL,
                    skipped_items INTEGER NOT NULL,
                    failed_harvesters INTEGER NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT 1;";
            var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return Convert.ToInt64(result, CultureInfo.InvariantCulture) == 1L;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            _logger.LogWarning(ex, "SQLite health check failed for '{DatabasePath}'.", _databasePath);
            return false;
        }
    }

    public async Task<IReadOnlyList<StoredWorkRecord>> LoadActiveWorksAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadActiveWorksCoreAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HarvesterHealthInfo>> LoadHarvesterStatusesAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadHarvesterStatusesCoreAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> GetLastHarvestedAtAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT completed_at FROM harvest_runs WHERE status != 'failed' ORDER BY id DESC LIMIT 1;";
        var raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    public async Task<IReadOnlyList<string>> SearchWorkIdsFtsAsync(string query, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
        {
            return [];
        }

        var matchExpression = BuildSafeFtsMatchQuery(query);
        if (string.IsNullOrEmpty(matchExpression))
        {
            return [];
        }

        using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT work_id
            FROM works_fts
            WHERE works_fts MATCH $match
            ORDER BY bm25(works_fts)
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$match", matchExpression);
        cmd.Parameters.AddWithValue("$limit", limit);

        var results = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }

    public async Task<HarvestCommitResult> CommitHarvestAsync(
        IReadOnlyList<HarvesterExecutionSummary> harvesterRuns,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(harvesterRuns);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var totalHarvested = 0;
            var totalSkipped = 0;
            var failedHarvesters = 0;

            foreach (var run in harvesterRuns)
            {
                totalSkipped += run.SkippedCount;
                int effectivePartitionCount;
                if (run.Succeeded)
                {
                    totalHarvested += run.Items.Count;
                    effectivePartitionCount = await SyncHarvesterPartitionIncrementalAsync(
                        connection,
                        transaction,
                        run,
                        cancellationToken).ConfigureAwait(false);
                    if (run.TransientFailureCount > 0)
                    {
                        failedHarvesters++;
                    }
                }
                else
                {
                    failedHarvesters++;
                    effectivePartitionCount = await CountHarvesterPartitionAsync(
                        connection,
                        transaction,
                        run.Name,
                        cancellationToken).ConfigureAwait(false);
                }

                await UpsertHarvesterStatusAsync(
                    connection,
                    transaction,
                    run,
                    effectivePartitionCount,
                    cancellationToken).ConfigureAwait(false);
            }

            var materializedWorks = await MaterializeMergedWorksIncrementalAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

            var runStatus = failedHarvesters == 0
                ? "succeeded"
                : harvesterRuns.All(r => !r.Succeeded) ? "failed" : "partial";

            using (var insertRun = connection.CreateCommand())
            {
                insertRun.Transaction = transaction;
                insertRun.CommandText = """
                    INSERT INTO harvest_runs (
                        started_at, completed_at, status, total_active_works, harvested_items, skipped_items, failed_harvesters
                    ) VALUES (
                        $startedAt, $completedAt, $status, $totalActive, $harvested, $skipped, $failed
                    );
                    """;
                insertRun.Parameters.AddWithValue("$startedAt", startedAt.ToString("O", CultureInfo.InvariantCulture));
                insertRun.Parameters.AddWithValue("$completedAt", completedAt.ToString("O", CultureInfo.InvariantCulture));
                insertRun.Parameters.AddWithValue("$status", runStatus);
                insertRun.Parameters.AddWithValue("$totalActive", materializedWorks.Count);
                insertRun.Parameters.AddWithValue("$harvested", totalHarvested);
                insertRun.Parameters.AddWithValue("$skipped", totalSkipped);
                insertRun.Parameters.AddWithValue("$failed", failedHarvesters);
                await insertRun.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var statuses = await ReadHarvesterStatusesCoreAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return new HarvestCommitResult
            {
                TotalActiveWorks = materializedWorks.Count,
                ActiveWorks = materializedWorks,
                HarvesterStatuses = statuses,
                CommittedAt = completedAt,
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _writeLock.Dispose();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var pragma = connection.CreateCommand();
        pragma.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -16000;
            PRAGMA busy_timeout = 5000;
            """;
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private sealed record ExistingPartitionRow(
        string SourceKey,
        int Priority,
        string ContentHash,
        long? EstimatedDownloadBytes,
        string? CoverUrl,
        string UpdatedAtIso,
        bool IsValid);

    private sealed record ExistingActiveWorkRow(
        string SourceProvider,
        string SourceKey,
        int Priority,
        string ContentHash,
        long? EstimatedDownloadBytes,
        string? CoverUrl,
        string UpdatedAtIso,
        bool IsValid);

    private static async Task<int> CountHarvesterPartitionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string providerName,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COUNT(*) FROM harvester_items WHERE source_provider = $provider;";
        cmd.Parameters.AddWithValue("$provider", providerName);
        var scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Incrementally synchronizes a single harvester's partition:
    /// preserves unchanged rows (keeping original <c>updated_at</c>), preserves rows whose IDs experienced
    /// transient upstream failures, upserts only new/changed items, and deletes only authoritatively removed items.
    /// </summary>
    private static async Task<int> SyncHarvesterPartitionIncrementalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarvesterExecutionSummary run,
        CancellationToken cancellationToken)
    {
        var existing = new Dictionary<string, ExistingPartitionRow>(StringComparer.Ordinal);
        using (var selectExisting = connection.CreateCommand())
        {
            selectExisting.Transaction = transaction;
            selectExisting.CommandText = """
                SELECT work_id, source_key, priority, content_hash, estimated_download_bytes, cover_url, updated_at, recipe_json
                FROM harvester_items
                WHERE source_provider = $provider;
                """;
            selectExisting.Parameters.AddWithValue("$provider", run.Name);

            using var reader = await selectExisting.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var workId = reader.GetString(0);
                var coverUrl = reader.IsDBNull(5) ? null : reader.GetString(5);
                var updatedIso = reader.GetString(6);
                var storedJson = reader.GetString(7);
                var storedHash = reader.GetString(3);
                var isValid = IsPersistedRecipeRowValid(workId, storedJson, storedHash, coverUrl, updatedIso);

                existing[workId] = new ExistingPartitionRow(
                    reader.GetString(1),
                    reader.GetInt32(2),
                    storedHash,
                    reader.IsDBNull(4) ? null : reader.GetInt64(4),
                    coverUrl,
                    updatedIso,
                    isValid);
            }
        }

        var incomingIds = new HashSet<string>(run.Items.Count, StringComparer.Ordinal);
        var toUpsert = new List<StoredWorkRecord>();
        var toTouchVerified = new List<(string WorkId, string? VerifiedAtIso)>();

        foreach (var item in run.Items)
        {
            incomingIds.Add(item.Id);
            if (existing.TryGetValue(item.Id, out var current)
                && current.IsValid
                && string.Equals(current.ContentHash, item.ContentHash, StringComparison.Ordinal)
                && string.Equals(current.SourceKey, item.SourceKey, StringComparison.Ordinal)
                && current.Priority == item.Priority
                && current.EstimatedDownloadBytes == item.EstimatedDownloadBytes
                && string.Equals(current.CoverUrl, item.CoverUrl, StringComparison.Ordinal))
            {
                if (item.VerifiedAt.HasValue)
                {
                    toTouchVerified.Add((item.Id, item.VerifiedAt.Value.ToString("O", CultureInfo.InvariantCulture)));
                }

                continue;
            }

            toUpsert.Add(item);
        }

        var toDelete = new List<string>();
        foreach (var oldWorkId in existing.Keys)
        {
            if (!incomingIds.Contains(oldWorkId) && !run.PreservedOnTransientFailureIds.Contains(oldWorkId))
            {
                toDelete.Add(oldWorkId);
            }
        }

        if (toDelete.Count > 0)
        {
            using var deleteCmd = connection.CreateCommand();
            deleteCmd.Transaction = transaction;
            deleteCmd.CommandText = "DELETE FROM harvester_items WHERE source_provider = $provider AND work_id = $workId;";
            var pProvider = deleteCmd.Parameters.Add("$provider", SqliteType.Text);
            var pWorkId = deleteCmd.Parameters.Add("$workId", SqliteType.Text);
            pProvider.Value = run.Name;

            foreach (var workId in toDelete)
            {
                pWorkId.Value = workId;
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (toTouchVerified.Count > 0)
        {
            using var touchCmd = connection.CreateCommand();
            touchCmd.Transaction = transaction;
            touchCmd.CommandText = """
                UPDATE harvester_items
                SET verified_at = $verifiedAt
                WHERE source_provider = $provider AND work_id = $workId;
                """;
            var pProvider = touchCmd.Parameters.Add("$provider", SqliteType.Text);
            var pWorkId = touchCmd.Parameters.Add("$workId", SqliteType.Text);
            var pVerifiedAt = touchCmd.Parameters.Add("$verifiedAt", SqliteType.Text);
            pProvider.Value = run.Name;

            foreach (var (workId, verifiedIso) in toTouchVerified)
            {
                pWorkId.Value = workId;
                pVerifiedAt.Value = (object?)verifiedIso ?? DBNull.Value;
                await touchCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (toUpsert.Count > 0)
        {
            using var upsertCmd = connection.CreateCommand();
            upsertCmd.Transaction = transaction;
            upsertCmd.CommandText = """
                INSERT INTO harvester_items (
                    source_provider, work_id, source_key, priority, content_hash,
                    estimated_download_bytes, cover_url, recipe_json, verified_at, updated_at
                ) VALUES (
                    $provider, $workId, $sourceKey, $priority, $hash,
                    $bytes, $coverUrl, $recipeJson, $verifiedAt, $updatedAt
                )
                ON CONFLICT(source_provider, work_id) DO UPDATE SET
                    source_key = excluded.source_key,
                    priority = excluded.priority,
                    content_hash = excluded.content_hash,
                    estimated_download_bytes = excluded.estimated_download_bytes,
                    cover_url = excluded.cover_url,
                    recipe_json = excluded.recipe_json,
                    verified_at = excluded.verified_at,
                    updated_at = excluded.updated_at;
                """;

            var pProvider = upsertCmd.Parameters.Add("$provider", SqliteType.Text);
            var pWorkId = upsertCmd.Parameters.Add("$workId", SqliteType.Text);
            var pSourceKey = upsertCmd.Parameters.Add("$sourceKey", SqliteType.Text);
            var pPriority = upsertCmd.Parameters.Add("$priority", SqliteType.Integer);
            var pHash = upsertCmd.Parameters.Add("$hash", SqliteType.Text);
            var pBytes = upsertCmd.Parameters.Add("$bytes", SqliteType.Integer);
            var pCoverUrl = upsertCmd.Parameters.Add("$coverUrl", SqliteType.Text);
            var pRecipeJson = upsertCmd.Parameters.Add("$recipeJson", SqliteType.Text);
            var pVerifiedAt = upsertCmd.Parameters.Add("$verifiedAt", SqliteType.Text);
            var pUpdatedAt = upsertCmd.Parameters.Add("$updatedAt", SqliteType.Text);
            pProvider.Value = run.Name;

            foreach (var item in toUpsert)
            {
                pWorkId.Value = item.Id;
                pSourceKey.Value = item.SourceKey;
                pPriority.Value = item.Priority;
                pHash.Value = item.ContentHash;
                pBytes.Value = item.EstimatedDownloadBytes.HasValue ? item.EstimatedDownloadBytes.Value : DBNull.Value;
                pCoverUrl.Value = (object?)item.CoverUrl ?? DBNull.Value;
                pRecipeJson.Value = item.RecipeJson;
                pVerifiedAt.Value = item.VerifiedAt.HasValue
                    ? item.VerifiedAt.Value.ToString("O", CultureInfo.InvariantCulture)
                    : DBNull.Value;
                pUpdatedAt.Value = item.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);

                await upsertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return await CountHarvesterPartitionAsync(connection, transaction, run.Name, cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertHarvesterStatusAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarvesterExecutionSummary run,
        int effectivePartitionCount,
        CancellationToken cancellationToken)
    {
        var isHealthy = run.Succeeded && run.TransientFailureCount == 0;
        var status = isHealthy ? "healthy" : "degraded";
        var errorMessage = run.ErrorMessage;
        if (string.IsNullOrWhiteSpace(errorMessage) && run.TransientFailureCount > 0)
        {
            errorMessage = $"{run.TransientFailureCount} item(s) experienced transient upstream errors; previously verified records preserved.";
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO harvester_status (
                name, description, priority, status, last_attempted_at, last_succeeded_at,
                item_count, skipped_count, last_duration_ms, last_error
            ) VALUES (
                $name, $description, $priority, $status, $attemptedAt, $succeededAt,
                $itemCount, $skippedCount, $durationMs, $error
            )
            ON CONFLICT(name) DO UPDATE SET
                description = excluded.description,
                priority = excluded.priority,
                status = excluded.status,
                last_attempted_at = excluded.last_attempted_at,
                last_succeeded_at = CASE
                    WHEN excluded.last_succeeded_at IS NOT NULL THEN excluded.last_succeeded_at
                    ELSE harvester_status.last_succeeded_at
                END,
                item_count = excluded.item_count,
                skipped_count = excluded.skipped_count,
                last_duration_ms = excluded.last_duration_ms,
                last_error = excluded.last_error;
            """;

        cmd.Parameters.AddWithValue("$name", run.Name);
        cmd.Parameters.AddWithValue("$description", run.Description);
        cmd.Parameters.AddWithValue("$priority", run.Priority);
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$attemptedAt", run.AttemptedAt.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$succeededAt", isHealthy && run.SucceededAt.HasValue
            ? run.SucceededAt.Value.ToString("O", CultureInfo.InvariantCulture)
            : DBNull.Value);
        cmd.Parameters.AddWithValue("$itemCount", effectivePartitionCount);
        cmd.Parameters.AddWithValue("$skippedCount", run.SkippedCount);
        cmd.Parameters.AddWithValue("$durationMs", run.DurationMs);
        cmd.Parameters.AddWithValue("$error", (object?)errorMessage ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<StoredWorkRecord>> MaterializeMergedWorksIncrementalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        // Select highest-priority VALID record per work_id (automatically falls back if a corrupted persisted row exists).
        var winners = new List<StoredWorkRecord>();
        var seenWinnerIds = new HashSet<string>(StringComparer.Ordinal);
        using (var selectCmd = connection.CreateCommand())
        {
            selectCmd.Transaction = transaction;
            selectCmd.CommandText = """
                SELECT
                    work_id, source_provider, source_key, priority, content_hash,
                    estimated_download_bytes, cover_url, recipe_json, verified_at, updated_at
                FROM harvester_items
                ORDER BY work_id ASC, priority DESC, updated_at DESC, source_provider ASC;
                """;

            using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = DeserializeAndValidateWorkRecord(reader);
                if (record is not null && seenWinnerIds.Add(record.Id))
                {
                    winners.Add(record);
                }
            }
        }

        // Load existing active works metadata for incremental diffing (validate persisted rows so corrupted rows self-heal).
        var existingActive = new Dictionary<string, ExistingActiveWorkRow>(StringComparer.Ordinal);
        using (var selectActive = connection.CreateCommand())
        {
            selectActive.Transaction = transaction;
            selectActive.CommandText = """
                SELECT id, source_provider, source_key, priority, content_hash, estimated_download_bytes, cover_url, updated_at, recipe_json
                FROM works
                WHERE is_active = 1;
                """;

            using var reader = await selectActive.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var storedHash = reader.GetString(4);
                var coverUrl = reader.IsDBNull(6) ? null : reader.GetString(6);
                var updatedIso = reader.GetString(7);
                var storedJson = reader.GetString(8);
                var isValid = IsPersistedRecipeRowValid(id, storedJson, storedHash, coverUrl, updatedIso);

                existingActive[id] = new ExistingActiveWorkRow(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    storedHash,
                    reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    coverUrl,
                    updatedIso,
                    isValid);
            }
        }

        var toDeactivate = new List<string>();
        foreach (var existingId in existingActive.Keys)
        {
            if (!seenWinnerIds.Contains(existingId))
            {
                toDeactivate.Add(existingId);
            }
        }

        var toUpsert = new List<StoredWorkRecord>();
        var toTouchVerified = new List<(string Id, string? VerifiedAtIso)>();
        for (var i = 0; i < winners.Count; i++)
        {
            var item = winners[i];
            if (existingActive.TryGetValue(item.Id, out var prev)
                && prev.IsValid
                && string.Equals(prev.ContentHash, item.ContentHash, StringComparison.Ordinal)
                && string.Equals(prev.SourceProvider, item.SourceProvider, StringComparison.Ordinal)
                && string.Equals(prev.SourceKey, item.SourceKey, StringComparison.Ordinal)
                && prev.Priority == item.Priority
                && prev.EstimatedDownloadBytes == item.EstimatedDownloadBytes
                && string.Equals(prev.CoverUrl, item.CoverUrl, StringComparison.Ordinal))
            {
                // Unchanged active work: preserve original updated_at and skip FTS rebuild.
                if (DateTimeOffset.TryParse(prev.UpdatedAtIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var prevUpdated)
                    && prevUpdated != item.UpdatedAt)
                {
                    winners[i] = new StoredWorkRecord
                    {
                        Id = item.Id,
                        Recipe = item.Recipe,
                        RecipeJson = item.RecipeJson,
                        ContentHash = item.ContentHash,
                        SourceProvider = item.SourceProvider,
                        SourceKey = item.SourceKey,
                        Priority = item.Priority,
                        EstimatedDownloadBytes = item.EstimatedDownloadBytes,
                        CoverUrl = item.CoverUrl,
                        VerifiedAt = item.VerifiedAt,
                        UpdatedAt = prevUpdated,
                    };
                }

                if (item.VerifiedAt.HasValue)
                {
                    toTouchVerified.Add((item.Id, item.VerifiedAt.Value.ToString("O", CultureInfo.InvariantCulture)));
                }

                continue;
            }

            toUpsert.Add(item);
        }

        // Deactivate removed works and delete their FTS rows only.
        if (toDeactivate.Count > 0)
        {
            using var deactivateCmd = connection.CreateCommand();
            deactivateCmd.Transaction = transaction;
            deactivateCmd.CommandText = "UPDATE works SET is_active = 0 WHERE id = $id;";
            var pDeactivateId = deactivateCmd.Parameters.Add("$id", SqliteType.Text);

            using var deleteFtsCmd = connection.CreateCommand();
            deleteFtsCmd.Transaction = transaction;
            deleteFtsCmd.CommandText = "DELETE FROM works_fts WHERE work_id = $id;";
            var pDeleteFtsId = deleteFtsCmd.Parameters.Add("$id", SqliteType.Text);

            foreach (var removedId in toDeactivate)
            {
                pDeactivateId.Value = removedId;
                await deactivateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                pDeleteFtsId.Value = removedId;
                await deleteFtsCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (toTouchVerified.Count > 0)
        {
            using var touchCmd = connection.CreateCommand();
            touchCmd.Transaction = transaction;
            touchCmd.CommandText = "UPDATE works SET verified_at = $verifiedAt WHERE id = $id;";
            var pId = touchCmd.Parameters.Add("$id", SqliteType.Text);
            var pVerifiedAt = touchCmd.Parameters.Add("$verifiedAt", SqliteType.Text);

            foreach (var (id, verifiedIso) in toTouchVerified)
            {
                pId.Value = id;
                pVerifiedAt.Value = (object?)verifiedIso ?? DBNull.Value;
                await touchCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // Differential upsert into works + works_fts only for added or modified entries.
        if (toUpsert.Count > 0)
        {
            using var upsertCmd = connection.CreateCommand();
            upsertCmd.Transaction = transaction;
            upsertCmd.CommandText = """
                INSERT INTO works (
                    id, title, original_title, author, dynasty, script, medium, collection, description,
                    index_level, char_count, page_count, acquisition_mode, license,
                    estimated_download_bytes, cover_url, source_provider, source_key, priority,
                    content_hash, recipe_json, verified_at, updated_at, is_active
                ) VALUES (
                    $id, $title, $originalTitle, $author, $dynasty, $script, $medium, $collection, $description,
                    $indexLevel, $charCount, $pageCount, $acquisitionMode, $license,
                    $bytes, $coverUrl, $provider, $sourceKey, $priority,
                    $hash, $recipeJson, $verifiedAt, $updatedAt, 1
                )
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    original_title = excluded.original_title,
                    author = excluded.author,
                    dynasty = excluded.dynasty,
                    script = excluded.script,
                    medium = excluded.medium,
                    collection = excluded.collection,
                    description = excluded.description,
                    index_level = excluded.index_level,
                    char_count = excluded.char_count,
                    page_count = excluded.page_count,
                    acquisition_mode = excluded.acquisition_mode,
                    license = excluded.license,
                    estimated_download_bytes = excluded.estimated_download_bytes,
                    cover_url = excluded.cover_url,
                    source_provider = excluded.source_provider,
                    source_key = excluded.source_key,
                    priority = excluded.priority,
                    content_hash = excluded.content_hash,
                    recipe_json = excluded.recipe_json,
                    verified_at = excluded.verified_at,
                    updated_at = excluded.updated_at,
                    is_active = 1;
                """;

            var pId = upsertCmd.Parameters.Add("$id", SqliteType.Text);
            var pTitle = upsertCmd.Parameters.Add("$title", SqliteType.Text);
            var pOriginalTitle = upsertCmd.Parameters.Add("$originalTitle", SqliteType.Text);
            var pAuthor = upsertCmd.Parameters.Add("$author", SqliteType.Text);
            var pDynasty = upsertCmd.Parameters.Add("$dynasty", SqliteType.Text);
            var pScript = upsertCmd.Parameters.Add("$script", SqliteType.Text);
            var pMedium = upsertCmd.Parameters.Add("$medium", SqliteType.Text);
            var pCollection = upsertCmd.Parameters.Add("$collection", SqliteType.Text);
            var pDescription = upsertCmd.Parameters.Add("$description", SqliteType.Text);
            var pIndexLevel = upsertCmd.Parameters.Add("$indexLevel", SqliteType.Text);
            var pCharCount = upsertCmd.Parameters.Add("$charCount", SqliteType.Integer);
            var pPageCount = upsertCmd.Parameters.Add("$pageCount", SqliteType.Integer);
            var pAcquisitionMode = upsertCmd.Parameters.Add("$acquisitionMode", SqliteType.Text);
            var pLicense = upsertCmd.Parameters.Add("$license", SqliteType.Text);
            var pBytes = upsertCmd.Parameters.Add("$bytes", SqliteType.Integer);
            var pCoverUrl = upsertCmd.Parameters.Add("$coverUrl", SqliteType.Text);
            var pProvider = upsertCmd.Parameters.Add("$provider", SqliteType.Text);
            var pSourceKey = upsertCmd.Parameters.Add("$sourceKey", SqliteType.Text);
            var pPriority = upsertCmd.Parameters.Add("$priority", SqliteType.Integer);
            var pHash = upsertCmd.Parameters.Add("$hash", SqliteType.Text);
            var pRecipeJson = upsertCmd.Parameters.Add("$recipeJson", SqliteType.Text);
            var pVerifiedAt = upsertCmd.Parameters.Add("$verifiedAt", SqliteType.Text);
            var pUpdatedAt = upsertCmd.Parameters.Add("$updatedAt", SqliteType.Text);

            using var deleteFts = connection.CreateCommand();
            deleteFts.Transaction = transaction;
            deleteFts.CommandText = "DELETE FROM works_fts WHERE work_id = $workId;";
            var pDelFtsWorkId = deleteFts.Parameters.Add("$workId", SqliteType.Text);

            using var insertFts = connection.CreateCommand();
            insertFts.Transaction = transaction;
            insertFts.CommandText = """
                INSERT INTO works_fts (
                    work_id, title, original_title, author, dynasty, script, collection, description
                ) VALUES (
                    $workId, $title, $originalTitle, $author, $dynasty, $script, $collection, $description
                );
                """;
            var fWorkId = insertFts.Parameters.Add("$workId", SqliteType.Text);
            var fTitle = insertFts.Parameters.Add("$title", SqliteType.Text);
            var fOriginalTitle = insertFts.Parameters.Add("$originalTitle", SqliteType.Text);
            var fAuthor = insertFts.Parameters.Add("$author", SqliteType.Text);
            var fDynasty = insertFts.Parameters.Add("$dynasty", SqliteType.Text);
            var fScript = insertFts.Parameters.Add("$script", SqliteType.Text);
            var fCollection = insertFts.Parameters.Add("$collection", SqliteType.Text);
            var fDescription = insertFts.Parameters.Add("$description", SqliteType.Text);

            foreach (var item in toUpsert)
            {
                var work = item.Recipe.Manifest.Work;
                var pageCount = item.Recipe.UpstreamAssets.Sum(a => a.PageSegments.Count);
                var charCount = item.Recipe.Manifest.IndexLevel == CallipackIndexLevel.Character
                    ? item.Recipe.Index?.Characters.Count
                    : null;

                pId.Value = item.Id;
                pTitle.Value = work.Title;
                pOriginalTitle.Value = (object?)work.OriginalTitle ?? DBNull.Value;
                pAuthor.Value = (object?)work.Author ?? DBNull.Value;
                pDynasty.Value = (object?)work.Dynasty ?? DBNull.Value;
                pScript.Value = (object?)work.Script ?? DBNull.Value;
                pMedium.Value = (object?)work.Medium ?? DBNull.Value;
                pCollection.Value = (object?)work.Collection ?? DBNull.Value;
                pDescription.Value = (object?)work.Description ?? DBNull.Value;
                pIndexLevel.Value = item.Recipe.Manifest.IndexLevel == CallipackIndexLevel.Character ? "character" : "page";
                pCharCount.Value = charCount.HasValue ? charCount.Value : DBNull.Value;
                pPageCount.Value = pageCount;
                pAcquisitionMode.Value = item.Recipe.AcquisitionMode == CopybookAcquisitionMode.DirectDownload
                    ? "direct-download"
                    : "local-file-match";
                pLicense.Value = item.Recipe.Manifest.Attribution?.License ?? string.Empty;
                pBytes.Value = item.EstimatedDownloadBytes.HasValue ? item.EstimatedDownloadBytes.Value : DBNull.Value;
                pCoverUrl.Value = (object?)item.CoverUrl ?? DBNull.Value;
                pProvider.Value = item.SourceProvider;
                pSourceKey.Value = item.SourceKey;
                pPriority.Value = item.Priority;
                pHash.Value = item.ContentHash;
                pRecipeJson.Value = item.RecipeJson;
                pVerifiedAt.Value = item.VerifiedAt.HasValue
                    ? item.VerifiedAt.Value.ToString("O", CultureInfo.InvariantCulture)
                    : DBNull.Value;
                pUpdatedAt.Value = item.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);

                await upsertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                pDelFtsWorkId.Value = item.Id;
                await deleteFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                fWorkId.Value = item.Id;
                fTitle.Value = SpaceCjkForFts(work.Title);
                fOriginalTitle.Value = SpaceCjkForFts(work.OriginalTitle);
                fAuthor.Value = SpaceCjkForFts(work.Author);
                fDynasty.Value = SpaceCjkForFts(work.Dynasty);
                fScript.Value = SpaceCjkForFts(work.Script);
                fCollection.Value = SpaceCjkForFts(work.Collection);
                fDescription.Value = SpaceCjkForFts(work.Description);
                await insertFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return winners
            .OrderByDescending(w => w.UpdatedAt)
            .ThenBy(w => w.Id, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<IReadOnlyList<StoredWorkRecord>> ReadActiveWorksCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var list = new List<StoredWorkRecord>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT
                id, source_provider, source_key, priority, content_hash,
                estimated_download_bytes, cover_url, recipe_json, verified_at, updated_at
            FROM works
            WHERE is_active = 1
            ORDER BY updated_at DESC, id ASC;
            """;

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var record = DeserializeAndValidateWorkRecord(reader);
            if (record is not null)
            {
                list.Add(record);
            }
        }

        return list;
    }

    private static async Task<IReadOnlyList<HarvesterHealthInfo>> ReadHarvesterStatusesCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var statuses = new List<HarvesterHealthInfo>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT
                name, description, priority, status, last_attempted_at, last_succeeded_at,
                item_count, skipped_count, last_duration_ms, last_error
            FROM harvester_status
            ORDER BY priority DESC, name ASC;
            """;

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            statuses.Add(new HarvesterHealthInfo
            {
                Name = reader.GetString(0),
                Description = reader.GetString(1),
                Priority = reader.GetInt32(2),
                Status = reader.GetString(3),
                LastAttemptedAt = reader.IsDBNull(4) ? null : reader.GetString(4),
                LastSucceededAt = reader.IsDBNull(5) ? null : reader.GetString(5),
                ItemCount = reader.GetInt32(6),
                SkippedCount = reader.GetInt32(7),
                LastDurationMs = reader.GetInt64(8),
                LastError = reader.IsDBNull(9) ? null : reader.GetString(9),
            });
        }

        return statuses;
    }

    private static bool IsPersistedRecipeRowValid(
        string workId,
        string recipeJson,
        string storedContentHash,
        string? rawCoverUrl,
        string updatedAtIso)
    {
        try
        {
            if (!DateTimeOffset.TryParse(updatedAtIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
            {
                return false;
            }

            var utf8Bytes = Encoding.UTF8.GetBytes(recipeJson);
            if (utf8Bytes.Length > RecipeValidator.MaxRecipeUtf8Bytes)
            {
                return false;
            }

            Span<byte> actualHash = stackalloc byte[32];
            System.Security.Cryptography.SHA256.HashData(utf8Bytes, actualHash);
            if (!string.Equals(Convert.ToHexStringLower(actualHash), storedContentHash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var recipe = JsonSerializer.Deserialize(utf8Bytes, CatalogJsonContext.Default.CopybookRecipeDocument);
            if (recipe is null || !string.Equals(recipe.Id, workId, StringComparison.Ordinal))
            {
                return false;
            }

            RecipeValidator.ValidateRecipe(recipe);
            RecipeValidator.ValidateSerializedRecipeBudgets(recipe, utf8Bytes.Length);
            _ = UpstreamCompliancePolicy.ValidateCoverUrl(rawCoverUrl, recipe.AcquisitionMode, workId);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private StoredWorkRecord? DeserializeAndValidateWorkRecord(SqliteDataReader reader)
    {
        string? id = null;
        try
        {
            id = reader.GetString(0);
            var provider = reader.GetString(1);
            var sourceKey = reader.GetString(2);
            var priority = reader.GetInt32(3);
            var contentHash = reader.GetString(4);
            long? bytes = reader.IsDBNull(5) ? null : reader.GetInt64(5);
            var rawCoverUrl = reader.IsDBNull(6) ? null : reader.GetString(6);
            var recipeJson = reader.GetString(7);
            DateTimeOffset? verifiedAt = reader.IsDBNull(8)
                ? null
                : DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var updatedAt = DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

            var recipeUtf8Length = Encoding.UTF8.GetByteCount(recipeJson);
            if (recipeUtf8Length > RecipeValidator.MaxRecipeUtf8Bytes)
            {
                _logger.LogWarning("Skipping persisted work '{WorkId}' because recipe exceeds MaxRecipeUtf8Bytes.", id);
                return null;
            }

            var recipe = JsonSerializer.Deserialize(recipeJson, CatalogJsonContext.Default.CopybookRecipeDocument);
            if (recipe is null)
            {
                _logger.LogWarning("Skipping work '{WorkId}' from SQLite because recipe JSON deserialized to null.", id);
                return null;
            }

            if (!string.Equals(recipe.Id, id, StringComparison.Ordinal))
            {
                _logger.LogWarning("Skipping persisted work '{WorkId}' because recipe.id '{RecipeId}' mismatches row id.", id, recipe.Id);
                return null;
            }

            RecipeValidator.ValidateRecipe(recipe);
            RecipeValidator.ValidateSerializedRecipeBudgets(recipe, recipeUtf8Length);
            var validatedCoverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(rawCoverUrl, recipe.AcquisitionMode, id);

            return new StoredWorkRecord
            {
                Id = id,
                Recipe = recipe,
                RecipeJson = recipeJson,
                ContentHash = contentHash,
                SourceProvider = provider,
                SourceKey = sourceKey,
                Priority = priority,
                EstimatedDownloadBytes = bytes,
                CoverUrl = validatedCoverUrl,
                VerifiedAt = verifiedAt,
                UpdatedAt = updatedAt,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or InvalidCastException or ArgumentException)
        {
            _logger.LogWarning(ex, "Skipping invalid or non-compliant persisted SQLite work row '{WorkId}'.", id ?? "<unknown>");
            return null;
        }
    }

    /// <summary>
    /// Spaces CJK ideographs so SQLite unicode61 FTS5 tokenizes Chinese characters cleanly alongside Latin words.
    /// </summary>
    private static string SpaceCjkForFts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = Query.TextNormalizer.Normalize(text);
        var sb = new StringBuilder(normalized.Length * 2);
        foreach (var ch in normalized)
        {
            if (Query.TextNormalizer.IsCjk(ch))
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }

                sb.Append(ch);
                sb.Append(' ');
            }
            else if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != ' ')
            {
                sb.Append(' ');
            }
        }

        return sb.ToString().Trim();
    }

    private static string BuildSafeFtsMatchQuery(string rawQuery)
    {
        var spaced = SpaceCjkForFts(rawQuery);
        if (string.IsNullOrWhiteSpace(spaced))
        {
            return string.Empty;
        }

        var tokens = spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < tokens.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(" AND ");
            }

            sb.Append('"');
            sb.Append(tokens[i].Replace("\"", string.Empty, StringComparison.Ordinal));
            sb.Append('"');
            if (tokens[i].Length >= 2 && !Query.TextNormalizer.IsCjk(tokens[i][0]))
            {
                sb.Append('*');
            }
        }

        return sb.ToString();
    }
}
