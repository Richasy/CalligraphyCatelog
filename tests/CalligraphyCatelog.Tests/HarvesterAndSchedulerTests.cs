// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core;
using Richasy.CalligraphyCatelog.Core.Harvesting;
using Richasy.CalligraphyCatelog.Core.Query;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Net;
using System.Text;
using Xunit;

namespace Richasy.CalligraphyCatelog.Tests;

public sealed class HarvesterAndSchedulerTests
{
    [Fact]
    public async Task WikimediaHarvester_HarvestsCompliantWorksStripsUtmAndSkipsNonCommercial()
    {
        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "wikimedia.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "apiEndpoint": "https://commons.wikimedia.org/w/api.php",
              "works": [
                {
                  "id": "yan-jizhi",
                  "fileTitle": "File:Jizhi.png",
                  "title": "颜真卿 · 祭侄文稿",
                  "author": "颜真卿",
                  "dynasty": "唐",
                  "script": "行草"
                },
                {
                  "id": "blocked-nc",
                  "fileTitle": "File:NonCommercial.png",
                  "title": "非商用学术集",
                  "author": "佚名",
                  "dynasty": "唐",
                  "script": "楷书"
                },
                {
                  "id": "missing-file",
                  "fileTitle": "File:Missing.png",
                  "title": "缺失条目"
                }
              ]
            }
            """);

        const string apiResponseJson = """
            {
              "query": {
                "pages": {
                  "100": {
                    "title": "File:Jizhi.png",
                    "imageinfo": [
                      {
                        "url": "https://upload.wikimedia.org/wikipedia/commons/a/ab/Jizhi.png?utm_source=commons.wikimedia.org&utm_campaign=imageinfo",
                        "descriptionurl": "https://commons.wikimedia.org/wiki/File:Jizhi.png",
                        "width": 5400,
                        "height": 2160,
                        "size": 12345678,
                        "mime": "image/png",
                        "extmetadata": {
                          "CommonsMetadataExtension": { "value": 1.2 },
                          "LicenseShortName": { "value": "CC0" }
                        }
                      }
                    ]
                  },
                  "101": {
                    "title": "File:NonCommercial.png",
                    "imageinfo": [
                      {
                        "url": "https://upload.wikimedia.org/wikipedia/commons/c/cd/NonCommercial.png",
                        "descriptionurl": "https://commons.wikimedia.org/wiki/File:NonCommercial.png",
                        "width": 2000,
                        "height": 1500,
                        "size": 1000000,
                        "mime": "image/png",
                        "extmetadata": {
                          "LicenseShortName": { "value": "CC BY-NC-SA 4.0" }
                        }
                      }
                    ]
                  },
                  "-1": {
                    "title": "File:Missing.png",
                    "missing": ""
                  }
                }
              }
            }
            """;

        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiResponseJson, Encoding.UTF8, "application/json"),
            }));

        var factory = new StubHttpClientFactory(handler);
        var harvester = new WikimediaCommonsHarvester(manifestPath, factory, NullLogger<WikimediaCommonsHarvester>.Instance);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var result = await harvester.HarvestAsync(
            new HarvesterContext
            {
                HarvestTimestamp = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero),
                VerifyUpstream = true,
                UserAgent = "CalligraphyCatelog-Test/1.0",
                Verifier = verifier,
            },
            CancellationToken.None);

        Assert.Equal(2, result.SkippedCount);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("yan-jizhi", candidate.Recipe.Id);
        Assert.Equal("CC0-1.0", candidate.Recipe.Manifest.Attribution!.License);
        Assert.Equal("https://upload.wikimedia.org/wikipedia/commons/a/ab/Jizhi.png", candidate.Recipe.UpstreamAssets[0].Sources[0].Url);
        Assert.True(candidate.Recipe.UpstreamAssets[0].PageSegments.Count >= 2, "Wide scroll should be segmented into ordered pages.");
        RecipeValidator.ValidateRecipe(candidate.Recipe);
    }

    [Fact]
    public async Task IiifMuseumHarvester_VerifiesInfoJsonAndIsolatesBrokenOrNonCompliantItems()
    {
        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "iiif.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "works": [
                {
                  "id": "zhao-luoshenfu",
                  "institution": "Princeton University Art Museum",
                  "infoJsonUrl": "https://media.artmuseum.princeton.edu/iiif/3/collection/ok/info.json",
                  "title": "赵孟頫 · 洛神赋",
                  "author": "赵孟頫",
                  "dynasty": "元",
                  "script": "行书",
                  "license": "PD-Art",
                  "credit": "Princeton University Art Museum",
                  "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/36538"
                },
                {
                  "id": "broken-iiif",
                  "institution": "Test Museum",
                  "infoJsonUrl": "https://media.artmuseum.princeton.edu/iiif/3/collection/fail/info.json",
                  "title": "故障条目",
                  "license": "CC0-1.0",
                  "credit": "Test",
                  "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/1"
                },
                {
                  "id": "nc-iiif",
                  "institution": "Test Museum",
                  "infoJsonUrl": "https://media.artmuseum.princeton.edu/iiif/3/collection/nc/info.json",
                  "title": "非商用条目",
                  "license": "CC-BY-NC-4.0",
                  "credit": "Test",
                  "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/2"
                }
              ]
            }
            """);

        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/ok/info.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "@context": "http://iiif.io/api/image/3/context.json",
                          "id": "https://media.artmuseum.princeton.edu/iiif/3/collection/ok",
                          "type": "ImageService3",
                          "width": 8382,
                          "height": 5145
                        }
                        """, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var factory = new StubHttpClientFactory(handler);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);
        var harvester = new IiifMuseumHarvester(manifestPath, NullLogger<IiifMuseumHarvester>.Instance);

        var result = await harvester.HarvestAsync(
            new HarvesterContext
            {
                HarvestTimestamp = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero),
                VerifyUpstream = true,
                UserAgent = "CalligraphyCatelog-Test/1.0",
                Verifier = verifier,
            },
            CancellationToken.None);

        Assert.Equal(2, result.SkippedCount);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("zhao-luoshenfu", candidate.Recipe.Id);
        Assert.Equal(8382, candidate.Recipe.UpstreamAssets[0].RefWidth);
        Assert.Equal(5145, candidate.Recipe.UpstreamAssets[0].RefHeight);
        Assert.Equal(CopybookUpstreamSourceKind.IiifInfo, candidate.Recipe.UpstreamAssets[0].Sources[0].Kind);
        RecipeValidator.ValidateRecipe(candidate.Recipe);
    }

    [Fact]
    public async Task WikimediaHarvester_CategoryDiscovery_FiltersPortraitsLowResNonCommercialAndDeduplicates()
    {
        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "wiki-cat.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "apiEndpoint": "https://commons.wikimedia.org/w/api.php",
              "works": [],
              "categories": [
                { "category": "Category:Yan Zhenqing", "author": "颜真卿", "dynasty": "唐", "defaultScript": "楷书", "limit": 10 }
              ]
            }
            """);

        const string catJson = """
            {
              "query": {
                "pages": {
                  "1": {
                    "title": "File:Yan Zhenqing Duobao Pagoda Stele rubbing.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/Duobao.jpg",
                      "thumburl": "https://thumb.wikimedia.org/wikipedia/commons/thumb/1/1/Duobao.jpg/960px-Duobao.jpg",
                      "width": 2400, "height": 1800, "size": 2500000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  },
                  "2": {
                    "title": "File:Yan Zhenqing portrait statue.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/2/2/Portrait.jpg",
                      "width": 2400, "height": 1800, "size": 1000000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  },
                  "3": {
                    "title": "File:Yan Zhenqing tiny icon.png",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/3/3/Tiny.png",
                      "width": 300, "height": 200, "size": 10000, "mime": "image/png",
                      "extmetadata": { "LicenseShortName": { "value": "CC0" } }
                    }]
                  },
                  "4": {
                    "title": "File:Yan Zhenqing Calligraphy NC.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/4/4/Nc.jpg",
                      "width": 2400, "height": 1800, "size": 1000000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "CC BY-NC 4.0" } }
                    }]
                  }
                }
              }
            }
            """;

        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(catJson, Encoding.UTF8, "application/json"),
            }));
        var factory = new StubHttpClientFactory(handler);
        var harvester = new WikimediaCommonsHarvester(manifestPath, factory, NullLogger<WikimediaCommonsHarvester>.Instance);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var res = await harvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = false, UserAgent = "Test/1.0", Verifier = verifier },
            CancellationToken.None);

        var ok = Assert.Single(res.Candidates);
        Assert.Equal("颜真卿", ok.Recipe.Manifest.Work.Author);
        Assert.Equal("唐", ok.Recipe.Manifest.Work.Dynasty);
        Assert.Equal(CallipackInkPolarity.LightOnDark, ok.Recipe.Manifest.InkProfile.Polarity);
        Assert.Equal("https://thumb.wikimedia.org/wikipedia/commons/thumb/1/1/Duobao.jpg/960px-Duobao.jpg", ok.CoverUrl);
        RecipeValidator.ValidateRecipe(ok.Recipe);
    }

    [Fact]
    public async Task ClevelandMuseumHarvester_HarvestsCc0WorksAndRejectsNonCc0()
    {
        const string cmaJson = """
            {
              "data": [
                {
                  "id": 136951,
                  "title": "Poem by Wang Wei in Cursive Script",
                  "creation_date": "1256",
                  "technique": "Ink on silk",
                  "url": "https://www.clevelandart.org/art/1961.421.2",
                  "share_license_status": "CC0",
                  "creators": [{ "description": "Song Lizong (Chinese, 1205–1264)" }],
                  "images": {
                    "web": { "url": "https://openaccess-cdn.clevelandart.org/1961.421.2/1961.421.2_web.jpg", "width": "900", "height": "743" },
                    "print": { "url": "https://openaccess-cdn.clevelandart.org/1961.421.2/1961.421.2_print.jpg", "width": "3400", "height": "2807", "filesize": "3906217" }
                  }
                },
                {
                  "id": 999999,
                  "title": "Copyrighted Modern Work",
                  "share_license_status": "Copyrighted",
                  "images": {
                    "print": { "url": "https://openaccess-cdn.clevelandart.org/999/999.jpg", "width": "2000", "height": "2000" }
                  }
                }
              ]
            }
            """;

        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(cmaJson, Encoding.UTF8, "application/json"),
            }));
        var factory = new StubHttpClientFactory(handler);
        var harvester = new ClevelandMuseumHarvester(factory, NullLogger<ClevelandMuseumHarvester>.Instance);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var res = await harvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = false, UserAgent = "Test/1.0", Verifier = verifier },
            CancellationToken.None);

        Assert.Equal(1, res.SkippedCount);
        var ok = Assert.Single(res.Candidates);
        Assert.Equal("cma-136951", ok.Recipe.Id);
        Assert.Equal("宋理宗", ok.Recipe.Manifest.Work.Author);
        Assert.Equal("草书", ok.Recipe.Manifest.Work.Script);
        Assert.Equal("CC0-1.0", ok.Recipe.Manifest.Attribution!.License);
        Assert.Equal("https://openaccess-cdn.clevelandart.org/1961.421.2/1961.421.2_web.jpg", ok.CoverUrl);
        RecipeValidator.ValidateRecipe(ok.Recipe);
    }

    [Fact]
    public async Task IiifHarvester_MultiAssetHandscroll_AssemblesAllSegmentsInOrder_AndRefusesPartialOnSegmentFailure()
    {
        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "iiif-multi.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "works": [
                {
                  "id": "complete-scroll",
                  "institution": "Princeton",
                  "infoJsonUrls": [
                    "https://media.artmuseum.princeton.edu/iiif/3/collection/seg1/info.json",
                    "https://media.artmuseum.princeton.edu/iiif/3/collection/seg2/info.json",
                    "https://media.artmuseum.princeton.edu/iiif/3/collection/seg3/info.json"
                  ],
                  "title": "完整三段手卷",
                  "license": "PD-Art",
                  "credit": "Public Domain",
                  "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/36538"
                },
                {
                  "id": "broken-middle-scroll",
                  "institution": "Princeton",
                  "infoJsonUrls": [
                    "https://media.artmuseum.princeton.edu/iiif/3/collection/seg1/info.json",
                    "https://media.artmuseum.princeton.edu/iiif/3/collection/failing/info.json",
                    "https://media.artmuseum.princeton.edu/iiif/3/collection/seg3/info.json"
                  ],
                  "title": "缺段测试手卷",
                  "license": "PD-Art",
                  "credit": "Public Domain",
                  "sourceUrl": "https://artmuseum.princeton.edu/collections/objects/99999"
                }
              ]
            }
            """);

        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/failing/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            var id = req.RequestUri.AbsoluteUri.Replace("/info.json", string.Empty, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"{{id}}","type":"ImageService3","width":8382,"height":5145}""", Encoding.UTF8, "application/json"),
            });
        });

        var factory = new StubHttpClientFactory(handler);
        var harvester = new IiifMuseumHarvester(manifestPath, NullLogger<IiifMuseumHarvester>.Instance);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var res = await harvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = true, UserAgent = "Test/1.0", Verifier = verifier },
            CancellationToken.None);

        var complete = Assert.Single(res.Candidates);
        Assert.Equal("complete-scroll", complete.Recipe.Id);
        Assert.Equal(3, complete.Recipe.UpstreamAssets.Count);
        Assert.Equal(["scroll-01", "scroll-02", "scroll-03"], complete.Recipe.UpstreamAssets.Select(static a => a.AssetId).ToArray());
        Assert.Equal(["p001", "p002", "p003"], complete.Recipe.UpstreamAssets.SelectMany(static a => a.PageSegments).Select(static s => s.Id).ToArray());
        RecipeValidator.ValidateRecipe(complete.Recipe);

        Assert.Contains("broken-middle-scroll", res.TransientFailedWorkIds);
        Assert.Equal(1, res.SkippedCount);
    }

    [Fact]
    public async Task ClevelandMuseumHarvester_Handscroll_AssemblesDominantAlternateSegmentsInsteadOfThinOverview()
    {
        const string cmaJson = """
            {
              "data": [
                {
                  "id": 542082,
                  "title": "Retreat on an Autumn Day, in Cursive Script",
                  "creation_date": "1600",
                  "technique": "Handscroll; ink on paper",
                  "url": "https://www.clevelandart.org/art/2025.192",
                  "share_license_status": "CC0",
                  "images": {
                    "web": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/2025.192_web.jpg", "width": "900", "height": "53" },
                    "print": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/2025.192_print.jpg", "width": "3400", "height": "201", "filesize": "300000" }
                  },
                  "alternate_images": [
                    {
                      "web": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt0_web.jpg", "width": "263", "height": "900" },
                      "print": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt0_print.jpg", "width": "993", "height": "3400", "filesize": "1700000" }
                    },
                    {
                      "web": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt1_web.jpg", "width": "900", "height": "469" },
                      "print": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt1_print.jpg", "width": "3400", "height": "1772", "filesize": "1700000" }
                    },
                    {
                      "web": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt2_web.jpg", "width": "900", "height": "469" },
                      "print": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt2_print.jpg", "width": "3400", "height": "1772", "filesize": "1700000" }
                    },
                    {
                      "web": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt3_web.jpg", "width": "900", "height": "469" },
                      "print": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt3_print.jpg", "width": "3400", "height": "1772", "filesize": "1700000" }
                    },
                    {
                      "web": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt4_web.jpg", "width": "900", "height": "469" },
                      "print": { "url": "https://openaccess-cdn.clevelandart.org/2025.192/alt4_print.jpg", "width": "3400", "height": "1772", "filesize": "1700000" }
                    }
                  ]
                }
              ]
            }
            """;

        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(cmaJson, Encoding.UTF8, "application/json"),
            }));
        var factory = new StubHttpClientFactory(handler);
        var harvester = new ClevelandMuseumHarvester(factory, NullLogger<ClevelandMuseumHarvester>.Instance);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var res = await harvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = false, UserAgent = "Test/1.0", Verifier = verifier },
            CancellationToken.None);

        var ok = Assert.Single(res.Candidates);
        Assert.Equal(4, ok.Recipe.UpstreamAssets.Count);
        Assert.Equal(["scroll-01", "scroll-02", "scroll-03", "scroll-04"], ok.Recipe.UpstreamAssets.Select(static a => a.AssetId).ToArray());
        Assert.Equal(["p001", "p002", "p003", "p004"], ok.Recipe.UpstreamAssets.SelectMany(static a => a.PageSegments).Select(static s => s.Id).ToArray());
        Assert.Equal("https://openaccess-cdn.clevelandart.org/2025.192/alt2_web.jpg", ok.CoverUrl);
        Assert.Equal(6_800_000L, ok.EstimatedDownloadBytes);
        RecipeValidator.ValidateRecipe(ok.Recipe);
    }

    [Fact]
    public async Task WikimediaHarvester_CategoryDiscovery_RejectsPartialDetailsWrappersFragmentsAndPaintings()
    {
        using var temp = new TempDirectoryScope();
        var manifestPath = Path.Combine(temp.Path, "wiki-fragments.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "version": 1,
              "apiEndpoint": "https://commons.wikimedia.org/w/api.php",
              "works": [],
              "categories": [
                { "category": "Category:Calligraphy by Zhao Mengfu", "author": "赵孟頫", "dynasty": "元", "defaultScript": "行书", "limit": 10 }
              ]
            }
            """);

        const string catJson = """
            {
              "query": {
                "pages": {
                  "1": {
                    "title": "File:快雪時晴帖(局部).jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/1/1/A.jpg",
                      "width": 2400, "height": 1800, "size": 1000000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  },
                  "2": {
                    "title": "File:Chu Shi Biao calligraphy detail Zhu Yunming.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/2/2/B.jpg",
                      "width": 2400, "height": 1800, "size": 1000000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  },
                  "3": {
                    "title": "File:清 王鐸 王屋圖並詩 包首 1.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/3/3/C.jpg",
                      "width": 2400, "height": 1800, "size": 1000000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  },
                  "4": {
                    "title": "File:MET 1989 363 1 sec01-02.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/4/4/D.jpg",
                      "width": 2400, "height": 1800, "size": 1000000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  },
                  "5": {
                    "title": "File:仇英 修竹仕女图轴.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/5/5/E.jpg",
                      "width": 2400, "height": 1800, "size": 1000000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  },
                  "6": {
                    "title": "File:元趙孟頫書洛神賦卷.jpg",
                    "imageinfo": [{
                      "url": "https://upload.wikimedia.org/wikipedia/commons/6/6/Complete.jpg",
                      "width": 4000, "height": 1800, "size": 2500000, "mime": "image/jpeg",
                      "extmetadata": { "LicenseShortName": { "value": "Public Domain" } }
                    }]
                  }
                }
              }
            }
            """;

        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(catJson, Encoding.UTF8, "application/json"),
            }));
        var factory = new StubHttpClientFactory(handler);
        var harvester = new WikimediaCommonsHarvester(manifestPath, factory, NullLogger<WikimediaCommonsHarvester>.Instance);
        var verifier = new HttpUpstreamImageVerifier(factory, NullLogger<HttpUpstreamImageVerifier>.Instance);

        var res = await harvester.HarvestAsync(
            new HarvesterContext { HarvestTimestamp = DateTimeOffset.UtcNow, VerifyUpstream = false, UserAgent = "Test/1.0", Verifier = verifier },
            CancellationToken.None);

        var ok = Assert.Single(res.Candidates);
        Assert.Contains("元趙孟頫書洛神賦卷", ok.Recipe.Manifest.Work.Title, StringComparison.Ordinal);
        RecipeValidator.ValidateRecipe(ok.Recipe);
    }

    [Fact]
    public async Task DailyHarvestBackgroundService_PollsDeterministicallyOncePerDayUsingFakeTimeProvider()
    {
        using var temp = new TempDirectoryScope();
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new CatalogOptions
        {
            DatabasePath = Path.Combine(temp.Path, "sched.db"),
            HarvestInterval = TimeSpan.FromDays(1),
            EnableStartupHarvest = true,
            EnableBackgroundHarvest = true,
            VerifyUpstreamOnHarvest = false,
        });

        using var store = new SqliteCatalogStore(options, NullLogger<SqliteCatalogStore>.Instance);
        var engine = new InMemoryCatalogEngine(options, fakeTime);
        var countingHarvester = new CountingHarvester();
        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var verifier = new HttpUpstreamImageVerifier(new StubHttpClientFactory(handler), NullLogger<HttpUpstreamImageVerifier>.Instance);

        using var coordinator = new CatalogHarvestCoordinator(
            store,
            engine,
            [countingHarvester],
            verifier,
            options,
            fakeTime,
            NullLogger<CatalogHarvestCoordinator>.Instance);

        using var backgroundService = new DailyHarvestBackgroundService(
            coordinator,
            engine,
            options,
            fakeTime,
            NullLogger<DailyHarvestBackgroundService>.Instance);

        await backgroundService.StartAsync(CancellationToken.None);
        await WaitForScheduledStateAsync(coordinator, engine, countingHarvester, expectedCount: 1, expectedNextRun: new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        Assert.Single(engine.Current.Entries);

        // Advancing 12 hours should not trigger a second harvest yet.
        fakeTime.Advance(TimeSpan.FromHours(12));
        Assert.Equal(1, countingHarvester.RunCount);

        // Advancing another 12 hours completes the 1-day interval and triggers harvest #2.
        fakeTime.Advance(TimeSpan.FromHours(12));
        await WaitForScheduledStateAsync(coordinator, engine, countingHarvester, expectedCount: 2, expectedNextRun: new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(2, engine.Current.Entries.Length);

        // Advancing another full day triggers harvest #3.
        fakeTime.Advance(TimeSpan.FromDays(1));
        await WaitForScheduledStateAsync(coordinator, engine, countingHarvester, expectedCount: 3, expectedNextRun: new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(3, engine.Current.Entries.Length);

        await backgroundService.StopAsync(CancellationToken.None);
    }

    private static async Task WaitForScheduledStateAsync(
        CatalogHarvestCoordinator coordinator,
        InMemoryCatalogEngine engine,
        CountingHarvester harvester,
        int expectedCount,
        DateTimeOffset expectedNextRun)
    {
        var expectedNextIso = expectedNextRun.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (harvester.RunCount == expectedCount
                && engine.Current.Entries.Length == expectedCount
                && string.Equals(coordinator.GetStatus().NextScheduledHarvestAt, expectedNextIso, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Equal(expectedCount, harvester.RunCount);
        Assert.Equal(expectedCount, engine.Current.Entries.Length);
        Assert.Equal(expectedNextIso, coordinator.GetStatus().NextScheduledHarvestAt);
    }

    private sealed class CountingHarvester : ICalligraphyHarvester
    {
        private int _runCount;

        public int RunCount => Volatile.Read(ref _runCount);

        public string Name => "counting-test";

        public string Description => "Deterministic test harvester";

        public int Priority => 500;

        public Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken)
        {
            var next = Interlocked.Increment(ref _runCount);
            var candidates = Enumerable.Range(1, next)
                .Select(i => new HarvestedWorkCandidate
                {
                    Recipe = TestFixtures.CreateValidDirectL0Recipe($"daily-work-{i}", $"每日轮询法帖 {i}"),
                    SourceKey = $"daily-{i}",
                    VerifiedAt = context.HarvestTimestamp,
                })
                .ToArray();

            return Task.FromResult(new HarvesterResult { Candidates = candidates, SkippedCount = 0 });
        }
    }
}
