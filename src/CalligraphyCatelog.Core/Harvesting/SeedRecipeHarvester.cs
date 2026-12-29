// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Loads curated L1/L0 seed recipes maintained in the repository (<c>data/seeds/**/*.recipe.json</c>).
/// Highest priority (1000) so verified character-indexed L1 recipes supersede auto-harvested L0 entries.
/// </summary>
public sealed class SeedRecipeHarvester : ICalligraphyHarvester
{
    private readonly string _seedsDirectory;
    private readonly ILogger<SeedRecipeHarvester> _logger;

    public SeedRecipeHarvester(IOptions<CatalogOptions> options, ILogger<SeedRecipeHarvester> logger)
        : this(options.Value.SeedsDirectory, logger)
    {
    }

    public SeedRecipeHarvester(string seedsDirectory, ILogger<SeedRecipeHarvester> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seedsDirectory);
        ArgumentNullException.ThrowIfNull(logger);
        _seedsDirectory = seedsDirectory;
        _logger = logger;
    }

    public string Name => "seed-recipes";

    public string Description => "Curated repository L1/L0 copybook recipes (including verified character-indexed seeds and local-file-match recipes).";

    public int Priority => 1000;

    public async Task<HarvesterResult> HarvestAsync(HarvesterContext context, CancellationToken cancellationToken)
    {
        var fullDir = CatalogOptions.ResolveBundledInputPath(_seedsDirectory);
        if (!Directory.Exists(fullDir))
        {
            throw new DirectoryNotFoundException($"Seeds directory '{fullDir}' (configured '{_seedsDirectory}') was not found.");
        }

        var recipeFiles = Directory.EnumerateFiles(fullDir, "*.recipe.json", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var candidates = new List<HarvestedWorkCandidate>(recipeFiles.Length);
        var transientFailedIds = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;

        foreach (var filePath in recipeFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
                var recipe = JsonSerializer.Deserialize(bytes, CatalogJsonContext.Default.CopybookRecipeDocument)
                    ?? throw new InvalidDataException("Seed recipe JSON deserialized to null.");

                RecipeValidator.ValidateRecipe(recipe);

                SeedSidecarMetadata? meta = null;
                var metaPath = filePath[..^".recipe.json".Length] + ".meta.json";
                if (File.Exists(metaPath))
                {
                    var metaBytes = await File.ReadAllBytesAsync(metaPath, cancellationToken).ConfigureAwait(false);
                    meta = JsonSerializer.Deserialize(metaBytes, SourceManifestJsonContext.Default.SeedSidecarMetadata);
                }

                var validatedCoverUrl = UpstreamCompliancePolicy.ValidateCoverUrl(
                    meta?.CoverUrl,
                    recipe.AcquisitionMode,
                    recipe.Id);

                long? downloadBytes = meta?.EstimatedDownloadBytes;
                DateTimeOffset? verifiedAt = context.HarvestTimestamp;

                if (context.VerifyUpstream && recipe.AcquisitionMode == CopybookAcquisitionMode.DirectDownload)
                {
                    var verification = await context.Verifier
                        .VerifyRecipeAsync(recipe, context.UserAgent, cancellationToken)
                        .ConfigureAwait(false);
                    if (!verification.Succeeded)
                    {
                        skipped++;
                        if (verification.IsTransientFailure)
                        {
                            transientFailedIds.Add(recipe.Id);
                        }

                        _logger.LogWarning(
                            "Seed recipe '{RecipeId}' failed upstream verification (transient={Transient}): {Reason}",
                            recipe.Id,
                            verification.IsTransientFailure,
                            verification.FailureReason);
                        continue;
                    }

                    downloadBytes ??= verification.DetectedDownloadBytes;
                }

                candidates.Add(new HarvestedWorkCandidate
                {
                    Recipe = recipe,
                    SourceKey = Path.GetRelativePath(fullDir, filePath).Replace('\\', '/'),
                    EstimatedDownloadBytes = downloadBytes,
                    CoverUrl = validatedCoverUrl,
                    VerifiedAt = verifiedAt,
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                skipped++;
                _logger.LogWarning(ex, "Skipping invalid seed recipe file '{FilePath}'.", filePath);
            }
        }

        return new HarvesterResult
        {
            Candidates = candidates,
            SkippedCount = skipped,
            TransientFailedWorkIds = transientFailedIds,
        };
    }
}
