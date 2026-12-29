// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;

namespace Richasy.CalligraphyCatelog.Core.Storage;

/// <summary>
/// Canonical persisted work record materialized from the highest-priority valid harvester.
/// </summary>
public sealed class StoredWorkRecord
{
    public required string Id { get; init; }

    public required CopybookRecipeDocument Recipe { get; init; }

    public required string RecipeJson { get; init; }

    public required string ContentHash { get; init; }

    public required string SourceProvider { get; init; }

    public required string SourceKey { get; init; }

    public int Priority { get; init; }

    public long? EstimatedDownloadBytes { get; init; }

    public string? CoverUrl { get; init; }

    public DateTimeOffset? VerifiedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Outcome of a single harvester execution recorded into SQLite.
/// </summary>
public sealed class HarvesterExecutionSummary
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    public int Priority { get; init; }

    public required bool Succeeded { get; init; }

    public required DateTimeOffset AttemptedAt { get; init; }

    public DateTimeOffset? SucceededAt { get; init; }

    public int ItemCount { get; init; }

    public int SkippedCount { get; init; }

    public int TransientFailureCount { get; init; }

    public long DurationMs { get; init; }

    public string? ErrorMessage { get; init; }

    public required IReadOnlyList<StoredWorkRecord> Items { get; init; }

    /// <summary>
    /// Work IDs that encountered transient upstream failures during this run and MUST retain
    /// their previously verified rows in SQLite rather than being evicted.
    /// </summary>
    public IReadOnlySet<string> PreservedOnTransientFailureIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}

/// <summary>
/// Summary of a committed full harvest cycle.
/// </summary>
public sealed class HarvestCommitResult
{
    public required int TotalActiveWorks { get; init; }

    public required IReadOnlyList<StoredWorkRecord> ActiveWorks { get; init; }

    public required IReadOnlyList<HarvesterHealthInfo> HarvesterStatuses { get; init; }

    public required DateTimeOffset CommittedAt { get; init; }
}
