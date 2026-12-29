# CalligraphyCatelog

Centralized, **metadata-only** calligraphy copybook catalog & recipe aggregation Web API (**.NET 11**) for [Rodel.Reader](https://github.com/Richasy/Rodel.Reader) (`Rodel.Reader.Sprout` desktop and `Rodel.Reader.Android` mobile).

## Hard Boundaries

- **Zero image or `.callipack` hosting/proxying**: This service strictly aggregates, verifies, indexes, and serves JSON metadata and v1 `recipe.json` documents. Clients fetch upstream open museum/IIIF imagery directly, verify pixel dimensions/SHA-256 locally, and assemble offline `.callipack` archives on-device.
- **Open-license compliance**: Only `PD-Art` / `Public Domain`, `CC0-1.0`, and `CC-BY-4.0` (with all four attribution fields: `credit`, `licenseUrl`, `sourceUrl`, `modifications`) are accepted for `direct-download`. Non-commercial (`CC-BY-NC*`), no-derivatives (`*ND`), closed/anti-hotlink platforms, token/session query URLs, and cloud-drive links are rejected. Works without open download endpoints are only published as zero-URL `local-file-match` recipes.

## Architecture

- **`src/CalligraphyCatelog.Contracts`**: Rodel.Reader v1 `.callipack` / `catalog.json` / `recipe.json` models, source-generated `CatalogJsonContext`, `UpstreamCompliancePolicy`, and `RecipeValidator`.
- **`src/CalligraphyCatelog.Core`**:
  - **SQLite persistence** (`SqliteCatalogStore`): WAL mode, composite facet indexes, FTS5 full-text search, and per-harvester fault-isolated partitions (`harvester_items` -> materialized `works`).
  - **Lock-free in-memory read engine** (`InMemoryCatalogEngine` / `CatalogSnapshot`): immutable snapshots atomically swapped via `Interlocked.Exchange`, multi-dimensional inverted indexes, simplified/traditional Chinese + ASCII prefix posting lists, and pre-serialized UTF-8 payloads with strong ETags.
  - **Daily polling harvesters** (`DailyHarvestBackgroundService` + `PeriodicTimer`):
    - `SeedRecipeHarvester` (priority `1000`): curated L1 character-indexed and `local-file-match` recipes under `data/seeds/`.
    - `IiifMuseumHarvester` (priority `600`): open museum IIIF Image API v2/v3 endpoints with live `info.json` dimension verification (`data/sources/iiif-sources.json`).
    - `WikimediaCommonsHarvester` (priority `500`): Wikimedia Commons open-domain / Taipei NPM CC0 works via MediaWiki `imageinfo` API (`data/sources/wikimedia-sources.json`).
- **`src/CalligraphyCatelog.Server`**: ASP.NET Core `.NET 11` read-only Minimal API with strong `ETag` + `If-None-Match` (`304 Not Modified`), `Cache-Control`, Brotli/Gzip response compression, read-only CORS, and per-IP fixed-window rate limiting.

## Read-Only Endpoints

| Method & Route | Description |
|---|---|
| `GET /api/v1/catalog` | Search & filter (`q`, `author`, `dynasty`, `script`, `indexLevel`, `license`, `acquisitionMode`, `sort`, `order`, `page`, `pageSize`) |
| `GET /api/v1/facets` | Global or filter-aware facet counts (authors, dynasties, scripts, index levels, licenses, acquisition modes) |
| `GET /api/v1/works/{id}` | Complete bibliographic metadata, open-license attribution, and upstream asset summary |
| `GET /api/v1/works/{id}/recipe` | Rodel.Reader v1 compliant `recipe.json` (pre-serialized UTF-8 + strong `ETag`) |
| `GET /api/v1/catalog.json` | Static-compatible Rodel.Reader v1 `catalog.json` snapshot (`recipeUrl` resolves to `works/{id}/recipe`) |
| `GET /health` | Lightweight snapshot & SQLite readiness probe |
| `GET /api/v1/status` | Last/next harvest timestamps, work counts, and per-harvester health metrics |
| `POST /api/v1/admin/harvest` | Manual harvest trigger (Development or `EnableManualHarvestEndpoint=true` with optional `X-Admin-Key`) |

## Quick Start

```powershell
# Build & test (requires .NET 11 SDK)
dotnet test CalligraphyCatelog.slnx -c Release -p:NuGetAudit=false

# Run locally on http://127.0.0.1:5268
dotnet run --project src\CalligraphyCatelog.Server\CalligraphyCatelog.Server.csproj -c Release
```
