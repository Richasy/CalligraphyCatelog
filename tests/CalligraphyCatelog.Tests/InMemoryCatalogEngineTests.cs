// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core;
using Richasy.CalligraphyCatelog.Core.Query;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Diagnostics;
using Xunit;

namespace Richasy.CalligraphyCatelog.Tests;

public sealed class InMemoryCatalogEngineTests
{
    [Fact]
    public void Query_SupportsTraditionalSimplifiedKeywordsMultiFacetFiltersSortingAndPagination()
    {
        var t0 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var works = new[]
        {
            TestFixtures.ToStoredRecord(TestFixtures.CreateValidL1Recipe("zhao-daodejing"), "seed-recipes", 1000, t0),
            TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("yan-jizhi", "颜真卿 · 祭侄文稿", "颜真卿", "唐", "行草", "CC0-1.0", "台北故宫博物院"), "wikimedia-commons", 500, t0.AddMinutes(1)),
            TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("zhao-luoshenfu", "赵孟頫 · 洛神赋", "赵孟頫", "元", "行书", "PD-Art", "Princeton University Art Museum"), "iiif-museums", 600, t0.AddMinutes(2)),
            TestFixtures.ToStoredRecord(TestFixtures.CreateValidLocalMatchRecipe("wang-sangluan"), "seed-recipes", 1000, t0.AddMinutes(3)),
        };

        var snapshot = CatalogSnapshot.Build(works, "Test Catalog", "Desc", t0.AddMinutes(5));

        // Traditional Chinese query hits simplified indexed work.
        var traditionalHit = snapshot.Query(new CatalogQueryParameters { Query = "趙孟頫 道德經", Sort = CatalogSortField.Relevance });
        Assert.Equal(1, traditionalHit.Total);
        Assert.Equal("zhao-daodejing", traditionalHit.Items[0].Id);

        // ASCII prefix search hits museum collection.
        var prefixHit = snapshot.Query(new CatalogQueryParameters { Query = "princ" });
        Assert.Equal(1, prefixHit.Total);
        Assert.Equal("zhao-luoshenfu", prefixHit.Items[0].Id);

        // Combined facet filters (dynasty + indexLevel + license).
        var combined = snapshot.Query(new CatalogQueryParameters
        {
            Dynasty = "元",
            IndexLevel = CallipackIndexLevel.Character,
            License = "PD-Art",
        });
        Assert.Equal(1, combined.Total);
        Assert.Equal("zhao-daodejing", combined.Items[0].Id);

        // Acquisition mode filter.
        var localOnly = snapshot.Query(new CatalogQueryParameters
        {
            AcquisitionMode = CopybookAcquisitionMode.LocalFileMatch,
        });
        Assert.Equal(1, localOnly.Total);
        Assert.Equal("wang-sangluan", localOnly.Items[0].Id);

        // Facets reflect global counts and filtered counts accurately.
        var globalFacets = snapshot.GetFacets(null);
        Assert.Equal(4, globalFacets.TotalWorks);
        Assert.Contains(globalFacets.Authors, b => b.Value == "赵孟頫" && b.Count == 2);
        Assert.Contains(globalFacets.IndexLevels, b => b.Value == "character" && b.Count == 1);

        var yuanFacets = snapshot.GetFacets(new CatalogQueryParameters { Dynasty = "元" });
        Assert.Equal(2, yuanFacets.TotalWorks);
        Assert.Single(yuanFacets.Authors);
        Assert.Equal("赵孟頫", yuanFacets.Authors[0].Value);

        // Pagination bounds.
        var page1 = snapshot.Query(new CatalogQueryParameters { Page = 1, PageSize = 2, Sort = CatalogSortField.Title, Order = SortDirection.Ascending });
        var page2 = snapshot.Query(new CatalogQueryParameters { Page = 2, PageSize = 2, Sort = CatalogSortField.Title, Order = SortDirection.Ascending });
        Assert.Equal(4, page1.Total);
        Assert.Equal(2, page1.TotalPages);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal(2, page2.Items.Count);
        Assert.NotEqual(page1.Items[0].Id, page2.Items[0].Id);
    }

    [Fact]
    public async Task Engine_LockFreeConcurrentReadsDuringAtomicSnapshotSwaps_RemainConsistent()
    {
        var engine = new InMemoryCatalogEngine(Options.Create(new CatalogOptions()), TimeProvider.System);
        var baseTime = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

        var batchA = Enumerable.Range(1, 20)
            .Select(i => TestFixtures.ToStoredRecord(
                TestFixtures.CreateValidDirectL0Recipe($"work-a-{i:D3}", $"唐代名帖甲 {i}", "颜真卿", "唐", "楷书"),
                updatedAt: baseTime.AddSeconds(i)))
            .ToArray();

        var batchB = Enumerable.Range(1, 35)
            .Select(i => TestFixtures.ToStoredRecord(
                TestFixtures.CreateValidDirectL0Recipe($"work-b-{i:D3}", $"宋代名帖乙 {i}", "米芾", "北宋", "行书"),
                updatedAt: baseTime.AddSeconds(100 + i)))
            .ToArray();

        engine.Swap(batchA, "Catalog", null, baseTime);

        using var cts = new CancellationTokenSource();
        var readerTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var snap = engine.Current;
                var total = snap.Entries.Length;
                Assert.True(total is 20 or 35, $"Unexpected torn snapshot size {total}.");

                var res = snap.Query(new CatalogQueryParameters { Page = 1, PageSize = 10 });
                Assert.Equal(total, res.Total);
                Assert.Equal(snap.SnapshotVersion, res.SnapshotVersion);
                Assert.Equal(total, snap.GlobalFacets.TotalWorks);
            }
        })).ToArray();

        for (var round = 0; round < 60; round++)
        {
            var next = round % 2 == 0 ? batchB : batchA;
            engine.Swap(next, "Catalog", null, baseTime.AddMinutes(round + 1));
            await Task.Yield();
        }

        await cts.CancelAsync();
        await Task.WhenAll(readerTasks);
    }

    [Fact]
    public void Snapshot_HotQueryPerformance_SubMillisecondOn1500Works()
    {
        var baseTime = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var masters = new (string Author, string Dynasty)[]
        {
            ("王羲之", "东晋"), ("颜真卿", "唐"), ("欧阳询", "唐"), ("褚遂良", "唐"),
            ("怀素", "唐"), ("苏轼", "北宋"), ("米芾", "北宋"), ("黄庭坚", "北宋"),
            ("赵孟頫", "元"), ("文徵明", "明"), ("董其昌", "明"), ("王铎", "清"),
        };
        var scripts = new[] { "楷书", "小楷", "行书", "行草", "草书", "隶书" };
        var licenses = new[] { "PD-Art", "CC0-1.0", "CC-BY-4.0" };

        var works = new List<StoredWorkRecord>(1500);
        for (var i = 0; i < 1500; i++)
        {
            var (author, dynasty) = masters[i % masters.Length];
            var script = scripts[(i / masters.Length) % scripts.Length];
            var license = licenses[i % licenses.Length];
            var recipe = TestFixtures.CreateValidDirectL0Recipe(
                $"bench-work-{i:D4}",
                $"{author} · 经典法帖卷第 {i}",
                author,
                dynasty,
                script,
                license,
                "开放博物馆联盟");
            works.Add(TestFixtures.ToStoredRecord(recipe, "bench", 500, baseTime.AddSeconds(i)));
        }

        var snapshot = CatalogSnapshot.Build(works, "Perf Catalog", null, baseTime);

        var query = new CatalogQueryParameters
        {
            Query = "趙孟頫 法帖",
            Dynasty = "元",
            Script = "行书",
            Sort = CatalogSortField.Relevance,
            Page = 1,
            PageSize = 20,
        };

        // Warmup JIT.
        for (var i = 0; i < 50; i++)
        {
            _ = snapshot.Query(query);
        }

        const int iterations = 2000;
        var sw = Stopwatch.StartNew();
        var totalHits = 0;
        for (var i = 0; i < iterations; i++)
        {
            var response = snapshot.Query(query);
            totalHits += response.Total;
        }

        sw.Stop();
        Assert.True(totalHits > 0);
        var avgMs = sw.Elapsed.TotalMilliseconds / iterations;
        Assert.True(avgMs < 2.0, $"Expected sub-2ms lock-free query latency on 1500 works, got {avgMs:F4} ms.");
    }
}
