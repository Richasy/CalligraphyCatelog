// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging;
using Richasy.CalligraphyCatelog.Contracts;
using System.Net;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Verification outcome for an upstream recipe's declared image/IIIF metadata endpoints.
/// </summary>
public sealed record UpstreamVerificationResult(
    bool Succeeded,
    long? DetectedDownloadBytes,
    string? FailureReason,
    bool IsTransientFailure);

/// <summary>
/// Verifies upstream image reachability and IIIF <c>info.json</c> dimensions without downloading or storing image bytes.
/// </summary>
public interface IUpstreamImageVerifier
{
    Task<UpstreamVerificationResult> VerifyRecipeAsync(
        CopybookRecipeDocument recipe,
        string userAgent,
        CancellationToken cancellationToken);

    Task<IiifImageInfoDocument> FetchIiifInfoAsync(
        Uri infoUri,
        string userAgent,
        CancellationToken cancellationToken);
}

/// <summary>
/// HTTP metadata-only verifier (uses HEAD / Range 0-0 for direct images and bounded GET for IIIF <c>info.json</c>).
/// </summary>
public sealed class HttpUpstreamImageVerifier : IUpstreamImageVerifier
{
    public const int MaxIiifInfoBytes = 1024 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HttpUpstreamImageVerifier> _logger;

    public HttpUpstreamImageVerifier(
        IHttpClientFactory httpClientFactory,
        ILogger<HttpUpstreamImageVerifier> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<UpstreamVerificationResult> VerifyRecipeAsync(
        CopybookRecipeDocument recipe,
        string userAgent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (recipe.AcquisitionMode == CopybookAcquisitionMode.LocalFileMatch)
        {
            return new UpstreamVerificationResult(Succeeded: true, DetectedDownloadBytes: null, FailureReason: null, IsTransientFailure: false);
        }

        long totalBytes = 0;
        var hasAnyBytes = false;

        foreach (var asset in recipe.UpstreamAssets)
        {
            var assetVerified = false;
            var sawTransientFailure = false;
            string? lastError = null;

            foreach (var source in asset.Sources)
            {
                try
                {
                    var uri = new Uri(source.Url.Trim(), UriKind.Absolute);
                    UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(uri, asset.AssetId);

                    if (source.Kind == CopybookUpstreamSourceKind.IiifInfo)
                    {
                        var info = await FetchIiifInfoAsync(uri, userAgent, cancellationToken).ConfigureAwait(false);
                        if (info.Width != asset.RefWidth || info.Height != asset.RefHeight)
                        {
                            lastError = $"IIIF info.json dimensions ({info.Width}x{info.Height}) do not match declared ({asset.RefWidth}x{asset.RefHeight}) for asset '{asset.AssetId}'.";
                            continue;
                        }

                        assetVerified = true;
                        break;
                    }

                    var (ok, contentLength, error, isTransient) = await ProbeImageHeadOnlyAsync(uri, userAgent, asset.AssetId, cancellationToken).ConfigureAwait(false);
                    if (ok)
                    {
                        if (contentLength is > 0)
                        {
                            totalBytes += contentLength.Value;
                            hasAnyBytes = true;
                        }

                        assetVerified = true;
                        break;
                    }

                    sawTransientFailure |= isTransient;
                    lastError = error;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (InvalidDataException ex)
                {
                    lastError = ex.Message;
                    _logger.LogDebug(ex, "Upstream compliance/metadata validation error for asset '{AssetId}' source '{Url}'.", asset.AssetId, source.Url);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or TimeoutException or JsonException)
                {
                    sawTransientFailure = true;
                    lastError = ex.Message;
                    _logger.LogDebug(ex, "Transient upstream error while verifying asset '{AssetId}' source '{Url}'.", asset.AssetId, source.Url);
                }
            }

            if (!assetVerified)
            {
                return new UpstreamVerificationResult(
                    Succeeded: false,
                    DetectedDownloadBytes: null,
                    FailureReason: lastError ?? $"No reachable upstream source for asset '{asset.AssetId}'.",
                    IsTransientFailure: sawTransientFailure);
            }
        }

        return new UpstreamVerificationResult(
            Succeeded: true,
            DetectedDownloadBytes: hasAnyBytes ? totalBytes : null,
            FailureReason: null,
            IsTransientFailure: false);
    }

    public async Task<IiifImageInfoDocument> FetchIiifInfoAsync(
        Uri infoUri,
        string userAgent,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HarvesterHttpClients.Upstream);
        var bytes = await UpstreamHttpHelper
            .FetchBoundedJsonBytesAsync(
                client,
                infoUri,
                userAgent,
                "iiif-info",
                MaxIiifInfoBytes,
                static uri => uri.AbsolutePath.EndsWith("/info.json", StringComparison.OrdinalIgnoreCase),
                cancellationToken)
            .ConfigureAwait(false);

        var info = JsonSerializer.Deserialize(bytes, CatalogJsonContext.Default.IiifImageInfoDocument)
            ?? throw new InvalidDataException("IIIF info.json deserialized to null.");

        if (info.Width <= 0 || info.Height <= 0)
        {
            throw new InvalidDataException($"IIIF info.json declared invalid dimensions ({info.Width}x{info.Height}).");
        }

        var declaredServiceId = !string.IsNullOrWhiteSpace(info.Id) ? info.Id.Trim() : info.LegacyId?.Trim();
        if (!string.IsNullOrWhiteSpace(declaredServiceId))
        {
            if (!UpstreamCompliancePolicy.TryParseSupportedHttpUri(declaredServiceId, out var serviceUri))
            {
                throw new InvalidDataException($"IIIF info.json declares invalid service id '{declaredServiceId}'.");
            }

            UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(serviceUri!, "iiif-service-id");
        }

        return info;
    }

    private async Task<(bool Ok, long? ContentLength, string? Error, bool IsTransient)> ProbeImageHeadOnlyAsync(
        Uri uri,
        string userAgent,
        string assetId,
        CancellationToken cancellationToken)
    {
        // Strict zero-image-download boundary: HEAD only; never issue GET/Range to image URLs.
        var client = _httpClientFactory.CreateClient(HarvesterHttpClients.Upstream);
        using var response = await UpstreamHttpHelper
            .SendHeadWithComplianceAsync(client, uri, userAgent, assetId, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var isTransient = status >= 500
                || response.StatusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.NotImplemented;
            return (false, null, $"Upstream HEAD returned HTTP {status}.", isTransient);
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(mediaType)
            && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, $"Unexpected upstream Content-Type '{mediaType}'; expected image/*.", false);
        }

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > RecipeValidator.MaxUpstreamAssetBytes)
        {
            return (false, null, $"Upstream asset exceeds Rodel.Reader per-asset limit ({RecipeValidator.MaxUpstreamAssetBytes} bytes).", false);
        }

        return (true, contentLength, null, false);
    }
}

public static class HarvesterHttpClients
{
    public const string Upstream = "CalligraphyUpstream";
}
