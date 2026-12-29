// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging.Abstractions;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core.Storage;
using Xunit;

namespace Richasy.CalligraphyCatelog.Tests;

public sealed class SqliteCatalogStoreTests
{
    [Fact]
    public async Task CommitHarvest_SupportsPriorityOverrideFaultIsolationAndFts5Search()
    {
        using var temp = new TempDirectoryScope();
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        using var store = new SqliteCatalogStore(dbPath, NullLogger<SqliteCatalogStore>.Instance);

        await store.InitializeAsync(CancellationToken.None);
        Assert.True(await store.CheckHealthAsync(CancellationToken.None));

        var t1 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

        // First harvest: wikimedia produces L0 daodejing + jizhi-wengao; seed-recipes produces higher-priority L1 daodejing.
        var l0Daodejing = TestFixtures.ToStoredRecord(
            TestFixtures.CreateValidDirectL0Recipe("zhao-mengfu-daodejing-sanzhang", "赵孟頫 · 道德经（自动 L0）", "赵孟頫", "元", "小楷"),
            sourceProvider: "wikimedia-commons",
            priority: 500,
            updatedAt: t1);
        var jizhi = TestFixtures.ToStoredRecord(
            TestFixtures.CreateValidDirectL0Recipe("yan-zhenqing-jizhi-wengao", "颜真卿 · 祭侄文稿", "颜真卿", "唐", "行草"),
            sourceProvider: "wikimedia-commons",
            priority: 500,
            updatedAt: t1);
        var l1Daodejing = TestFixtures.ToStoredRecord(
            TestFixtures.CreateValidL1Recipe("zhao-mengfu-daodejing-sanzhang"),
            sourceProvider: "seed-recipes",
            priority: 1000,
            updatedAt: t1);

        var commit1 = await store.CommitHarvestAsync(
            [
                new HarvesterExecutionSummary
                {
                    Name = "seed-recipes",
                    Description = "Seeds",
                    Priority = 1000,
                    Succeeded = true,
                    AttemptedAt = t1,
                    SucceededAt = t1,
                    ItemCount = 1,
                    SkippedCount = 0,
                    DurationMs = 12,
                    Items = [l1Daodejing],
                },
                new HarvesterExecutionSummary
                {
                    Name = "wikimedia-commons",
                    Description = "Wikimedia",
                    Priority = 500,
                    Succeeded = true,
                    AttemptedAt = t1,
                    SucceededAt = t1,
                    ItemCount = 2,
                    SkippedCount = 0,
                    DurationMs = 200,
                    Items = [l0Daodejing, jizhi],
                },
            ],
            t1,
            t1.AddSeconds(1),
            CancellationToken.None);

        Assert.Equal(2, commit1.TotalActiveWorks);
        var mergedDaodejing = Assert.Single(commit1.ActiveWorks, w => w.Id == "zhao-mengfu-daodejing-sanzhang");
        Assert.Equal(CallipackIndexLevel.Character, mergedDaodejing.Recipe.Manifest.IndexLevel);
        Assert.Equal("seed-recipes", mergedDaodejing.SourceProvider);

        // Verify FTS5 full-text search handles traditional -> simplified normalization.
        var ftsHits = await store.SearchWorkIdsFtsAsync("祭姪文稿", 10, CancellationToken.None);
        Assert.Equal(["yan-zhenqing-jizhi-wengao"], ftsHits);

        // Second harvest: wikimedia fails completely; its previously verified work MUST remain live (fault isolation).
        var t2 = t1.AddDays(1);
        var commit2 = await store.CommitHarvestAsync(
            [
                new HarvesterExecutionSummary
                {
                    Name = "seed-recipes",
                    Description = "Seeds",
                    Priority = 1000,
                    Succeeded = true,
                    AttemptedAt = t2,
                    SucceededAt = t2,
                    ItemCount = 1,
                    SkippedCount = 0,
                    DurationMs = 10,
                    Items = [l1Daodejing],
                },
                new HarvesterExecutionSummary
                {
                    Name = "wikimedia-commons",
                    Description = "Wikimedia",
                    Priority = 500,
                    Succeeded = false,
                    AttemptedAt = t2,
                    SucceededAt = null,
                    ItemCount = 0,
                    SkippedCount = 0,
                    DurationMs = 5000,
                    ErrorMessage = "HTTP 503 Service Unavailable",
                    Items = [],
                },
            ],
            t2,
            t2.AddSeconds(5),
            CancellationToken.None);

        Assert.Equal(2, commit2.TotalActiveWorks);
        Assert.Contains(commit2.ActiveWorks, w => w.Id == "yan-zhenqing-jizhi-wengao");

        var wikiStatus = Assert.Single(commit2.HarvesterStatuses, h => h.Name == "wikimedia-commons");
        Assert.Equal("degraded", wikiStatus.Status);
        Assert.Equal("HTTP 503 Service Unavailable", wikiStatus.LastError);
        Assert.Equal(2, wikiStatus.ItemCount);
        Assert.NotNull(wikiStatus.LastSucceededAt);
    }
}
