// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core.Storage;

namespace Richasy.CalligraphyCatelog.Core.Query;

/// <summary>
/// Thread-safe, lock-free read engine holding the current immutable <see cref="CatalogSnapshot"/>.
/// Background harvests replace the snapshot atomically via <see cref="Interlocked.Exchange{T}"/>.
/// </summary>
public sealed class InMemoryCatalogEngine
{
    private CatalogSnapshot _current;
    private int _isReady;

    public InMemoryCatalogEngine(IOptions<CatalogOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _current = CatalogSnapshot.Build(
            [],
            options.Value.CatalogName,
            options.Value.CatalogDescription,
            timeProvider.GetUtcNow());
    }

    public CatalogSnapshot Current => Volatile.Read(ref _current);

    public bool IsReady => Volatile.Read(ref _isReady) == 1;

    public CatalogSnapshot Swap(
        IReadOnlyList<StoredWorkRecord> activeWorks,
        string catalogName,
        string? catalogDescription,
        DateTimeOffset updatedAt)
    {
        var next = CatalogSnapshot.Build(activeWorks, catalogName, catalogDescription, updatedAt);
        Interlocked.Exchange(ref _current, next);
        Volatile.Write(ref _isReady, 1);
        return next;
    }

    public CatalogQueryResponse Query(CatalogQueryParameters parameters)
        => Current.Query(parameters);

    public CatalogFacetsResponse GetFacets(CatalogQueryParameters? parameters)
        => Current.GetFacets(parameters);

    public bool TryGetWork(string id, out IndexedWorkEntry entry)
        => Current.TryGetWork(id, out entry);
}
