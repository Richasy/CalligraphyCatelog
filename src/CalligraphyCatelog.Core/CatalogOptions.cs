// Copyright (c) Richasy. All rights reserved.

namespace Richasy.CalligraphyCatelog.Core;

/// <summary>
/// Configuration options for the CalligraphyCatelog aggregation and read-only API service.
/// </summary>
public sealed class CatalogOptions
{
    public const string SectionName = "CalligraphyCatalog";

    public string CatalogName { get; set; } = "公版名家法帖目录";

    public string CatalogDescription { get; set; } = "聚合 Wikimedia Commons、台北故宫 Open Data 与海外 IIIF 博物馆公有领域高清法帖配方（仅分发元数据与配方，不存储或代理任何图片）。";

    public string DatabasePath { get; set; } = Path.Combine("data", "runtime", "catalog.db");

    public string SeedsDirectory { get; set; } = Path.Combine("data", "seeds");

    public string WikimediaManifestPath { get; set; } = Path.Combine("data", "sources", "wikimedia-sources.json");

    public string IiifManifestPath { get; set; } = Path.Combine("data", "sources", "iiif-sources.json");

    /// <summary>
    /// Polling cadence for background harvesting. Defaults to once per day (24 hours).
    /// </summary>
    public TimeSpan HarvestInterval { get; set; } = TimeSpan.FromDays(1);

    public bool EnableStartupHarvest { get; set; } = true;

    public bool EnableBackgroundHarvest { get; set; } = true;

    /// <summary>
    /// Verifies upstream direct-image HEAD / IIIF info.json reachability during harvest.
    /// </summary>
    public bool VerifyUpstreamOnHarvest { get; set; } = true;

    public string UserAgent { get; set; } = "CalligraphyCatelog/1.0 (+https://github.com/Richasy/CalligraphyCatelog)";

    public bool EnableManualHarvestEndpoint { get; set; }

    public string? AdminApiKey { get; set; }

    public int RateLimitPermitLimit { get; set; } = 120;

    public int RateLimitWindowSeconds { get; set; } = 60;

    /// <summary>
    /// Resolves read-only bundled asset paths (seeds &amp; source manifests) deterministically:
    /// preserves explicit rooted paths; checks the current working directory first, then falls back
    /// to <see cref="AppContext.BaseDirectory"/> so <c>dotnet run --project ...</c> finds bundled data reliably.
    /// </summary>
    public static string ResolveBundledInputPath(string configuredPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuredPath);
        if (Path.IsPathRooted(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        var cwdCandidate = Path.GetFullPath(configuredPath);
        if (File.Exists(cwdCandidate) || Directory.Exists(cwdCandidate))
        {
            return cwdCandidate;
        }

        var baseDirCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configuredPath));
        if (File.Exists(baseDirCandidate) || Directory.Exists(baseDirCandidate))
        {
            return baseDirCandidate;
        }

        return baseDirCandidate;
    }
}
