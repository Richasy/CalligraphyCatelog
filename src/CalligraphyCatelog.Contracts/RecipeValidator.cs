// Copyright (c) Richasy. All rights reserved.

namespace Richasy.CalligraphyCatelog.Contracts;

/// <summary>
/// Strict protocol, compliance, pixel-budget, segment-geometry, and L1 character index validator
/// aligned with Rodel.Reader <c>CopybookCatalogValidator</c> and <c>CallipackValidator</c>.
/// </summary>
public static class RecipeValidator
{
    public const int MaxPageDimension = 16_384;
    public const long MaxPagePixels = 64_000_000L;
    public const long MaxUpstreamPixels = 120_000_000L;
    public const long MaxScaledPixels = 64_000_000L;

    /// <summary>Matches Rodel.Reader <c>CopybookCatalogClient.MaxCatalogBytes</c> (4 MiB).</summary>
    public const int MaxCatalogUtf8Bytes = 4 * 1024 * 1024;

    /// <summary>Matches Rodel.Reader <c>CopybookCatalogClient.MaxRecipeBytes</c> (36 MiB).</summary>
    public const int MaxRecipeUtf8Bytes = 36 * 1024 * 1024;

    /// <summary>Matches Rodel.Reader <c>CallipackArchive.MaxManifestBytes</c> (4 MiB).</summary>
    public const int MaxManifestUtf8Bytes = 4 * 1024 * 1024;

    /// <summary>Matches Rodel.Reader <c>CallipackArchive.MaxIndexBytes</c> (32 MiB).</summary>
    public const int MaxIndexUtf8Bytes = 32 * 1024 * 1024;

    /// <summary>Matches Rodel.Reader <c>CopybookRecipeAssembler.MaxAssetBytes</c> (256 MiB per upstream asset).</summary>
    public const long MaxUpstreamAssetBytes = 256L * 1024 * 1024;

    public static void ValidateSerializedRecipeBudgets(CopybookRecipeDocument recipe, int recipeUtf8ByteCount)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (recipeUtf8ByteCount > MaxRecipeUtf8Bytes)
        {
            throw new InvalidDataException(
                $"Serialized recipe '{recipe.Id}' ({recipeUtf8ByteCount} bytes) exceeds Rodel.Reader MaxRecipeBytes ({MaxRecipeUtf8Bytes}).");
        }

        var manifestBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            recipe.Manifest,
            CatalogJsonContext.Default.CallipackManifest).Length;
        if (manifestBytes > MaxManifestUtf8Bytes)
        {
            throw new InvalidDataException(
                $"Serialized manifest for '{recipe.Id}' ({manifestBytes} bytes) exceeds Rodel.Reader MaxManifestBytes ({MaxManifestUtf8Bytes}).");
        }

        if (recipe.Index is not null)
        {
            var indexBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                recipe.Index,
                CatalogJsonContext.Default.CallipackIndex).Length;
            if (indexBytes > MaxIndexUtf8Bytes)
            {
                throw new InvalidDataException(
                    $"Serialized L1 index for '{recipe.Id}' ({indexBytes} bytes) exceeds Rodel.Reader MaxIndexBytes ({MaxIndexUtf8Bytes}).");
            }
        }
    }

    public static (int Width, int Height) ComputeScaledDimensions(int sourceWidth, int sourceHeight, int? targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            throw new InvalidDataException($"Source dimensions ({sourceWidth}x{sourceHeight}) must be positive.");
        }

        int scaledWidth;
        int scaledHeight;
        if (!targetHeight.HasValue || targetHeight.Value == sourceHeight)
        {
            scaledWidth = sourceWidth;
            scaledHeight = sourceHeight;
        }
        else
        {
            scaledHeight = targetHeight.Value;
            if (scaledHeight <= 0)
            {
                throw new InvalidDataException($"Target height ({scaledHeight}) must be positive.");
            }

            var rawWidth = Math.Round(sourceWidth * ((double)scaledHeight / sourceHeight), MidpointRounding.AwayFromZero);
            if (!double.IsFinite(rawWidth) || rawWidth < 1d || rawWidth > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"Scaled asset dimensions for ({sourceWidth}x{sourceHeight}) -> height {scaledHeight} overflow valid pixel bounds.");
            }

            scaledWidth = checked((int)rawWidth);
        }

        long scaledPixels;
        try
        {
            scaledPixels = checked((long)scaledWidth * scaledHeight);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException(
                $"Scaled asset dimensions ({scaledWidth}x{scaledHeight}) overflow pixel budget.",
                ex);
        }

        if (scaledPixels > MaxScaledPixels)
        {
            throw new InvalidDataException(
                $"Scaled asset dimensions ({scaledWidth}x{scaledHeight}, {scaledPixels} pixels) exceed maximum allowed pixel budget ({MaxScaledPixels}).");
        }

        return (scaledWidth, scaledHeight);
    }

    public static void ValidateRecipe(CopybookRecipeDocument recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (recipe.RecipeVersion != CopybookRecipeDocument.CurrentRecipeVersion)
        {
            throw new InvalidDataException(
                $"Unsupported copybook recipeVersion {recipe.RecipeVersion}; expected {CopybookRecipeDocument.CurrentRecipeVersion}.");
        }

        if (string.IsNullOrWhiteSpace(recipe.Id))
        {
            throw new InvalidDataException("Recipe 'id' is required.");
        }

        ValidateWorkId(recipe.Id);

        if (!Enum.IsDefined(recipe.AcquisitionMode))
        {
            throw new InvalidDataException($"Unsupported recipe acquisitionMode '{recipe.AcquisitionMode}'.");
        }

        ValidateManifestTemplate(recipe);
        UpstreamCompliancePolicy.ValidateComplianceBoundary(recipe);
        var pagesById = ValidateUpstreamAssets(recipe);

        if (recipe.Manifest.IndexLevel == CallipackIndexLevel.Character)
        {
            if (recipe.Index is null)
            {
                throw new InvalidDataException("L1 character-indexed recipe requires a non-null 'index'.");
            }

            ValidateIndex(recipe.Index, pagesById);
        }
        else if (recipe.Index is not null)
        {
            throw new InvalidDataException("L0 page-only recipe must not supply an 'index'.");
        }
    }

    public static void ValidateWorkId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            throw new InvalidDataException($"Work id '{id}' must be 1..128 characters.");
        }

        foreach (var ch in id)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_')
            {
                throw new InvalidDataException($"Work id '{id}' contains disallowed character '{ch}'.");
            }
        }
    }

    public static string ValidateArchiveEntryPath(string? rawPath, bool allowDirectoryTrailingSlash)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new InvalidDataException("Archive entry path cannot be empty.");
        }

        foreach (var ch in rawPath)
        {
            if (ch == '\0' || char.IsControl(ch))
            {
                throw new InvalidDataException("Archive entry path contains illegal control or NUL characters.");
            }

            if (ch == '\\')
            {
                throw new InvalidDataException($"Archive entry path '{rawPath}' cannot contain backslashes.");
            }

            if (ch == ':')
            {
                throw new InvalidDataException($"Archive entry path '{rawPath}' cannot contain drive or stream colons.");
            }
        }

        if (rawPath[0] == '/' || Path.IsPathRooted(rawPath))
        {
            throw new InvalidDataException($"Archive entry path '{rawPath}' must be a relative path.");
        }

        var path = rawPath;
        if (path[^1] == '/')
        {
            if (!allowDirectoryTrailingSlash)
            {
                throw new InvalidDataException($"Archive file path '{rawPath}' cannot end with a slash.");
            }

            path = path[..^1];
            if (path.Length == 0)
            {
                throw new InvalidDataException("Archive directory path cannot be root.");
            }
        }

        var span = path.AsSpan();
        while (!span.IsEmpty)
        {
            var slash = span.IndexOf('/');
            var segment = slash < 0 ? span : span[..slash];
            if (segment.IsEmpty || segment.SequenceEqual(".") || segment.SequenceEqual(".."))
            {
                throw new InvalidDataException($"Archive entry path '{rawPath}' contains forbidden traversal or empty segments.");
            }

            if (slash < 0)
            {
                break;
            }

            span = span[(slash + 1)..];
            if (span.IsEmpty)
            {
                throw new InvalidDataException($"Archive entry path '{rawPath}' contains trailing empty segment.");
            }
        }

        return rawPath;
    }

    public static void ValidatePageDimensions(string pageId, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"Page '{pageId}' must declare positive pixel dimensions.");
        }

        if (width > MaxPageDimension || height > MaxPageDimension)
        {
            throw new InvalidDataException(
                $"Page '{pageId}' dimensions ({width}x{height}) exceed maximum allowed dimension ({MaxPageDimension}px per side).");
        }

        long pixels;
        try
        {
            pixels = checked((long)width * height);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Page '{pageId}' dimensions ({width}x{height}) overflow pixel budget.", ex);
        }

        if (pixels > MaxPagePixels)
        {
            throw new InvalidDataException(
                $"Page '{pageId}' pixel count ({pixels}) exceeds maximum allowed pixel budget ({MaxPagePixels}).");
        }
    }

    private static void ValidateManifestTemplate(CopybookRecipeDocument recipe)
    {
        var manifest = recipe.Manifest ?? throw new InvalidDataException("Recipe 'manifest' is required.");
        if (manifest.FormatVersion != CallipackManifest.CurrentFormatVersion)
        {
            throw new InvalidDataException(
                $"Unsupported manifest formatVersion {manifest.FormatVersion}; expected {CallipackManifest.CurrentFormatVersion}.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            throw new InvalidDataException("Recipe manifest 'id' is required.");
        }

        if (!string.Equals(manifest.Id, recipe.Id, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Recipe manifest id '{manifest.Id}' must match recipe id '{recipe.Id}'.");
        }

        if (!Enum.IsDefined(manifest.IndexLevel))
        {
            throw new InvalidDataException($"Unsupported manifest indexLevel '{manifest.IndexLevel}'.");
        }

        if (manifest.Work is null || string.IsNullOrWhiteSpace(manifest.Work.Title))
        {
            throw new InvalidDataException("Recipe manifest 'work.title' is required.");
        }

        if (manifest.InkProfile is null
            || !Enum.IsDefined(manifest.InkProfile.Polarity)
            || manifest.InkProfile.CleanThreshold is < 0 or > 255)
        {
            throw new InvalidDataException("Recipe manifest 'inkProfile' is invalid.");
        }

        if (!string.IsNullOrWhiteSpace(manifest.Cover))
        {
            var coverPath = ValidateArchiveEntryPath(manifest.Cover, allowDirectoryTrailingSlash: false);
            if (coverPath.Equals(CallipackManifest.ManifestEntryPath, StringComparison.OrdinalIgnoreCase)
                || coverPath.Equals(CallipackManifest.IndexEntryPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Recipe manifest 'cover' path '{coverPath}' conflicts with reserved metadata entry.");
            }
        }
    }

    private static Dictionary<string, CallipackPage> ValidateUpstreamAssets(CopybookRecipeDocument recipe)
    {
        if (recipe.UpstreamAssets is null || recipe.UpstreamAssets.Count == 0)
        {
            throw new InvalidDataException("Recipe 'upstreamAssets' must contain at least one asset.");
        }

        var seenAssetIds = new HashSet<string>(recipe.UpstreamAssets.Count, StringComparer.Ordinal);
        var pagesById = new Dictionary<string, CallipackPage>(StringComparer.Ordinal);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CallipackManifest.ManifestEntryPath,
            CallipackManifest.IndexEntryPath,
            string.IsNullOrWhiteSpace(recipe.Manifest.Cover) ? "cover.jpg" : recipe.Manifest.Cover,
        };

        foreach (var asset in recipe.UpstreamAssets)
        {
            if (asset is null)
            {
                throw new InvalidDataException("Recipe 'upstreamAssets' cannot contain null entries.");
            }

            if (string.IsNullOrWhiteSpace(asset.AssetId))
            {
                throw new InvalidDataException("Every upstream asset requires a non-empty 'assetId'.");
            }

            if (!seenAssetIds.Add(asset.AssetId))
            {
                throw new InvalidDataException($"Duplicate upstream assetId '{asset.AssetId}'.");
            }

            if (asset.RefWidth <= 0 || asset.RefHeight <= 0)
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' must declare positive refWidth and refHeight.");
            }

            ValidateUpstreamPixelBudget(asset.AssetId, asset.RefWidth, asset.RefHeight);

            if (!string.IsNullOrWhiteSpace(asset.Sha256) && !IsValidSha256Hex(asset.Sha256.Trim()))
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' declares an invalid SHA-256 digest.");
            }

            ValidateAssetSources(asset, recipe.AcquisitionMode);

            var workingWidth = asset.RefWidth;
            var workingHeight = asset.RefHeight;
            if (asset.CropRect is { } crop)
            {
                if (crop.X < 0 || crop.Y < 0 || crop.W <= 0 || crop.H <= 0
                    || checked((long)crop.X + crop.W) > asset.RefWidth
                    || checked((long)crop.Y + crop.H) > asset.RefHeight)
                {
                    throw new InvalidDataException($"Upstream asset '{asset.AssetId}' has an out-of-bounds cropRect.");
                }

                workingWidth = crop.W;
                workingHeight = crop.H;
            }

            if (asset.TargetHeight is { } targetHeight && targetHeight <= 0)
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' targetHeight must be positive.");
            }

            var (scaledWidth, scaledHeight) = ComputeScaledDimensions(workingWidth, workingHeight, asset.TargetHeight);
            ValidateAssetSegments(asset, scaledWidth, scaledHeight, pagesById, usedPaths);
        }

        return pagesById;
    }

    private static void ValidateUpstreamPixelBudget(string assetId, int width, int height)
    {
        long pixels;
        try
        {
            pixels = checked((long)width * height);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Upstream asset '{assetId}' dimensions ({width}x{height}) overflow pixel budget.", ex);
        }

        if (pixels > MaxUpstreamPixels)
        {
            throw new InvalidDataException(
                $"Upstream asset '{assetId}' dimensions ({width}x{height}, {pixels} pixels) exceed maximum allowed upstream pixel budget ({MaxUpstreamPixels}).");
        }
    }

    private static void ValidateAssetSources(CopybookUpstreamAsset asset, CopybookAcquisitionMode acquisitionMode)
    {
        if (asset.Sources is null)
        {
            throw new InvalidDataException(
                $"Upstream asset '{asset.AssetId}' 'sources' must be a non-null array (use [] for local-file-match).");
        }

        var sources = asset.Sources;
        if (acquisitionMode == CopybookAcquisitionMode.LocalFileMatch)
        {
            if (sources.Count > 0)
            {
                throw new InvalidDataException(
                    $"Local-file-match asset '{asset.AssetId}' must not declare upstream download sources.");
            }

            return;
        }

        if (sources.Count == 0)
        {
            throw new InvalidDataException($"Direct-download asset '{asset.AssetId}' must declare at least one upstream source.");
        }

        foreach (var source in sources)
        {
            if (source is null)
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' contains a null source entry.");
            }

            if (!Enum.IsDefined(source.Kind))
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' contains an unsupported source kind.");
            }

            if (string.IsNullOrWhiteSpace(source.Url)
                || !Uri.TryCreate(source.Url.Trim(), UriKind.Absolute, out var sourceUri))
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' source URL '{source.Url}' must be an absolute HTTP(S) URI.");
            }

            UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(sourceUri, asset.AssetId);
        }
    }

    private static void ValidateAssetSegments(
        CopybookUpstreamAsset asset,
        int scaledWidth,
        int scaledHeight,
        Dictionary<string, CallipackPage> pagesById,
        HashSet<string> usedPaths)
    {
        if (asset.PageSegments is null || asset.PageSegments.Count == 0)
        {
            throw new InvalidDataException($"Upstream asset '{asset.AssetId}' must declare at least one pageSegment.");
        }

        foreach (var segment in asset.PageSegments)
        {
            if (segment is null)
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' contains a null pageSegment.");
            }

            if (string.IsNullOrWhiteSpace(segment.Id) || segment.Id.Contains('/', StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Upstream asset '{asset.AssetId}' contains an invalid pageSegment id '{segment.Id}'.");
            }

            var pagePath = ValidateArchiveEntryPath($"pages/{segment.Id}.jpg", allowDirectoryTrailingSlash: false);
            if (!usedPaths.Add(pagePath))
            {
                throw new InvalidDataException($"Duplicate or reserved page archive path '{pagePath}' in recipe.");
            }

            if (segment.X < 0 || segment.Y < 0 || segment.W <= 0 || segment.H <= 0
                || checked((long)segment.X + segment.W) > scaledWidth
                || checked((long)segment.Y + segment.H) > scaledHeight)
            {
                throw new InvalidDataException(
                    $"Page segment '{segment.Id}' ({segment.X},{segment.Y},{segment.W}x{segment.H}) exceeds scaled asset bounds ({scaledWidth}x{scaledHeight}).");
            }

            ValidatePageDimensions(segment.Id, segment.W, segment.H);

            var page = new CallipackPage
            {
                Id = segment.Id,
                Path = pagePath,
                Width = segment.W,
                Height = segment.H,
            };

            if (!pagesById.TryAdd(segment.Id, page))
            {
                throw new InvalidDataException($"Duplicate pageSegment id '{segment.Id}' across recipe assets.");
            }
        }
    }

    private static void ValidateIndex(CallipackIndex index, Dictionary<string, CallipackPage> pagesById)
    {
        if (index.IndexVersion != CallipackIndex.CurrentIndexVersion)
        {
            throw new InvalidDataException(
                $"Unsupported callipack indexVersion {index.IndexVersion}; expected {CallipackIndex.CurrentIndexVersion}.");
        }

        if (index.Characters is null || index.Characters.Count == 0)
        {
            throw new InvalidDataException("L1 index 'characters' must contain at least one character.");
        }

        var seenIds = new HashSet<string>(index.Characters.Count, StringComparer.Ordinal);
        for (var i = 0; i < index.Characters.Count; i++)
        {
            var character = index.Characters[i]
                ?? throw new InvalidDataException("Index 'characters' cannot contain null entries.");

            if (string.IsNullOrWhiteSpace(character.Id))
            {
                throw new InvalidDataException("Every indexed character requires a non-empty 'id'.");
            }

            if (!seenIds.Add(character.Id))
            {
                throw new InvalidDataException($"Duplicate character id '{character.Id}' in index.");
            }

            var expectedIdx = i + 1;
            if (character.Idx != expectedIdx)
            {
                throw new InvalidDataException(
                    $"Character '{character.Id}' has non-sequential idx {character.Idx}; expected {expectedIdx}.");
            }

            if (string.IsNullOrWhiteSpace(character.Glyph))
            {
                throw new InvalidDataException($"Character '{character.Id}' requires non-empty 'char' text.");
            }

            if (character.Col < 1)
            {
                throw new InvalidDataException($"Character '{character.Id}' must declare col >= 1 (got {character.Col}).");
            }

            if (string.IsNullOrWhiteSpace(character.PageId) || !pagesById.TryGetValue(character.PageId, out var page))
            {
                throw new InvalidDataException($"Character '{character.Id}' references unknown pageId '{character.PageId}'.");
            }

            ValidateCharacterGeometry(character, page);
        }
    }

    private static void ValidateCharacterGeometry(CallipackCharacter character, CallipackPage page)
    {
        if (character.X < 0 || character.Y < 0 || character.W <= 0 || character.H <= 0
            || ((long)character.X + character.W) > page.Width
            || ((long)character.Y + character.H) > page.Height)
        {
            throw new InvalidDataException(
                $"Character '{character.Id}' bounding box ({character.X}, {character.Y}, {character.W}x{character.H}) exceeds page '{page.Id}' bounds ({page.Width}x{page.Height}).");
        }

        if (character.ColLx < 0 || character.ColRx <= character.ColLx || character.ColRx > page.Width)
        {
            throw new InvalidDataException(
                $"Character '{character.Id}' column bounds ({character.ColLx}..{character.ColRx}) are invalid for page '{page.Id}' width {page.Width}.");
        }

        if (!double.IsFinite(character.Cx) || character.Cx < 0.0 || character.Cx > 1.0
            || !double.IsFinite(character.Cy) || character.Cy < 0.0 || character.Cy > 1.0)
        {
            throw new InvalidDataException(
                $"Character '{character.Id}' centroid ({character.Cx}, {character.Cy}) must be finite and within [0, 1].");
        }

        if (!double.IsFinite(character.Aspect) || character.Aspect <= 0.0)
        {
            throw new InvalidDataException(
                $"Character '{character.Id}' aspect ({character.Aspect}) must be finite and positive.");
        }

        if (!double.IsFinite(character.Tilt) || character.Tilt < -90.0 || character.Tilt > 90.0)
        {
            throw new InvalidDataException(
                $"Character '{character.Id}' tilt ({character.Tilt}) must be finite and within [-90, 90].");
        }
    }

    private static bool IsValidSha256Hex(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
