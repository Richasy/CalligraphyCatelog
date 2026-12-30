// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging;
using Richasy.CalligraphyCatelog.Contracts;
using System.Globalization;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Harvests Open Access CC0-1.0 Chinese calligraphy masterpieces directly from
/// The Cleveland Museum of Art Open Access API (<c>cc0=1&amp;type=Calligraphy&amp;culture=China</c>).
/// Never stores or proxies image bytes; emits high-resolution <c>print</c> source recipes + lightweight <c>web</c> cover previews.
/// </summary>
public sealed class ClevelandMuseumHarvester : ICalligraphyHarvester
{
    public const string DefaultApiUrl =
        "https://openaccess-api.clevelandart.org/api/artworks/?cc0=1&has_image=1&type=Calligraphy&culture=China&limit=100";

    private const int MaxApiResponseBytes = 4 * 1024 * 1024;
    private const int MinLongSidePixels = 1000;
    private const int MinShortSidePixels = 200;

    private readonly string _apiUrl;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ClevelandMuseumHarvester> _logger;

    public ClevelandMuseumHarvester(
        IHttpClientFactory httpClientFactory,
        ILogger<ClevelandMuseumHarvester> logger)
        : this(DefaultApiUrl, httpClientFactory, logger)
    {
    }

    public ClevelandMuseumHarvester(
        string apiUrl,
        IHttpClientFactory httpClientFactory,
        ILogger<ClevelandMuseumHarvester> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiUrl);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _apiUrl = apiUrl;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string Name => "cleveland-museum-cc0";

    public string Description => "The Cleveland Museum of Art Open Access CC0-1.0 Chinese calligraphy works.";

    public int Priority => 650;

    public async Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken)
    {
        var requestUri = new Uri(_apiUrl, UriKind.Absolute);
        var client = _httpClientFactory.CreateClient(HarvesterHttpClients.Upstream);
        var bytes = await UpstreamHttpHelper
            .FetchBoundedJsonBytesAsync(
                client,
                requestUri,
                context.UserAgent,
                "cleveland-api",
                MaxApiResponseBytes,
                static uri => !UpstreamCompliancePolicy.LooksLikeDownloadableAssetUri(uri),
                cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Deserialize(bytes, SourceManifestJsonContext.Default.ClevelandArtworksResponse)
            ?? throw new InvalidDataException("Cleveland Museum Open Access API response deserialized to null.");

        if (payload.Data is null || payload.Data.Count == 0)
        {
            return new HarvesterResult { Candidates = [], SkippedCount = 0 };
        }

        var candidates = new List<HarvestedWorkCandidate>(payload.Data.Count);
        var skipped = 0;

        foreach (var artwork in payload.Data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var licenseStatus = artwork.ShareLicenseStatusSnake ?? artwork.ShareLicenseStatus;
                if (!string.Equals(licenseStatus, "CC0", StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                var selectedImages = SelectOrderedScrollImages(artwork);
                if (selectedImages.Length == 0)
                {
                    skipped++;
                    continue;
                }

                var isMultiAsset = selectedImages.Length > 1;
                var upstreamAssets = new List<CopybookUpstreamAsset>(selectedImages.Length);
                var nextPageNumber = 1;
                long totalEstimatedBytes = 0;
                var hasAnyFileSize = false;

                for (var i = 0; i < selectedImages.Length; i++)
                {
                    var item = selectedImages[i];
                    var assetId = isMultiAsset ? $"scroll-{i + 1:D2}" : "scroll-main";
                    UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(item.ImageUri, assetId);

                    if (item.FileSize is > 0)
                    {
                        totalEstimatedBytes += item.FileSize.Value;
                        hasAnyFileSize = true;
                    }

                    var (targetHeight, segments) = PageSegmentPlanner.PlanSegments(
                        item.Width,
                        item.Height,
                        null,
                        null,
                        "vertical-rtl",
                        startPageNumber: nextPageNumber,
                        keepSinglePageWhenWithinBounds: isMultiAsset);

                    nextPageNumber += segments.Count;
                    upstreamAssets.Add(new CopybookUpstreamAsset
                    {
                        AssetId = assetId,
                        RefWidth = item.Width,
                        RefHeight = item.Height,
                        Sources =
                        [
                            new CopybookUpstreamSource
                            {
                                Kind = CopybookUpstreamSourceKind.DirectImage,
                                Url = item.ImageUri.AbsoluteUri,
                                RequiresUserAgent = false,
                            },
                        ],
                        TargetHeight = targetHeight,
                        PageSegments = segments,
                    });
                }

                var totalPages = nextPageNumber - 1;
                var title = string.IsNullOrWhiteSpace(artwork.Title) ? $"CMA Calligraphy #{artwork.Id}" : artwork.Title.Trim();
                var creatorRaw = artwork.Creators is { Count: > 0 } ? artwork.Creators[0].Description?.Trim() : null;
                var (author, dynasty) = InferAuthorAndDynasty(creatorRaw, artwork.CreationDate);
                var script = CalligraphyMetadataClassifier.InferScript(title, artwork.Description, fallback: "行草");
                var isRubbing = CalligraphyMetadataClassifier.IsRubbing(title, artwork.Technique, artwork.Description);

                var id = $"cma-{artwork.Id}";

                var sourceUrl = UpstreamCompliancePolicy.TryParseSupportedHttpUri(artwork.Url, out var pageUri)
                    ? pageUri!.AbsoluteUri
                    : $"https://www.clevelandart.org/art/{artwork.Id}";

                var recipe = new CopybookRecipeDocument
                {
                    RecipeVersion = CopybookRecipeDocument.CurrentRecipeVersion,
                    Id = id,
                    AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
                    Manifest = new CallipackManifest
                    {
                        FormatVersion = CallipackManifest.CurrentFormatVersion,
                        Id = id,
                        IndexLevel = CallipackIndexLevel.Page,
                        Work = new CallipackWork
                        {
                            Title = string.IsNullOrWhiteSpace(author) ? title : $"{author} · {title}",
                            OriginalTitle = title,
                            Author = author,
                            Dynasty = dynasty,
                            Script = script,
                            Medium = artwork.Technique?.Trim(),
                            Collection = "克利夫兰艺术博物馆（The Cleveland Museum of Art, CC0）",
                            Language = "zh-Hant",
                            Description = (artwork.WallDescription ?? artwork.Description)?.Trim(),
                        },
                        Attribution = new CallipackAttribution
                        {
                            License = "CC0-1.0",
                            LicenseUrl = "https://creativecommons.org/publicdomain/zero/1.0/",
                            Credit = $"The Cleveland Museum of Art Open Access (CC0-1.0, Artwork #{artwork.Id})",
                            SourceUrl = sourceUrl,
                            Modifications = isMultiAsset
                                ? $"Assembled {selectedImages.Length} ordered high-resolution handscroll segments ({totalPages} pages) by CalligraphyCatelog; client downloads directly."
                                : $"Auto-segmented into {totalPages} ordered page(s) by CalligraphyCatelog; client downloads directly.",
                        },
                        ReadingDirection = "vertical-rtl",
                        InkProfile = new CallipackInkProfile
                        {
                            Polarity = isRubbing ? CallipackInkPolarity.LightOnDark : CallipackInkPolarity.DarkOnLight,
                            SuppressRedSeals = !isRubbing,
                            CleanThreshold = 38,
                        },
                        Cover = "cover.jpg",
                    },
                    UpstreamAssets = upstreamAssets,
                };

                RecipeValidator.ValidateRecipe(recipe);

                // For multi-segment handscrolls, pick an interior segment cover so card thumbnails show brushwork instead of blank silk borders.
                var rawCoverUrl = isMultiAsset
                    ? selectedImages[Math.Clamp(selectedImages.Length / 3, 0, selectedImages.Length - 1)].CoverUrl
                        ?? artwork.Images?.Web?.Url
                    : artwork.Images?.Web?.Url;
                string? coverUrl = null;
                if (!string.IsNullOrWhiteSpace(rawCoverUrl))
                {
                    coverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(
                        rawCoverUrl,
                        CopybookAcquisitionMode.DirectDownload,
                        id);
                }

                candidates.Add(new HarvestedWorkCandidate
                {
                    Recipe = recipe,
                    SourceKey = $"cma:{artwork.Id}",
                    EstimatedDownloadBytes = hasAnyFileSize ? totalEstimatedBytes : null,
                    CoverUrl = coverUrl,
                    VerifiedAt = context.HarvestTimestamp,
                });
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                skipped++;
                _logger.LogWarning(ex, "Skipping Cleveland Museum artwork #{ArtworkId} due to validation error.", artwork.Id);
            }
        }

        return new HarvesterResult
        {
            Candidates = candidates,
            SkippedCount = skipped,
        };
    }

    private static ResolvedClevelandImage[] SelectOrderedScrollImages(ClevelandArtworkRecord artwork)
    {
        var isHandscroll = !string.IsNullOrWhiteSpace(artwork.Technique)
            && artwork.Technique.Contains("handscroll", StringComparison.OrdinalIgnoreCase);

        if (isHandscroll && artwork.AlternateImages is { Count: >= 4 })
        {
            var altLandscape = new List<(int Index, ResolvedClevelandImage Image)>(artwork.AlternateImages.Count);
            for (var i = 0; i < artwork.AlternateImages.Count; i++)
            {
                if (TryResolveVariant(artwork.AlternateImages[i], out var resolved)
                    && resolved.Width >= 2000
                    && resolved.Height >= 800
                    && resolved.Width > resolved.Height)
                {
                    altLandscape.Add((i, resolved));
                }
            }

            // Pick the dominant contiguous same-dimension handscroll sequence (e.g. 14x 3400x1772 or 22x 3400x2550).
            if (altLandscape.Count >= 4)
            {
                var dominantGroup = altLandscape
                    .GroupBy(static x => (x.Image.Width, x.Image.Height))
                    .OrderByDescending(static g => g.Count())
                    .First();

                if (dominantGroup.Count() >= 4)
                {
                    return dominantGroup
                        .OrderBy(static x => x.Index)
                        .Select(static x => x.Image)
                        .ToArray();
                }
            }
        }

        return TryResolveVariant(artwork.Images, out var primary) ? [primary] : [];
    }

    private static bool TryResolveVariant(ClevelandImagesRecord? record, out ResolvedClevelandImage resolved)
    {
        resolved = default;
        var variant = record?.Print ?? record?.Web;
        if (variant is null
            || string.IsNullOrWhiteSpace(variant.Url)
            || !int.TryParse(variant.Width, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            || !int.TryParse(variant.Height, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
        {
            return false;
        }

        var longSide = Math.Max(width, height);
        var shortSide = Math.Min(width, height);
        if (longSide < MinLongSidePixels || shortSide < MinShortSidePixels)
        {
            return false;
        }

        long? fileSize = long.TryParse(variant.Filesize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize) && parsedSize > 0
            ? parsedSize
            : null;
        if (fileSize is > RecipeValidator.MaxUpstreamAssetBytes)
        {
            return false;
        }

        if (!UpstreamCompliancePolicy.TryParseSupportedHttpUri(variant.Url, out var imageUri))
        {
            return false;
        }

        resolved = new ResolvedClevelandImage(imageUri!, width, height, fileSize, record?.Web?.Url);
        return true;
    }

    private static (string? Author, string? Dynasty) InferAuthorAndDynasty(string? creatorRaw, string? creationDate)
    {
        string? author = null;
        if (!string.IsNullOrWhiteSpace(creatorRaw))
        {
            var paren = creatorRaw.IndexOf('(', StringComparison.Ordinal);
            var clean = (paren > 0 ? creatorRaw[..paren] : creatorRaw).Trim();
            author = CalligraphyMetadataClassifier.NormalizeMasterName(clean);
        }

        var dynasty = CalligraphyMetadataClassifier.InferDynasty(creatorRaw, creationDate);
        return (author, dynasty);
    }

    private readonly record struct ResolvedClevelandImage(
        Uri ImageUri,
        int Width,
        int Height,
        long? FileSize,
        string? CoverUrl);
}
