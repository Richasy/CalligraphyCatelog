// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Harvests open/public-domain Chinese calligraphy metadata and verified image dimensions
/// from Wikimedia Commons Action API without downloading or storing any image bytes.
/// </summary>
public sealed class WikimediaCommonsHarvester : ICalligraphyHarvester
{
    private const int BatchSize = 20;
    private const int MaxApiResponseBytes = 4 * 1024 * 1024;

    private readonly string _manifestPath;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WikimediaCommonsHarvester> _logger;

    public WikimediaCommonsHarvester(
        IOptions<CatalogOptions> options,
        IHttpClientFactory httpClientFactory,
        ILogger<WikimediaCommonsHarvester> logger)
        : this(options.Value.WikimediaManifestPath, httpClientFactory, logger)
    {
    }

    public WikimediaCommonsHarvester(
        string manifestPath,
        IHttpClientFactory httpClientFactory,
        ILogger<WikimediaCommonsHarvester> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _manifestPath = manifestPath;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string Name => "wikimedia-commons";

    public string Description => "Wikimedia Commons open-domain and Taipei NPM CC0 calligraphy works via MediaWiki imageinfo API.";

    public int Priority => 500;

    public async Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken)
    {
        var fullPath = CatalogOptions.ResolveBundledInputPath(_manifestPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Wikimedia manifest '{fullPath}' (configured '{_manifestPath}') was not found.", fullPath);
        }

        var manifestBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        var envelope = JsonSerializer.Deserialize(manifestBytes, SourceManifestJsonContext.Default.WikimediaSourceManifestEnvelope)
            ?? throw new InvalidDataException("Wikimedia source manifest deserialized to null.");

        if (envelope.Works is not { ValueKind: JsonValueKind.Array } worksArray)
        {
            throw new InvalidDataException("Wikimedia source manifest 'works' must be a JSON array.");
        }

        var apiEndpoint = string.IsNullOrWhiteSpace(envelope.ApiEndpoint)
            ? "https://commons.wikimedia.org/w/api.php"
            : envelope.ApiEndpoint.Trim();

        var parsedEntries = new List<WikimediaSourceEntry>(worksArray.GetArrayLength());
        var skipped = 0;

        foreach (var element in worksArray.EnumerateArray())
        {
            try
            {
                var entry = element.Deserialize(SourceManifestJsonContext.Default.WikimediaSourceEntry);
                if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.FileTitle) || string.IsNullOrWhiteSpace(entry.Title))
                {
                    skipped++;
                    _logger.LogWarning("Skipping malformed Wikimedia manifest entry missing required id, fileTitle, or title.");
                    continue;
                }

                parsedEntries.Add(entry);
            }
            catch (JsonException ex)
            {
                skipped++;
                _logger.LogWarning(ex, "Skipping malformed Wikimedia manifest entry.");
            }
        }

        if (parsedEntries.Count == 0 && envelope.Categories is not { ValueKind: JsonValueKind.Array })
        {
            return new HarvesterResult { Candidates = [], SkippedCount = skipped };
        }

        var categoryRules = new List<WikimediaCategoryRule>();
        if (envelope.Categories is { ValueKind: JsonValueKind.Array } categoriesArray)
        {
            foreach (var element in categoriesArray.EnumerateArray())
            {
                try
                {
                    var rule = element.Deserialize(SourceManifestJsonContext.Default.WikimediaCategoryRule);
                    if (rule is not null && !string.IsNullOrWhiteSpace(rule.Category))
                    {
                        categoryRules.Add(rule);
                    }
                    else
                    {
                        skipped++;
                    }
                }
                catch (JsonException ex)
                {
                    skipped++;
                    _logger.LogWarning(ex, "Skipping malformed Wikimedia category rule.");
                }
            }
        }

        var candidates = new List<HarvestedWorkCandidate>(parsedEntries.Count + (categoryRules.Count * 12));
        var seenFileTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var transientFailedIds = new HashSet<string>(StringComparer.Ordinal);
        var successfulBatches = 0;
        var totalBatches = 0;
        Exception? lastBatchError = null;

        for (var offset = 0; offset < parsedEntries.Count; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalBatches++;
            var batch = parsedEntries.Skip(offset).Take(BatchSize).ToArray();
            Dictionary<string, WikimediaPageRecord> pagesByTitle;
            try
            {
                pagesByTitle = await QueryImageInfoBatchAsync(apiEndpoint, batch, context.UserAgent, cancellationToken).ConfigureAwait(false);
                successfulBatches++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or TimeoutException or InvalidDataException or JsonException)
            {
                lastBatchError = ex;
                foreach (var entry in batch)
                {
                    transientFailedIds.Add(entry.Id);
                    skipped++;
                }

                _logger.LogWarning(
                    ex,
                    "Wikimedia API batch ({BatchCount} work(s)) failed; preserving prior SQLite records for affected entries.",
                    batch.Length);
                continue;
            }

            foreach (var entry in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!TryFindPage(pagesByTitle, entry.FileTitle, out var page))
                    {
                        // Omitted page in API response is inconclusive (not an authoritative missing flag); preserve prior record.
                        skipped++;
                        transientFailedIds.Add(entry.Id);
                        _logger.LogWarning("Wikimedia API response omitted requested file '{FileTitle}' for work '{WorkId}'; preserving prior record.", entry.FileTitle, entry.Id);
                        continue;
                    }

                    if (page.IsMissing)
                    {
                        skipped++;
                        _logger.LogWarning("Wikimedia file '{FileTitle}' for work '{WorkId}' was authoritatively reported missing.", entry.FileTitle, entry.Id);
                        continue;
                    }

                    if (page.ImageInfo is not { Count: > 0 })
                    {
                        skipped++;
                        transientFailedIds.Add(entry.Id);
                        _logger.LogWarning("Wikimedia file '{FileTitle}' for work '{WorkId}' returned empty imageinfo; preserving prior record.", entry.FileTitle, entry.Id);
                        continue;
                    }

                    var info = page.ImageInfo[0];
                    if (info.Size > RecipeValidator.MaxUpstreamAssetBytes)
                    {
                        skipped++;
                        _logger.LogWarning(
                            "Wikimedia file '{FileTitle}' size ({Size} bytes) exceeds Rodel.Reader per-asset limit ({Limit} bytes); skipping.",
                            entry.FileTitle,
                            info.Size,
                            RecipeValidator.MaxUpstreamAssetBytes);
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(info.Mime)
                        || !info.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                        || info.Mime.Contains("svg", StringComparison.OrdinalIgnoreCase)
                        || info.Mime.Contains("djvu", StringComparison.OrdinalIgnoreCase))
                    {
                        skipped++;
                        _logger.LogWarning("Wikimedia file '{FileTitle}' has unsupported raster MIME '{Mime}'.", entry.FileTitle, info.Mime);
                        continue;
                    }

                    if (!TryExtractAllowedLicense(info.ExtMetadata, out var canonicalLicense, out var canonicalLicenseUrl))
                    {
                        skipped++;
                        _logger.LogWarning(
                            "Wikimedia file '{FileTitle}' rejected by compliance policy (disallowed, conflicting, or missing open license).",
                            entry.FileTitle);
                        continue;
                    }

                    var cleanImageUrl = StripTrackingParameters(info.Url);
                    if (!UpstreamCompliancePolicy.TryParseSupportedHttpUri(cleanImageUrl, out var imageUri))
                    {
                        skipped++;
                        _logger.LogWarning("Wikimedia file '{FileTitle}' produced invalid image URL '{Url}'.", entry.FileTitle, info.Url);
                        continue;
                    }

                    UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(imageUri!, "scroll-main");

                    var sourcePageUrl = UpstreamCompliancePolicy.TryParseSupportedHttpUri(info.DescriptionUrl, out var descUri)
                        ? descUri!.AbsoluteUri
                        : $"https://commons.wikimedia.org/wiki/{Uri.EscapeDataString(entry.FileTitle.Replace(' ', '_'))}";

                    var credit = ResolveCredit(entry, canonicalLicense, info.ExtMetadata);
                    if (string.IsNullOrWhiteSpace(credit))
                    {
                        skipped++;
                        _logger.LogWarning(
                            "Wikimedia CC-BY-4.0 work '{WorkId}' ({FileTitle}) rejected because genuine attribution credit could not be established.",
                            entry.Id,
                            entry.FileTitle);
                        continue;
                    }

                    var (targetHeight, segments) = PageSegmentPlanner.PlanSegments(
                        info.Width,
                        info.Height,
                        entry.CropRect,
                        entry.TargetHeight,
                        entry.ReadingDirection,
                        startPageNumber: 1,
                        keepSinglePageWhenWithinBounds: false);

                    var modifications = !string.IsNullOrWhiteSpace(entry.ModificationsOverride)
                        ? entry.ModificationsOverride
                        : $"Auto-segmented into {segments.Count} ordered page(s) by CalligraphyCatelog metadata recipe; images fetched directly by client.";

                    var recipe = new CopybookRecipeDocument
                    {
                        RecipeVersion = CopybookRecipeDocument.CurrentRecipeVersion,
                        Id = entry.Id,
                        AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
                        Manifest = new CallipackManifest
                        {
                            FormatVersion = CallipackManifest.CurrentFormatVersion,
                            Id = entry.Id,
                            IndexLevel = CallipackIndexLevel.Page,
                            Work = new CallipackWork
                            {
                                Title = entry.Title,
                                OriginalTitle = entry.OriginalTitle,
                                Author = entry.Author,
                                Dynasty = entry.Dynasty,
                                Script = entry.Script,
                                Medium = entry.Medium,
                                Collection = entry.Collection,
                                Language = entry.Language,
                                Description = entry.Description,
                            },
                            Attribution = new CallipackAttribution
                            {
                                License = canonicalLicense,
                                LicenseUrl = canonicalLicenseUrl,
                                Credit = credit,
                                SourceUrl = sourcePageUrl,
                                Modifications = modifications,
                            },
                            ReadingDirection = entry.ReadingDirection,
                            InkProfile = new CallipackInkProfile
                            {
                                Polarity = entry.Polarity,
                                SuppressRedSeals = entry.SuppressRedSeals,
                                CleanThreshold = entry.CleanThreshold,
                            },
                            Cover = "cover.jpg",
                        },
                        UpstreamAssets =
                        [
                            new CopybookUpstreamAsset
                            {
                                AssetId = "scroll-main",
                                RefWidth = info.Width,
                                RefHeight = info.Height,
                                Sources =
                                [
                                    new CopybookUpstreamSource
                                    {
                                        Kind = CopybookUpstreamSourceKind.DirectImage,
                                        Url = imageUri!.AbsoluteUri,
                                        RequiresUserAgent = true,
                                    },
                                ],
                                CropRect = entry.CropRect,
                                TargetHeight = targetHeight,
                                PageSegments = segments,
                            },
                        ],
                    };

                    RecipeValidator.ValidateRecipe(recipe);

                    string? coverUrl = null;
                    var cleanThumbUrl = StripTrackingParameters(info.ThumbUrl);
                    if (!string.IsNullOrWhiteSpace(cleanThumbUrl))
                    {
                        try
                        {
                            coverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(
                                cleanThumbUrl,
                                CopybookAcquisitionMode.DirectDownload,
                                entry.Id);
                        }
                        catch (InvalidDataException)
                        {
                            coverUrl = null;
                        }
                    }

                    seenFileTitles.Add(NormalizeFileTitle(entry.FileTitle));
                    candidates.Add(new HarvestedWorkCandidate
                    {
                        Recipe = recipe,
                        SourceKey = entry.FileTitle,
                        EstimatedDownloadBytes = info.Size > 0 ? info.Size : null,
                        CoverUrl = coverUrl,
                        VerifiedAt = context.HarvestTimestamp,
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                {
                    skipped++;
                    _logger.LogWarning(ex, "Skipping Wikimedia work '{WorkId}' ({FileTitle}) due to validation error.", entry.Id, entry.FileTitle);
                }
            }
        }

        foreach (var rule in categoryRules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalBatches++;
            try
            {
                var categoryPages = await QueryCategoryImageInfoAsync(apiEndpoint, rule, context.UserAgent, cancellationToken).ConfigureAwait(false);
                successfulBatches++;

                var isStrictlyCalligraphy = rule.Category.Contains("Calligraphy", StringComparison.OrdinalIgnoreCase)
                    || rule.Category.Contains("尺牘", StringComparison.Ordinal)
                    || rule.Category.Contains("書翰", StringComparison.Ordinal)
                    || rule.Category.Contains("書譜", StringComparison.Ordinal);

                foreach (var page in categoryPages)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(page.Title)
                        || page.IsMissing
                        || page.ImageInfo is not { Count: > 0 })
                    {
                        continue;
                    }

                    var normalizedTitle = NormalizeFileTitle(page.Title);
                    if (seenFileTitles.Contains(normalizedTitle)
                        || normalizedTitle.Equals("File:赵孟頫书道德经三章卷.png", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var info = page.ImageInfo[0];
                    if (!IsSupportedRasterMime(info.Mime)
                        || info.Size > RecipeValidator.MaxUpstreamAssetBytes
                        || Math.Max(info.Width, info.Height) < 1000
                        || Math.Min(info.Width, info.Height) < 260)
                    {
                        continue;
                    }

                    var extDescription = info.ExtMetadata is not null
                        && info.ExtMetadata.TryGetValue("ImageDescription", out var descVal)
                        ? StripHtmlTags(descVal.GetStringValue())
                        : null;

                    if (!CalligraphyMetadataClassifier.IsLikelyCalligraphyFile(page.Title, extDescription, isStrictlyCalligraphy))
                    {
                        continue;
                    }

                    if (!TryExtractAllowedLicense(info.ExtMetadata, out var canonicalLicense, out var canonicalLicenseUrl))
                    {
                        continue;
                    }

                    var cleanImageUrl = StripTrackingParameters(info.Url);
                    if (!UpstreamCompliancePolicy.TryParseSupportedHttpUri(cleanImageUrl, out var imageUri))
                    {
                        continue;
                    }

                    try
                    {
                        UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(imageUri!, "scroll-main");
                    }
                    catch (InvalidDataException)
                    {
                        continue;
                    }

                    var workId = BuildDeterministicCategoryWorkId(rule.Author ?? rule.Category, normalizedTitle);
                    var displayTitle = CalligraphyMetadataClassifier.CleanWikimediaDisplayTitle(page.Title, rule.Author);
                    var script = CalligraphyMetadataClassifier.InferScript(page.Title, extDescription, rule.DefaultScript);
                    var isRubbing = rule.IsRubbing || CalligraphyMetadataClassifier.IsRubbing(page.Title, null, extDescription);

                    var syntheticEntry = new WikimediaSourceEntry
                    {
                        Id = workId,
                        FileTitle = page.Title,
                        Title = displayTitle,
                    };
                    var credit = ResolveCredit(syntheticEntry, canonicalLicense, info.ExtMetadata);
                    if (string.IsNullOrWhiteSpace(credit))
                    {
                        continue;
                    }

                    var sourcePageUrl = UpstreamCompliancePolicy.TryParseSupportedHttpUri(info.DescriptionUrl, out var descUri)
                        ? descUri!.AbsoluteUri
                        : $"https://commons.wikimedia.org/wiki/{Uri.EscapeDataString(page.Title.Replace(' ', '_'))}";

                    try
                    {
                        var (targetHeight, segments) = PageSegmentPlanner.PlanSegments(
                            info.Width,
                            info.Height,
                            null,
                            null,
                            "vertical-rtl",
                            startPageNumber: 1,
                            keepSinglePageWhenWithinBounds: false);
                        var recipe = new CopybookRecipeDocument
                        {
                            RecipeVersion = CopybookRecipeDocument.CurrentRecipeVersion,
                            Id = workId,
                            AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
                            Manifest = new CallipackManifest
                            {
                                FormatVersion = CallipackManifest.CurrentFormatVersion,
                                Id = workId,
                                IndexLevel = CallipackIndexLevel.Page,
                                Work = new CallipackWork
                                {
                                    Title = displayTitle,
                                    OriginalTitle = page.Title.StartsWith("File:", StringComparison.OrdinalIgnoreCase) ? page.Title[5..] : page.Title,
                                    Author = rule.Author,
                                    Dynasty = rule.Dynasty,
                                    Script = script,
                                    Medium = isRubbing ? "石刻拓本" : "纸本/绢本墨迹",
                                    Collection = rule.Collection ?? "Wikimedia Commons 公版馆藏",
                                    Language = "zh-Hant",
                                    Description = TrimDescription(extDescription),
                                },
                                Attribution = new CallipackAttribution
                                {
                                    License = canonicalLicense,
                                    LicenseUrl = canonicalLicenseUrl,
                                    Credit = credit,
                                    SourceUrl = sourcePageUrl,
                                    Modifications = $"Auto-segmented into {segments.Count} ordered page(s) by CalligraphyCatelog; images fetched directly by client.",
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
                                    RefWidth = info.Width,
                                    RefHeight = info.Height,
                                    Sources =
                                    [
                                        new CopybookUpstreamSource
                                        {
                                            Kind = CopybookUpstreamSourceKind.DirectImage,
                                            Url = imageUri!.AbsoluteUri,
                                            RequiresUserAgent = true,
                                        },
                                    ],
                                    TargetHeight = targetHeight,
                                    PageSegments = segments,
                                },
                            ],
                        };

                        RecipeValidator.ValidateRecipe(recipe);

                        string? coverUrl = null;
                        var cleanThumbUrl = StripTrackingParameters(info.ThumbUrl);
                        if (!string.IsNullOrWhiteSpace(cleanThumbUrl))
                        {
                            try
                            {
                                coverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(
                                    cleanThumbUrl,
                                    CopybookAcquisitionMode.DirectDownload,
                                    workId);
                            }
                            catch (InvalidDataException)
                            {
                                coverUrl = null;
                            }
                        }

                        seenFileTitles.Add(normalizedTitle);
                        candidates.Add(new HarvestedWorkCandidate
                        {
                            Recipe = recipe,
                            SourceKey = page.Title,
                            EstimatedDownloadBytes = info.Size > 0 ? info.Size : null,
                            CoverUrl = coverUrl,
                            VerifiedAt = context.HarvestTimestamp,
                        });
                    }
                    catch (InvalidDataException)
                    {
                        skipped++;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or TimeoutException or InvalidDataException or JsonException)
            {
                lastBatchError = ex;
                _logger.LogWarning(ex, "Wikimedia category discovery failed for '{Category}'; continuing with other sources.", rule.Category);
            }
        }

        if (successfulBatches == 0 && totalBatches > 0 && lastBatchError is not null)
        {
            throw new HttpRequestException($"All {totalBatches} Wikimedia Commons API batch(es) failed: {lastBatchError.Message}", lastBatchError);
        }

        return new HarvesterResult
        {
            Candidates = candidates,
            SkippedCount = skipped,
            TransientFailedWorkIds = transientFailedIds,
        };
    }

    private async Task<IReadOnlyList<WikimediaPageRecord>> QueryCategoryImageInfoAsync(
        string apiEndpoint,
        WikimediaCategoryRule rule,
        string userAgent,
        CancellationToken cancellationToken)
    {
        var limit = Math.Clamp(rule.Limit <= 0 ? 25 : rule.Limit, 1, 50);
        var separator = apiEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var requestUrl = $"{apiEndpoint}{separator}action=query&format=json&generator=categorymembers&gcmtype=file&gcmlimit={limit}&gcmtitle={Uri.EscapeDataString(rule.Category)}&prop=imageinfo&iiprop=url|size|mime|extmetadata&iiurlwidth=960";
        if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var requestUri))
        {
            throw new InvalidDataException($"Invalid Wikimedia API endpoint '{apiEndpoint}'.");
        }

        var client = _httpClientFactory.CreateClient(HarvesterHttpClients.Upstream);
        var bytes = await UpstreamHttpHelper
            .FetchBoundedJsonBytesAsync(
                client,
                requestUri,
                userAgent,
                "wikimedia-category",
                MaxApiResponseBytes,
                static uri => !UpstreamCompliancePolicy.LooksLikeDownloadableAssetUri(uri),
                cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Deserialize(bytes, SourceManifestJsonContext.Default.WikimediaQueryResponse)
            ?? throw new InvalidDataException("Wikimedia category API response deserialized to null.");

        if (payload.Error is not null)
        {
            throw new InvalidDataException($"Wikimedia API returned error '{payload.Error.Code}': {payload.Error.Info}");
        }

        if (payload.Query?.Pages is null)
        {
            return [];
        }

        return payload.Query.Pages.Values
            .OrderBy(p => p.Title, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsSupportedRasterMime(string? mime)
        => !string.IsNullOrWhiteSpace(mime)
            && (mime.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
                || mime.Equals("image/png", StringComparison.OrdinalIgnoreCase)
                || mime.Equals("image/webp", StringComparison.OrdinalIgnoreCase));

    private static string BuildDeterministicCategoryWorkId(string prefixSeed, string normalizedFileTitle)
    {
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalizedFileTitle.ToLowerInvariant()), hash);
        var hex = Convert.ToHexStringLower(hash[..6]);
        var sb = new System.Text.StringBuilder("wiki-");
        foreach (var ch in prefixSeed)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                if (sb.Length >= 18)
                {
                    break;
                }
            }
        }

        if (sb[^1] != '-')
        {
            sb.Append('-');
        }

        sb.Append(hex);
        return sb.ToString();
    }

    private static string? TrimDescription(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240].TrimEnd() + "…";
    }

    private async Task<Dictionary<string, WikimediaPageRecord>> QueryImageInfoBatchAsync(
        string apiEndpoint,
        WikimediaSourceEntry[] batch,
        string userAgent,
        CancellationToken cancellationToken)
    {
        var titlesParam = string.Join('|', batch.Select(b => b.FileTitle));
        var separator = apiEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var requestUrl = $"{apiEndpoint}{separator}action=query&format=json&prop=imageinfo&iiprop=url|size|mime|extmetadata&iiurlwidth=960&titles={Uri.EscapeDataString(titlesParam)}";
        if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var requestUri))
        {
            throw new InvalidDataException($"Invalid Wikimedia API endpoint '{apiEndpoint}'.");
        }

        var client = _httpClientFactory.CreateClient(HarvesterHttpClients.Upstream);
        var bytes = await UpstreamHttpHelper
            .FetchBoundedJsonBytesAsync(
                client,
                requestUri,
                userAgent,
                "wikimedia-api",
                MaxApiResponseBytes,
                static uri => !UpstreamCompliancePolicy.LooksLikeDownloadableAssetUri(uri),
                cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Deserialize(bytes, SourceManifestJsonContext.Default.WikimediaQueryResponse)
            ?? throw new InvalidDataException("Wikimedia API response deserialized to null.");

        if (payload.Error is not null)
        {
            throw new InvalidDataException($"Wikimedia API returned error '{payload.Error.Code}': {payload.Error.Info}");
        }

        if (payload.Query?.Pages is null)
        {
            throw new InvalidDataException("Wikimedia API response is missing 'query.pages'.");
        }

        var byTitle = new Dictionary<string, WikimediaPageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in payload.Query.Pages.Values)
        {
            if (!string.IsNullOrWhiteSpace(page.Title))
            {
                byTitle[NormalizeFileTitle(page.Title)] = page;
            }
        }

        return byTitle;
    }

    private static bool TryFindPage(
        Dictionary<string, WikimediaPageRecord> pagesByTitle,
        string requestedTitle,
        out WikimediaPageRecord page)
        => pagesByTitle.TryGetValue(NormalizeFileTitle(requestedTitle), out page!);

    private static string NormalizeFileTitle(string title)
        => title.Trim().Replace('_', ' ');

    private static bool TryExtractAllowedLicense(
        Dictionary<string, WikimediaExtMetadataValue>? metadata,
        out string canonicalLicense,
        out string canonicalLicenseUrl)
    {
        canonicalLicense = string.Empty;
        canonicalLicenseUrl = string.Empty;
        if (metadata is null)
        {
            return false;
        }

        var shortName = metadata.TryGetValue("LicenseShortName", out var s) ? StripHtmlTags(s.GetStringValue()) : null;
        var usageTerms = metadata.TryGetValue("UsageTerms", out var u) ? StripHtmlTags(u.GetStringValue()) : null;
        var licenseField = metadata.TryGetValue("License", out var l) ? StripHtmlTags(l.GetStringValue()) : null;
        var licenseUrl = metadata.TryGetValue("LicenseUrl", out var lu) ? StripHtmlTags(lu.GetStringValue()) : null;

        // Reject immediately if ANY declared field or URL signals a prohibited, non-commercial, share-alike, or negated license.
        if (UpstreamCompliancePolicy.IsExplicitlyProhibitedLicense(shortName)
            || UpstreamCompliancePolicy.IsExplicitlyProhibitedLicense(usageTerms)
            || UpstreamCompliancePolicy.IsExplicitlyProhibitedLicense(licenseField)
            || UpstreamCompliancePolicy.IsProhibitedLicenseUrl(licenseUrl))
        {
            return false;
        }

        var hasShort = UpstreamCompliancePolicy.TryNormalizeUpstreamLicense(shortName, out var shortCanon, out var shortUrl);
        var hasUsage = UpstreamCompliancePolicy.TryNormalizeUpstreamLicense(usageTerms, out var usageCanon, out var usageUrl);

        // Reject when a populated field declares an unrecognized/non-whitelisted license or conflicts with another field.
        if (!string.IsNullOrWhiteSpace(shortName) && !hasShort)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(usageTerms) && !hasUsage)
        {
            return false;
        }

        if (hasShort && hasUsage && !string.Equals(shortCanon, usageCanon, StringComparison.Ordinal))
        {
            return false;
        }

        if (hasShort)
        {
            canonicalLicense = shortCanon;
            canonicalLicenseUrl = shortUrl;
            return true;
        }

        if (hasUsage)
        {
            canonicalLicense = usageCanon;
            canonicalLicenseUrl = usageUrl;
            return true;
        }

        return false;
    }

    private static string? ResolveCredit(
        WikimediaSourceEntry entry,
        string canonicalLicense,
        Dictionary<string, WikimediaExtMetadataValue>? metadata)
    {
        if (!string.IsNullOrWhiteSpace(entry.CreditOverride))
        {
            return entry.CreditOverride.Trim();
        }

        var isCcBy = string.Equals(canonicalLicense, "CC-BY-4.0", StringComparison.OrdinalIgnoreCase);
        if (metadata is not null)
        {
            var credit = metadata.TryGetValue("Credit", out var c) ? StripHtmlTags(c.GetStringValue()) : null;
            var artist = metadata.TryGetValue("Artist", out var a) ? StripHtmlTags(a.GetStringValue()) : null;
            var attribution = metadata.TryGetValue("Attribution", out var attr) ? StripHtmlTags(attr.GetStringValue()) : null;

            if (!string.IsNullOrWhiteSpace(attribution))
            {
                return $"{attribution} via Wikimedia Commons ({entry.FileTitle})";
            }

            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(credit))
            {
                return $"{artist} — {credit} via Wikimedia Commons ({entry.FileTitle})";
            }

            if (!string.IsNullOrWhiteSpace(artist))
            {
                return $"{artist} via Wikimedia Commons ({entry.FileTitle})";
            }

            if (!string.IsNullOrWhiteSpace(credit))
            {
                return $"{credit} via Wikimedia Commons ({entry.FileTitle})";
            }
        }

        // For CC-BY-4.0, never synthesize fake "Public Domain" credit when genuine attribution metadata is missing.
        if (isCcBy)
        {
            return null;
        }

        return $"{canonicalLicense} via Wikimedia Commons ({entry.FileTitle})";
    }

    private static string? StripHtmlTags(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var sb = new System.Text.StringBuilder(input.Length);
        var insideTag = false;
        foreach (var ch in input)
        {
            if (ch == '<')
            {
                insideTag = true;
                continue;
            }

            if (ch == '>')
            {
                insideTag = false;
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }

                continue;
            }

            if (!insideTag)
            {
                sb.Append(ch);
            }
        }

        var decoded = System.Net.WebUtility.HtmlDecode(sb.ToString()).Trim();
        return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
    }

    /// <summary>
    /// Removes Wikimedia imageinfo tracking parameters (<c>utm_*</c>) while keeping canonical file paths intact.
    /// </summary>
    internal static string StripTrackingParameters(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        if (string.IsNullOrEmpty(uri.Query))
        {
            return uri.AbsoluteUri;
        }

        var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            var key = eq < 0 ? part : part[..eq];
            if (!key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase))
            {
                kept.Add(part);
            }
        }

        var builder = new UriBuilder(uri)
        {
            Query = kept.Count == 0 ? string.Empty : string.Join('&', kept),
            Fragment = string.Empty,
        };
        return builder.Uri.AbsoluteUri;
    }
}
