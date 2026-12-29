// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;
using System.Buffers;
using System.Net;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Compliance-enforcing HTTP helper for metadata-only harvesting.
/// Handles redirects hop-by-hop (blocking HTTPS downgrades, blocked hosts, and token parameters),
/// enforces JSON Content-Type before reading metadata bodies, and applies bounded streaming + read deadlines.
/// Never issues GET requests to image URLs.
/// </summary>
internal static class UpstreamHttpHelper
{
    public const int MaxRedirects = 5;
    public static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan DefaultReadIdleTimeout = TimeSpan.FromSeconds(15);

    public static async Task<HttpResponseMessage> SendHeadWithComplianceAsync(
        HttpClient client,
        Uri initialUri,
        string userAgent,
        string assetId,
        CancellationToken cancellationToken)
    {
        UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(initialUri, assetId);

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(DefaultOperationTimeout);

        var currentUri = initialUri;
        for (var hop = 0; ; hop++)
        {
            overallCts.Token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Head, currentUri);
            request.Headers.UserAgent.ParseAdd(userAgent);

            var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, overallCts.Token)
                .ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                var nextUri = ResolveAndValidateRedirect(currentUri, response, hop, assetId);
                response.Dispose();
                currentUri = nextUri;
                continue;
            }

            return response;
        }
    }

    public static async Task<byte[]> FetchBoundedJsonBytesAsync(
        HttpClient client,
        Uri initialUri,
        string userAgent,
        string contextId,
        int maxBytes,
        Func<Uri, bool> isAllowedMetadataUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isAllowedMetadataUri);
        ValidateMetadataEndpointUri(initialUri, contextId, isAllowedMetadataUri);

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(DefaultOperationTimeout);

        var currentUri = initialUri;
        for (var hop = 0; ; hop++)
        {
            overallCts.Token.ThrowIfCancellationRequested();
            ValidateMetadataEndpointUri(currentUri, contextId, isAllowedMetadataUri);

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.ParseAdd(userAgent);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("application/ld+json");

            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, overallCts.Token)
                .ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                var nextUri = ResolveAndValidateRedirect(currentUri, response, hop, contextId);
                ValidateMetadataEndpointUri(nextUri, contextId, isAllowedMetadataUri);
                currentUri = nextUri;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Metadata endpoint '{currentUri.GetLeftPart(UriPartial.Path)}' returned HTTP {(int)response.StatusCode}.",
                    null,
                    response.StatusCode);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!IsAllowedJsonMediaType(mediaType))
            {
                throw new InvalidDataException(
                    $"Metadata endpoint '{currentUri.GetLeftPart(UriPartial.Path)}' returned non-JSON Content-Type '{mediaType ?? "<missing>"}'; refusing to read body.");
            }

            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            {
                throw new InvalidDataException(
                    $"Metadata JSON response from '{currentUri.GetLeftPart(UriPartial.Path)}' exceeds {maxBytes} byte limit (declared {declared}).");
            }

            using var stream = await response.Content.ReadAsStreamAsync(overallCts.Token).ConfigureAwait(false);
            return await ReadStreamBoundedAsync(stream, maxBytes, response.Content.Headers.ContentLength, overallCts.Token).ConfigureAwait(false);
        }
    }

    private static void ValidateMetadataEndpointUri(Uri uri, string contextId, Func<Uri, bool> isAllowedMetadataUri)
    {
        UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(uri, contextId);
        if (!isAllowedMetadataUri(uri))
        {
            throw new InvalidDataException(
                $"Metadata endpoint URI '{uri.GetLeftPart(UriPartial.Path)}' is not an approved metadata resource (refusing GET on potential image/archive URL).");
        }
    }

    private static bool IsAllowedJsonMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/ld+json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("text/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static Uri ResolveAndValidateRedirect(Uri currentUri, HttpResponseMessage response, int hop, string contextId)
    {
        if (response.Headers.Location is null)
        {
            throw new HttpRequestException("Redirect response is missing Location header.", null, response.StatusCode);
        }

        if (hop >= MaxRedirects)
        {
            throw new HttpRequestException($"Exceeded maximum redirect limit ({MaxRedirects}).", null, response.StatusCode);
        }

        if (!Uri.TryCreate(currentUri, response.Headers.Location, out var nextUri))
        {
            throw new InvalidDataException($"Invalid redirect Location '{response.Headers.Location}'.");
        }

        if (currentUri.Scheme == Uri.UriSchemeHttps && nextUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException($"HTTPS downgrade redirect to '{nextUri}' is not permitted.");
        }

        UpstreamCompliancePolicy.ValidateDirectDownloadSourceUri(nextUri, contextId);
        return nextUri;
    }

    private static async Task<byte[]> ReadStreamBoundedAsync(
        Stream stream,
        int maxBytes,
        long? declaredLength,
        CancellationToken overallToken)
    {
        var initialCapacity = declaredLength is > 0 and <= 262_144 ? (int)declaredLength.Value : 16_384;
        using var output = new MemoryStream(initialCapacity);
        var buffer = ArrayPool<byte>.Shared.Rent(32_768);
        try
        {
            var totalRead = 0;
            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(overallToken);
                readCts.CancelAfter(DefaultReadIdleTimeout);

                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (read > maxBytes - totalRead)
                {
                    throw new InvalidDataException($"Metadata JSON response exceeded maximum allowed size of {maxBytes} bytes.");
                }

                output.Write(buffer, 0, read);
                totalRead += read;
            }

            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
