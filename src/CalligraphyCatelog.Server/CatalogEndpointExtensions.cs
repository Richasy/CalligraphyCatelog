// Copyright (c) Richasy. All rights reserved.

using Microsoft.Extensions.Options;
using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core;
using Richasy.CalligraphyCatelog.Core.Harvesting;
using Richasy.CalligraphyCatelog.Core.Query;
using Richasy.CalligraphyCatelog.Core.Storage;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Richasy.CalligraphyCatelog.Server;

internal static class CatalogEndpointExtensions
{
    private static readonly string[] ReadMethods = ["GET", "HEAD"];

    public static WebApplication MapCatalogEndpoints(this WebApplication app)
    {
        app.MapMethods("/health", ReadMethods, HandleHealthAsync);

        var api = app.MapGroup("/api/v1").RequireRateLimiting("public-read");

        api.MapMethods("/catalog", ReadMethods, HandleCatalogQueryAsync);
        api.MapMethods("/facets", ReadMethods, HandleFacetsAsync);
        api.MapMethods("/works/{id}", ReadMethods, HandleWorkDetailAsync);
        api.MapMethods("/works/{id}/recipe", ReadMethods, HandleWorkRecipeAsync);
        api.MapMethods("/catalog.json", ReadMethods, HandleStaticCatalogAsync);
        api.MapMethods("/status", ReadMethods, HandleStatus);

        var options = app.Services.GetRequiredService<IOptions<CatalogOptions>>().Value;
        if (app.Environment.IsDevelopment() || options.EnableManualHarvestEndpoint)
        {
            app.MapPost("/api/v1/admin/harvest", HandleManualHarvestAsync);
        }

        return app;
    }

    private static async Task HandleHealthAsync(
        HttpContext context,
        InMemoryCatalogEngine engine,
        ICatalogStore store,
        TimeProvider timeProvider)
    {
        context.Response.Headers.CacheControl = "no-store";
        var dbReady = await store.CheckHealthAsync(context.RequestAborted).ConfigureAwait(false);
        var snapshot = engine.Current;
        var ready = engine.IsReady && dbReady;

        var payload = new HealthResponse
        {
            Status = ready ? "healthy" : "degraded",
            SnapshotReady = engine.IsReady,
            DatabaseReady = dbReady,
            TotalWorks = snapshot.Entries.Length,
            SnapshotVersion = snapshot.SnapshotVersion,
            CheckedAt = timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
        };

        await HttpCaching.WriteJsonAsync(
            context,
            ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable,
            payload,
            CatalogJsonContext.Default.HealthResponse).ConfigureAwait(false);
    }

    private static Task HandleStatus(HttpContext context, CatalogHarvestCoordinator coordinator)
    {
        context.Response.Headers.CacheControl = "no-cache";
        var status = coordinator.GetStatus();
        return HttpCaching.WriteJsonAsync(context, StatusCodes.Status200OK, status, CatalogJsonContext.Default.CatalogStatusResponse);
    }

    private static async Task HandleCatalogQueryAsync(
        HttpContext context,
        InMemoryCatalogEngine engine)
    {
        if (!engine.IsReady)
        {
            await HttpCaching.WriteServiceUnavailableAsync(context, "Catalog snapshot is warming up; please retry shortly.").ConfigureAwait(false);
            return;
        }

        if (!TryBindQueryParameters(context.Request.Query, out var parameters, out var error))
        {
            await HttpCaching.WriteJsonAsync(
                context,
                StatusCodes.Status400BadRequest,
                error!,
                CatalogJsonContext.Default.ApiErrorResponse).ConfigureAwait(false);
            return;
        }

        var response = engine.Query(parameters!);
        await HttpCaching.WriteDynamicCachedJsonAsync(
            context,
            response,
            CatalogJsonContext.Default.CatalogQueryResponse,
            HttpCaching.PublicCacheControl).ConfigureAwait(false);
    }

    private static async Task HandleFacetsAsync(
        HttpContext context,
        InMemoryCatalogEngine engine)
    {
        if (!engine.IsReady)
        {
            await HttpCaching.WriteServiceUnavailableAsync(context, "Catalog snapshot is warming up; please retry shortly.").ConfigureAwait(false);
            return;
        }

        if (!TryBindQueryParameters(context.Request.Query, out var parameters, out var error))
        {
            await HttpCaching.WriteJsonAsync(
                context,
                StatusCodes.Status400BadRequest,
                error!,
                CatalogJsonContext.Default.ApiErrorResponse).ConfigureAwait(false);
            return;
        }

        var snapshot = engine.Current;
        if (!parameters!.HasAnyFilter)
        {
            await HttpCaching.WriteEncodedPayloadAsync(
                context,
                snapshot.GlobalFacetsPayload,
                HttpCaching.PublicCacheControl).ConfigureAwait(false);
            return;
        }

        var filteredFacets = snapshot.GetFacets(parameters);
        await HttpCaching.WriteDynamicCachedJsonAsync(
            context,
            filteredFacets,
            CatalogJsonContext.Default.CatalogFacetsResponse,
            HttpCaching.PublicCacheControl).ConfigureAwait(false);
    }

    private static async Task HandleWorkDetailAsync(
        string id,
        HttpContext context,
        InMemoryCatalogEngine engine)
    {
        if (!engine.IsReady)
        {
            await HttpCaching.WriteServiceUnavailableAsync(context, "Catalog snapshot is warming up; please retry shortly.").ConfigureAwait(false);
            return;
        }

        if (!engine.TryGetWork(id, out var entry))
        {
            await HttpCaching.WriteJsonAsync(
                context,
                StatusCodes.Status404NotFound,
                new ApiErrorResponse("work_not_found", $"Copybook work '{id}' was not found."),
                CatalogJsonContext.Default.ApiErrorResponse).ConfigureAwait(false);
            return;
        }

        await HttpCaching.WriteEncodedPayloadAsync(
            context,
            entry.DetailPayload,
            HttpCaching.PublicCacheControl).ConfigureAwait(false);
    }

    private static async Task HandleWorkRecipeAsync(
        string id,
        HttpContext context,
        InMemoryCatalogEngine engine)
    {
        if (!engine.IsReady)
        {
            await HttpCaching.WriteServiceUnavailableAsync(context, "Catalog snapshot is warming up; please retry shortly.").ConfigureAwait(false);
            return;
        }

        if (!engine.TryGetWork(id, out var entry))
        {
            await HttpCaching.WriteJsonAsync(
                context,
                StatusCodes.Status404NotFound,
                new ApiErrorResponse("recipe_not_found", $"Recipe for work '{id}' was not found."),
                CatalogJsonContext.Default.ApiErrorResponse).ConfigureAwait(false);
            return;
        }

        await HttpCaching.WriteEncodedPayloadAsync(
            context,
            entry.RecipePayload,
            HttpCaching.RecipeCacheControl).ConfigureAwait(false);
    }

    private static Task HandleStaticCatalogAsync(
        HttpContext context,
        InMemoryCatalogEngine engine)
    {
        if (!engine.IsReady)
        {
            return HttpCaching.WriteServiceUnavailableAsync(context, "Catalog snapshot is warming up; please retry shortly.");
        }

        var snapshot = engine.Current;
        return HttpCaching.WriteEncodedPayloadAsync(
            context,
            snapshot.StaticCatalogPayload,
            HttpCaching.StaticCatalogCacheControl);
    }

    private static async Task HandleManualHarvestAsync(
        HttpContext context,
        CatalogHarvestCoordinator coordinator,
        IOptions<CatalogOptions> options)
    {
        var configuredKey = options.Value.AdminApiKey;
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            var suppliedKey = context.Request.Headers["X-Admin-Key"].FirstOrDefault() ?? string.Empty;
            var expectedBytes = Encoding.UTF8.GetBytes(configuredKey);
            var actualBytes = Encoding.UTF8.GetBytes(suppliedKey);
            if (!CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
            {
                await HttpCaching.WriteJsonAsync(
                    context,
                    StatusCodes.Status401Unauthorized,
                    new ApiErrorResponse("unauthorized", "Missing or invalid X-Admin-Key."),
                    CatalogJsonContext.Default.ApiErrorResponse).ConfigureAwait(false);
                return;
            }
        }

        var result = await coordinator.RunHarvestAsync("manual-trigger", context.RequestAborted).ConfigureAwait(false);
        context.Response.Headers.CacheControl = "no-store";
        await HttpCaching.WriteJsonAsync(
            context,
            StatusCodes.Status200OK,
            result,
            CatalogJsonContext.Default.HarvestTriggerResponse).ConfigureAwait(false);
    }

    private static bool TryBindQueryParameters(
        IQueryCollection query,
        out CatalogQueryParameters? parameters,
        out ApiErrorResponse? error)
    {
        parameters = null;
        error = null;

        CallipackIndexLevel? indexLevel = null;
        var rawIndexLevel = query["indexLevel"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawIndexLevel))
        {
            switch (rawIndexLevel.Trim().ToLowerInvariant())
            {
                case "page":
                case "l0":
                    indexLevel = CallipackIndexLevel.Page;
                    break;
                case "character":
                case "l1":
                    indexLevel = CallipackIndexLevel.Character;
                    break;
                default:
                    error = new ApiErrorResponse("invalid_index_level", $"Unsupported indexLevel '{rawIndexLevel}'. Expected 'page' or 'character'.");
                    return false;
            }
        }

        CopybookAcquisitionMode? acquisitionMode = null;
        var rawMode = query["acquisitionMode"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawMode))
        {
            switch (rawMode.Trim().ToLowerInvariant())
            {
                case "direct-download":
                    acquisitionMode = CopybookAcquisitionMode.DirectDownload;
                    break;
                case "local-file-match":
                    acquisitionMode = CopybookAcquisitionMode.LocalFileMatch;
                    break;
                default:
                    error = new ApiErrorResponse("invalid_acquisition_mode", $"Unsupported acquisitionMode '{rawMode}'. Expected 'direct-download' or 'local-file-match'.");
                    return false;
            }
        }

        var rawQuery = query["q"].FirstOrDefault();
        var sort = string.IsNullOrWhiteSpace(rawQuery) ? CatalogSortField.UpdatedAt : CatalogSortField.Relevance;
        var rawSort = query["sort"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawSort))
        {
            switch (rawSort.Trim().ToLowerInvariant())
            {
                case "relevance":
                    sort = CatalogSortField.Relevance;
                    break;
                case "updatedat":
                case "updated_at":
                    sort = CatalogSortField.UpdatedAt;
                    break;
                case "title":
                    sort = CatalogSortField.Title;
                    break;
                case "charcount":
                case "char_count":
                    sort = CatalogSortField.CharCount;
                    break;
                case "author":
                    sort = CatalogSortField.Author;
                    break;
                case "dynasty":
                    sort = CatalogSortField.Dynasty;
                    break;
                default:
                    error = new ApiErrorResponse("invalid_sort", $"Unsupported sort '{rawSort}'. Expected relevance, updatedAt, title, charCount, author, or dynasty.");
                    return false;
            }
        }

        var order = SortDirection.Descending;
        var rawOrder = query["order"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawOrder))
        {
            switch (rawOrder.Trim().ToLowerInvariant())
            {
                case "asc":
                    order = SortDirection.Ascending;
                    break;
                case "desc":
                    order = SortDirection.Descending;
                    break;
                default:
                    error = new ApiErrorResponse("invalid_order", $"Unsupported order '{rawOrder}'. Expected 'asc' or 'desc'.");
                    return false;
            }
        }

        var page = CatalogQueryParameters.DefaultPage;
        var rawPage = query["page"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawPage)
            && (!int.TryParse(rawPage, NumberStyles.Integer, CultureInfo.InvariantCulture, out page) || page < 1))
        {
            error = new ApiErrorResponse("invalid_page", $"Invalid page '{rawPage}'. Expected positive integer.");
            return false;
        }

        var pageSize = CatalogQueryParameters.DefaultPageSize;
        var rawPageSize = query["pageSize"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawPageSize)
            && (!int.TryParse(rawPageSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize)
                || pageSize < 1
                || pageSize > CatalogQueryParameters.MaxPageSize))
        {
            error = new ApiErrorResponse(
                "invalid_page_size",
                $"Invalid pageSize '{rawPageSize}'. Expected integer between 1 and {CatalogQueryParameters.MaxPageSize}.");
            return false;
        }

        parameters = new CatalogQueryParameters
        {
            Query = rawQuery,
            Author = query["author"].FirstOrDefault(),
            Dynasty = query["dynasty"].FirstOrDefault(),
            Script = query["script"].FirstOrDefault(),
            IndexLevel = indexLevel,
            License = query["license"].FirstOrDefault(),
            AcquisitionMode = acquisitionMode,
            Sort = sort,
            Order = order,
            Page = page,
            PageSize = pageSize,
        }.Normalize();

        return true;
    }
}
