// Copyright (c) Richasy. All rights reserved.

using System.Collections.Frozen;

namespace Richasy.CalligraphyCatelog.Contracts;

/// <summary>
/// Enforces the Rodel.Reader v1 upstream open-license allowlist, attribution completeness,
/// HTTP(S) URI hygiene, and closed-platform/credential-token blocking rules.
/// </summary>
public static class UpstreamCompliancePolicy
{
    private static readonly FrozenSet<string> AllowedOpenLicenses = new[]
    {
        "CC0-1.0",
        "CC0",
        "PD-Art",
        "Public Domain",
        "CC-BY-4.0",
        "CC BY 4.0",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ExactCc0Tokens = new[]
    {
        "CC0",
        "CC0 1.0",
        "CC0-1.0",
        "CC0 1.0 Universal",
        "Creative Commons Zero v1.0 Universal",
        "Creative Commons Zero, Public Domain Dedication",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ExactPublicDomainTokens = new[]
    {
        "PD-Art",
        "Public Domain",
        "PD",
        "PDM",
        "PDM 1.0",
        "Public Domain Mark 1.0",
        "PD-old",
        "PD-old-70",
        "PD-old-100",
        "PD-old-auto",
        "PD-old-auto-1923",
        "PD-old-auto-expired",
        "PD-China",
        "PD-US",
        "PD-US-expired",
        "PD-1923",
        "PD-Art-100",
        "PD-Art-70",
        "PD-scan",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ExactCcBy40Tokens = new[]
    {
        "CC-BY-4.0",
        "CC BY 4.0",
        "CC-BY 4.0",
        "Creative Commons Attribution 4.0",
        "Creative Commons Attribution 4.0 International",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] ProhibitedLicenseFragments =
    [
        "non-commercial",
        "noncommercial",
        "no-deriv",
        "noderiv",
        "share-alike",
        "sharealike",
        "all rights reserved",
        "copyrighted",
        "fair use",
        "not public domain",
        "not in the public domain",
        "no free license",
        "restricted",
        "disputed",
        "unknown",
        "gfdl",
        "by-nc",
        "by nc",
        "by-nd",
        "by nd",
        "by-sa",
        "by sa",
    ];

    private static readonly string[] DownloadableAssetExtensions =
    [
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp",
        ".tif", ".tiff", ".avif", ".svg", ".pdf", ".djvu",
        ".zip", ".callipack",
    ];

    private static readonly FrozenSet<string> DisallowedQueryTokenParameters = new[]
    {
        "token",
        "access_token",
        "auth",
        "sig",
        "signature",
        "expires",
        "x-amz-signature",
        "x-amz-security-token",
        "key",
        "apikey",
        "api_key",
        "session",
        "ticket",
        "cookie",
        "jwt",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] DisallowedUpstreamHosts =
    [
        "minghuaji.dpm.org.cn",
        "ltfc.net",
        "read.nlc.cn",
        "pan.baidu.com",
        "alipan.com",
        "aliyundrive.com",
        "115.com",
        "pan.quark.cn",
        "quark.cn",
        "drive.google.com",
        "onedrive.live.com",
        "dropbox.com",
        "mega.nz",
    ];

    public static bool IsAllowedOpenLicense(string? license)
        => !string.IsNullOrWhiteSpace(license) && AllowedOpenLicenses.Contains(license.Trim());

    /// <summary>
    /// Detects explicitly prohibited non-commercial, no-derivatives, copyrighted, or negated license declarations.
    /// </summary>
    public static bool IsExplicitlyProhibitedLicense(string? rawLicense)
    {
        if (string.IsNullOrWhiteSpace(rawLicense))
        {
            return false;
        }

        var trimmed = rawLicense.Trim();
        var lowered = trimmed.ToLowerInvariant();
        foreach (var fragment in ProhibitedLicenseFragments)
        {
            if (lowered.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        var tokens = trimmed.Split([' ', '-', '_', '/', ',', ';', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (token.Equals("nc", StringComparison.OrdinalIgnoreCase)
                || token.Equals("nd", StringComparison.OrdinalIgnoreCase)
                || token.Equals("sa", StringComparison.OrdinalIgnoreCase)
                || token.Equals("not", StringComparison.OrdinalIgnoreCase)
                || token.Equals("disputed", StringComparison.OrdinalIgnoreCase)
                || token.Equals("prohibited", StringComparison.OrdinalIgnoreCase)
                || token.Equals("copyright", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsProhibitedLicenseUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        var lowered = rawUrl.Trim().ToLowerInvariant();
        return lowered.Contains("/by-nc", StringComparison.Ordinal)
            || lowered.Contains("/by-nd", StringComparison.Ordinal)
            || lowered.Contains("/by-sa", StringComparison.Ordinal)
            || lowered.Contains("noncommercial", StringComparison.Ordinal)
            || lowered.Contains("noderiv", StringComparison.Ordinal)
            || lowered.Contains("sharealike", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true if the URI path or host points to a downloadable image/archive/IIIF media endpoint
    /// rather than a pure informational web page or metadata API.
    /// </summary>
    public static bool LooksLikeDownloadableAssetUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var path = uri.AbsolutePath;
        foreach (var ext in DownloadableAssetExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (uri.Host.Equals("upload.wikimedia.org", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (path.Contains("/iiif/", StringComparison.OrdinalIgnoreCase)
            && (path.EndsWith("/info.json", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/default.", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Strictly maps known open/public-domain museum and Wikimedia license labels to canonical protocol identifiers
    /// (<c>PD-Art</c>, <c>CC0-1.0</c>, <c>CC-BY-4.0</c>). Uses explicit canonical allowlists only.
    /// </summary>
    public static bool TryNormalizeUpstreamLicense(string? rawLicense, out string canonicalLicense, out string canonicalLicenseUrl)
    {
        canonicalLicense = string.Empty;
        canonicalLicenseUrl = string.Empty;

        if (string.IsNullOrWhiteSpace(rawLicense) || IsExplicitlyProhibitedLicense(rawLicense))
        {
            return false;
        }

        var trimmed = rawLicense.Trim();

        if (ExactCc0Tokens.Contains(trimmed))
        {
            canonicalLicense = "CC0-1.0";
            canonicalLicenseUrl = "https://creativecommons.org/publicdomain/zero/1.0/";
            return true;
        }

        if (ExactPublicDomainTokens.Contains(trimmed))
        {
            canonicalLicense = "PD-Art";
            canonicalLicenseUrl = "https://creativecommons.org/publicdomain/mark/1.0/";
            return true;
        }

        if (ExactCcBy40Tokens.Contains(trimmed))
        {
            canonicalLicense = "CC-BY-4.0";
            canonicalLicenseUrl = "https://creativecommons.org/licenses/by/4.0/";
            return true;
        }

        return false;
    }

    public static bool IsSupportedHttpUri(Uri uri)
        => uri.IsAbsoluteUri
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host)
            && uri.UserInfo.Length == 0
            && uri.Fragment.Length == 0;

    public static bool TryParseSupportedHttpUri(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw)
            || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var parsed)
            || !IsSupportedHttpUri(parsed))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static void ValidateComplianceBoundary(CopybookRecipeDocument recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var attribution = recipe.Manifest.Attribution;

        if (recipe.AcquisitionMode == CopybookAcquisitionMode.LocalFileMatch)
        {
            if (attribution is not null)
            {
                if (IsExplicitlyProhibitedLicense(attribution.License)
                    || IsProhibitedLicenseUrl(attribution.LicenseUrl))
                {
                    throw new InvalidDataException(
                        $"License '{attribution.License}' is prohibited even for local-file-match copybook recipes.");
                }

                ValidateOptionalPublishedUri(attribution.LicenseUrl, "attribution.licenseUrl", disallowDownloadableAssets: true);
                ValidateOptionalPublishedUri(attribution.SourceUrl, "attribution.sourceUrl", disallowDownloadableAssets: true);
            }

            return;
        }

        if (attribution is null)
        {
            throw new InvalidDataException(
                "Direct-download recipes require an explicit manifest 'attribution' with an open or public-domain license.");
        }

        var license = attribution.License?.Trim();
        if (!IsAllowedOpenLicense(license)
            || IsExplicitlyProhibitedLicense(license)
            || IsProhibitedLicenseUrl(attribution.LicenseUrl))
        {
            throw new InvalidDataException(
                $"License '{attribution.License}' is not allowed for direct-download copybook recipes; only public-domain, CC0, or CC-BY-4.0 licenses are permitted.");
        }

        ValidateOptionalPublishedUri(attribution.LicenseUrl, "attribution.licenseUrl", disallowDownloadableAssets: false);
        ValidateOptionalPublishedUri(attribution.SourceUrl, "attribution.sourceUrl", disallowDownloadableAssets: false);

        var isCcBy = string.Equals(license, "CC-BY-4.0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(license, "CC BY 4.0", StringComparison.OrdinalIgnoreCase);
        if (isCcBy)
        {
            if (string.IsNullOrWhiteSpace(attribution.Credit))
            {
                throw new InvalidDataException("CC-BY-4.0 direct-download recipes require a non-empty manifest 'attribution.credit'.");
            }

            if (!TryParseSupportedHttpUri(attribution.LicenseUrl, out var licenseUri))
            {
                throw new InvalidDataException("CC-BY-4.0 direct-download recipes require a valid HTTP(S) manifest 'attribution.licenseUrl'.");
            }

            ValidateDirectDownloadSourceUri(licenseUri!, "attribution.licenseUrl");

            if (!TryParseSupportedHttpUri(attribution.SourceUrl, out var sourceUri))
            {
                throw new InvalidDataException("CC-BY-4.0 direct-download recipes require a valid HTTP(S) manifest 'attribution.sourceUrl'.");
            }

            ValidateDirectDownloadSourceUri(sourceUri!, "attribution.sourceUrl");

            if (string.IsNullOrWhiteSpace(attribution.Modifications))
            {
                throw new InvalidDataException("CC-BY-4.0 direct-download recipes require a non-empty manifest 'attribution.modifications'.");
            }
        }
    }

    /// <summary>
    /// Validates optional secondary <c>coverUrl</c> according to acquisition mode and upstream compliance rules.
    /// Local-file-match recipes MUST NOT carry remote image URLs.
    /// </summary>
    public static string? ValidateCoverUrl(string? rawCoverUrl, CopybookAcquisitionMode acquisitionMode, string workId)
    {
        if (string.IsNullOrWhiteSpace(rawCoverUrl))
        {
            return null;
        }

        if (acquisitionMode == CopybookAcquisitionMode.LocalFileMatch)
        {
            throw new InvalidDataException(
                $"Local-file-match work '{workId}' must not declare a remote coverUrl '{rawCoverUrl}'.");
        }

        if (!TryParseSupportedHttpUri(rawCoverUrl, out var coverUri))
        {
            throw new InvalidDataException($"Work '{workId}' declares invalid coverUrl '{rawCoverUrl}'.");
        }

        ValidateDirectDownloadSourceUri(coverUri!, $"{workId}:coverUrl");
        return coverUri!.AbsoluteUri;
    }

    private static void ValidateOptionalPublishedUri(string? rawUrl, string fieldName, bool disallowDownloadableAssets)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return;
        }

        if (!TryParseSupportedHttpUri(rawUrl, out var uri))
        {
            throw new InvalidDataException($"Manifest '{fieldName}' ('{rawUrl}') must be a valid HTTP(S) URI without user info or fragment.");
        }

        ValidateDirectDownloadSourceUri(uri!, fieldName);

        if (disallowDownloadableAssets && LooksLikeDownloadableAssetUri(uri!))
        {
            throw new InvalidDataException(
                $"Local-file-match manifest '{fieldName}' ('{rawUrl}') must not point to downloadable imagery or archive URLs.");
        }
    }

    public static void ValidateDirectDownloadSourceUri(Uri sourceUri, string assetId)
    {
        ArgumentNullException.ThrowIfNull(sourceUri);
        if (!sourceUri.IsAbsoluteUri
            || (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(sourceUri.Host)
            || sourceUri.UserInfo.Length != 0)
        {
            throw new InvalidDataException(
                $"Upstream asset '{assetId}' source URL '{sourceUri}' must be an absolute HTTP(S) URI without user info.");
        }

        if (ContainsDisallowedTokenParameter(sourceUri.Query) || ContainsDisallowedTokenParameter(sourceUri.Fragment))
        {
            throw new InvalidDataException(
                $"Upstream asset '{assetId}' source URL '{sourceUri}' contains a disallowed token or session parameter.");
        }

        if (sourceUri.Fragment.Length != 0)
        {
            throw new InvalidDataException(
                $"Upstream asset '{assetId}' source URL '{sourceUri}' must not contain a URI fragment.");
        }

        if (IsDisallowedUpstreamHost(sourceUri.Host))
        {
            throw new InvalidDataException(
                $"Upstream asset '{assetId}' source host '{sourceUri.Host}' is disallowed for direct-download copybook recipes.");
        }
    }

    private static bool IsDisallowedUpstreamHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.');
        foreach (var blocked in DisallowedUpstreamHosts)
        {
            if (normalized.Equals(blocked, StringComparison.OrdinalIgnoreCase)
                || (normalized.Length > blocked.Length
                    && normalized.EndsWith(blocked, StringComparison.OrdinalIgnoreCase)
                    && normalized[normalized.Length - blocked.Length - 1] == '.'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsDisallowedTokenParameter(string queryOrFragment)
    {
        if (string.IsNullOrEmpty(queryOrFragment))
        {
            return false;
        }

        var trimmed = queryOrFragment.TrimStart('?', '#');
        if (trimmed.Length == 0)
        {
            return false;
        }

        var span = trimmed.AsSpan();
        while (!span.IsEmpty)
        {
            var sep = span.IndexOfAny('&', ';');
            var pair = sep < 0 ? span : span[..sep];
            if (!pair.IsEmpty)
            {
                var eq = pair.IndexOf('=');
                var rawKey = (eq < 0 ? pair : pair[..eq]).Trim().ToString();
                if (rawKey.Length > 0)
                {
                    if (DisallowedQueryTokenParameters.Contains(rawKey))
                    {
                        return true;
                    }

                    try
                    {
                        var decodedKey = Uri.UnescapeDataString(rawKey.Replace('+', ' ')).Trim();
                        if (decodedKey.Length > 0 && DisallowedQueryTokenParameters.Contains(decodedKey))
                        {
                            return true;
                        }
                    }
                    catch (UriFormatException)
                    {
                        return true;
                    }
                }
            }

            if (sep < 0)
            {
                break;
            }

            span = span[(sep + 1)..];
        }

        return false;
    }
}
