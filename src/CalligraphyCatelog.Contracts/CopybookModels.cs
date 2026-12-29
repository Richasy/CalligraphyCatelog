// Copyright (c) Richasy. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Richasy.CalligraphyCatelog.Contracts;

/// <summary>
/// Capability tier for a calligraphy copybook package (<c>.callipack</c>).
/// </summary>
[JsonConverter(typeof(CallipackIndexLevelJsonConverter))]
public enum CallipackIndexLevel
{
    /// <summary>L0: high-resolution page or scroll slices only, without character coordinates.</summary>
    Page = 0,

    /// <summary>L1: complete reading-order character coordinate index (<c>index.json</c>).</summary>
    Character = 1,
}

/// <summary>
/// Background and ink polarity of the source calligraphy work.
/// </summary>
[JsonConverter(typeof(CallipackInkPolarityJsonConverter))]
public enum CallipackInkPolarity
{
    /// <summary>Dark ink on light paper or silk.</summary>
    DarkOnLight = 0,

    /// <summary>Light characters on dark stone rubbing.</summary>
    LightOnDark = 1,
}

/// <summary>
/// Upstream image acquisition strategy for a catalog entry.
/// </summary>
[JsonConverter(typeof(CopybookAcquisitionModeJsonConverter))]
public enum CopybookAcquisitionMode
{
    /// <summary>Client directly fetches open-licensed imagery from upstream museum or Wikimedia endpoints.</summary>
    DirectDownload = 0,

    /// <summary>Catalog distributes coordinates and dimension fingerprint only; user pairs local scan files.</summary>
    LocalFileMatch = 1,
}

/// <summary>
/// Upstream image endpoint protocol kind.
/// </summary>
[JsonConverter(typeof(CopybookUpstreamSourceKindJsonConverter))]
public enum CopybookUpstreamSourceKind
{
    /// <summary>Direct HTTPS PNG, JPEG, or WebP original image fetch.</summary>
    DirectImage = 0,

    /// <summary>Direct IIIF Image API region endpoint.</summary>
    IiifRegion = 1,

    /// <summary>IIIF Image API v2/v3 <c>info.json</c> endpoint verified and resolved by the client.</summary>
    IiifInfo = 2,
}

/// <summary>
/// <c>manifest.json</c> v1 model aligned with Rodel.Reader <c>.callipack</c> protocol.
/// </summary>
public sealed class CallipackManifest
{
    public const int CurrentFormatVersion = 1;
    public const string ManifestEntryPath = "manifest.json";
    public const string IndexEntryPath = "index.json";

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    public string Id { get; init; } = string.Empty;

    public CallipackIndexLevel IndexLevel { get; init; } = CallipackIndexLevel.Page;

    public CallipackWork Work { get; init; } = new();

    public CallipackAttribution? Attribution { get; init; }

    public string ReadingDirection { get; init; } = "vertical-rtl";

    public CallipackInkProfile InkProfile { get; init; } = new();

    public string Cover { get; init; } = "cover.jpg";

    public IReadOnlyList<CallipackPage>? Pages { get; init; }
}

/// <summary>
/// Bibliographic metadata for a calligraphy work.
/// </summary>
public sealed class CallipackWork
{
    public string Title { get; init; } = string.Empty;

    public string? OriginalTitle { get; init; }

    public string? Author { get; init; }

    public string? Dynasty { get; init; }

    public string? Script { get; init; }

    public string? Medium { get; init; }

    public string? Collection { get; init; }

    public string? Language { get; init; }

    public string? Description { get; init; }
}

/// <summary>
/// Open-license attribution metadata for an upstream work.
/// </summary>
public sealed class CallipackAttribution
{
    public string License { get; init; } = string.Empty;

    public string? LicenseUrl { get; init; }

    public string? Credit { get; init; }

    public string? SourceUrl { get; init; }

    public string? Modifications { get; init; }
}

/// <summary>
/// Ink cleaning and rubbing inversion profile.
/// </summary>
public sealed class CallipackInkProfile
{
    public CallipackInkPolarity Polarity { get; init; } = CallipackInkPolarity.DarkOnLight;

    public bool SuppressRedSeals { get; init; }

    public int CleanThreshold { get; init; } = 38;
}

/// <summary>
/// Single page or segmented scroll slice inside a <c>.callipack</c> archive.
/// </summary>
public sealed class CallipackPage
{
    public string Id { get; init; } = string.Empty;

    public string Path { get; init; } = string.Empty;

    public int Width { get; init; }

    public int Height { get; init; }
}

/// <summary>
/// L1 <c>index.json</c> v1 character coordinate index.
/// </summary>
public sealed class CallipackIndex
{
    public const int CurrentIndexVersion = 1;

    public int IndexVersion { get; init; } = CurrentIndexVersion;

    public IReadOnlyList<CallipackCharacter> Characters { get; init; } = [];
}

/// <summary>
/// Indexed character bounding box and objective geometric metrics.
/// </summary>
public sealed class CallipackCharacter
{
    public string Id { get; init; } = string.Empty;

    public int Idx { get; init; }

    [JsonPropertyName("char")]
    public string Glyph { get; init; } = string.Empty;

    public int Col { get; init; }

    public string PageId { get; init; } = string.Empty;

    public int X { get; init; }

    public int Y { get; init; }

    public int W { get; init; }

    public int H { get; init; }

    public int ColLx { get; init; }

    public int ColRx { get; init; }

    public double Cx { get; init; } = 0.5;

    public double Cy { get; init; } = 0.5;

    public double Aspect { get; init; }

    public double Tilt { get; init; }
}

/// <summary>
/// Static-compatible <c>catalog.json</c> v1 document consumed directly by Rodel.Reader.
/// </summary>
public sealed class CopybookCatalogDocument
{
    public const int CurrentCatalogVersion = 1;

    public int CatalogVersion { get; init; } = CurrentCatalogVersion;

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    public string? UpdatedAt { get; init; }

    public IReadOnlyList<CopybookCatalogItem> Items { get; init; } = [];
}

/// <summary>
/// Catalog summary entry in <c>catalog.json</c> v1.
/// </summary>
public sealed class CopybookCatalogItem
{
    public string Id { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string? Author { get; init; }

    public string? Dynasty { get; init; }

    public string? Script { get; init; }

    public CallipackIndexLevel IndexLevel { get; init; } = CallipackIndexLevel.Page;

    public int? CharCount { get; init; }

    public CopybookAcquisitionMode AcquisitionMode { get; init; } = CopybookAcquisitionMode.DirectDownload;

    public string License { get; init; } = string.Empty;

    public string RecipeUrl { get; init; } = string.Empty;

    public long? EstimatedDownloadBytes { get; init; }

    public string? CoverUrl { get; init; }

    public string? Collection { get; init; }

    public string? Description { get; init; }
}

/// <summary>
/// <c>recipe.json</c> v1 document aligned with Rodel.Reader client assembler.
/// </summary>
public sealed class CopybookRecipeDocument
{
    public const int CurrentRecipeVersion = 1;

    public int RecipeVersion { get; init; } = CurrentRecipeVersion;

    public string Id { get; init; } = string.Empty;

    public CopybookAcquisitionMode AcquisitionMode { get; init; } = CopybookAcquisitionMode.DirectDownload;

    public CallipackManifest Manifest { get; init; } = new();

    public IReadOnlyList<CopybookUpstreamAsset> UpstreamAssets { get; init; } = [];

    public CallipackIndex? Index { get; init; }
}

/// <summary>
/// Upstream asset reference dimensions, source priority list, crop/scale, and page slice rectangles.
/// </summary>
public sealed class CopybookUpstreamAsset
{
    public string AssetId { get; init; } = string.Empty;

    public int RefWidth { get; init; }

    public int RefHeight { get; init; }

    public string? Sha256 { get; init; }

    public IReadOnlyList<CopybookUpstreamSource> Sources { get; init; } = [];

    public CopybookCropRect? CropRect { get; init; }

    public int? TargetHeight { get; init; }

    public IReadOnlyList<CopybookPageSegment> PageSegments { get; init; } = [];
}

/// <summary>
/// Upstream image endpoint candidate.
/// </summary>
public sealed class CopybookUpstreamSource
{
    public CopybookUpstreamSourceKind Kind { get; init; } = CopybookUpstreamSourceKind.DirectImage;

    public string Url { get; init; } = string.Empty;

    public bool RequiresUserAgent { get; init; }
}

/// <summary>
/// Crop rectangle in original reference pixel coordinates.
/// </summary>
public sealed class CopybookCropRect
{
    public int X { get; init; }

    public int Y { get; init; }

    public int W { get; init; }

    public int H { get; init; }
}

/// <summary>
/// Output page slice rectangle in scaled pixel coordinates.
/// </summary>
public sealed class CopybookPageSegment
{
    public string Id { get; init; } = string.Empty;

    public int X { get; init; }

    public int Y { get; init; }

    public int W { get; init; }

    public int H { get; init; }
}

/// <summary>
/// IIIF Image API v2/v3 <c>info.json</c> response subset used during harvest verification.
/// </summary>
public sealed class IiifImageInfoDocument
{
    [JsonPropertyName("@context")]
    public JsonElement? Context { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("@id")]
    public string? LegacyId { get; init; }

    public string? Type { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }
}

public sealed class CallipackIndexLevelJsonConverter : JsonConverter<CallipackIndexLevel>
{
    public override CallipackIndexLevel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected string for indexLevel.");
        }

        return reader.GetString() switch
        {
            "page" => CallipackIndexLevel.Page,
            "character" => CallipackIndexLevel.Character,
            var value => throw new JsonException($"Unsupported callipack indexLevel '{value}'."),
        };
    }

    public override void Write(Utf8JsonWriter writer, CallipackIndexLevel value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            CallipackIndexLevel.Page => "page",
            CallipackIndexLevel.Character => "character",
            _ => throw new JsonException($"Unsupported callipack indexLevel '{value}'."),
        });
    }
}

public sealed class CallipackInkPolarityJsonConverter : JsonConverter<CallipackInkPolarity>
{
    public override CallipackInkPolarity Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected string for inkProfile.polarity.");
        }

        return reader.GetString() switch
        {
            "dark-on-light" => CallipackInkPolarity.DarkOnLight,
            "light-on-dark" => CallipackInkPolarity.LightOnDark,
            var value => throw new JsonException($"Unsupported callipack ink polarity '{value}'."),
        };
    }

    public override void Write(Utf8JsonWriter writer, CallipackInkPolarity value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            CallipackInkPolarity.DarkOnLight => "dark-on-light",
            CallipackInkPolarity.LightOnDark => "light-on-dark",
            _ => throw new JsonException($"Unsupported callipack ink polarity '{value}'."),
        });
    }
}

public sealed class CopybookAcquisitionModeJsonConverter : JsonConverter<CopybookAcquisitionMode>
{
    public override CopybookAcquisitionMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected string for acquisitionMode.");
        }

        return reader.GetString() switch
        {
            "direct-download" => CopybookAcquisitionMode.DirectDownload,
            "local-file-match" => CopybookAcquisitionMode.LocalFileMatch,
            var value => throw new JsonException($"Unsupported copybook acquisitionMode '{value}'."),
        };
    }

    public override void Write(Utf8JsonWriter writer, CopybookAcquisitionMode value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            CopybookAcquisitionMode.DirectDownload => "direct-download",
            CopybookAcquisitionMode.LocalFileMatch => "local-file-match",
            _ => throw new JsonException($"Unsupported copybook acquisitionMode '{value}'."),
        });
    }
}

public sealed class CopybookUpstreamSourceKindJsonConverter : JsonConverter<CopybookUpstreamSourceKind>
{
    public override CopybookUpstreamSourceKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected string for upstream source kind.");
        }

        return reader.GetString() switch
        {
            "direct-image" => CopybookUpstreamSourceKind.DirectImage,
            "iiif-region" => CopybookUpstreamSourceKind.IiifRegion,
            "iiif-info" => CopybookUpstreamSourceKind.IiifInfo,
            var value => throw new JsonException($"Unsupported copybook upstream source kind '{value}'."),
        };
    }

    public override void Write(Utf8JsonWriter writer, CopybookUpstreamSourceKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            CopybookUpstreamSourceKind.DirectImage => "direct-image",
            CopybookUpstreamSourceKind.IiifRegion => "iiif-region",
            CopybookUpstreamSourceKind.IiifInfo => "iiif-info",
            _ => throw new JsonException($"Unsupported copybook upstream source kind '{value}'."),
        });
    }
}
