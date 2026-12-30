// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Harvests open-access museum calligraphy works via IIIF Image API v2/v3 <c>info.json</c> endpoints
/// (e.g., Princeton University Art Museum, Taipei National Palace Museum Open Data/IIIF, The Met, Smithsonian, ColBase).
/// Verifies live pixel dimensions from <c>info.json</c> and never downloads or proxies image bytes.
/// </summary>
public sealed class IiifMuseumHarvester : ICalligraphyHarvester
{
    private readonly string _manifestPath;
    private readonly ILogger<IiifMuseumHarvester> _logger;

    public IiifMuseumHarvester(IOptions<CatalogOptions> options, ILogger<IiifMuseumHarvester> logger)
        : this(options.Value.IiifManifestPath, logger)
    {
    }

    public IiifMuseumHarvester(string manifestPath, ILogger<IiifMuseumHarvester> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        ArgumentNullException.ThrowIfNull(logger);
        _manifestPath = manifestPath;
        _logger = logger;
    }

    public string Name => "iiif-museums";

    public string Description => "Open-access museum IIIF Image API v2/v3 calligraphy works with live info.json dimension verification.";

    public int Priority => 600;

    public async Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken)
    {
        var fullPath = CatalogOptions.ResolveBundledInputPath(_manifestPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"IIIF museum manifest '{fullPath}' (configured '{_manifestPath}') was not found.", fullPath);
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        var envelope = JsonSerializer.Deserialize(bytes, SourceManifestJsonContext.Default.IiifSourceManifestEnvelope)
            ?? throw new InvalidDataException("IIIF source manifest deserialized to null.");

        if (envelope.Works is not { ValueKind: JsonValueKind.Array } worksArray)
        {
            throw new InvalidDataException("IIIF source manifest 'works' must be a JSON array.");
        }

        var candidates = new List<HarvestedWorkCandidate>(worksArray.GetArrayLength());
        var transientFailedIds = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;

        foreach (var element in worksArray.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            IiifSourceEntry? entry;
            try
            {
                entry = element.Deserialize(SourceManifestJsonContext.Default.IiifSourceEntry);
                if (entry is null)
                {
                    skipped++;
                    continue;
                }
            }
            catch (JsonException ex)
            {
                skipped++;
                _logger.LogWarning(ex, "Skipping malformed IIIF manifest entry.");
                continue;
            }

            try
            {
                if (!UpstreamCompliancePolicy.TryNormalizeUpstreamLicense(entry.License, out var canonicalLicense, out var defaultLicenseUrl))
                {
                    skipped++;
                    _logger.LogWarning(
                        "IIIF work '{WorkId}' from '{Institution}' rejected due to disallowed license '{License}'.",
                        entry.Id,
                        entry.Institution,
                        entry.License);
                    continue;
                }

                var rawUrls = ResolveInfoJsonUrls(entry);
                if (rawUrls.Length == 0)
                {
                    skipped++;
                    _logger.LogWarning("IIIF work '{WorkId}' declares neither infoJsonUrl nor infoJsonUrls.", entry.Id);
                    continue;
                }

                var infoUris = new List<Uri>(rawUrls.Length);
                var hasInvalidUri = false;
                for (var i = 0; i < rawUrls.Length; i++)
                {
                    var assetId = rawUrls.Length == 1 ? "scroll-main" : $"scroll-{i + 1:D2}";
                    if (!UpstreamCompliancePolicy.TryParseSupportedHttpUri(rawUrls[i], out var parsedInfoUri))
                    {
                        hasInvalidUri = true;
                        _logger.LogWarning("IIIF work '{WorkId}' declares invalid infoJsonUrl '{Url}'.", entry.Id, rawUrls[i]);
                        break;
                    }

                    UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(parsedInfoUri!, assetId);
                    infoUris.Add(parsedInfoUri!);
                }

                if (hasInvalidUri)
                {
                    skipped++;
                    continue;
                }

                var isMultiAsset = infoUris.Count > 1;
                var verifiedParts = new List<(Uri InfoUri, IiifImageInfoDocument Info)>(infoUris.Count);
                var transientFailure = false;
                foreach (var infoUri in infoUris)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var info = await context.Verifier
                            .FetchIiifInfoAsync(infoUri, context.UserAgent, cancellationToken)
                            .ConfigureAwait(false);
                        verifiedParts.Add((infoUri, info));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or TimeoutException or JsonException or InvalidDataException)
                    {
                        // Never emit a partial scroll when any segment fails; preserve previously verified SQLite record.
                        transientFailure = true;
                        transientFailedIds.Add(entry.Id);
                        _logger.LogWarning(
                            ex,
                            "Inconclusive or transient upstream response for IIIF work '{WorkId}' ({InfoUrl}); preserving previously verified SQLite record.",
                            entry.Id,
                            infoUri.AbsoluteUri);
                        break;
                    }
                }

                if (transientFailure)
                {
                    skipped++;
                    continue;
                }

                var upstreamAssets = new List<CopybookUpstreamAsset>(verifiedParts.Count);
                var nextPageNumber = 1;
                for (var i = 0; i < verifiedParts.Count; i++)
                {
                    var (partUri, partInfo) = verifiedParts[i];
                    var assetId = isMultiAsset ? $"scroll-{i + 1:D2}" : "scroll-main";
                    var cropRect = isMultiAsset ? null : entry.CropRect;
                    var (targetHeight, segments) = PageSegmentPlanner.PlanSegments(
                        partInfo.Width,
                        partInfo.Height,
                        cropRect,
                        entry.TargetHeight,
                        entry.ReadingDirection,
                        startPageNumber: nextPageNumber,
                        keepSinglePageWhenWithinBounds: isMultiAsset);

                    nextPageNumber += segments.Count;
                    upstreamAssets.Add(new CopybookUpstreamAsset
                    {
                        AssetId = assetId,
                        RefWidth = partInfo.Width,
                        RefHeight = partInfo.Height,
                        Sources =
                        [
                            new CopybookUpstreamSource
                            {
                                Kind = CopybookUpstreamSourceKind.IiifInfo,
                                Url = partUri.AbsoluteUri,
                                RequiresUserAgent = entry.RequiresUserAgent,
                            },
                        ],
                        CropRect = cropRect,
                        TargetHeight = targetHeight,
                        PageSegments = segments,
                    });
                }

                var totalPages = nextPageNumber - 1;
                var firstPart = verifiedParts[0];

                var licenseUrl = UpstreamCompliancePolicy.TryParseSupportedHttpUri(entry.LicenseUrl, out var parsedLicenseUri)
                    ? parsedLicenseUri!.AbsoluteUri
                    : defaultLicenseUrl;

                var modifications = !string.IsNullOrWhiteSpace(entry.Modifications)
                    ? entry.Modifications
                    : isMultiAsset
                        ? $"IIIF info.json dimensions verified across all {verifiedParts.Count} ordered scroll segments ({totalPages} pages); client fetches regions directly."
                        : $"IIIF info.json dimensions verified ({firstPart.Info.Width}x{firstPart.Info.Height}) and segmented into {totalPages} ordered page(s); client fetches regions directly.";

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
                            Collection = entry.Collection ?? entry.Institution,
                            Language = entry.Language,
                            Description = entry.Description,
                        },
                        Attribution = new CallipackAttribution
                        {
                            License = canonicalLicense,
                            LicenseUrl = licenseUrl,
                            Credit = entry.Credit,
                            SourceUrl = entry.SourceUrl,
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
                    UpstreamAssets = upstreamAssets,
                };

                RecipeValidator.ValidateRecipe(recipe);
                var rawCoverUrl = !string.IsNullOrWhiteSpace(entry.CoverUrl)
                    ? entry.CoverUrl
                    : BuildIiifPreviewCoverUrl(firstPart.Info, firstPart.InfoUri);
                var validatedCoverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(rawCoverUrl, recipe.AcquisitionMode, recipe.Id);

                candidates.Add(new HarvestedWorkCandidate
                {
                    Recipe = recipe,
                    SourceKey = $"{entry.Institution}:{firstPart.InfoUri.AbsoluteUri}",
                    EstimatedDownloadBytes = null,
                    CoverUrl = validatedCoverUrl,
                    VerifiedAt = context.HarvestTimestamp,
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException)
            {
                skipped++;
                _logger.LogWarning(
                    ex,
                    "Skipping IIIF work '{WorkId}' ({InfoUrl}) due to compliance or local recipe validation error.",
                    entry.Id,
                    entry.InfoJsonUrl ?? (entry.InfoJsonUrls is { Count: > 0 } ? entry.InfoJsonUrls[0] : null));
            }
        }

        return new HarvesterResult
        {
            Candidates = candidates,
            SkippedCount = skipped,
            TransientFailedWorkIds = transientFailedIds,
        };
    }

    private static string[] ResolveInfoJsonUrls(IiifSourceEntry entry)
    {
        if (entry.InfoJsonUrls is { Count: > 0 })
        {
            return entry.InfoJsonUrls
                .Where(static u => !string.IsNullOrWhiteSpace(u))
                .Select(static u => u.Trim())
                .ToArray();
        }

        return string.IsNullOrWhiteSpace(entry.InfoJsonUrl)
            ? []
            : [entry.InfoJsonUrl.Trim()];
    }

    private static string? BuildIiifPreviewCoverUrl(IiifImageInfoDocument info, Uri infoUri)
    {
        var serviceBase = ResolveServiceBase(info, infoUri);
        if (string.IsNullOrWhiteSpace(serviceBase) || info.Width <= 0 || info.Height <= 0)
        {
            return null;
        }

        // Crop a clean 16:10 representative region for wide handscrolls or tall hanging scrolls so card previews show crisp calligraphy strokes.
        string region;
        if (info.Width > info.Height * 1.8)
        {
            var cropW = Math.Clamp((int)Math.Round(info.Height * 1.6), 1, info.Width);
            var cropX = Math.Max(0, (info.Width - cropW) / 2);
            region = FormattableString.Invariant($"{cropX},0,{cropW},{info.Height}");
        }
        else if (info.Height > info.Width * 1.45)
        {
            var cropH = Math.Clamp((int)Math.Round(info.Width / 1.6), 1, info.Height);
            var cropY = Math.Max(0, (info.Height - cropH) / 3);
            region = FormattableString.Invariant($"0,{cropY},{info.Width},{cropH}");
        }
        else
        {
            region = "full";
        }

        return $"{serviceBase}/{region}/640,/0/default.jpg";
    }

    private static string ResolveServiceBase(IiifImageInfoDocument info, Uri infoUri)
    {
        var declared = !string.IsNullOrWhiteSpace(info.Id) ? info.Id.Trim() : info.LegacyId?.Trim();
        if (!string.IsNullOrWhiteSpace(declared)
            && UpstreamCompliancePolicy.TryParseSupportedHttpUri(declared, out var parsed))
        {
            return parsed!.AbsoluteUri.TrimEnd('/');
        }

        var path = infoUri.GetLeftPart(UriPartial.Path);
        const string suffix = "/info.json";
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^suffix.Length];
        }

        return path.TrimEnd('/');
    }
}
