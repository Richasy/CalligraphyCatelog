// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Tests;

internal static class TestFixtures
{
    public static CopybookRecipeDocument CreateValidDirectL0Recipe(
        string id,
        string title = "颜真卿 · 祭侄文稿",
        string author = "颜真卿",
        string dynasty = "唐",
        string script = "行草",
        string license = "CC0-1.0",
        string collection = "台北故宫博物院",
        string sourceUrl = "https://upload.wikimedia.org/wikipedia/commons/test/sample.png",
        CopybookUpstreamSourceKind sourceKind = CopybookUpstreamSourceKind.DirectImage,
        int refWidth = 2831,
        int refHeight = 2119)
    {
        var licenseUrl = license.Equals("CC-BY-4.0", StringComparison.OrdinalIgnoreCase)
            ? "https://creativecommons.org/licenses/by/4.0/"
            : "https://creativecommons.org/publicdomain/zero/1.0/";

        return new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = id,
            AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = id,
                IndexLevel = CallipackIndexLevel.Page,
                Work = new CallipackWork
                {
                    Title = title,
                    OriginalTitle = title,
                    Author = author,
                    Dynasty = dynasty,
                    Script = script,
                    Medium = "纸本墨迹",
                    Collection = collection,
                    Language = "zh-Hant",
                    Description = $"{dynasty}代{author}{script}代表作品（{collection}）。",
                },
                Attribution = new CallipackAttribution
                {
                    License = license,
                    LicenseUrl = licenseUrl,
                    Credit = $"Open Access via {collection}",
                    SourceUrl = "https://commons.wikimedia.org/wiki/File:Sample.png",
                    Modifications = "Segmented into ordered pages.",
                },
                ReadingDirection = "vertical-rtl",
                InkProfile = new CallipackInkProfile
                {
                    Polarity = CallipackInkPolarity.DarkOnLight,
                    SuppressRedSeals = true,
                    CleanThreshold = 38,
                },
                Cover = "cover.jpg",
            },
            UpstreamAssets =
            [
                new CopybookUpstreamAsset
                {
                    AssetId = "scroll-main",
                    RefWidth = refWidth,
                    RefHeight = refHeight,
                    Sources =
                    [
                        new CopybookUpstreamSource
                        {
                            Kind = sourceKind,
                            Url = sourceUrl,
                            RequiresUserAgent = true,
                        },
                    ],
                    TargetHeight = 1620,
                    PageSegments =
                    [
                        new CopybookPageSegment { Id = "p001", X = 0, Y = 0, W = Math.Min(1400, (int)Math.Round(refWidth * (1620.0 / refHeight))), H = 1620 },
                    ],
                },
            ],
        };
    }

    public static CopybookRecipeDocument CreateValidL1Recipe(string id, string title = "赵孟頫 · 道德经三章卷")
    {
        return new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = id,
            AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = id,
                IndexLevel = CallipackIndexLevel.Character,
                Work = new CallipackWork
                {
                    Title = title,
                    OriginalTitle = "趙孟頫書道德經三章卷",
                    Author = "赵孟頫",
                    Dynasty = "元",
                    Script = "小楷",
                    Medium = "纸本墨迹",
                    Collection = "故宫博物院",
                    Language = "zh-Hant",
                    Description = "元代小楷墨迹名作。",
                },
                Attribution = new CallipackAttribution
                {
                    License = "PD-Art",
                    LicenseUrl = "https://creativecommons.org/publicdomain/mark/1.0/",
                    Credit = "Public Domain via Wikimedia Commons",
                    SourceUrl = "https://commons.wikimedia.org/wiki/File:Daodejing.png",
                    Modifications = "Cropped and character-indexed.",
                },
                ReadingDirection = "vertical-rtl",
                InkProfile = new CallipackInkProfile(),
                Cover = "cover.jpg",
            },
            UpstreamAssets =
            [
                new CopybookUpstreamAsset
                {
                    AssetId = "scroll-main",
                    RefWidth = 2000,
                    RefHeight = 1620,
                    Sources =
                    [
                        new CopybookUpstreamSource
                        {
                            Kind = CopybookUpstreamSourceKind.DirectImage,
                            Url = "https://upload.wikimedia.org/wikipedia/commons/9/9e/test-daodejing.png",
                            RequiresUserAgent = true,
                        },
                    ],
                    PageSegments =
                    [
                        new CopybookPageSegment { Id = "p001", X = 0, Y = 0, W = 1200, H = 1620 },
                    ],
                },
            ],
            Index = new CallipackIndex
            {
                IndexVersion = 1,
                Characters =
                [
                    new CallipackCharacter
                    {
                        Id = "c001",
                        Idx = 1,
                        Glyph = "道",
                        Col = 1,
                        PageId = "p001",
                        X = 900,
                        Y = 50,
                        W = 120,
                        H = 140,
                        ColLx = 880,
                        ColRx = 1040,
                        Cx = 0.5,
                        Cy = 0.5,
                        Aspect = 0.85,
                        Tilt = -2.0,
                    },
                    new CallipackCharacter
                    {
                        Id = "c002",
                        Idx = 2,
                        Glyph = "可",
                        Col = 1,
                        PageId = "p001",
                        X = 900,
                        Y = 220,
                        W = 120,
                        H = 110,
                        ColLx = 880,
                        ColRx = 1040,
                        Cx = 0.51,
                        Cy = 0.48,
                        Aspect = 1.09,
                        Tilt = -10.5,
                    },
                ],
            },
        };
    }

    public static CopybookRecipeDocument CreateValidLocalMatchRecipe(string id)
    {
        return new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = id,
            AcquisitionMode = CopybookAcquisitionMode.LocalFileMatch,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = id,
                IndexLevel = CallipackIndexLevel.Page,
                Work = new CallipackWork
                {
                    Title = "王羲之 · 丧乱帖（本地配对）",
                    OriginalTitle = "王羲之喪亂帖",
                    Author = "王羲之",
                    Dynasty = "东晋",
                    Script = "行草",
                    Collection = "日本宫内厅",
                    Description = "仅分发尺寸指纹与分页定义。",
                },
                Attribution = new CallipackAttribution
                {
                    License = "PD-Art",
                    Credit = "Local file match recipe",
                },
                Cover = "cover.jpg",
            },
            UpstreamAssets =
            [
                new CopybookUpstreamAsset
                {
                    AssetId = "scroll-main",
                    RefWidth = 2000,
                    RefHeight = 1200,
                    Sources = [],
                    PageSegments =
                    [
                        new CopybookPageSegment { Id = "p001", X = 0, Y = 0, W = 1200, H = 1200 },
                    ],
                },
            ],
        };
    }

    public static StoredWorkRecord ToStoredRecord(
        CopybookRecipeDocument recipe,
        string sourceProvider = "test-provider",
        int priority = 500,
        DateTimeOffset? updatedAt = null,
        long? estimatedBytes = 1_234_567)
    {
        RecipeValidator.ValidateRecipe(recipe);
        var json = JsonSerializer.Serialize(recipe, CatalogJsonContext.Default.CopybookRecipeDocument);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        var ts = updatedAt ?? new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);

        return new StoredWorkRecord
        {
            Id = recipe.Id,
            Recipe = recipe,
            RecipeJson = json,
            ContentHash = hash,
            SourceProvider = sourceProvider,
            SourceKey = recipe.Id,
            Priority = priority,
            EstimatedDownloadBytes = estimatedBytes,
            VerifiedAt = ts,
            UpdatedAt = ts,
        };
    }

    public static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalligraphyCatelog.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate CalligraphyCatelog.slnx root.");
    }
}

internal sealed class TempDirectoryScope : IDisposable
{
    public string Path { get; }

    public TempDirectoryScope()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"calligraphy-catelog-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup for SQLite WAL lock handles in tests.
        }
    }
}

internal sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => handler(request, cancellationToken);
}

internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
