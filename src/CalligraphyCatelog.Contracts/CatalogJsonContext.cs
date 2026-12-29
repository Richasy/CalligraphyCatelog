// Copyright (c) Richasy. All rights reserved.

using System.Text.Json.Serialization;

namespace Richasy.CalligraphyCatelog.Contracts;

/// <summary>
/// Source-generated JSON serialization context for all protocol and API DTOs.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(CallipackManifest))]
[JsonSerializable(typeof(CallipackWork))]
[JsonSerializable(typeof(CallipackAttribution))]
[JsonSerializable(typeof(CallipackInkProfile))]
[JsonSerializable(typeof(CallipackPage))]
[JsonSerializable(typeof(CallipackIndex))]
[JsonSerializable(typeof(CallipackCharacter))]
[JsonSerializable(typeof(CopybookCatalogDocument))]
[JsonSerializable(typeof(CopybookCatalogItem))]
[JsonSerializable(typeof(CopybookRecipeDocument))]
[JsonSerializable(typeof(CopybookUpstreamAsset))]
[JsonSerializable(typeof(CopybookUpstreamSource))]
[JsonSerializable(typeof(CopybookCropRect))]
[JsonSerializable(typeof(CopybookPageSegment))]
[JsonSerializable(typeof(IiifImageInfoDocument))]
[JsonSerializable(typeof(CatalogWorkSummary))]
[JsonSerializable(typeof(CatalogQueryResponse))]
[JsonSerializable(typeof(FacetBucket))]
[JsonSerializable(typeof(CatalogFacetsResponse))]
[JsonSerializable(typeof(UpstreamAssetSummary))]
[JsonSerializable(typeof(WorkDetailResponse))]
[JsonSerializable(typeof(HarvesterHealthInfo))]
[JsonSerializable(typeof(CatalogStatusResponse))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(HarvestTriggerResponse))]
[JsonSerializable(typeof(ApiErrorResponse))]
public sealed partial class CatalogJsonContext : JsonSerializerContext;
