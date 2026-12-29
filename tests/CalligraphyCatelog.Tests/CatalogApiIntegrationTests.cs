// Copyright (c) Richasy. All rights reserved.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core.Harvesting;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace Richasy.CalligraphyCatelog.Tests;

public sealed class CatalogApiIntegrationTests : IAsyncLifetime, IDisposable
{
    private readonly TempDirectoryScope _temp = new();
    private WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
        _temp.Dispose();
    }

    public async Task InitializeAsync()
    {
        var dbPath = Path.Combine(_temp.Path, "api-test.db");
        var repoRoot = TestFixtures.FindRepositoryRoot();
        var seedsDir = Path.Combine(repoRoot, "data", "seeds");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CalligraphyCatalog:DatabasePath"] = dbPath,
                    ["CalligraphyCatalog:SeedsDirectory"] = seedsDir,
                    ["CalligraphyCatalog:EnableStartupHarvest"] = "true",
                    ["CalligraphyCatalog:EnableBackgroundHarvest"] = "false",
                    ["CalligraphyCatalog:VerifyUpstreamOnHarvest"] = "false",
                    ["CalligraphyCatalog:EnableManualHarvestEndpoint"] = "true",
                    ["CalligraphyCatalog:AdminApiKey"] = "test-secret-key",
                    ["CalligraphyCatalog:RateLimitPermitLimit"] = "1000",
                    ["CalligraphyCatalog:RateLimitWindowSeconds"] = "60",
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICalligraphyHarvester>();
                services.AddSingleton<ICalligraphyHarvester, SeedRecipeHarvester>();
                services.AddSingleton<ICalligraphyHarvester, DeterministicTestHarvester>();
            });
        });

        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        // Wait until startup harvest completes and snapshot is ready.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            using var res = await _client.GetAsync("/health");
            if (res.StatusCode == HttpStatusCode.OK)
            {
                var body = await res.Content.ReadAsByteArrayAsync();
                var health = JsonSerializer.Deserialize(body, CatalogJsonContext.Default.HealthResponse);
                if (health is { SnapshotReady: true, TotalWorks: >= 4 })
                {
                    return;
                }
            }

            await Task.Delay(30);
        }

        throw new TimeoutException("Test server did not become ready with harvested works within 10 seconds.");
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        _temp.Dispose();
    }

    [Fact]
    public async Task StaticCatalogAndRecipes_AreByteCompatibleWithRodelReaderV1Protocol()
    {
        using var catalogResponse = await _client!.GetAsync("/api/v1/catalog.json");
        Assert.Equal(HttpStatusCode.OK, catalogResponse.StatusCode);
        Assert.NotNull(catalogResponse.Headers.ETag);
        Assert.Contains("max-age=", catalogResponse.Headers.CacheControl!.ToString(), StringComparison.Ordinal);

        var catalogBytes = await catalogResponse.Content.ReadAsByteArrayAsync();
        var catalog = JsonSerializer.Deserialize(catalogBytes, CatalogJsonContext.Default.CopybookCatalogDocument);
        Assert.NotNull(catalog);
        Assert.Equal(1, catalog!.CatalogVersion);
        Assert.True(catalog.Items.Count >= 4);

        // Verify ETag -> 304 Not Modified.
        using var conditionalReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        conditionalReq.Headers.IfNoneMatch.Add(catalogResponse.Headers.ETag!);
        using var notModified = await _client.SendAsync(conditionalReq);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);

        // Verify every relative recipeUrl resolves cleanly against /api/v1/catalog.json and passes v1 validation.
        var catalogUri = new Uri(_client.BaseAddress!, "/api/v1/catalog.json");
        foreach (var item in catalog.Items)
        {
            var resolvedRecipeUri = new Uri(catalogUri, item.RecipeUrl);
            using var recipeResponse = await _client.GetAsync(resolvedRecipeUri);
            Assert.Equal(HttpStatusCode.OK, recipeResponse.StatusCode);
            Assert.NotNull(recipeResponse.Headers.ETag);

            var recipeBytes = await recipeResponse.Content.ReadAsByteArrayAsync();
            var recipe = JsonSerializer.Deserialize(recipeBytes, CatalogJsonContext.Default.CopybookRecipeDocument);
            Assert.NotNull(recipe);
            Assert.Equal(item.Id, recipe!.Id);
            RecipeValidator.ValidateRecipe(recipe);

            // Conditional ETag check on recipe.
            using var recipeCondReq = new HttpRequestMessage(HttpMethod.Get, resolvedRecipeUri);
            recipeCondReq.Headers.IfNoneMatch.Add(recipeResponse.Headers.ETag!);
            using var recipe304 = await _client.SendAsync(recipeCondReq);
            Assert.Equal(HttpStatusCode.NotModified, recipe304.StatusCode);
        }
    }

    [Fact]
    public async Task ReadOnlyApi_SupportsQueryFacetsWorkDetailStatusCompressionAndErrors()
    {
        // Query with traditional Chinese keyword + facet filters.
        using var queryRes = await _client!.GetAsync("/api/v1/catalog?q=%E8%B6%99%E5%AD%9F%E9%A0%AB&indexLevel=character&page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, queryRes.StatusCode);
        var queryPayload = JsonSerializer.Deserialize(await queryRes.Content.ReadAsByteArrayAsync(), CatalogJsonContext.Default.CatalogQueryResponse)!;
        Assert.Equal(1, queryPayload.Total);
        Assert.Equal("zhao-mengfu-daodejing-sanzhang", queryPayload.Items[0].Id);
        Assert.Equal(235, queryPayload.Items[0].CharCount);

        // Facets endpoint with ETag 304.
        using var facetsRes = await _client.GetAsync("/api/v1/facets");
        Assert.Equal(HttpStatusCode.OK, facetsRes.StatusCode);
        var facets = JsonSerializer.Deserialize(await facetsRes.Content.ReadAsByteArrayAsync(), CatalogJsonContext.Default.CatalogFacetsResponse)!;
        Assert.True(facets.TotalWorks >= 4);
        Assert.Contains(facets.Dynasties, d => d.Value == "元");
        Assert.Contains(facets.IndexLevels, l => l.Value == "character" && l.Count == 1);

        using var facetsCond = new HttpRequestMessage(HttpMethod.Get, "/api/v1/facets");
        facetsCond.Headers.IfNoneMatch.Add(facetsRes.Headers.ETag!);
        using var facets304 = await _client.SendAsync(facetsCond);
        Assert.Equal(HttpStatusCode.NotModified, facets304.StatusCode);

        // Work detail endpoint + 404 check.
        using var detailRes = await _client.GetAsync("/api/v1/works/zhao-mengfu-daodejing-sanzhang");
        Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
        var detail = JsonSerializer.Deserialize(await detailRes.Content.ReadAsByteArrayAsync(), CatalogJsonContext.Default.WorkDetailResponse)!;
        Assert.Equal("赵孟頫", detail.Work.Author);
        Assert.Equal(235, detail.CharCount);
        Assert.Equal(4, detail.PageCount);

        using var missingRes = await _client.GetAsync("/api/v1/works/non-existent-work");
        Assert.Equal(HttpStatusCode.NotFound, missingRes.StatusCode);

        // Invalid query parameter returns 400.
        using var badParamRes = await _client.GetAsync("/api/v1/catalog?indexLevel=invalid");
        Assert.Equal(HttpStatusCode.BadRequest, badParamRes.StatusCode);

        // Status endpoint exposes harvester health.
        using var statusRes = await _client.GetAsync("/api/v1/status");
        Assert.Equal(HttpStatusCode.OK, statusRes.StatusCode);
        var status = JsonSerializer.Deserialize(await statusRes.Content.ReadAsByteArrayAsync(), CatalogJsonContext.Default.CatalogStatusResponse)!;
        Assert.True(status.TotalWorks >= 4);
        Assert.Equal(1, status.L1CharacterWorks);
        Assert.Equal(2, status.Harvesters.Count);
        Assert.All(status.Harvesters, h => Assert.Equal("healthy", h.Status));

        // Brotli compression check on recipe payload.
        using var brReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/works/zhao-mengfu-daodejing-sanzhang/recipe");
        brReq.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));
        using var brRes = await _client.SendAsync(brReq);
        Assert.Equal(HttpStatusCode.OK, brRes.StatusCode);
        Assert.Contains("br", brRes.Content.Headers.ContentEncoding);
        await using var brStream = new BrotliStream(await brRes.Content.ReadAsStreamAsync(), CompressionMode.Decompress);
        var decompressedRecipe = await JsonSerializer.DeserializeAsync(brStream, CatalogJsonContext.Default.CopybookRecipeDocument);
        Assert.NotNull(decompressedRecipe);
        Assert.Equal(235, decompressedRecipe!.Index!.Characters.Count);

        // Manual harvest endpoint requires valid X-Admin-Key.
        using var unauthRes = await _client.PostAsync("/api/v1/admin/harvest", content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);

        using var authReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/harvest");
        authReq.Headers.Add("X-Admin-Key", "test-secret-key");
        using var authRes = await _client.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.OK, authRes.StatusCode);
    }

    [Fact]
    public async Task RateLimiter_RejectsExcessRequestsWith429AndRetryAfter()
    {
        using var temp = new TempDirectoryScope();
        var dbPath = Path.Combine(temp.Path, "rl.db");
        var repoRoot = TestFixtures.FindRepositoryRoot();

        await using var rlFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CalligraphyCatalog:DatabasePath"] = dbPath,
                    ["CalligraphyCatalog:SeedsDirectory"] = Path.Combine(repoRoot, "data", "seeds"),
                    ["CalligraphyCatalog:EnableStartupHarvest"] = "true",
                    ["CalligraphyCatalog:EnableBackgroundHarvest"] = "false",
                    ["CalligraphyCatalog:VerifyUpstreamOnHarvest"] = "false",
                    ["CalligraphyCatalog:RateLimitPermitLimit"] = "3",
                    ["CalligraphyCatalog:RateLimitWindowSeconds"] = "60",
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICalligraphyHarvester>();
                services.AddSingleton<ICalligraphyHarvester, SeedRecipeHarvester>();
            });
        });

        using var rlClient = rlFactory.CreateClient();
        var readyDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < readyDeadline)
        {
            using var h = await rlClient.GetAsync("/health");
            if (h.StatusCode == HttpStatusCode.OK)
            {
                break;
            }

            await Task.Delay(20);
        }

        for (var i = 0; i < 3; i++)
        {
            using var okRes = await rlClient.GetAsync("/api/v1/facets");
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        }

        using var throttledRes = await rlClient.GetAsync("/api/v1/facets");
        Assert.Equal(HttpStatusCode.TooManyRequests, throttledRes.StatusCode);
        Assert.True(throttledRes.Headers.Contains("Retry-After"));
    }

    private sealed class DeterministicTestHarvester : ICalligraphyHarvester
    {
        public string Name => "deterministic-open-museum";

        public string Description => "Offline deterministic museum harvester for integration testing";

        public int Priority => 600;

        public Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken)
        {
            var candidates = new[]
            {
                new HarvestedWorkCandidate
                {
                    Recipe = TestFixtures.CreateValidDirectL0Recipe(
                        "yan-zhenqing-jizhi-wengao",
                        "颜真卿 · 祭侄文稿",
                        "颜真卿",
                        "唐",
                        "行草",
                        "CC0-1.0",
                        "台北故宫博物院"),
                    SourceKey = "npm:jizhi",
                    EstimatedDownloadBytes = 13_150_543,
                    VerifiedAt = context.HarvestTimestamp,
                },
                new HarvestedWorkCandidate
                {
                    Recipe = TestFixtures.CreateValidDirectL0Recipe(
                        "zhao-mengfu-luoshenfu-puam",
                        "赵孟頫 · 洛神赋",
                        "赵孟頫",
                        "元",
                        "行书",
                        "PD-Art",
                        "Princeton University Art Museum",
                        "https://media.artmuseum.princeton.edu/iiif/3/collection/PUAMANX24_240801_15670/info.json",
                        CopybookUpstreamSourceKind.IiifInfo,
                        8382,
                        5145),
                    SourceKey = "puam:36538",
                    VerifiedAt = context.HarvestTimestamp,
                },
            };

            return Task.FromResult(new HarvesterResult { Candidates = candidates, SkippedCount = 0 });
        }
    }
}
