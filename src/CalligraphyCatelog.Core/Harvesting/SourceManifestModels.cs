// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;
using System.Text.Json.Serialization;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

public sealed class SeedSidecarMetadata
{
    public long? EstimatedDownloadBytes { get; init; }

    public string? CoverUrl { get; init; }
}

public sealed class WikimediaSourceManifest
{
    public int Version { get; init; } = 1;

    public string ApiEndpoint { get; init; } = "https://commons.wikimedia.org/w/api.php";

    public IReadOnlyList<WikimediaSourceEntry> Works { get; init; } = [];
}

public sealed class WikimediaSourceEntry
{
    public required string Id { get; init; }

    /// <summary>Wikimedia Commons file title, e.g. <c>File:唐顏真卿祭姪文稿 卷.png</c>.</summary>
    public required string FileTitle { get; init; }

    public required string Title { get; init; }

    public string? OriginalTitle { get; init; }

    public string? Author { get; init; }

    public string? Dynasty { get; init; }

    public string? Script { get; init; }

    public string? Medium { get; init; }

    public string? Collection { get; init; }

    public string? Language { get; init; } = "zh-Hant";

    public string? Description { get; init; }

    public string ReadingDirection { get; init; } = "vertical-rtl";

    public CallipackInkPolarity Polarity { get; init; } = CallipackInkPolarity.DarkOnLight;

    public bool SuppressRedSeals { get; init; } = true;

    public int CleanThreshold { get; init; } = 38;

    public CopybookCropRect? CropRect { get; init; }

    public int? TargetHeight { get; init; }

    public string? CreditOverride { get; init; }

    public string? ModificationsOverride { get; init; }
}

public sealed class IiifSourceManifest
{
    public int Version { get; init; } = 1;

    public IReadOnlyList<IiifSourceEntry> Works { get; init; } = [];
}

public sealed class IiifSourceEntry
{
    public required string Id { get; init; }

    public required string Institution { get; init; }

    public string? InfoJsonUrl { get; init; }

    public IReadOnlyList<string>? InfoJsonUrls { get; init; }

    public required string Title { get; init; }

    public string? OriginalTitle { get; init; }

    public string? Author { get; init; }

    public string? Dynasty { get; init; }

    public string? Script { get; init; }

    public string? Medium { get; init; }

    public string? Collection { get; init; }

    public string? Language { get; init; } = "zh-Hant";

    public string? Description { get; init; }

    public required string License { get; init; }

    public string? LicenseUrl { get; init; }

    public required string Credit { get; init; }

    public required string SourceUrl { get; init; }

    public string? Modifications { get; init; }

    public string ReadingDirection { get; init; } = "vertical-rtl";

    public CallipackInkPolarity Polarity { get; init; } = CallipackInkPolarity.DarkOnLight;

    public bool SuppressRedSeals { get; init; } = true;

    public int CleanThreshold { get; init; } = 38;

    public CopybookCropRect? CropRect { get; init; }

    public int? TargetHeight { get; init; }

    public bool RequiresUserAgent { get; init; } = true;

    public string? CoverUrl { get; init; }
}

public sealed class WikimediaCategoryRule
{
    public required string Category { get; init; }

    public string? Author { get; init; }

    public string? Dynasty { get; init; }

    public string? DefaultScript { get; init; }

    public string? Collection { get; init; }

    public int Limit { get; init; } = 25;

    public bool IsRubbing { get; init; }
}

internal sealed class WikimediaSourceManifestEnvelope
{
    public int Version { get; init; } = 1;

    public string? ApiEndpoint { get; init; }

    public System.Text.Json.JsonElement? Works { get; init; }

    public System.Text.Json.JsonElement? Categories { get; init; }
}

internal sealed class ClevelandArtworksResponse
{
    public IReadOnlyList<ClevelandArtworkRecord>? Data { get; init; }
}

internal sealed class ClevelandArtworkRecord
{
    public int Id { get; init; }

    public string? Title { get; init; }

    [JsonPropertyName("creation_date")]
    public string? CreationDate { get; init; }

    public string? Technique { get; init; }

    public string? Description { get; init; }

    [JsonPropertyName("wall_description")]
    public string? WallDescription { get; init; }

    public string? Url { get; init; }

    public string? ShareLicenseStatus { get; init; }

    [JsonPropertyName("share_license_status")]
    public string? ShareLicenseStatusSnake { get; init; }

    public IReadOnlyList<ClevelandCreatorRecord>? Creators { get; init; }

    public ClevelandImagesRecord? Images { get; init; }

    [JsonPropertyName("alternate_images")]
    public IReadOnlyList<ClevelandImagesRecord>? AlternateImages { get; init; }
}

internal sealed class ClevelandCreatorRecord
{
    public string? Description { get; init; }
}

internal sealed class ClevelandImagesRecord
{
    public ClevelandImageVariant? Web { get; init; }

    public ClevelandImageVariant? Print { get; init; }
}

internal sealed class ClevelandImageVariant
{
    public string? Url { get; init; }

    public string? Width { get; init; }

    public string? Height { get; init; }

    public string? Filesize { get; init; }
}

internal sealed class IiifSourceManifestEnvelope
{
    public int Version { get; init; } = 1;

    public System.Text.Json.JsonElement? Works { get; init; }
}

internal sealed class WikimediaQueryResponse
{
    public WikimediaErrorRecord? Error { get; init; }

    public WikimediaQuerySection? Query { get; init; }
}

internal sealed class WikimediaErrorRecord
{
    public string? Code { get; init; }

    public string? Info { get; init; }
}

internal sealed class WikimediaQuerySection
{
    public Dictionary<string, WikimediaPageRecord>? Pages { get; init; }
}

internal sealed class WikimediaPageRecord
{
    public string? Title { get; init; }

    public System.Text.Json.JsonElement? Missing { get; init; }

    [JsonPropertyName("imageinfo")]
    public IReadOnlyList<WikimediaImageInfo>? ImageInfo { get; init; }

    public bool IsMissing => Missing is { ValueKind: not System.Text.Json.JsonValueKind.False and not System.Text.Json.JsonValueKind.Null and not System.Text.Json.JsonValueKind.Undefined };
}

internal sealed class WikimediaImageInfo
{
    public string? Url { get; init; }

    [JsonPropertyName("thumburl")]
    public string? ThumbUrl { get; init; }

    [JsonPropertyName("descriptionurl")]
    public string? DescriptionUrl { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public long Size { get; init; }

    public string? Mime { get; init; }

    [JsonPropertyName("extmetadata")]
    public Dictionary<string, WikimediaExtMetadataValue>? ExtMetadata { get; init; }
}

internal sealed class WikimediaExtMetadataValue
{
    public System.Text.Json.JsonElement? Value { get; init; }

    public string? GetStringValue() => Value is { ValueKind: System.Text.Json.JsonValueKind.String } el ? el.GetString() : null;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(SeedSidecarMetadata))]
[JsonSerializable(typeof(WikimediaSourceManifest))]
[JsonSerializable(typeof(WikimediaSourceManifestEnvelope))]
[JsonSerializable(typeof(WikimediaSourceEntry))]
[JsonSerializable(typeof(WikimediaCategoryRule))]
[JsonSerializable(typeof(IiifSourceManifest))]
[JsonSerializable(typeof(IiifSourceManifestEnvelope))]
[JsonSerializable(typeof(IiifSourceEntry))]
[JsonSerializable(typeof(WikimediaQueryResponse))]
[JsonSerializable(typeof(ClevelandArtworksResponse))]
internal sealed partial class SourceManifestJsonContext : JsonSerializerContext;
