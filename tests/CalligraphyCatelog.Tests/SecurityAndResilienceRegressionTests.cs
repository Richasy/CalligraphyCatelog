// Copyright (c) Richasy. All rights reserved.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core;
using Richasy.CalligraphyCatelog.Core.Harvesting;
using Richasy.CalligraphyCatelog.Core.Query;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Richasy.CalligraphyCatelog.Tests;

/// <summary>
/// Targeted regression suite verifying hard compliance boundaries, zero-image-download guarantees,
/// per-item transient fault preservation, persisted row defense-in-depth, RFC 9110 representation ETags,
/// cold-start 503 behavior, incremental SQLite timestamps, and 4 MiB static catalog budget enforcement.
/// </summary>
public sealed class SecurityAndResilienceRegressionTests
{
    [Fact]
    public async Task B1_VerifierNeverFallsBackToGetOn405AndBlocksUnsafeRedirectsAndNonJsonMetadata()
    {
        var seenMethods = new List<HttpMethod>();
        using var head405Handler = new StubHttpMessageHandler((req, _) =>
        {
            seenMethods.Add(req.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        });

        var verifier = new HttpUpstreamImageVerifier(
            new StubHttpClientFactory(head405Handler),
            NullLogger<HttpUpstreamImageVerifier>.Instance);
        var recipe = TestFixtures.CreateValidDirectL0Recipe("head-405-test");

        var result = await verifier.VerifyRecipeAsync(recipe, "TestAgent/1.0", CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.True(result.IsTransientFailure);
        Assert.Single(seenMethods);
        Assert.Equal(HttpMethod.Head, seenMethods[0]);

        // Redirect to disallowed host must fail compliance check.
        using var badRedirectHandler = new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://cdn.ltfc.net/blocked.png");
            return Task.FromResult(resp);
        });
        var redirectVerifier = new HttpUpstreamImageVerifier(
            new StubHttpClientFactory(badRedirectHandler),
            NullLogger<HttpUpstreamImageVerifier>.Instance);
        var redirectRes = await redirectVerifier.VerifyRecipeAsync(recipe, "TestAgent/1.0", CancellationToken.None);
        Assert.False(redirectRes.Succeeded);

        // IIIF info.json returning image/jpeg Content-Type must be rejected before reading body.
        using var nonJsonHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0xFF, 0xD8, 0xFF])
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("image/jpeg") },
                },
            }));
        var jsonVerifier = new HttpUpstreamImageVerifier(
            new StubHttpClientFactory(nonJsonHandler),
            NullLogger<HttpUpstreamImageVerifier>.Instance);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            jsonVerifier.FetchIiifInfoAsync(new Uri("https://media.artmuseum.princeton.edu/iiif/3/x/info.json"), "TestAgent/1.0", CancellationToken.None));
    }

    [Fact]
    public async Task B2_LicenseNormalizationRejectsNegationConflictsAndFabricatedCcByCredit()
    {
        Assert.False(UpstreamCompliancePolicy.TryNormalizeUpstreamLicense("Not public domain", out _, out _));
        Assert.False(UpstreamCompliancePolicy.TryNormalizeUpstreamLicense("Not in the public domain", out _, out _));
        Assert.False(UpstreamCompliancePolicy.TryNormalizeUpstreamLicense("Public Domain? No, All Rights Reserved", out _, out _));

        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "wiki-b2.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "apiEndpoint": "https://commons.wikimedia.org/w/api.php",
              "works": [
                { "id": "conflict-nc", "fileTitle": "File:Conflict.png", "title": "冲突协议" },
                { "id": "ccby-no-credit", "fileTitle": "File:CcByNoCredit.png", "title": "缺署名CCBY" },
                { "id": "ccby-with-artist", "fileTitle": "File:CcByArtist.png", "title": "合法CCBY" }
              ]
            }
            """);

        const string apiJson = """
            {
              "query": {
                "pages": {
                  "1": {
                    "title": "File:Conflict.png",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/Conflict.png",
                      "width": 2000, "height": 1500, "size": 1000, "mime": "image/png",
                      "extmetadata": {
                        "LicenseShortName": { "value": "CC BY-NC 4.0" },
                        "UsageTerms": { "value": "Public Domain" }
                      }
                    }]
                  },
                  "2": {
                    "title": "File:CcByNoCredit.png",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/2/2/CcByNoCredit.png",
                      "width": 2000, "height": 1500, "size": 1000, "mime": "image/png",
                      "extmetadata": {
                        "LicenseShortName": { "value": "CC BY 4.0" }
                      }
                    }]
                  },
                  "3": {
                    "title": "File:CcByArtist.png",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/3/3/CcByArtist.png",
                      "width": 2000, "height": 1500, "size": 1000, "mime": "image/png",
                      "extmetadata": {
                        "LicenseShortName": { "value": "CC BY 4.0" },
                        "Artist": { "value": "<a href=\"https://example.org\">National Palace Museum</a>" }
                      }
                    }]
                  }
                }
              }
            }
            """;

        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiJson, Encoding.UTF8, "application/json"),
            }));
        var factory = new StubHttpClientFactory(handler);
        var harvester = new WikimediaCommonsHarvester(manifestPath, factory, NullLogger<WikimediaCommonsHarvester>.Instance);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var result = await harvester.HarvestAsync(
            new HarvesterContext
            {
                HarvestTimestamp = DateTimeOffset.UtcNow,
                VerifyUpstream = false,
                UserAgent = "Test/1.0",
                Verifier = verifier,
            },
            CancellationToken.None);

        Assert.Equal(2, result.SkippedCount);
        var ok = Assert.Single(result.Candidates);
        Assert.Equal("ccby-with-artist", ok.Recipe.Id);
        Assert.Equal("CC-BY-4.0", ok.Recipe.Manifest.Attribution!.License);
        Assert.Contains("National Palace Museum", ok.Recipe.Manifest.Attribution.Credit, StringComparison.Ordinal);
        Assert.DoesNotContain("Public Domain", ok.Recipe.Manifest.Attribution.Credit, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void B3_LocalFileMatchRejectsProhibitedLicenseRemoteCoverAndBlockedAttributionUrls()
    {
        var ncLocal = new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = "local-nc",
            AcquisitionMode = CopybookAcquisitionMode.LocalFileMatch,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = "local-nc",
                IndexLevel = CallipackIndexLevel.Page,
                Work = new CallipackWork { Title = "NC Dataset" },
                Attribution = new CallipackAttribution { License = "CC-BY-NC-4.0" },
                Cover = "cover.jpg",
            },
            UpstreamAssets =
            [
                new CopybookUpstreamAsset
                {
                    AssetId = "a1",
                    RefWidth = 1000,
                    RefHeight = 1000,
                    Sources = [],
                    PageSegments = [new CopybookPageSegment { Id = "p001", X = 0, Y = 0, W = 1000, H = 1000 }],
                },
            ],
        };

        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(ncLocal));
        Assert.Throws<InvalidDataException>(() =>
            UpstreamCompliancePolicy.ValidateCoverUrl(
                "https://upload.wikimedia.org/wikipedia/commons/test.jpg",
                CopybookAcquisitionMode.LocalFileMatch,
                "local-work"));

        var badAttributionSource = TestFixtures.CreateValidDirectL0Recipe("bad-attr");
        var tampered = new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = badAttributionSource.Id,
            AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = badAttributionSource.Id,
                IndexLevel = CallipackIndexLevel.Page,
                Work = badAttributionSource.Manifest.Work,
                Attribution = new CallipackAttribution
                {
                    License = "PD-Art",
                    SourceUrl = "https://pan.baidu.com/s/123456",
                },
                Cover = "cover.jpg",
            },
            UpstreamAssets = badAttributionSource.UpstreamAssets,
        };
        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(tampered));
    }

    [Fact]
    public async Task B4_And_I2_TransientItemFailurePreservesPriorRowAndUnchangedRowsKeepOriginalUpdatedAt()
    {
        using var temp = new TempDirectoryScope();
        var dbPath = Path.Combine(temp.Path, "b4.db");
        using var store = new SqliteCatalogStore(dbPath, NullLogger<SqliteCatalogStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);

        var t1 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var w1 = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("work-1", "名帖一"), "seed-recipes", 1000, t1);
        var w2 = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("work-2", "名帖二"), "seed-recipes", 1000, t1);

        var c1 = await store.CommitHarvestAsync(
            [
                new HarvesterExecutionSummary
                {
                    Name = "seed-recipes",
                    Description = "Seeds",
                    Priority = 1000,
                    Succeeded = true,
                    AttemptedAt = t1,
                    SucceededAt = t1,
                    ItemCount = 2,
                    SkippedCount = 0,
                    TransientFailureCount = 0,
                    DurationMs = 10,
                    Items = [w1, w2],
                },
            ],
            t1,
            t1.AddSeconds(1),
            CancellationToken.None);
        Assert.Equal(2, c1.TotalActiveWorks);

        // Harvest 2: work-1 unchanged (new timestamp t2 supplied), work-2 encounters transient 503 failure.
        var t2 = t1.AddDays(1);
        var w1Again = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("work-1", "名帖一"), "seed-recipes", 1000, t2);
        var c2 = await store.CommitHarvestAsync(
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
                    SkippedCount = 1,
                    TransientFailureCount = 1,
                    DurationMs = 20,
                    Items = [w1Again],
                    PreservedOnTransientFailureIds = new HashSet<string>(StringComparer.Ordinal) { "work-2" },
                },
            ],
            t2,
            t2.AddSeconds(1),
            CancellationToken.None);

        // Both works MUST remain active; unchanged work-1 preserves its original t1 updated_at; status is degraded.
        Assert.Equal(2, c2.TotalActiveWorks);
        Assert.Contains(c2.ActiveWorks, w => w.Id == "work-2");
        var activeW1 = Assert.Single(c2.ActiveWorks, w => w.Id == "work-1");
        Assert.Equal(t1, activeW1.UpdatedAt);

        var status = Assert.Single(c2.HarvesterStatuses, h => h.Name == "seed-recipes");
        Assert.Equal("degraded", status.Status);
        Assert.Equal(2, status.ItemCount);
    }

    [Fact]
    public async Task B5_TamperedOrCorruptedPersistedRowsAreSkippedWithoutCrashingHost()
    {
        using var temp = new TempDirectoryScope();
        var dbPath = Path.Combine(temp.Path, "b5.db");
        using var store = new SqliteCatalogStore(dbPath, NullLogger<SqliteCatalogStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);

        var t1 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var healthy = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("healthy-work", "完好法帖"), "seed-recipes", 1000, t1);
        var willTamperNd = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("tampered-nd", "篡改协议法帖"), "seed-recipes", 1000, t1);
        var willTamperNullManifest = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("tampered-null", "损坏清单元"), "seed-recipes", 1000, t1);

        await store.CommitHarvestAsync(
            [
                new HarvesterExecutionSummary
                {
                    Name = "seed-recipes",
                    Description = "Seeds",
                    Priority = 1000,
                    Succeeded = true,
                    AttemptedAt = t1,
                    SucceededAt = t1,
                    ItemCount = 3,
                    SkippedCount = 0,
                    DurationMs = 10,
                    Items = [healthy, willTamperNd, willTamperNullManifest],
                },
            ],
            t1,
            t1.AddSeconds(1),
            CancellationToken.None);

        // Tamper directly in SQLite.
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE works SET recipe_json = REPLACE(recipe_json, 'CC0-1.0', 'CC-BY-ND-4.0') WHERE id = 'tampered-nd';
                UPDATE works SET recipe_json = '{"recipeVersion":1,"id":"tampered-null","acquisitionMode":"direct-download","manifest":null,"upstreamAssets":[]}' WHERE id = 'tampered-null';
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Reloading must safely skip both tampered rows and load only the healthy sibling.
        var reloaded = await store.LoadActiveWorksAsync(CancellationToken.None);
        var only = Assert.Single(reloaded);
        Assert.Equal("healthy-work", only.Id);
    }

    [Fact]
    public void B6_ResolveBundledInputPath_FindsBundledDataEvenFromArbitraryWorkingDirectory()
    {
        var originalCwd = Environment.CurrentDirectory;
        using var unrelatedDir = new TempDirectoryScope();
        try
        {
            Environment.CurrentDirectory = unrelatedDir.Path;
            var resolvedSeeds = CatalogOptions.ResolveBundledInputPath(Path.Combine("data", "seeds"));
            var resolvedWiki = CatalogOptions.ResolveBundledInputPath(Path.Combine("data", "sources", "wikimedia-sources.json"));
            var resolvedIiif = CatalogOptions.ResolveBundledInputPath(Path.Combine("data", "sources", "iiif-sources.json"));

            Assert.True(Directory.Exists(resolvedSeeds), $"Expected bundled seeds dir at '{resolvedSeeds}'.");
            Assert.True(File.Exists(resolvedWiki), $"Expected bundled wikimedia manifest at '{resolvedWiki}'.");
            Assert.True(File.Exists(resolvedIiif), $"Expected bundled iiif manifest at '{resolvedIiif}'.");
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task I6_IiifManifestMalformedSiblingEntryDoesNotBlockHealthyEntries()
    {
        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "iiif-i6.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "works": [
                {
                  "id": "broken-missing-required-credit",
                  "institution": "Broken Museum",
                  "infoJsonUrl": "https://media.artmuseum.princeton.edu/iiif/3/collection/bad/info.json",
                  "title": "缺字段条目",
                  "license": "PD-Art"
                },
                {
                  "id": "healthy-sibling",
                  "institution": "Princeton University Art Museum",
                  "infoJsonUrl": "https://media.artmuseum.princeton.edu/iiif/3/collection/good/info.json",
                  "title": "完好兄弟条目",
                  "author": "赵孟頫",
                  "dynasty": "元",
                  "script": "行书",
                  "license": "PD-Art",
                  "credit": "Princeton University Art Museum",
                  "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/36538"
                }
              ]
            }
            """);

        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"@context":"http://iiif.io/api/image/3/context.json","id":"https://media.artmuseum.princeton.edu/iiif/3/collection/good","type":"ImageService3","width":3000,"height":1620}""",
                    Encoding.UTF8,
                    "application/json"),
            }));

        var verifier = new HttpUpstreamImageVerifier(new StubHttpClientFactory(handler), NullLogger<HttpUpstreamImageVerifier>.Instance);
        var harvester = new IiifMuseumHarvester(manifestPath, NullLogger<IiifMuseumHarvester>.Instance);

        var result = await harvester.HarvestAsync(
            new HarvesterContext
            {
                HarvestTimestamp = DateTimeOffset.UtcNow,
                VerifyUpstream = true,
                UserAgent = "Test/1.0",
                Verifier = verifier,
            },
            CancellationToken.None);

        Assert.Equal(1, result.SkippedCount);
        var ok = Assert.Single(result.Candidates);
        Assert.Equal("healthy-sibling", ok.Recipe.Id);
    }

    [Fact]
    public void I3_And_I7_StaticCatalogRespects4MiBBudgetAndHugePageNeverOverflows()
    {
        var baseTime = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var hugeDescription = new string('书', 8000);
        var works = new List<StoredWorkRecord>(250);
        for (var i = 0; i < 250; i++)
        {
            var baseRecipe = TestFixtures.CreateValidDirectL0Recipe($"oversize-{i:D4}", $"超大规模目录项 {i}");
            var richRecipe = new CopybookRecipeDocument
            {
                RecipeVersion = 1,
                Id = baseRecipe.Id,
                AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
                Manifest = new CallipackManifest
                {
                    FormatVersion = 1,
                    Id = baseRecipe.Id,
                    IndexLevel = CallipackIndexLevel.Page,
                    Work = new CallipackWork
                    {
                        Title = baseRecipe.Manifest.Work.Title,
                        Author = baseRecipe.Manifest.Work.Author,
                        Dynasty = baseRecipe.Manifest.Work.Dynasty,
                        Script = baseRecipe.Manifest.Work.Script,
                        Collection = baseRecipe.Manifest.Work.Collection,
                        Description = hugeDescription,
                    },
                    Attribution = baseRecipe.Manifest.Attribution,
                    Cover = "cover.jpg",
                },
                UpstreamAssets = baseRecipe.UpstreamAssets,
            };
            works.Add(TestFixtures.ToStoredRecord(richRecipe, "bench", 500, baseTime.AddSeconds(i)));
        }

        // Uncompacted would be ~6 MiB (> 4 MiB Rodel.Reader MaxCatalogBytes).
        var snapshot = CatalogSnapshot.Build(works, "Huge Catalog", "Desc", baseTime);
        Assert.True(
            snapshot.StaticCatalogPayload.Identity.Bytes.Length <= RecipeValidator.MaxCatalogUtf8Bytes,
            $"Static catalog bytes ({snapshot.StaticCatalogPayload.Identity.Bytes.Length}) must stay <= 4 MiB.");

        // I7: page = int.MaxValue must return empty page cleanly without int overflow.
        var pageResp = snapshot.Query(new CatalogQueryParameters { Page = int.MaxValue, PageSize = 20 });
        Assert.Equal(250, pageResp.Total);
        Assert.Empty(pageResp.Items);
    }

    [Fact]
    public async Task I4_And_I5_ColdStartReturns503NoStoreAndDistinctStrongETagsPerEncoding()
    {
        using var temp = new TempDirectoryScope();
        var dbPath = Path.Combine(temp.Path, "i4-i5.db");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CalligraphyCatalog:DatabasePath"] = dbPath,
                    ["CalligraphyCatalog:EnableStartupHarvest"] = "true",
                    ["CalligraphyCatalog:EnableBackgroundHarvest"] = "false",
                    ["CalligraphyCatalog:VerifyUpstreamOnHarvest"] = "false",
                    ["CalligraphyCatalog:RateLimitPermitLimit"] = "1000",
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICalligraphyHarvester>();
                services.AddSingleton<ICalligraphyHarvester>(new GatedHarvester(gate.Task));
            });
        });

        using var client = factory.CreateClient();

        // I4: While initial cold-start harvest is still pending, /health and /api/v1/catalog.json MUST return 503 + no-store.
        using (var coldHealth = await client.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, coldHealth.StatusCode);
            Assert.Contains("no-store", coldHealth.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        }

        using (var coldCatalog = await client.GetAsync("/api/v1/catalog.json"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, coldCatalog.StatusCode);
            Assert.Contains("no-store", coldCatalog.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        }

        // Release initial harvest and wait for readiness.
        gate.SetResult();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            using var h = await client.GetAsync("/health");
            if (h.StatusCode == HttpStatusCode.OK)
            {
                break;
            }

            await Task.Delay(20);
        }

        // I5: Identity, Brotli, and Gzip MUST have distinct strong ETags, and identity ETag MUST NOT match br request.
        using var idReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        using var idRes = await client.SendAsync(idReq);
        Assert.Equal(HttpStatusCode.OK, idRes.StatusCode);
        var idETag = idRes.Headers.ETag!.ToString();

        using var brReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        brReq.Headers.AcceptEncoding.ParseAdd("br");
        using var brRes = await client.SendAsync(brReq);
        Assert.Equal(HttpStatusCode.OK, brRes.StatusCode);
        Assert.Contains("br", brRes.Content.Headers.ContentEncoding);
        var brETag = brRes.Headers.ETag!.ToString();

        using var gzReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        gzReq.Headers.AcceptEncoding.ParseAdd("gzip");
        using var gzRes = await client.SendAsync(gzReq);
        Assert.Equal(HttpStatusCode.OK, gzRes.StatusCode);
        Assert.Contains("gzip", gzRes.Content.Headers.ContentEncoding);
        var gzETag = gzRes.Headers.ETag!.ToString();

        Assert.NotEqual(idETag, brETag);
        Assert.NotEqual(idETag, gzETag);
        Assert.NotEqual(brETag, gzETag);

        // Sending identity ETag with Accept-Encoding: br must NOT return 304.
        using var mismatchReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        mismatchReq.Headers.AcceptEncoding.ParseAdd("br");
        mismatchReq.Headers.TryAddWithoutValidation("If-None-Match", idETag);
        using var mismatchRes = await client.SendAsync(mismatchReq);
        Assert.Equal(HttpStatusCode.OK, mismatchRes.StatusCode);

        // Sending br ETag with Accept-Encoding: br MUST return 304.
        using var matchBrReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        matchBrReq.Headers.AcceptEncoding.ParseAdd("br");
        matchBrReq.Headers.TryAddWithoutValidation("If-None-Match", brETag);
        using var matchBrRes = await client.SendAsync(matchBrReq);
        Assert.Equal(HttpStatusCode.NotModified, matchBrRes.StatusCode);

        // I7 over HTTP: page=2147483647 must return 200 OK instead of 500.
        using var hugePageRes = await client.GetAsync("/api/v1/catalog?page=2147483647&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, hugePageRes.StatusCode);

        // I5 round-2: identity;q=1, br;q=0.1 selects identity; identity;q=0, *;q=0 returns 406 Not Acceptable.
        using var prefIdReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        prefIdReq.Headers.TryAddWithoutValidation("Accept-Encoding", "identity;q=1, br;q=0.1");
        using var prefIdRes = await client.SendAsync(prefIdReq);
        Assert.Equal(HttpStatusCode.OK, prefIdRes.StatusCode);
        Assert.Empty(prefIdRes.Content.Headers.ContentEncoding);

        using var rejectAllReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/catalog.json");
        rejectAllReq.Headers.TryAddWithoutValidation("Accept-Encoding", "identity;q=0, *;q=0");
        using var rejectAllRes = await client.SendAsync(rejectAllReq);
        Assert.Equal(HttpStatusCode.NotAcceptable, rejectAllRes.StatusCode);
    }

    [Fact]
    public async Task Round2_MetadataRedirectToImageBlockedAndConflictingLicensesAndOversizedAssetsRejected()
    {
        // B1: IIIF redirect /a/info.json -> /media.jpg must be blocked BEFORE issuing GET to /media.jpg.
        var requestedPaths = new List<string>();
        using var redirectToImgHandler = new StubHttpMessageHandler((req, _) =>
        {
            requestedPaths.Add(req.RequestUri!.AbsolutePath);
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://media.artmuseum.princeton.edu/media.jpg");
            return Task.FromResult(resp);
        });
        var verifier = new HttpUpstreamImageVerifier(new StubHttpClientFactory(redirectToImgHandler), NullLogger<HttpUpstreamImageVerifier>.Instance);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            verifier.FetchIiifInfoAsync(new Uri("https://media.artmuseum.princeton.edu/iiif/3/a/info.json"), "Test/1.0", CancellationToken.None));
        Assert.Single(requestedPaths);
        Assert.DoesNotContain("/media.jpg", requestedPaths);

        // B2: PD-disputed, PD+CC-BY-4.0, PD+CC-BY-SA, PD+CC-BY-ND URL all rejected; I3: 300 MiB asset rejected; real NPM CC0 passes.
        Assert.False(UpstreamCompliancePolicy.TryNormalizeUpstreamLicense("PD-disputed", out _, out _));

        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "wiki-r2.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "apiEndpoint": "https://commons.wikimedia.org/w/api.php",
              "works": [
                { "id": "pd-disputed", "fileTitle": "File:Disputed.png", "title": "争议" },
                { "id": "pd-ccby", "fileTitle": "File:PdCcBy.png", "title": "冲突BY" },
                { "id": "pd-ccbysa", "fileTitle": "File:PdCcBySa.png", "title": "冲突SA" },
                { "id": "pd-nd-url", "fileTitle": "File:PdNdUrl.png", "title": "冲突ND链接" },
                { "id": "oversized-300m", "fileTitle": "File:Huge300M.png", "title": "超大资产" },
                { "id": "npm-cc0-ok", "fileTitle": "File:NpmCc0.png", "title": "台北故宫CC0" },
                { "id": "omitted-by-api", "fileTitle": "File:Omitted.png", "title": "API漏返回" }
              ]
            }
            """);

        const string apiJson = """
            {
              "query": {
                "pages": {
                  "1": { "title": "File:Disputed.png", "imageinfo": [{ "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/a.png", "width": 2000, "height": 1500, "size": 1000, "mime": "image/png", "extmetadata": { "LicenseShortName": { "value": "PD-disputed" } } }] },
                  "2": { "title": "File:PdCcBy.png", "imageinfo": [{ "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/b.png", "width": 2000, "height": 1500, "size": 1000, "mime": "image/png", "extmetadata": { "LicenseShortName": { "value": "Public Domain" }, "UsageTerms": { "value": "CC BY 4.0" } } }] },
                  "3": { "title": "File:PdCcBySa.png", "imageinfo": [{ "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/c.png", "width": 2000, "height": 1500, "size": 1000, "mime": "image/png", "extmetadata": { "LicenseShortName": { "value": "Public Domain" }, "UsageTerms": { "value": "CC BY-SA 4.0" } } }] },
                  "4": { "title": "File:PdNdUrl.png", "imageinfo": [{ "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/d.png", "width": 2000, "height": 1500, "size": 1000, "mime": "image/png", "extmetadata": { "LicenseShortName": { "value": "Public Domain" }, "LicenseUrl": { "value": "https://creativecommons.org/licenses/by-nd/4.0/" } } }] },
                  "5": { "title": "File:Huge300M.png", "imageinfo": [{ "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/e.png", "width": 2000, "height": 1500, "size": 314572800, "mime": "image/png", "extmetadata": { "LicenseShortName": { "value": "CC0" } } }] },
                  "6": { "title": "File:NpmCc0.png", "imageinfo": [{ "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/f.png", "width": 2000, "height": 1500, "size": 5000000, "mime": "image/png", "extmetadata": { "LicenseShortName": { "value": "CC0" }, "UsageTerms": { "value": "Creative Commons Zero, Public Domain Dedication" }, "LicenseUrl": { "value": "http://creativecommons.org/publicdomain/zero/1.0/deed.en" } } }] }
                }
              }
            }
            """;

        using var wikiHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiJson, Encoding.UTF8, "application/json"),
            }));
        var factory = new StubHttpClientFactory(wikiHandler);
        var harvester = new WikimediaCommonsHarvester(manifestPath, factory, NullLogger<WikimediaCommonsHarvester>.Instance);
        var wikiVerifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var res = await harvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = false, UserAgent = "Test/1.0", Verifier = wikiVerifier },
            CancellationToken.None);

        var single = Assert.Single(res.Candidates);
        Assert.Equal("npm-cc0-ok", single.Recipe.Id);
        Assert.Equal(6, res.SkippedCount);
        // B4: Omitted page must be recorded as transient so prior verified rows are preserved.
        Assert.Contains("omitted-by-api", res.TransientFailedWorkIds);
        Assert.DoesNotContain("pd-disputed", res.TransientFailedWorkIds);
    }

    [Fact]
    public async Task Round2_LocalMatchImageAttributionRejectedAndTruncatedIiifAndInterruptedBatchPreserved()
    {
        // B3: local-file-match attribution.sourceUrl pointing to scan.jpg must be rejected; informational museum page allowed.
        var badLocal = new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = "local-img-attr",
            AcquisitionMode = CopybookAcquisitionMode.LocalFileMatch,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = "local-img-attr",
                IndexLevel = CallipackIndexLevel.Page,
                Work = new CallipackWork { Title = "Local" },
                Attribution = new CallipackAttribution { License = "PD-Art", SourceUrl = "https://example.org/scan.jpg" },
                Cover = "cover.jpg",
            },
            UpstreamAssets = [new CopybookUpstreamAsset { AssetId = "a1", RefWidth = 1000, RefHeight = 1000, Sources = [], PageSegments = [new CopybookPageSegment { Id = "p001", X = 0, Y = 0, W = 1000, H = 1000 }] }],
        };
        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(badLocal));

        // B5: local-file-match with null sources rejected during validation (never crashes CatalogSnapshot.Build).
        var nullSourcesJson = """{"recipeVersion":1,"id":"null-src","acquisitionMode":"local-file-match","manifest":{"formatVersion":1,"id":"null-src","indexLevel":"page","work":{"title":"Null Sources"},"cover":"cover.jpg"},"upstreamAssets":[{"assetId":"a1","refWidth":1000,"refHeight":1000,"sources":null,"pageSegments":[{"id":"p001","x":0,"y":0,"w":1000,"h":1000}]}]}""";
        var parsedNullSources = JsonSerializer.Deserialize(nullSourcesJson, CatalogJsonContext.Default.CopybookRecipeDocument)!;
        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(parsedNullSources));

        // B4: IIIF truncated JSON & wrong Content-Type both mark item as transient (preserving prior rows).
        using var temp = new TempDirectoryScope();
        var iiifPath = Path.Combine(temp.Path, "iiif-r2.json");
        await File.WriteAllTextAsync(iiifPath, """
            {
              "version": 1,
              "works": [
                { "id": "iiif-trunc", "institution": "M", "infoJsonUrl": "https://media.artmuseum.princeton.edu/iiif/3/trunc/info.json", "title": "截断", "license": "PD-Art", "credit": "M", "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/1" },
                { "id": "iiif-html", "institution": "M", "infoJsonUrl": "https://media.artmuseum.princeton.edu/iiif/3/html/info.json", "title": "非JSON", "license": "PD-Art", "credit": "M", "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/2" }
              ]
            }
            """);

        using var iiifHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/trunc/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"width": 1000, "hei""", Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>502</html>", Encoding.UTF8, "text/html"),
            });
        });

        var iiifVerifier = new HttpUpstreamImageVerifier(new StubHttpClientFactory(iiifHandler), NullLogger<HttpUpstreamImageVerifier>.Instance);
        var iiifHarvester = new IiifMuseumHarvester(iiifPath, NullLogger<IiifMuseumHarvester>.Instance);
        var iiifRes = await iiifHarvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = true, UserAgent = "Test/1.0", Verifier = iiifVerifier },
            CancellationToken.None);

        Assert.Empty(iiifRes.Candidates);
        Assert.Contains("iiif-trunc", iiifRes.TransientFailedWorkIds);
        Assert.Contains("iiif-html", iiifRes.TransientFailedWorkIds);

        // I6: 21-work Wikimedia manifest (2 batches); batch 2 throws IOException mid-stream -> batch 1 succeeds and batch 2 preserved.
        var wiki21Path = Path.Combine(temp.Path, "wiki-21.json");
        var entries = Enumerable.Range(1, 21)
            .Select(i => $$"""{"id":"w-{{i:D2}}","fileTitle":"File:W{{i:D2}}.png","title":"作品 {{i}}"}""");
        await File.WriteAllTextAsync(wiki21Path, $$"""{"version":1,"apiEndpoint":"https://commons.wikimedia.org/w/api.php","works":[{{string.Join(',', entries)}}]}""");

        var callIndex = 0;
        using var batchHandler = new StubHttpMessageHandler((_, _) =>
        {
            var current = Interlocked.Increment(ref callIndex);
            if (current == 1)
            {
                var pages = Enumerable.Range(1, 20)
                    .Select(i => $$""" "{{i}}": { "title": "File:W{{i:D2}}.png", "imageinfo": [{ "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/W{{i:D2}}.png", "width": 1800, "height": 1500, "size": 500000, "mime": "image/png", "extmetadata": { "LicenseShortName": { "value": "CC0" } } }] } """);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"query\":{\"pages\":{" + string.Join(',', pages) + "}}}", Encoding.UTF8, "application/json"),
                });
            }

            // Simulate premature response-stream termination (IOException) on batch 2.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ThrowingStream())
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
                },
            });
        });

        var batchFactory = new StubHttpClientFactory(batchHandler);
        var batchHarvester = new WikimediaCommonsHarvester(wiki21Path, batchFactory, NullLogger<WikimediaCommonsHarvester>.Instance);
        var batchVerifier = new HttpUpstreamImageVerifier(batchFactory, NullLogger<HttpUpstreamImageVerifier>.Instance);
        var batchRes = await batchHarvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = false, UserAgent = "Test/1.0", Verifier = batchVerifier },
            CancellationToken.None);

        Assert.Equal(20, batchRes.Candidates.Count);
        Assert.Contains("w-21", batchRes.TransientFailedWorkIds);
    }

    [Fact]
    public async Task Round2_CorruptedRowRepairsOnNextHarvestAndFailedBootstrapStays503AndSanitizesPaths()
    {
        // I2: Corrupting recipe_json while leaving content_hash unchanged MUST self-heal on next valid harvest.
        using var temp = new TempDirectoryScope();
        var dbPath = Path.Combine(temp.Path, "repair.db");
        using var store = new SqliteCatalogStore(dbPath, NullLogger<SqliteCatalogStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);

        var t1 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var w1 = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("heal-me", "自愈法帖"), "seed-recipes", 1000, t1);
        await store.CommitHarvestAsync(
            [new HarvesterExecutionSummary { Name = "seed-recipes", Description = "Seeds", Priority = 1000, Succeeded = true, AttemptedAt = t1, SucceededAt = t1, ItemCount = 1, SkippedCount = 0, DurationMs = 5, Items = [w1] }],
            t1,
            t1.AddSeconds(1),
            CancellationToken.None);

        // Corrupt recipe_json in both tables WITHOUT changing content_hash.
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE harvester_items SET recipe_json = '{"corrupted":true}' WHERE work_id = 'heal-me';
                UPDATE works SET recipe_json = '{"corrupted":true}' WHERE id = 'heal-me';
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Next harvest supplies valid replacement with identical content_hash -> must repair!
        var t2 = t1.AddDays(1);
        var w1Replacement = TestFixtures.ToStoredRecord(TestFixtures.CreateValidDirectL0Recipe("heal-me", "自愈法帖"), "seed-recipes", 1000, t2);
        var repaired = await store.CommitHarvestAsync(
            [new HarvesterExecutionSummary { Name = "seed-recipes", Description = "Seeds", Priority = 1000, Succeeded = true, AttemptedAt = t2, SucceededAt = t2, ItemCount = 1, SkippedCount = 0, DurationMs = 5, Items = [w1Replacement] }],
            t2,
            t2.AddSeconds(1),
            CancellationToken.None);

        var healed = Assert.Single(repaired.ActiveWorks);
        Assert.Equal("heal-me", healed.Id);
        Assert.Single(await store.LoadActiveWorksAsync(CancellationToken.None));

        // I4 + Path Sanitization: Fresh DB with all harvesters failing missing config stays 503 and exposes NO filesystem path in /api/v1/status.
        var failDbPath = Path.Combine(temp.Path, "failed-bootstrap.db");
        var missingSecretPath = Path.Combine(temp.Path, "non-existent-secret-dir");

        await using var failFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CalligraphyCatalog:DatabasePath"] = failDbPath,
                    ["CalligraphyCatalog:SeedsDirectory"] = missingSecretPath,
                    ["CalligraphyCatalog:WikimediaManifestPath"] = Path.Combine(missingSecretPath, "wiki.json"),
                    ["CalligraphyCatalog:IiifManifestPath"] = Path.Combine(missingSecretPath, "iiif.json"),
                    ["CalligraphyCatalog:EnableStartupHarvest"] = "true",
                    ["CalligraphyCatalog:EnableBackgroundHarvest"] = "false",
                    ["CalligraphyCatalog:VerifyUpstreamOnHarvest"] = "false",
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICalligraphyHarvester>();
                services.AddSingleton<ICalligraphyHarvester, SeedRecipeHarvester>();
                services.AddSingleton<ICalligraphyHarvester, IiifMuseumHarvester>();
                services.AddSingleton<ICalligraphyHarvester, WikimediaCommonsHarvester>();
            });
        });

        using var failClient = failFactory.CreateClient();
        // Wait until status reflects attempted degraded harvesters.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        CatalogStatusResponse? status = null;
        while (DateTime.UtcNow < deadline)
        {
            using var stRes = await failClient.GetAsync("/api/v1/status");
            status = JsonSerializer.Deserialize(await stRes.Content.ReadAsByteArrayAsync(), CatalogJsonContext.Default.CatalogStatusResponse);
            if (status is not null && status.Harvesters.All(h => h.Status == "degraded"))
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.NotNull(status);
        Assert.All(status!.Harvesters, h =>
        {
            Assert.Equal("degraded", h.Status);
            Assert.Equal("source_configuration_unavailable", h.LastError);
            Assert.DoesNotContain(missingSecretPath, h.LastError!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\", h.LastError!, StringComparison.Ordinal);
        });

        using var failHealth = await failClient.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failHealth.StatusCode);

        using var failCatalog = await failClient.GetAsync("/api/v1/catalog.json");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failCatalog.StatusCode);
        Assert.Contains("no-store", failCatalog.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Premature EOF");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("Premature EOF"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class GatedHarvester(Task releaseTask) : ICalligraphyHarvester
    {
        public string Name => "gated-test";

        public string Description => "Gated harvester for cold-start testing";

        public int Priority => 500;

        public async Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken)
        {
            await releaseTask.WaitAsync(cancellationToken);
            return new HarvesterResult
            {
                Candidates =
                [
                    new HarvestedWorkCandidate
                    {
                        Recipe = TestFixtures.CreateValidDirectL0Recipe("gated-work-1", "冷启动测试法帖"),
                        SourceKey = "gated-1",
                        VerifiedAt = context.HarvestTimestamp,
                    },
                ],
                SkippedCount = 0,
            };
        }
    }
}
