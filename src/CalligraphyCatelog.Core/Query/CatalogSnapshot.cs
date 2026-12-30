// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Richasy.CalligraphyCatelog.Core.Query;

/// <summary>
/// Pre-indexed, pre-serialized immutable entry inside <see cref="CatalogSnapshot"/>.
/// </summary>
public sealed class IndexedWorkEntry
{
    public required int Ordinal { get; init; }

    public required string Id { get; init; }

    public required CatalogWorkSummary Summary { get; init; }

    public required CopybookCatalogItem StaticCatalogItem { get; init; }

    public required WorkDetailResponse Detail { get; init; }

    public required EncodedPayload DetailPayload { get; init; }

    public required EncodedPayload RecipePayload { get; init; }

    public ReadOnlyMemory<byte> DetailUtf8 => DetailPayload.Identity.Bytes;

    public string DetailETag => DetailPayload.Identity.StrongETag;

    public ReadOnlyMemory<byte> RecipeUtf8 => RecipePayload.Identity.Bytes;

    public string RecipeETag => RecipePayload.Identity.StrongETag;

    public required string NormalizedTitle { get; init; }

    public required string NormalizedOriginalTitle { get; init; }

    public required string NormalizedAuthor { get; init; }

    public required string NormalizedDynasty { get; init; }

    public required string NormalizedScript { get; init; }

    public required string NormalizedCollection { get; init; }

    public required string NormalizedDescription { get; init; }

    public required string NormalizedLicense { get; init; }

    public required string IndexLevelKey { get; init; }

    public required string AcquisitionModeKey { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Lock-free immutable read snapshot containing multi-dimensional inverted indexes,
/// CJK/prefix search posting lists, and pre-serialized UTF-8 payloads with strong ETags.
/// </summary>
public sealed class CatalogSnapshot
{
    public string SnapshotVersion { get; }

    public DateTimeOffset UpdatedAt { get; }

    public string UpdatedAtIso { get; }

    public ImmutableArray<IndexedWorkEntry> Entries { get; }

    public FrozenDictionary<string, IndexedWorkEntry> EntriesById { get; }

    public CatalogFacetsResponse GlobalFacets { get; }

    public EncodedPayload GlobalFacetsPayload { get; }

    public ReadOnlyMemory<byte> GlobalFacetsUtf8 => GlobalFacetsPayload.Identity.Bytes;

    public string GlobalFacetsETag => GlobalFacetsPayload.Identity.StrongETag;

    public CopybookCatalogDocument StaticCatalog { get; }

    public EncodedPayload StaticCatalogPayload { get; }

    public ReadOnlyMemory<byte> StaticCatalogUtf8 => StaticCatalogPayload.Identity.Bytes;

    public string StaticCatalogETag => StaticCatalogPayload.Identity.StrongETag;

    public int L1CharacterCount { get; }

    public int L0PageCount { get; }

    public int DirectDownloadCount { get; }

    public int LocalFileMatchCount { get; }

    private readonly FrozenDictionary<string, int[]> _byAuthor;
    private readonly FrozenDictionary<string, int[]> _byDynasty;
    private readonly FrozenDictionary<string, int[]> _byScript;
    private readonly FrozenDictionary<string, int[]> _byIndexLevel;
    private readonly FrozenDictionary<string, int[]> _byLicense;
    private readonly FrozenDictionary<string, int[]> _byAcquisitionMode;
    private readonly FrozenDictionary<string, int[]> _unigramsAndPrefixes;
    private readonly FrozenDictionary<string, int[]> _cjkBigrams;

    private CatalogSnapshot(
        string snapshotVersion,
        DateTimeOffset updatedAt,
        ImmutableArray<IndexedWorkEntry> entries,
        FrozenDictionary<string, IndexedWorkEntry> entriesById,
        FrozenDictionary<string, int[]> byAuthor,
        FrozenDictionary<string, int[]> byDynasty,
        FrozenDictionary<string, int[]> byScript,
        FrozenDictionary<string, int[]> byIndexLevel,
        FrozenDictionary<string, int[]> byLicense,
        FrozenDictionary<string, int[]> byAcquisitionMode,
        FrozenDictionary<string, int[]> unigramsAndPrefixes,
        FrozenDictionary<string, int[]> cjkBigrams,
        CatalogFacetsResponse globalFacets,
        EncodedPayload globalFacetsPayload,
        CopybookCatalogDocument staticCatalog,
        EncodedPayload staticCatalogPayload,
        int l1CharacterCount,
        int l0PageCount,
        int directDownloadCount,
        int localFileMatchCount)
    {
        SnapshotVersion = snapshotVersion;
        UpdatedAt = updatedAt;
        UpdatedAtIso = updatedAt.ToString("O", CultureInfo.InvariantCulture);
        Entries = entries;
        EntriesById = entriesById;
        _byAuthor = byAuthor;
        _byDynasty = byDynasty;
        _byScript = byScript;
        _byIndexLevel = byIndexLevel;
        _byLicense = byLicense;
        _byAcquisitionMode = byAcquisitionMode;
        _unigramsAndPrefixes = unigramsAndPrefixes;
        _cjkBigrams = cjkBigrams;
        GlobalFacets = globalFacets;
        GlobalFacetsPayload = globalFacetsPayload;
        StaticCatalog = staticCatalog;
        StaticCatalogPayload = staticCatalogPayload;
        L1CharacterCount = l1CharacterCount;
        L0PageCount = l0PageCount;
        DirectDownloadCount = directDownloadCount;
        LocalFileMatchCount = localFileMatchCount;
    }

    public static CatalogSnapshot Build(
        IReadOnlyList<StoredWorkRecord> works,
        string catalogName,
        string? catalogDescription,
        DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(works);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogName);

        // Deterministic canonical order: L1 character works first, direct-download before local-file-match, curated priority, then newest updatedAt.
        var ordered = works
            .OrderByDescending(w => w.Recipe.Manifest.IndexLevel == CallipackIndexLevel.Character)
            .ThenByDescending(w => w.Recipe.AcquisitionMode == CopybookAcquisitionMode.DirectDownload)
            .ThenByDescending(w => w.Priority)
            .ThenByDescending(w => w.UpdatedAt)
            .ThenBy(w => w.Id, StringComparer.Ordinal)
            .ToArray();

        var updatedAtIso = updatedAt.ToString("O", CultureInfo.InvariantCulture);
        var entriesBuilder = ImmutableArray.CreateBuilder<IndexedWorkEntry>(ordered.Length);
        var byIdDict = new Dictionary<string, IndexedWorkEntry>(ordered.Length, StringComparer.Ordinal);
        var staticItems = new List<CopybookCatalogItem>(ordered.Length);

        var authorBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var dynastyBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var scriptBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var indexLevelBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var licenseBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var acquisitionBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var unigramBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var bigramBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        var l1Count = 0;
        var l0Count = 0;
        var directCount = 0;
        var localCount = 0;

        using var snapshotHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        snapshotHasher.AppendData(Encoding.UTF8.GetBytes(catalogName));

        var entryUnigrams = new HashSet<string>(StringComparer.Ordinal);
        var entryBigrams = new HashSet<string>(StringComparer.Ordinal);

        for (var ordinal = 0; ordinal < ordered.Length; ordinal++)
        {
            var record = ordered[ordinal];
            var recipe = record.Recipe;
            var manifest = recipe.Manifest;
            var work = manifest.Work;
            var indexLevelKey = manifest.IndexLevel == CallipackIndexLevel.Character ? "character" : "page";
            var acquisitionKey = recipe.AcquisitionMode == CopybookAcquisitionMode.DirectDownload
                ? "direct-download"
                : "local-file-match";

            if (manifest.IndexLevel == CallipackIndexLevel.Character)
            {
                l1Count++;
            }
            else
            {
                l0Count++;
            }

            if (recipe.AcquisitionMode == CopybookAcquisitionMode.DirectDownload)
            {
                directCount++;
            }
            else
            {
                localCount++;
            }

            var pageCount = recipe.UpstreamAssets.Sum(a => a.PageSegments.Count);
            var charCount = manifest.IndexLevel == CallipackIndexLevel.Character
                ? recipe.Index?.Characters.Count
                : null;
            var license = manifest.Attribution?.License?.Trim() ?? string.Empty;
            var itemUpdatedIso = record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
            var apiRecipeUrl = $"/api/v1/works/{Uri.EscapeDataString(record.Id)}/recipe";
            var relativeStaticRecipeUrl = $"works/{Uri.EscapeDataString(record.Id)}/recipe";

            var summary = new CatalogWorkSummary
            {
                Id = record.Id,
                Title = work.Title,
                OriginalTitle = work.OriginalTitle,
                Author = work.Author,
                Dynasty = work.Dynasty,
                Script = work.Script,
                Medium = work.Medium,
                Collection = work.Collection,
                Description = work.Description,
                IndexLevel = manifest.IndexLevel,
                CharCount = charCount,
                PageCount = pageCount,
                AcquisitionMode = recipe.AcquisitionMode,
                License = license,
                RecipeUrl = apiRecipeUrl,
                EstimatedDownloadBytes = record.EstimatedDownloadBytes,
                CoverUrl = record.CoverUrl,
                SourceProvider = record.SourceProvider,
                UpdatedAt = itemUpdatedIso,
            };

            var staticItem = new CopybookCatalogItem
            {
                Id = record.Id,
                Title = work.Title,
                Author = work.Author,
                Dynasty = work.Dynasty,
                Script = work.Script,
                IndexLevel = manifest.IndexLevel,
                CharCount = charCount,
                AcquisitionMode = recipe.AcquisitionMode,
                License = license,
                RecipeUrl = relativeStaticRecipeUrl,
                EstimatedDownloadBytes = record.EstimatedDownloadBytes,
                CoverUrl = record.CoverUrl,
                Collection = work.Collection,
                Description = work.Description,
            };
            staticItems.Add(staticItem);

            var assetSummaries = recipe.UpstreamAssets
                .Select(a => new UpstreamAssetSummary
                {
                    AssetId = a.AssetId,
                    RefWidth = a.RefWidth,
                    RefHeight = a.RefHeight,
                    HasSha256 = !string.IsNullOrWhiteSpace(a.Sha256),
                    SegmentCount = a.PageSegments.Count,
                    SourceKinds = a.Sources.Select(s => s.Kind).Distinct().ToArray(),
                })
                .ToArray();

            var detail = new WorkDetailResponse
            {
                Id = record.Id,
                IndexLevel = manifest.IndexLevel,
                AcquisitionMode = recipe.AcquisitionMode,
                Work = work,
                Attribution = manifest.Attribution,
                ReadingDirection = manifest.ReadingDirection,
                InkProfile = manifest.InkProfile,
                PageCount = pageCount,
                CharCount = charCount,
                EstimatedDownloadBytes = record.EstimatedDownloadBytes,
                CoverUrl = record.CoverUrl,
                RecipeUrl = apiRecipeUrl,
                SourceProvider = record.SourceProvider,
                UpdatedAt = itemUpdatedIso,
                VerifiedAt = record.VerifiedAt?.ToString("O", CultureInfo.InvariantCulture),
                UpstreamAssets = assetSummaries,
            };

            var detailUtf8 = JsonSerializer.SerializeToUtf8Bytes(detail, CatalogJsonContext.Default.WorkDetailResponse);
            var detailPayload = EncodedPayload.Create(detailUtf8);
            var recipeUtf8 = Encoding.UTF8.GetBytes(record.RecipeJson);
            var recipePayload = EncodedPayload.Create(recipeUtf8);

            snapshotHasher.AppendData(Encoding.UTF8.GetBytes(record.Id));
            snapshotHasher.AppendData(Encoding.UTF8.GetBytes(record.ContentHash));

            var normTitle = TextNormalizer.Normalize(work.Title);
            var normOriginalTitle = TextNormalizer.Normalize(work.OriginalTitle);
            var normAuthor = TextNormalizer.Normalize(work.Author);
            var normDynasty = TextNormalizer.Normalize(work.Dynasty);
            var normScript = TextNormalizer.Normalize(work.Script);
            var normCollection = TextNormalizer.Normalize(work.Collection);
            var normDescription = TextNormalizer.Normalize(work.Description);
            var normLicense = TextNormalizer.NormalizeFacetKey(license);

            var entry = new IndexedWorkEntry
            {
                Ordinal = ordinal,
                Id = record.Id,
                Summary = summary,
                StaticCatalogItem = staticItem,
                Detail = detail,
                DetailPayload = detailPayload,
                RecipePayload = recipePayload,
                NormalizedTitle = normTitle,
                NormalizedOriginalTitle = normOriginalTitle,
                NormalizedAuthor = normAuthor,
                NormalizedDynasty = normDynasty,
                NormalizedScript = normScript,
                NormalizedCollection = normCollection,
                NormalizedDescription = normDescription,
                NormalizedLicense = normLicense,
                IndexLevelKey = indexLevelKey,
                AcquisitionModeKey = acquisitionKey,
                UpdatedAt = record.UpdatedAt,
            };

            entriesBuilder.Add(entry);
            byIdDict[record.Id] = entry;

            AddBucket(authorBuckets, normAuthor, ordinal);
            AddBucket(dynastyBuckets, normDynasty, ordinal);
            AddBucket(scriptBuckets, normScript, ordinal);
            AddBucket(indexLevelBuckets, indexLevelKey, ordinal);
            AddBucket(licenseBuckets, normLicense, ordinal);
            AddBucket(acquisitionBuckets, acquisitionKey, ordinal);

            entryUnigrams.Clear();
            entryBigrams.Clear();
            TextNormalizer.ExtractIndexTokens(work.Title, entryUnigrams, entryBigrams);
            TextNormalizer.ExtractIndexTokens(work.OriginalTitle, entryUnigrams, entryBigrams);
            TextNormalizer.ExtractIndexTokens(work.Author, entryUnigrams, entryBigrams);
            TextNormalizer.ExtractIndexTokens(work.Dynasty, entryUnigrams, entryBigrams);
            TextNormalizer.ExtractIndexTokens(work.Script, entryUnigrams, entryBigrams);
            TextNormalizer.ExtractIndexTokens(work.Collection, entryUnigrams, entryBigrams);
            TextNormalizer.ExtractIndexTokens(work.Description, entryUnigrams, entryBigrams);

            foreach (var token in entryUnigrams)
            {
                AddBucket(unigramBuckets, token, ordinal);
            }

            foreach (var bigram in entryBigrams)
            {
                AddBucket(bigramBuckets, bigram, ordinal);
            }
        }

        var snapshotHashBytes = snapshotHasher.GetHashAndReset();
        var snapshotVersion = Convert.ToHexStringLower(snapshotHashBytes.AsSpan(0, 8));

        var entries = entriesBuilder.MoveToImmutable();
        var globalFacets = ComputeFacetsForIndices(entries, null, updatedAtIso, snapshotVersion);
        var globalFacetsUtf8 = JsonSerializer.SerializeToUtf8Bytes(globalFacets, CatalogJsonContext.Default.CatalogFacetsResponse);
        var globalFacetsPayload = EncodedPayload.Create(globalFacetsUtf8);

        var (staticCatalog, staticCatalogUtf8) = BuildBoundedStaticCatalog(
            catalogName,
            catalogDescription,
            updatedAtIso,
            staticItems);
        var staticCatalogPayload = EncodedPayload.Create(staticCatalogUtf8);

        return new CatalogSnapshot(
            snapshotVersion,
            updatedAt,
            entries,
            byIdDict.ToFrozenDictionary(StringComparer.Ordinal),
            FreezeBuckets(authorBuckets),
            FreezeBuckets(dynastyBuckets),
            FreezeBuckets(scriptBuckets),
            FreezeBuckets(indexLevelBuckets),
            FreezeBuckets(licenseBuckets),
            FreezeBuckets(acquisitionBuckets),
            FreezeBuckets(unigramBuckets),
            FreezeBuckets(bigramBuckets),
            globalFacets,
            globalFacetsPayload,
            staticCatalog,
            staticCatalogPayload,
            l1Count,
            l0Count,
            directCount,
            localCount);
    }

    /// <summary>
    /// Builds the static <c>catalog.json</c> payload strictly within Rodel.Reader's 4 MiB <c>MaxCatalogBytes</c> budget.
    /// Compacts optional descriptions first, then truncates lowest-priority trailing entries if still over budget.
    /// </summary>
    private static (CopybookCatalogDocument Document, byte[] Utf8Bytes) BuildBoundedStaticCatalog(
        string catalogName,
        string? catalogDescription,
        string updatedAtIso,
        List<CopybookCatalogItem> items)
    {
        var doc = new CopybookCatalogDocument
        {
            CatalogVersion = CopybookCatalogDocument.CurrentCatalogVersion,
            Name = catalogName,
            Description = catalogDescription,
            UpdatedAt = updatedAtIso,
            Items = items,
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, CatalogJsonContext.Default.CopybookCatalogDocument);
        if (bytes.Length <= RecipeValidator.MaxCatalogUtf8Bytes)
        {
            return (doc, bytes);
        }

        // Step 1: Omit optional long descriptions from static catalog items (still available via /api/v1/works/{id}).
        var compactItems = items
            .Select(i => new CopybookCatalogItem
            {
                Id = i.Id,
                Title = i.Title,
                Author = i.Author,
                Dynasty = i.Dynasty,
                Script = i.Script,
                IndexLevel = i.IndexLevel,
                CharCount = i.CharCount,
                AcquisitionMode = i.AcquisitionMode,
                License = i.License,
                RecipeUrl = i.RecipeUrl,
                EstimatedDownloadBytes = i.EstimatedDownloadBytes,
                CoverUrl = i.CoverUrl,
                Collection = i.Collection,
                Description = null,
            })
            .ToArray();

        doc = new CopybookCatalogDocument
        {
            CatalogVersion = CopybookCatalogDocument.CurrentCatalogVersion,
            Name = catalogName,
            Description = catalogDescription,
            UpdatedAt = updatedAtIso,
            Items = compactItems,
        };
        bytes = JsonSerializer.SerializeToUtf8Bytes(doc, CatalogJsonContext.Default.CopybookCatalogDocument);
        if (bytes.Length <= RecipeValidator.MaxCatalogUtf8Bytes)
        {
            return (doc, bytes);
        }

        // Step 2: Binary search the maximum prefix of highest-priority works that fits within 4 MiB.
        var low = 0;
        var high = compactItems.Length;
        var bestDoc = new CopybookCatalogDocument
        {
            CatalogVersion = CopybookCatalogDocument.CurrentCatalogVersion,
            Name = catalogName,
            Description = catalogDescription,
            UpdatedAt = updatedAtIso,
            Items = [],
        };
        var bestBytes = JsonSerializer.SerializeToUtf8Bytes(bestDoc, CatalogJsonContext.Default.CopybookCatalogDocument);

        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var candidateDoc = new CopybookCatalogDocument
            {
                CatalogVersion = CopybookCatalogDocument.CurrentCatalogVersion,
                Name = catalogName,
                Description = catalogDescription,
                UpdatedAt = updatedAtIso,
                Items = compactItems[..mid],
            };
            var candidateBytes = JsonSerializer.SerializeToUtf8Bytes(candidateDoc, CatalogJsonContext.Default.CopybookCatalogDocument);
            if (candidateBytes.Length <= RecipeValidator.MaxCatalogUtf8Bytes)
            {
                bestDoc = candidateDoc;
                bestBytes = candidateBytes;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return (bestDoc, bestBytes);
    }

    public bool TryGetWork(string id, out IndexedWorkEntry entry)
        => EntriesById.TryGetValue(id, out entry!);

    public CatalogQueryResponse Query(CatalogQueryParameters rawParameters)
    {
        var parameters = rawParameters.Normalize();
        var candidates = FilterCandidates(parameters, out var normalizedQuery, out var clauses);

        var total = candidates.Length;
        var totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)parameters.PageSize);

        var effectiveSort = parameters.Sort;
        if (effectiveSort == CatalogSortField.Relevance && string.IsNullOrEmpty(normalizedQuery))
        {
            effectiveSort = CatalogSortField.UpdatedAt;
        }

        var sortedIndices = SortCandidates(candidates, effectiveSort, parameters.Order, normalizedQuery, clauses);

        var skip = ((long)parameters.Page - 1L) * parameters.PageSize;
        var items = skip >= sortedIndices.Length
            ? Array.Empty<CatalogWorkSummary>()
            : SliceSummaries(sortedIndices, (int)skip, parameters.PageSize);

        return new CatalogQueryResponse
        {
            Items = items,
            Total = total,
            Page = parameters.Page,
            PageSize = parameters.PageSize,
            TotalPages = totalPages,
            Sort = FormatSortField(effectiveSort),
            Order = parameters.Order == SortDirection.Ascending ? "asc" : "desc",
            UpdatedAt = UpdatedAtIso,
            SnapshotVersion = SnapshotVersion,
        };
    }

    public CatalogFacetsResponse GetFacets(CatalogQueryParameters? rawParameters)
    {
        if (rawParameters is null || !rawParameters.HasAnyFilter)
        {
            return GlobalFacets;
        }

        var parameters = rawParameters.Normalize();
        var candidates = FilterCandidates(parameters, out _, out _);
        return ComputeFacetsForIndices(Entries, candidates, UpdatedAtIso, SnapshotVersion);
    }

    public static string ComputeStrongETag(ReadOnlySpan<byte> payload)
        => EncodedPayload.ComputeStrongETag(payload);

    private int[] FilterCandidates(
        CatalogQueryParameters parameters,
        out string normalizedQuery,
        out IReadOnlyList<string> clauses)
    {
        normalizedQuery = TextNormalizer.Normalize(parameters.Query);
        clauses = TextNormalizer.ExtractQueryClauses(normalizedQuery);

        var postingLists = new List<int[]>(8);

        if (!TryAddDimensionFilter(_byAuthor, parameters.Author, postingLists))
        {
            return [];
        }

        if (!TryAddDimensionFilter(_byDynasty, parameters.Dynasty, postingLists))
        {
            return [];
        }

        if (!TryAddDimensionFilter(_byScript, parameters.Script, postingLists))
        {
            return [];
        }

        if (parameters.IndexLevel.HasValue)
        {
            var key = parameters.IndexLevel.Value == CallipackIndexLevel.Character ? "character" : "page";
            if (!_byIndexLevel.TryGetValue(key, out var list))
            {
                return [];
            }

            postingLists.Add(list);
        }

        if (!TryAddDimensionFilter(_byLicense, parameters.License, postingLists))
        {
            return [];
        }

        if (parameters.AcquisitionMode.HasValue)
        {
            var key = parameters.AcquisitionMode.Value == CopybookAcquisitionMode.DirectDownload
                ? "direct-download"
                : "local-file-match";
            if (!_byAcquisitionMode.TryGetValue(key, out var list))
            {
                return [];
            }

            postingLists.Add(list);
        }

        foreach (var clause in clauses)
        {
            if (TextNormalizer.IsCjk(clause[0]))
            {
                if (clause.Length == 1)
                {
                    if (!_unigramsAndPrefixes.TryGetValue(clause, out var list))
                    {
                        return [];
                    }

                    postingLists.Add(list);
                }
                else
                {
                    for (var i = 0; i < clause.Length - 1; i++)
                    {
                        var bigram = clause.Substring(i, 2);
                        if (!_cjkBigrams.TryGetValue(bigram, out var list))
                        {
                            return [];
                        }

                        postingLists.Add(list);
                    }
                }
            }
            else
            {
                var lookup = clause.Length > 16 ? clause[..16] : clause;
                if (!_unigramsAndPrefixes.TryGetValue(lookup, out var list))
                {
                    return [];
                }

                postingLists.Add(list);
            }
        }

        int[] intersected;
        if (postingLists.Count == 0)
        {
            intersected = new int[Entries.Length];
            for (var i = 0; i < intersected.Length; i++)
            {
                intersected[i] = i;
            }
        }
        else
        {
            postingLists.Sort(static (a, b) => a.Length.CompareTo(b.Length));
            intersected = postingLists[0];
            for (var i = 1; i < postingLists.Count && intersected.Length > 0; i++)
            {
                intersected = IntersectSorted(intersected, postingLists[i]);
            }
        }

        if (clauses.Count == 0 || intersected.Length == 0)
        {
            return intersected;
        }

        // Verify exact clause substring containment so multi-char CJK or long ASCII queries have zero false positives.
        var verified = new List<int>(intersected.Length);
        foreach (var ordinal in intersected)
        {
            if (MatchesAllClauses(Entries[ordinal], clauses))
            {
                verified.Add(ordinal);
            }
        }

        return verified.ToArray();
    }

    private static bool TryAddDimensionFilter(
        FrozenDictionary<string, int[]> index,
        string? rawValue,
        List<int[]> postingLists)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return true;
        }

        var key = TextNormalizer.NormalizeFacetKey(rawValue);
        if (!index.TryGetValue(key, out var list))
        {
            return false;
        }

        postingLists.Add(list);
        return true;
    }

    private static int[] IntersectSorted(int[] smaller, int[] larger)
    {
        var result = new List<int>(smaller.Length);
        if (larger.Length > smaller.Length * 8)
        {
            // Galloping / binary search when one posting list is much smaller than the other.
            var searchStart = 0;
            foreach (var target in smaller)
            {
                var found = Array.BinarySearch(larger, searchStart, larger.Length - searchStart, target);
                if (found >= 0)
                {
                    result.Add(target);
                    searchStart = found + 1;
                }
                else
                {
                    var insertion = ~found;
                    if (insertion >= larger.Length)
                    {
                        break;
                    }

                    searchStart = insertion;
                }
            }

            return result.ToArray();
        }

        var i = 0;
        var j = 0;
        while (i < smaller.Length && j < larger.Length)
        {
            var a = smaller[i];
            var b = larger[j];
            if (a == b)
            {
                result.Add(a);
                i++;
                j++;
            }
            else if (a < b)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return result.ToArray();
    }

    private static bool MatchesAllClauses(IndexedWorkEntry entry, IReadOnlyList<string> clauses)
    {
        foreach (var clause in clauses)
        {
            if (entry.NormalizedTitle.Contains(clause, StringComparison.Ordinal)
                || entry.NormalizedOriginalTitle.Contains(clause, StringComparison.Ordinal)
                || entry.NormalizedAuthor.Contains(clause, StringComparison.Ordinal)
                || entry.NormalizedDynasty.Contains(clause, StringComparison.Ordinal)
                || entry.NormalizedScript.Contains(clause, StringComparison.Ordinal)
                || entry.NormalizedCollection.Contains(clause, StringComparison.Ordinal)
                || entry.NormalizedDescription.Contains(clause, StringComparison.Ordinal))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private int[] SortCandidates(
        int[] candidates,
        CatalogSortField sort,
        SortDirection direction,
        string normalizedQuery,
        IReadOnlyList<string> clauses)
    {
        if (candidates.Length <= 1)
        {
            return candidates;
        }

        var copy = (int[])candidates.Clone();
        var descending = direction == SortDirection.Descending;

        if (sort == CatalogSortField.Relevance && clauses.Count > 0)
        {
            var scores = new Dictionary<int, int>(copy.Length);
            foreach (var ordinal in copy)
            {
                scores[ordinal] = ComputeRelevanceScore(Entries[ordinal], normalizedQuery, clauses);
            }

            Array.Sort(copy, (a, b) =>
            {
                var cmp = scores[a].CompareTo(scores[b]);
                if (cmp != 0)
                {
                    return descending ? -cmp : cmp;
                }

                return a.CompareTo(b);
            });
            return copy;
        }

        Array.Sort(copy, (a, b) =>
        {
            var ea = Entries[a];
            var eb = Entries[b];
            var cmp = sort switch
            {
                CatalogSortField.Title => string.Compare(ea.Summary.Title, eb.Summary.Title, StringComparison.Ordinal),
                CatalogSortField.Author => string.Compare(ea.Summary.Author ?? string.Empty, eb.Summary.Author ?? string.Empty, StringComparison.Ordinal),
                CatalogSortField.Dynasty => string.Compare(ea.Summary.Dynasty ?? string.Empty, eb.Summary.Dynasty ?? string.Empty, StringComparison.Ordinal),
                CatalogSortField.CharCount => (ea.Summary.CharCount ?? 0).CompareTo(eb.Summary.CharCount ?? 0),
                _ => ea.UpdatedAt.CompareTo(eb.UpdatedAt),
            };

            if (cmp != 0)
            {
                return descending ? -cmp : cmp;
            }

            return string.Compare(ea.Id, eb.Id, StringComparison.Ordinal);
        });

        return copy;
    }

    private static int ComputeRelevanceScore(IndexedWorkEntry entry, string normalizedQuery, IReadOnlyList<string> clauses)
    {
        var score = entry.Summary.IndexLevel == CallipackIndexLevel.Character ? 15 : 0;

        if (!string.IsNullOrEmpty(normalizedQuery))
        {
            if (entry.NormalizedTitle.Equals(normalizedQuery, StringComparison.Ordinal)
                || entry.NormalizedAuthor.Equals(normalizedQuery, StringComparison.Ordinal))
            {
                score += 200;
            }
            else if (entry.NormalizedTitle.StartsWith(normalizedQuery, StringComparison.Ordinal))
            {
                score += 120;
            }
            else if (entry.NormalizedTitle.Contains(normalizedQuery, StringComparison.Ordinal))
            {
                score += 80;
            }
        }

        foreach (var clause in clauses)
        {
            if (entry.NormalizedTitle.Contains(clause, StringComparison.Ordinal))
            {
                score += 50;
            }

            if (entry.NormalizedOriginalTitle.Contains(clause, StringComparison.Ordinal))
            {
                score += 35;
            }

            if (entry.NormalizedAuthor.Contains(clause, StringComparison.Ordinal))
            {
                score += 45;
            }

            if (entry.NormalizedDynasty.Contains(clause, StringComparison.Ordinal))
            {
                score += 25;
            }

            if (entry.NormalizedScript.Contains(clause, StringComparison.Ordinal))
            {
                score += 30;
            }

            if (entry.NormalizedCollection.Contains(clause, StringComparison.Ordinal))
            {
                score += 20;
            }

            if (entry.NormalizedDescription.Contains(clause, StringComparison.Ordinal))
            {
                score += 10;
            }
        }

        return score;
    }

    private CatalogWorkSummary[] SliceSummaries(int[] sortedIndices, int skip, int take)
    {
        var count = Math.Min(take, sortedIndices.Length - skip);
        var result = new CatalogWorkSummary[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = Entries[sortedIndices[skip + i]].Summary;
        }

        return result;
    }

    private static CatalogFacetsResponse ComputeFacetsForIndices(
        ImmutableArray<IndexedWorkEntry> entries,
        int[]? candidateIndices,
        string updatedAtIso,
        string snapshotVersion)
    {
        var authors = new Dictionary<string, int>(StringComparer.Ordinal);
        var dynasties = new Dictionary<string, int>(StringComparer.Ordinal);
        var scripts = new Dictionary<string, int>(StringComparer.Ordinal);
        var indexLevels = new Dictionary<string, int>(StringComparer.Ordinal);
        var licenses = new Dictionary<string, int>(StringComparer.Ordinal);
        var acquisitionModes = new Dictionary<string, int>(StringComparer.Ordinal);

        var count = candidateIndices?.Length ?? entries.Length;
        for (var i = 0; i < count; i++)
        {
            var entry = candidateIndices is null ? entries[i] : entries[candidateIndices[i]];
            IncrementFacet(authors, entry.Summary.Author);
            IncrementFacet(dynasties, entry.Summary.Dynasty);
            IncrementFacet(scripts, entry.Summary.Script);
            IncrementFacet(indexLevels, entry.IndexLevelKey);
            IncrementFacet(licenses, entry.Summary.License);
            IncrementFacet(acquisitionModes, entry.AcquisitionModeKey);
        }

        return new CatalogFacetsResponse
        {
            TotalWorks = count,
            UpdatedAt = updatedAtIso,
            SnapshotVersion = snapshotVersion,
            Authors = ToOrderedFacetBuckets(authors),
            Dynasties = ToOrderedFacetBuckets(dynasties),
            Scripts = ToOrderedFacetBuckets(scripts),
            IndexLevels = ToOrderedFacetBuckets(indexLevels),
            Licenses = ToOrderedFacetBuckets(licenses),
            AcquisitionModes = ToOrderedFacetBuckets(acquisitionModes),
        };
    }

    private static void IncrementFacet(Dictionary<string, int> counts, string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        var trimmed = rawValue.Trim();
        counts[trimmed] = counts.TryGetValue(trimmed, out var current) ? current + 1 : 1;
    }

    private static FacetBucket[] ToOrderedFacetBuckets(Dictionary<string, int> counts)
        => counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new FacetBucket(kv.Key, kv.Value))
            .ToArray();

    private static void AddBucket(Dictionary<string, List<int>> buckets, string key, int ordinal)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        if (!buckets.TryGetValue(key, out var list))
        {
            list = new List<int>(4);
            buckets[key] = list;
        }

        list.Add(ordinal);
    }

    private static FrozenDictionary<string, int[]> FreezeBuckets(Dictionary<string, List<int>> buckets)
    {
        var materialized = new Dictionary<string, int[]>(buckets.Count, StringComparer.Ordinal);
        foreach (var (key, list) in buckets)
        {
            materialized[key] = list.ToArray();
        }

        return materialized.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string FormatSortField(CatalogSortField sort) => sort switch
    {
        CatalogSortField.Relevance => "relevance",
        CatalogSortField.Title => "title",
        CatalogSortField.CharCount => "charCount",
        CatalogSortField.Author => "author",
        CatalogSortField.Dynasty => "dynasty",
        _ => "updatedAt",
    };
}
