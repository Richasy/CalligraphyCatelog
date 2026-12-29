// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;
using System.Text.Json;
using Xunit;

namespace Richasy.CalligraphyCatelog.Tests;

public sealed class ComplianceAndValidationTests
{
    [Theory]
    [InlineData("PD-Art", "PD-Art")]
    [InlineData("Public Domain", "PD-Art")]
    [InlineData("Public domain", "PD-Art")]
    [InlineData("PD-old-100", "PD-Art")]
    [InlineData("CC0", "CC0-1.0")]
    [InlineData("CC0-1.0", "CC0-1.0")]
    [InlineData("CC-BY-4.0", "CC-BY-4.0")]
    [InlineData("CC BY 4.0", "CC-BY-4.0")]
    public void TryNormalizeUpstreamLicense_AllowsOpenLicenses(string input, string expectedCanonical)
    {
        var ok = UpstreamCompliancePolicy.TryNormalizeUpstreamLicense(input, out var canonical, out var url);

        Assert.True(ok);
        Assert.Equal(expectedCanonical, canonical);
        Assert.StartsWith("https://creativecommons.org/", url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CC-BY-NC-4.0")]
    [InlineData("CC BY-NC-SA 4.0")]
    [InlineData("CC-BY-ND-4.0")]
    [InlineData("CC-BY-NC-ND-3.0")]
    [InlineData("NonCommercial Academic Only")]
    [InlineData("All Rights Reserved")]
    [InlineData("Copyrighted")]
    [InlineData("")]
    [InlineData(null)]
    public void TryNormalizeUpstreamLicense_RejectsNonCommercialAndClosedLicenses(string? input)
    {
        var ok = UpstreamCompliancePolicy.TryNormalizeUpstreamLicense(input, out _, out _);
        Assert.False(ok);
    }

    [Fact]
    public void ValidateRecipe_CcBy40RequiresAllFourAttributionFields()
    {
        var valid = TestFixtures.CreateValidDirectL0Recipe("cc-by-valid", license: "CC-BY-4.0");
        RecipeValidator.ValidateRecipe(valid);

        // Missing modifications must fail.
        var missingModifications = new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = "cc-by-missing-mod",
            AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = "cc-by-missing-mod",
                IndexLevel = CallipackIndexLevel.Page,
                Work = valid.Manifest.Work,
                Attribution = new CallipackAttribution
                {
                    License = "CC-BY-4.0",
                    LicenseUrl = "https://creativecommons.org/licenses/by/4.0/",
                    Credit = "Taipei NPM",
                    SourceUrl = "https://theme.npm.edu.tw/opendata/",
                    Modifications = null,
                },
                Cover = "cover.jpg",
            },
            UpstreamAssets = valid.UpstreamAssets,
        };

        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(missingModifications));
    }

    [Theory]
    [InlineData("https://minghuaji.dpm.org.cn/image/123.jpg")]
    [InlineData("https://cdn.ltfc.net/scroll/abc.png")]
    [InlineData("https://read.nlc.cn/viewer/page.jpg")]
    [InlineData("https://pan.baidu.com/s/12345")]
    [InlineData("https://www.alipan.com/s/abc")]
    [InlineData("https://drive.google.com/uc?id=123")]
    [InlineData("https://upload.wikimedia.org/a.png?token=secret")]
    [InlineData("https://upload.wikimedia.org/a.png?X-Amz-Signature=deadbeef")]
    [InlineData("https://upload.wikimedia.org/a.png?%74oken=encoded")]
    [InlineData("https://user:pass@upload.wikimedia.org/a.png")]
    [InlineData("https://upload.wikimedia.org/a.png#frag")]
    public void ValidateRecipe_RejectsDisallowedHostsTokensAndMalformedUris(string badUrl)
    {
        var recipe = TestFixtures.CreateValidDirectL0Recipe("blocked-url", sourceUrl: badUrl);
        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(recipe));
    }

    [Fact]
    public void ValidateRecipe_LocalFileMatchRejectsDownloadUrlsAndAcceptsZeroUrls()
    {
        var validLocal = TestFixtures.CreateValidLocalMatchRecipe("local-ok");
        RecipeValidator.ValidateRecipe(validLocal);

        var invalidLocal = new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = "local-with-url",
            AcquisitionMode = CopybookAcquisitionMode.LocalFileMatch,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = "local-with-url",
                IndexLevel = CallipackIndexLevel.Page,
                Work = validLocal.Manifest.Work,
                Attribution = validLocal.Manifest.Attribution,
                Cover = "cover.jpg",
            },
            UpstreamAssets =
            [
                new CopybookUpstreamAsset
                {
                    AssetId = "scroll-main",
                    RefWidth = 1000,
                    RefHeight = 1000,
                    Sources =
                    [
                        new CopybookUpstreamSource
                        {
                            Kind = CopybookUpstreamSourceKind.DirectImage,
                            Url = "https://upload.wikimedia.org/wikipedia/commons/test.png",
                        },
                    ],
                    PageSegments = [new CopybookPageSegment { Id = "p001", X = 0, Y = 0, W = 1000, H = 1000 }],
                },
            ],
        };

        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(invalidLocal));
    }

    [Fact]
    public void ValidateRecipe_RejectsL0WithIndexAndL1WithoutIndex()
    {
        var l1 = TestFixtures.CreateValidL1Recipe("l1-valid");
        RecipeValidator.ValidateRecipe(l1);

        var l1WithoutIndex = new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = "l1-missing-index",
            AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = "l1-missing-index",
                IndexLevel = CallipackIndexLevel.Character,
                Work = l1.Manifest.Work,
                Attribution = l1.Manifest.Attribution,
                Cover = "cover.jpg",
            },
            UpstreamAssets = l1.UpstreamAssets,
            Index = null,
        };
        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(l1WithoutIndex));

        var l0WithIndex = new CopybookRecipeDocument
        {
            RecipeVersion = 1,
            Id = "l0-unexpected-index",
            AcquisitionMode = CopybookAcquisitionMode.DirectDownload,
            Manifest = new CallipackManifest
            {
                FormatVersion = 1,
                Id = "l0-unexpected-index",
                IndexLevel = CallipackIndexLevel.Page,
                Work = l1.Manifest.Work,
                Attribution = l1.Manifest.Attribution,
                Cover = "cover.jpg",
            },
            UpstreamAssets = l1.UpstreamAssets,
            Index = l1.Index,
        };
        Assert.Throws<InvalidDataException>(() => RecipeValidator.ValidateRecipe(l0WithIndex));
    }

    [Fact]
    public async Task RepositorySeedRecipes_PassFullRodelReaderV1Validation()
    {
        var seedsDir = Path.Combine(TestFixtures.FindRepositoryRoot(), "data", "seeds");
        var files = Directory.GetFiles(seedsDir, "*.recipe.json", SearchOption.AllDirectories);
        Assert.True(files.Length >= 2, "Expected canonical L1 seed and local-file-match seed recipes.");

        foreach (var file in files)
        {
            var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(true);
            var recipe = JsonSerializer.Deserialize(bytes, CatalogJsonContext.Default.CopybookRecipeDocument);
            Assert.NotNull(recipe);
            RecipeValidator.ValidateRecipe(recipe!);
        }
    }
}
