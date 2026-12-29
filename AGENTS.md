# CalligraphyCatelog Contributor Instructions

- **SDK & solution**: `.NET 11` (`global.json`), sole solution `CalligraphyCatelog.slnx` (`Contracts` -> `Core` -> `Server` + `Tests`).
- **Hard boundaries**:
  - Metadata & recipes only — never download, store, cache, or proxy upstream image bytes or `.callipack` archives.
  - Enforce `UpstreamCompliancePolicy` and `RecipeValidator` on every ingested work; stay 100% wire-compatible with Rodel.Reader `calligraphy-copybook` v1 protocol (`catalog.json` & `recipe.json`).
  - Keep read paths lock-free via immutable `CatalogSnapshot` + `Interlocked.Exchange` and source-generated JSON (`CatalogJsonContext`, reflection disabled in `Server`).
  - Never allow a single upstream failure to evict previously verified works (`harvester_items` per-provider partition isolation in SQLite WAL).
- **Verification**:
  ```powershell
  dotnet test CalligraphyCatelog.slnx -c Release -p:NuGetAudit=false
  ```
