// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Validated candidate work produced by an <see cref="ICalligraphyHarvester"/>.
/// </summary>
public sealed class HarvestedWorkCandidate
{
    public required CopybookRecipeDocument Recipe { get; init; }

    public required string SourceKey { get; init; }

    public long? EstimatedDownloadBytes { get; init; }

    public string? CoverUrl { get; init; }

    public DateTimeOffset? VerifiedAt { get; init; }
}

/// <summary>
/// Result returned by a single harvester execution.
/// </summary>
public sealed class HarvesterResult
{
    public required IReadOnlyList<HarvestedWorkCandidate> Candidates { get; init; }

    public int SkippedCount { get; init; }

    /// <summary>
    /// Work IDs that could not be verified due to transient upstream/network errors
    /// and should preserve their previously verified records in SQLite.
    /// </summary>
    public IReadOnlySet<string> TransientFailedWorkIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}

/// <summary>
/// Shared context supplied to harvesters during a harvest cycle.
/// </summary>
public sealed class HarvesterContext
{
    public required DateTimeOffset HarvestTimestamp { get; init; }

    public required bool VerifyUpstream { get; init; }

    public required string UserAgent { get; init; }

    public required IUpstreamImageVerifier Verifier { get; init; }
}

/// <summary>
/// Extensible upstream calligraphy metadata harvester contract.
/// Implementations MUST ONLY collect metadata and recipe references and NEVER store or proxy image bytes.
/// </summary>
public interface ICalligraphyHarvester
{
    /// <summary>Stable unique provider name (e.g., <c>seed-recipes</c>, <c>wikimedia-commons</c>, <c>iiif-museums</c>).</summary>
    string Name { get; }

    /// <summary>Human-readable provider description shown in <c>/api/v1/status</c>.</summary>
    string Description { get; }

    /// <summary>Higher priority wins when multiple harvesters produce the same work ID (e.g., curated L1 seed overrides L0).</summary>
    int Priority { get; }

    Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken);
}
