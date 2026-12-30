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

                var variant = artwork.Images?.Print ?? artwork.Images?.Web;
                if (variant is null
                    || string.IsNullOrWhiteSpace(variant.Url)
                    || !int.TryParse(variant.Width, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
                    || !int.TryParse(variant.Height, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
                {
                    skipped++;
                    continue;
                }

                var longSide = Math.Max(width, height);
                var shortSide = Math.Min(width, height);
                if (longSide < MinLongSidePixels || shortSide < MinShortSidePixels)
                {
                    skipped++;
                    continue;
                }

                long? fileSize = long.TryParse(variant.Filesize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize) && parsedSize > 0
                    ? parsedSize
                    : null;
                if (fileSize is > RecipeValidator.MaxUpstreamAssetBytes)
                {
                    skipped++;
                    continue;
                }

                if (!UpstreamCompliancePolicy.TryParseSupportedHttpUri(variant.Url, out var imageUri))
                {
                    skipped++;
                    continue;
                }

                UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(imageUri!, "scroll-main");

                var title = string.IsNullOrWhiteSpace(artwork.Title) ? $"CMA Calligraphy #{artwork.Id}" : artwork.Title.Trim();
                var creatorRaw = artwork.Creators is { Count: > 0 } ? artwork.Creators[0].Description?.Trim() : null;
                var (author, dynasty) = InferAuthorAndDynasty(creatorRaw, artwork.CreationDate);
                var script = CalligraphyMetadataClassifier.InferScript(title, artwork.Description, fallback: "行草");
                var isRubbing = CalligraphyMetadataClassifier.IsRubbing(title, artwork.Technique, artwork.Description);

                var id = $"cma-{artwork.Id}";
                var (targetHeight, segments) = PageSegmentPlanner.PlanSegments(width, height, null, null, "vertical-rtl");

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
                            Modifications = $"Auto-segmented into {segments.Count} ordered page(s) by CalligraphyCatelog; client downloads directly.",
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
                    UpstreamAssets =
                    [
                        new CopybookUpstreamAsset
                        {
                            AssetId = "scroll-main",
                            RefWidth = width,
                            RefHeight = height,
                            Sources =
                            [
                                new CopybookUpstreamSource
                                {
                                    Kind = CopybookUpstreamSourceKind.DirectImage,
                                    Url = imageUri!.AbsoluteUri,
                                    RequiresUserAgent = false,
                                },
                            ],
                            TargetHeight = targetHeight,
                            PageSegments = segments,
                        },
                    ],
                };

                RecipeValidator.ValidateRecipe(recipe);

                string? coverUrl = null;
                if (!string.IsNullOrWhiteSpace(artwork.Images?.Web?.Url))
                {
                    coverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(
                        artwork.Images.Web.Url,
                        CopybookAcquisitionMode.DirectDownload,
                        id);
                }

                candidates.Add(new HarvestedWorkCandidate
                {
                    Recipe = recipe,
                    SourceKey = $"cma:{artwork.Id}",
                    EstimatedDownloadBytes = fileSize,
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
}
