// Copyright (c) Richasy. All rights reserved.

using Microsoft.Net.Http.Headers;
using Richasy.CalligraphyCatelog.Core.Query;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Richasy.CalligraphyCatelog.Server;

/// <summary>
/// Strong ETag and conditional <c>If-None-Match</c> (304 Not Modified) response helpers
/// for zero-reflection pre-serialized and dynamic UTF-8 JSON payloads.
/// </summary>
internal static class HttpCaching
{
    public const string PublicCacheControl = "public, max-age=300, stale-while-revalidate=600";
    public const string StaticCatalogCacheControl = "public, max-age=300, stale-while-revalidate=900";
    public const string RecipeCacheControl = "public, max-age=3600, stale-while-revalidate=86400";
    public const string JsonContentType = "application/json; charset=utf-8";

    public static bool IsNotModified(HttpRequest request, string strongETag)
    {
        var headerValues = request.Headers.IfNoneMatch;
        if (headerValues.Count == 0)
        {
            return false;
        }

        foreach (var rawHeader in headerValues)
        {
            if (string.IsNullOrWhiteSpace(rawHeader))
            {
                continue;
            }

            if (rawHeader.Trim() == "*")
            {
                return true;
            }

            if (EntityTagHeaderValue.TryParseList([rawHeader], out var parsedList))
            {
                foreach (var candidate in parsedList)
                {
                    if (candidate.Tag.Equals(strongETag, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            else
            {
                foreach (var token in rawHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var normalized = token.StartsWith("W/", StringComparison.Ordinal) ? token[2..] : token;
                    if (string.Equals(normalized, strongETag, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public static bool TryNegotiateEncoding(HttpRequest request, out ResponseEncoding selected)
    {
        selected = ResponseEncoding.Identity;
        var headerValues = request.Headers.AcceptEncoding;
        if (headerValues.Count == 0)
        {
            return true;
        }

        var hasAnyToken = false;
        double brQ = -1;
        double gzipQ = -1;
        double identityQ = -1;
        double wildcardQ = -1;

        foreach (var raw in headerValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (StringWithQualityHeaderValue.TryParseList([raw], out var parsed))
            {
                foreach (var item in parsed)
                {
                    hasAnyToken = true;
                    var q = item.Quality ?? 1.0;
                    if (item.Value.Equals("br", StringComparison.OrdinalIgnoreCase))
                    {
                        brQ = Math.Max(brQ, q);
                    }
                    else if (item.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase))
                    {
                        gzipQ = Math.Max(gzipQ, q);
                    }
                    else if (item.Value.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    {
                        identityQ = Math.Max(identityQ, q);
                    }
                    else if (item.Value.Equals("*", StringComparison.Ordinal))
                    {
                        wildcardQ = Math.Max(wildcardQ, q);
                    }
                }
            }
        }

        if (!hasAnyToken)
        {
            return true;
        }

        // RFC 9110 §12.5.3: identity is acceptable unless explicitly excluded via identity;q=0 or *;q=0.
        var effectiveBr = brQ >= 0 ? brQ : (wildcardQ >= 0 ? wildcardQ : 0.0);
        var effectiveGzip = gzipQ >= 0 ? gzipQ : (wildcardQ >= 0 ? wildcardQ : 0.0);
        var effectiveIdentity = identityQ >= 0 ? identityQ : (wildcardQ >= 0 ? wildcardQ : 1.0);

        // Select highest quality; break ties in preference order br > gzip > identity.
        var bestQ = 0.0;
        var found = false;

        if (effectiveBr > bestQ)
        {
            bestQ = effectiveBr;
            selected = ResponseEncoding.Brotli;
            found = true;
        }

        if (effectiveGzip > bestQ)
        {
            bestQ = effectiveGzip;
            selected = ResponseEncoding.Gzip;
            found = true;
        }

        if (effectiveIdentity > bestQ)
        {
            bestQ = effectiveIdentity;
            selected = ResponseEncoding.Identity;
            found = true;
        }

        return found;
    }

    public static Task WriteEncodedPayloadAsync(
        HttpContext context,
        EncodedPayload payload,
        string cacheControl)
    {
        if (!TryNegotiateEncoding(context.Request, out var encoding))
        {
            return WriteNotAcceptableAsync(context);
        }

        var representation = payload.Select(encoding);
        return WriteRepresentationAsync(context, representation, cacheControl);
    }

    public static Task WriteDynamicCachedJsonAsync<T>(
        HttpContext context,
        T payload,
        JsonTypeInfo<T> jsonTypeInfo,
        string cacheControl)
    {
        if (!TryNegotiateEncoding(context.Request, out var encoding))
        {
            return WriteNotAcceptableAsync(context);
        }

        var identityBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonTypeInfo);
        var representation = EncodedPayload.CreateSingle(identityBytes, encoding);
        return WriteRepresentationAsync(context, representation, cacheControl);
    }

    private static Task WriteNotAcceptableAsync(HttpContext context)
    {
        context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
        return WriteJsonAsync(
            context,
            StatusCodes.Status406NotAcceptable,
            new Contracts.ApiErrorResponse("not_acceptable", "Requested Accept-Encoding is not supported; supported encodings are br, gzip, and identity."),
            Contracts.CatalogJsonContext.Default.ApiErrorResponse);
    }

    private static async Task WriteRepresentationAsync(
        HttpContext context,
        EncodedRepresentation representation,
        string cacheControl)
    {
        context.Response.Headers.ETag = representation.StrongETag;
        context.Response.Headers.CacheControl = cacheControl;
        context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
        if (representation.ContentEncodingHeader is not null)
        {
            context.Response.Headers.ContentEncoding = representation.ContentEncodingHeader;
        }

        if (IsNotModified(context.Request, representation.StrongETag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = JsonContentType;
        context.Response.ContentLength = representation.Bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(representation.Bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }

    public static async Task WriteServiceUnavailableAsync(HttpContext context, string message)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.RetryAfter = "5";
        await WriteJsonAsync(
            context,
            StatusCodes.Status503ServiceUnavailable,
            new Contracts.ApiErrorResponse("catalog_warming_up", message),
            Contracts.CatalogJsonContext.Default.ApiErrorResponse).ConfigureAwait(false);
    }

    public static async Task WriteJsonAsync<T>(
        HttpContext context,
        int statusCode,
        T payload,
        JsonTypeInfo<T> jsonTypeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonTypeInfo);
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = JsonContentType;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
