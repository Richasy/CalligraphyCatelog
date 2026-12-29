// Copyright (c) Richasy. All rights reserved.

namespace Richasy.CalligraphyCatelog.Contracts;

/// <summary>
/// Supported catalog query sort fields.
/// </summary>
public enum CatalogSortField
{
    Relevance = 0,
    UpdatedAt = 1,
    Title = 2,
    CharCount = 3,
    Author = 4,
    Dynasty = 5,
}

/// <summary>
/// Sort direction.
/// </summary>
public enum SortDirection
{
    Ascending = 0,
    Descending = 1,
}

/// <summary>
/// Structured read-only query parameters for <c>GET /api/v1/catalog</c> and filtered facets.
/// </summary>
public sealed record CatalogQueryParameters
{
    public const int DefaultPage = 1;
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    public string? Query { get; init; }

    public string? Author { get; init; }

    public string? Dynasty { get; init; }

    public string? Script { get; init; }

    public CallipackIndexLevel? IndexLevel { get; init; }

    public string? License { get; init; }

    public CopybookAcquisitionMode? AcquisitionMode { get; init; }

    public CatalogSortField Sort { get; init; } = CatalogSortField.UpdatedAt;

    public SortDirection Order { get; init; } = SortDirection.Descending;

    public int Page { get; init; } = DefaultPage;

    public int PageSize { get; init; } = DefaultPageSize;

    public bool HasAnyFilter
        => !string.IsNullOrWhiteSpace(Query)
            || !string.IsNullOrWhiteSpace(Author)
            || !string.IsNullOrWhiteSpace(Dynasty)
            || !string.IsNullOrWhiteSpace(Script)
            || IndexLevel.HasValue
            || !string.IsNullOrWhiteSpace(License)
            || AcquisitionMode.HasValue;

    public CatalogQueryParameters Normalize()
    {
        var normalizedQuery = TrimOrNull(Query);
        var normalizedPage = Page < 1 ? DefaultPage : Page;
        var normalizedPageSize = Math.Clamp(PageSize <= 0 ? DefaultPageSize : PageSize, 1, MaxPageSize);

        return new CatalogQueryParameters
        {
            Query = normalizedQuery,
            Author = TrimOrNull(Author),
            Dynasty = TrimOrNull(Dynasty),
            Script = TrimOrNull(Script),
            IndexLevel = IndexLevel,
            License = TrimOrNull(License),
            AcquisitionMode = AcquisitionMode,
            Sort = Sort,
            Order = Order,
            Page = normalizedPage,
            PageSize = normalizedPageSize,
        };
    }

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Enriched work summary returned by <c>GET /api/v1/catalog</c>.
/// </summary>
public sealed class CatalogWorkSummary
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public string? OriginalTitle { get; init; }

    public string? Author { get; init; }

    public string? Dynasty { get; init; }

    public string? Script { get; init; }

    public string? Medium { get; init; }

    public string? Collection { get; init; }

    public string? Description { get; init; }

    public CallipackIndexLevel IndexLevel { get; init; }

    public int? CharCount { get; init; }

    public int PageCount { get; init; }

    public CopybookAcquisitionMode AcquisitionMode { get; init; }

    public required string License { get; init; }

    public required string RecipeUrl { get; init; }

    public long? EstimatedDownloadBytes { get; init; }

    public string? CoverUrl { get; init; }

    public required string SourceProvider { get; init; }

    public required string UpdatedAt { get; init; }
}

/// <summary>
/// Paginated response envelope for <c>GET /api/v1/catalog</c>.
/// </summary>
public sealed class CatalogQueryResponse
{
    public required IReadOnlyList<CatalogWorkSummary> Items { get; init; }

    public int Total { get; init; }

    public int Page { get; init; }

    public int PageSize { get; init; }

    public int TotalPages { get; init; }

    public required string Sort { get; init; }

    public required string Order { get; init; }

    public required string UpdatedAt { get; init; }

    public required string SnapshotVersion { get; init; }
}

/// <summary>
/// Aggregated count bucket for a facet dimension.
/// </summary>
public sealed record FacetBucket(string Value, int Count);

/// <summary>
/// Multi-dimensional facet counts returned by <c>GET /api/v1/facets</c>.
/// </summary>
public sealed class CatalogFacetsResponse
{
    public int TotalWorks { get; init; }

    public required string UpdatedAt { get; init; }

    public required string SnapshotVersion { get; init; }

    public required IReadOnlyList<FacetBucket> Authors { get; init; }

    public required IReadOnlyList<FacetBucket> Dynasties { get; init; }

    public required IReadOnlyList<FacetBucket> Scripts { get; init; }

    public required IReadOnlyList<FacetBucket> IndexLevels { get; init; }

    public required IReadOnlyList<FacetBucket> Licenses { get; init; }

    public required IReadOnlyList<FacetBucket> AcquisitionModes { get; init; }
}

/// <summary>
/// Summary of an upstream asset inside <see cref="WorkDetailResponse"/> (metadata only; never hosts image bytes).
/// </summary>
public sealed class UpstreamAssetSummary
{
    public required string AssetId { get; init; }

    public int RefWidth { get; init; }

    public int RefHeight { get; init; }

    public bool HasSha256 { get; init; }

    public int SegmentCount { get; init; }

    public required IReadOnlyList<CopybookUpstreamSourceKind> SourceKinds { get; init; }
}

/// <summary>
/// Complete single-work metadata and attribution returned by <c>GET /api/v1/works/{id}</c>.
/// </summary>
public sealed class WorkDetailResponse
{
    public required string Id { get; init; }

    public CallipackIndexLevel IndexLevel { get; init; }

    public CopybookAcquisitionMode AcquisitionMode { get; init; }

    public required CallipackWork Work { get; init; }

    public CallipackAttribution? Attribution { get; init; }

    public required string ReadingDirection { get; init; }

    public required CallipackInkProfile InkProfile { get; init; }

    public int PageCount { get; init; }

    public int? CharCount { get; init; }

    public long? EstimatedDownloadBytes { get; init; }

    public string? CoverUrl { get; init; }

    public required string RecipeUrl { get; init; }

    public required string SourceProvider { get; init; }

    public required string UpdatedAt { get; init; }

    public string? VerifiedAt { get; init; }

    public required IReadOnlyList<UpstreamAssetSummary> UpstreamAssets { get; init; }
}

/// <summary>
/// Per-harvester health and latest execution metrics.
/// </summary>
public sealed class HarvesterHealthInfo
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    public int Priority { get; init; }

    public required string Status { get; init; }

    public string? LastAttemptedAt { get; init; }

    public string? LastSucceededAt { get; init; }

    public int ItemCount { get; init; }

    public int SkippedCount { get; init; }

    public long LastDurationMs { get; init; }

    public string? LastError { get; init; }
}

/// <summary>
/// Operational status payload returned by <c>GET /api/v1/status</c>.
/// </summary>
public sealed class CatalogStatusResponse
{
    public required string Service { get; init; }

    public int ProtocolVersion { get; init; } = CopybookCatalogDocument.CurrentCatalogVersion;

    public required string SnapshotVersion { get; init; }

    public string? LastHarvestedAt { get; init; }

    public string? NextScheduledHarvestAt { get; init; }

    public int TotalWorks { get; init; }

    public int L1CharacterWorks { get; init; }

    public int L0PageWorks { get; init; }

    public int DirectDownloadWorks { get; init; }

    public int LocalFileMatchWorks { get; init; }

    public required IReadOnlyList<HarvesterHealthInfo> Harvesters { get; init; }
}

/// <summary>
/// Lightweight health probe response returned by <c>GET /health</c>.
/// </summary>
public sealed class HealthResponse
{
    public required string Status { get; init; }

    public bool SnapshotReady { get; init; }

    public bool DatabaseReady { get; init; }

    public int TotalWorks { get; init; }

    public required string SnapshotVersion { get; init; }

    public required string CheckedAt { get; init; }
}

/// <summary>
/// Summary returned by manual harvest execution in development/admin mode.
/// </summary>
public sealed class HarvestTriggerResponse
{
    public required string Status { get; init; }

    public required string SnapshotVersion { get; init; }

    public int TotalWorks { get; init; }

    public int HarvestedWorks { get; init; }

    public int SkippedItems { get; init; }

    public long DurationMs { get; init; }

    public required string CompletedAt { get; init; }
}

/// <summary>
/// Structured API error response.
/// </summary>
public sealed record ApiErrorResponse(string Code, string Message);
