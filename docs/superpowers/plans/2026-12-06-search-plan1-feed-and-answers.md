# Search plan 1: the region feed and the viewer's answers — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** On a single-machine grid (plans Local, Simple Public, Grid Asset Server), the viewer's Places, Land sales and
Classifieds tabs answer from every region on the Robust computer, in under 10 ms inside the service, with regions sending
their data on a slow timer only when it changed.

**Architecture:** A new region module, `GridGateSearch`, wakes every 10 minutes per region, builds a JSON copy of the
region's parcels and "Show in search" objects, and POSTs it to the launcher only when its checksum changed. The launcher
checks the program's search key, stores the copy in a new `search` database, and keeps an in-memory index that answers
OpenSimSearch's XML-RPC `dir_*` calls on the main web port. Classifieds are read from Robust's `classifieds` table every
minute. Regions that aren't on Robust's map are hidden.

**Tech Stack:** C# / .NET 10, OpenSim region modules (Mono.Addins, Nini), ASP.NET minimal APIs, MySqlConnector on MariaDB,
xUnit v3 on Microsoft.Testing.Platform, `Microsoft.Extensions.TimeProvider.Testing`.

**Spec:** `docs/superpowers/specs/2026-12-06-search-design.md`

**The search plans:** this is plan 1 of 4. Plan 2 brings in Region Servers: pairing that works with money off, pins, and
the transport across computers. Plan 3 adds events. Plan 4 adds the `/search` page (objects included), the web search tab
and the Search settings page. Paid listings and bids are a later, separate money release (spec §8.3). Plan 1 already
collects objects, so plan 4 only has to show them.

## Global Constraints

- Regions do nothing for search while starting: the first send is about 10 minutes after the region is loaded (spec §2.4, §6.2).
- The region never walks all its objects for search; only the flagged-object list is read at a wake (spec §6.2).
- A wake with nothing changed makes no network call (spec §11).
- Service answer under 10 ms at the 99th percentile with 50,000 parcels and 50,000 objects (spec §11).
- Reading (`dir_*`) needs no key; sending needs the program's search key (spec §6.3, §6.4).
- Listed only if public: the parcel's "Show in search" flag (`0x1000`) is set, the region doesn't block search, the estate
  is public, and the parcel isn't limited to an access list or a group. Maturity flags are always applied (spec §6.4).
- Search works with money Off: nothing in this plan may depend on money's mode, keys, database or host.
- OpenSimSearch's only change: its timeout goes from 30 s to 2 s (spec §6.4).
- Connected Server and preset grids keep the preset's `[Search]` section untouched (`GridConfigWriter.PresetSections`).
- New region-module files use BCL types only where the launcher or integration tests also compile them (pattern:
  `addon-modules/GridGateMoney/MoneyServiceClient.cs`).
- Commit messages name no finding ids and no GridGate bugs; they end with
  `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

1. **Odd viewer input:** non-numeric `flags`, a negative or huge `query_start`, empty `text`, or an unknown method. Each
   gets `success` with an empty `data` array (or `success=false` for an unknown method), never a fault the module would
   crash on. Tests: Task 6 `Odd_input_answers_empty`.
2. **Accents, case and short words:** "Café" is found by "cafe", "CAFE" and "café", and "pub" matches a parcel named
   "The Pub". Tests: Task 4 `Text_matching_ignores_case_and_accents`, `Three_letter_words_match`.
3. **Parcels joined or deleted between sends:** a region's new copy replaces the old one completely, so a parcel that is
   gone stops showing. Tests: Task 5 `A_new_copy_replaces_the_region`.
4. **A send the key doesn't cover, or one that is too big:** refused, and nothing is stored or indexed. Tests: Task 5
   `Other_programs_region_is_refused`, `Oversized_send_is_refused`.
5. **Launcher restart:** the index comes back from the `search` database before any region sends, and a region missing from
   Robust's map is hidden, not deleted. Tests: Task 7 `Index_is_restored_at_start`, `Offline_region_is_hidden_then_back`.

---

### Task 1: The `search` database and its tables

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Settings/LauncherSettings.cs` (`DatabaseSecrets` gains `string SearchPassword = ""`)
- Modify: `Launcher/GridGate.Launcher.Core/Database/DatabaseProvisioner.cs`
- Modify: `Launcher/GridGate.Launcher.Core/Database/GridDb.cs`
- Create: `Launcher/GridGate.Launcher.Core/Search/SearchSchema.cs`
- Create: `Launcher/GridGate.Launcher.Core/Search/SearchStartup.cs`
- Modify: `Launcher/GridGate.Launcher.Core/Grid/GridController.cs` (call `SearchStartup.TryPrepareAsync` next to `MoneyStartup.TryPrepareAsync`, line ~1782)
- Test: `Launcher/GridGate.Launcher.IntegrationTests/SearchSchemaTests.cs`
- Test: `Launcher/GridGate.Launcher.Tests/SearchStartupTests.cs`

**Interfaces:**
- Produces: `GridDb.OpenSearchAsync(LauncherSettings s, uint timeoutSeconds, CancellationToken ct)` and
  `GridDb.OpenSearchAsRootAsync(...)`, same shape as the money pair.
- Produces: `SearchSchema.Version = 1`, `SearchSchema.EnsureAsync(MySqlConnection root, CancellationToken ct)`.
- Produces: `SearchStartup.TryPrepareAsync(LauncherSettings s, Func<Func<LauncherSettings, LauncherSettings>, LauncherSettings> update, ILogger log, CancellationToken ct)`:
  on a plan where `PlanCatalog.RunsRobust(s)`, it gives `Db.SearchPassword` a new password (`Secrets.NewPassword`, the same
  length as money's) when empty, provisions the database, and ensures the schema. Other plans: nothing. It never throws.
- Tables (all `utf8mb4`), the contract later tasks read and write:
  - `search_regions(region_id CHAR(36) PK, key_id VARCHAR(80) NOT NULL, name VARCHAR(255) NOT NULL, maturity TINYINT NOT NULL, block_search TINYINT NOT NULL, public_access TINYINT NOT NULL, checksum CHAR(64) NOT NULL, received_at BIGINT NOT NULL, last_online BIGINT NOT NULL)`
  - `search_parcels(parcel_id CHAR(36) PK, region_id CHAR(36) NOT NULL, name VARCHAR(255), description VARCHAR(255), flags INT UNSIGNED, category INT, area INT, sale_price INT, auth_buyer_id CHAR(36), owner_id CHAR(36), group_id CHAR(36), is_group_owned TINYINT, landing_x FLOAT, landing_y FLOAT, landing_z FLOAT, snapshot_id CHAR(36), access_limited TINYINT, KEY (region_id))`
  - `search_objects(object_id CHAR(36) PK, region_id CHAR(36) NOT NULL, parcel_id CHAR(36), name VARCHAR(255), description VARCHAR(255), owner_id CHAR(36), pos_x FLOAT, pos_y FLOAT, pos_z FLOAT, sale_price INT, KEY (region_id))`
  - `state(name VARCHAR(40) PK, value VARCHAR(255))`, seeded with `('schema_version','1')`.
- `searchuser` gets `SELECT, INSERT, UPDATE, DELETE` on these four tables only (pattern: `MoneySchema.Grants`).

- [ ] **Step 1: Write the failing tests.** Integration test `SearchSchemaTests.Schema_is_created_once_and_again_is_harmless`
  (with the `MoneyMariaDb` fixture pattern): `EnsureAsync` twice gives the four tables and `schema_version = '1'`.
  `Searchuser_cannot_drop_tables`: `DROP TABLE search_parcels` as searchuser fails. Unit test
  `SearchStartupTests.Region_server_and_connected_plans_do_nothing`, and `First_start_makes_a_password_once`: two calls
  leave the same non-empty `SearchPassword`.
- [ ] **Step 2: Run them and see them fail.** Run: `dotnet test --project Launcher/GridGate.Launcher.Tests -c Release -- --filter-class "*SearchStartupTests"`. Expected: FAIL (types missing).
- [ ] **Step 3: Implement** the secrets field, `Provision(conn, "search", "searchuser", s.Db.SearchPassword, grantAll: false, ct)` when the password isn't empty, the `GridDb` openers, `SearchSchema` and `SearchStartup`, and the `GridController` call.
- [ ] **Step 4: Run both test classes and see them pass.** Run the command above, then
  `dotnet test --project Launcher/GridGate.Launcher.IntegrationTests -c Release -- --filter-class "*SearchSchemaTests"` with `GRIDGATE_MARIADB_BIN` set. Expected: PASS.
- [ ] **Step 5: Commit** — `feat(search): the search database and its tables`.

### Task 2: Search keys and region INI settings

**Files:**
- Create: `Launcher/GridGate.Launcher.Core/Search/SearchSettings.cs`
- Modify: `Launcher/GridGate.Launcher.Core/Settings/LauncherSettings.cs` (`public SearchSettings Search { get; init; } = new();`)
- Modify: `Launcher/GridGate.Launcher.Core/Money/RegionKeyRing.cs` (add `ForSearch`)
- Modify: `Launcher/GridGate.Launcher.Core/Grid/GridController.cs` (ensure keys next to line ~1689)
- Modify: `Launcher/GridGate.Launcher.Core/Config/GridConfigWriter.cs`
- Modify: `addon-modules/OpenSimSearch/Modules/SearchModule/OpenSearch.cs:160` (`30000` → `2000`)
- Modify: `Launcher/GridGate.Launcher.Tests/Snapshots/{local,simple-public,grid-asset}.OpenSim.ini` (recapture)
- Test: `Launcher/GridGate.Launcher.Tests/SearchKeysTests.cs`, `Launcher/GridGate.Launcher.Tests/GridConfigWriterTests.cs`

**Interfaces:**
- Produces: `sealed record SearchSettings(Dictionary<string, string>? ProgramKeys = null)` with
  `IReadOnlyDictionary<string,string> Keys` (never null), and a `ToString` that hides the keys (pattern: `MoneySettings`).
- Produces: `SearchKeys.EnsureProgramKeys(LauncherSettings s) -> LauncherSettings`: one key per region program
  (`MoneyKeys.KeyLength` = 48 characters) when `PlanCatalog.RunsRobust(s)`; returns the same instance when nothing changed.
  Keys of programs that no longer exist are dropped.
- Produces: `RegionKeyRing.ForSearch(LauncherSettings s) -> RegionKeyRing`: one grant per search program key, whose
  `Regions` are that program's regions that aren't deleted. `TryAuthenticate` is unchanged.
- Region INI, written for each program only when `PlanCatalog.RunsRobust(s)` and the grid isn't a preset grid, as a `last:`
  action like `MoneySection`:
  - `[Search] Module = OpenSimSearch`, `SearchURL = http://127.0.0.1:{WebPort}/search/v1/query`
  - `[GridGateSearch] ServiceURI = http://127.0.0.1:{WebPort}/search/v1/`, `RegionKey = {that program's search key}`
  - `[DataSnapshot] index_sims = false`
- Robust INI: `[LoginService] SearchURL` stays commented out in this plan (plan 4 sets it).

- [ ] **Step 1: Write the failing tests.**
  - `SearchKeysTests.Each_program_gets_its_own_key`
  - `Keys_survive_a_second_call`
  - `Region_server_gets_no_keys`
  - `Search_ring_covers_only_that_programs_regions`: key of p1 authenticates with a grant holding p1's region IDs and none of p2's.
  - `Search_and_money_keys_are_different`: with money on, no search key equals a money key.
  - `GridConfigWriterTests.Search_section_points_at_the_launcher` (Local plan: the three sections above, with port 8001)
  - `Connected_server_keeps_the_presets_search` (OSgrid `SearchURL` unchanged; no `[GridGateSearch]`).
- [ ] **Step 2: Run them and see them fail.** `dotnet test --project Launcher/GridGate.Launcher.Tests -c Release -- --filter-class "*SearchKeysTests"`. Expected: FAIL.
- [ ] **Step 3: Implement** the settings, key ensuring, `ForSearch`, the INI action and the OpenSimSearch timeout. Recapture snapshots with `GG_CAPTURE_SNAPSHOTS=1` and check that the diff shows only the three sections.
- [ ] **Step 4: Run the whole Launcher unit test project.** `dotnet test --project Launcher/GridGate.Launcher.Tests -c Release`. Expected: PASS.
- [ ] **Step 5: Commit** — `feat(search): search keys and the regions' search settings`.

### Task 3: The wire format shared by region and launcher

**Files:**
- Create: `addon-modules/GridGateSearch/SearchFeedWire.cs` (BCL only)
- Modify: `Launcher/GridGate.Launcher.Core/GridGate.Launcher.Core.csproj` (`<Compile Include="..\..\addon-modules\GridGateSearch\SearchFeedWire.cs" Link="Search\SearchFeedWire.cs" />`)
- Test: `Launcher/GridGate.Launcher.Tests/SearchFeedWireTests.cs`

**Interfaces:**
- Produces, namespace `GridGate.Search.Wire`, serialized with `JsonSerializerDefaults.Web`:
  - `sealed record RegionFeed(Guid RegionId, string Name, int Maturity, bool BlockSearch, bool PublicAccess, IReadOnlyList<ParcelFeed> Parcels, IReadOnlyList<ObjectFeed> Objects)`
  - `sealed record ParcelFeed(Guid ParcelId, string Name, string Description, uint Flags, int Category, int Area, int SalePrice, Guid AuthBuyerId, Guid OwnerId, Guid GroupId, bool IsGroupOwned, float LandingX, float LandingY, float LandingZ, Guid SnapshotId, bool AccessLimited)`
  - `sealed record ObjectFeed(Guid ObjectId, Guid ParcelId, string Name, string Description, Guid OwnerId, float X, float Y, float Z, int SalePrice)`
  - `static class FeedLimits { MaxBodyBytes = 8 * 1024 * 1024; MaxParcels = 20_000; MaxObjects = 50_000; MaxName = 255; MaxDescription = 255; }`
  - `static class FeedChecksum { string Of(RegionFeed f) }`: lowercase hex SHA-256 of the serialized JSON, with parcels
    and objects sorted by ID first, so the same content always gives the same checksum.
- Every send is the region's **whole** copy. This plan has no partial sends and no "send everything" reply: the service
  replaces the region each time (Task 5).

- [ ] **Step 1: Write the failing tests.** `Round_trip_keeps_every_field`. `Checksum_ignores_order`: the same parcels in two orders give the same checksum. `Checksum_changes_with_a_name`.
- [ ] **Step 2: Run and see them fail.** `dotnet test --project Launcher/GridGate.Launcher.Tests -c Release -- --filter-class "*SearchFeedWireTests"`.
- [ ] **Step 3: Implement** the records, limits and checksum.
- [ ] **Step 4: Run and see them pass.**
- [ ] **Step 5: Commit** — `feat(search): the feed's wire format`.

### Task 4: Text matching and the in-memory index

**Files:**
- Create: `Launcher/GridGate.Launcher.Core/Search/SearchText.cs`
- Create: `Launcher/GridGate.Launcher.Core/Search/SearchIndex.cs`
- Create: `Launcher/GridGate.Launcher.Core/Search/DirFlags.cs`
- Test: `Launcher/GridGate.Launcher.Tests/SearchTextTests.cs`, `Launcher/GridGate.Launcher.Tests/SearchIndexTests.cs`

**Interfaces:**
- Produces: `SearchText.Fold(string s) -> string` (lower case, accents removed through `NormalizationForm.FormD` and
  dropping non-spacing marks, runs of white space collapsed). `SearchText.Rank(string query, string name, string description) -> int?`:
  0 exact name, 1 name starts with the query, 2 a whole word of the name equals a query word, 3 every query word appears as a
  word in name or description, `null` for no match. An empty query matches everything at rank 3.
- Produces: `DirFlags`, constants copied from `OpenMetaverse.DirectoryManager.DirFindFlags` in `bin/OpenMetaverse.dll`
  (read them with a one-off reflection snippet; don't guess): `IncludePG`, `IncludeMature`, `IncludeAdult`, `ForSale`,
  `Auction`, `LimitByPrice`, `LimitByArea`, `SortAsc`, `PricesSort`, `PerMeterSort`, `AreaSort`, `NameSort`, `DateEvents`.
  Also the parcel bits `ShowInSearch = 0x1000`, `MatureContent = 0x40000`, `ForSaleParcel = 1 << 14`, and the maturity
  rule `RatingOf(int maturity, int category, uint flags)` reused from `ListedParcels`. A test pins every value read.
- Produces: `sealed class SearchIndex`:
  - `void ReplaceRegion(Guid regionId, RegionFeed feed)`, `void RemoveRegion(Guid regionId)`, `void SetOnline(IReadOnlySet<Guid> online)`
  - `void ReplaceClassifieds(IReadOnlyList<ClassifiedEntry> all)`
  - `IReadOnlyList<PlaceHit> Places(string text, uint flags, int category, int start)`
  - `IReadOnlyList<LandHit> Land(uint flags, uint type, int price, int area, int start)`
  - `IReadOnlyList<ClassifiedHit> Classifieds(string text, uint flags, int category, int start)`, `ClassifiedEntry? Classified(Guid id)`
  - Each list returns at most **101** rows, so the viewer knows there's another page. Paging starts at `start`.
  - Thread safety: readers use an immutable snapshot reference swapped under a lock on write; queries never lock.
- Places listed: per the Global Constraints rules, plus the region online. Ordered by rank, then name.
- Land listed: the `ForSaleParcel` bit set, `AuthBuyerId` empty, region online, estate public, region not blocking search
  *(plan decision: land for sale doesn't need "Show in search", as in SL)*. Filtered by price and area limits and
  ordered by the sort flags.
- Produces: `sealed record ClassifiedEntry(Guid Id, Guid CreatorId, int CreationDate, int ExpirationDate, int Category, string Name, string Description, Guid ParcelId, int ParentEstate, Guid SnapshotId, string SimName, string PosGlobal, string ParcelName, int Flags, int PriceForListing)` in `SearchIndex.cs`, mirroring Robust's `classifieds` row. Classifieds are ordered by `PriceForListing` descending, then newest.

- [ ] **Step 1: Write the failing tests.**
  - `Text_matching_ignores_case_and_accents`: "Café" matched by "cafe", "CAFE" and "café".
  - `Three_letter_words_match`.
  - `Exact_name_ranks_first`.
  - `Hidden_without_show_in_search`.
  - `Hidden_when_region_blocks_search`.
  - `Hidden_when_estate_not_public`.
  - `Hidden_when_access_limited`.
  - `Adult_hidden_without_adult_flag`.
  - `Offline_region_hidden`.
  - `Pages_of_100_with_a_101st_row`.
  - `Land_for_sale_with_auth_buyer_hidden`.
  - `Land_filtered_by_price_and_area`.
  - `Classifieds_order_by_price_then_newest`.
  - `DirFlags_match_libomv`.
- [ ] **Step 2: Run and see them fail.** `dotnet test --project Launcher/GridGate.Launcher.Tests -c Release -- --filter-class "*SearchIndexTests"`.
- [ ] **Step 3: Implement** `SearchText`, `DirFlags` and `SearchIndex`. Keep folded names and descriptions in the entries so queries don't fold at query time.
- [ ] **Step 4: Run and see them pass.**
- [ ] **Step 5: Add the speed check.** Test `SearchIndexSpeed.Answers_under_10ms_p99`, marked `Explicit = true`: 50,000 parcels across 200 regions plus 50,000 objects and 1,000 mixed queries; it asserts the 99th percentile is under 10 ms. Run it once with `-- --filter-method "*Answers_under_10ms_p99" --explicit on` and note the number in the commit message.
- [ ] **Step 6: Commit** — `feat(search): in-memory index and text matching`.

### Task 5: Storing a region's copy, and the feed endpoint

**Files:**
- Create: `Launcher/GridGate.Launcher.Core/Search/SearchStore.cs`
- Create: `Launcher/GridGate.Launcher/Search/SearchFeedApi.cs`
- Modify: `Launcher/GridGate.Launcher/Program.cs` (register `SearchIndex` and `SearchStore` as singletons; `SearchFeedApi.Map(app)` beside `EconomyApi.Map(app)`)
- Test: `Launcher/GridGate.Launcher.IntegrationTests/SearchStoreTests.cs`, `Launcher/GridGate.Launcher.Tests/SearchFeedApiTests.cs`

**Interfaces:**
- Consumes: `RegionKeyRing.ForSearch`, `RegionFeed`, `FeedLimits`, `FeedChecksum`, `SearchIndex.ReplaceRegion`.
- Produces: `SearchStore(Func<LauncherSettings> settings, TimeProvider time)`:
  - `Task SaveRegionAsync(string keyId, RegionFeed feed, string checksum, CancellationToken ct)`: one transaction that
    deletes the region's parcels and objects and inserts the new ones, then upserts `search_regions`.
  - `Task<IReadOnlyList<(RegionFeed Feed, long LastOnline)>> LoadAllAsync(CancellationToken ct)`
  - `Task MarkOnlineAsync(IReadOnlyCollection<Guid> online, CancellationToken ct)`
  - `Task DropRegionsOfflineSinceAsync(long cutoffUnix, CancellationToken ct)`
- Endpoint `POST /search/v1/feed`, anonymous to ASP.NET auth (`.AllowAnonymous().DisableAntiforgery()`), with its own key check:
  - `Authorization: GridGateRegion <key>` must authenticate in `RegionKeyRing.ForSearch(settings)`, else **401**. Failures
    are logged at most once a minute per address.
  - A body over `FeedLimits.MaxBodyBytes`, or with too many parcels or objects, or with names or descriptions over the limits, gets **413** or **400**.
  - `RegionId` not in the grant's regions gets **403** and is logged with the key id.
  - Otherwise it saves, then `ReplaceRegion`, and answers **204**.
  - The endpoint accepts sends only on plans where `PlanCatalog.RunsRobust`; elsewhere it answers **404**.

- [ ] **Step 1: Write the failing tests.**
  - `SearchFeedApiTests` (with `WebApplicationFactory`, the existing pattern in `GridGate.Launcher.Tests`):
    - `Good_send_is_indexed`
    - `No_key_is_401`
    - `Other_programs_region_is_refused`: a 403, and the index unchanged.
    - `Oversized_send_is_refused`: a 413, nothing stored.
    - `Too_many_parcels_is_refused`
    - `Region_server_plan_has_no_feed`
  - `SearchStoreTests` (integration):
    - `A_new_copy_replaces_the_region`: send A with parcels 1 and 2, then A with parcel 3 only; load gives parcel 3 only.
    - `Two_regions_do_not_touch_each_other`.
- [ ] **Step 2: Run and see them fail.** `dotnet test --project Launcher/GridGate.Launcher.Tests -c Release -- --filter-class "*SearchFeedApiTests"`.
- [ ] **Step 3: Implement** the store and the endpoint.
- [ ] **Step 4: Run both and see them pass.**
- [ ] **Step 5: Commit** — `feat(search): regions' copies are checked, stored and indexed`.

### Task 6: Answering the viewer (XML-RPC)

**Files:**
- Modify: `Launcher/GridGate.Launcher/Economy/XmlRpc.cs` (responses may hold an array of structs)
- Create: `Launcher/GridGate.Launcher/Search/SearchQueryApi.cs`
- Create: `Launcher/GridGate.Launcher.Core/Search/SearchRateLimiter.cs`
- Modify: `Launcher/GridGate.Launcher/Program.cs` (`SearchQueryApi.Map(app)`)
- Test: `Launcher/GridGate.Launcher.Tests/SearchQueryApiTests.cs`, `Launcher/GridGate.Launcher.Tests/XmlRpcTests.cs` (existing or new)

**Interfaces:**
- Consumes: `SearchIndex` queries.
- Produces: `XmlRpc.Response` accepts a value of type `IEnumerable<IEnumerable<(string Name, object Value)>>` and writes it
  as `<array><data><value><struct>…` Existing economy answers must not change byte for byte (a test pins one).
- Produces: `SearchRateLimiter(TimeProvider time)` with `bool Allow(IPAddress from)`: 50 calls a second per address with
  a burst of 100. Loopback is never limited, because every local region calls from 127.0.0.1. Memory is capped at 4,096
  addresses, dropping the oldest.
- Endpoint `POST /search/v1/query`, `.AllowAnonymous().DisableAntiforgery()`; request read with `XmlRpc.Read(body, 16384)`.
  Answers are always `success` (bool), `errorMessage` (string) and `data` (array, never missing). Field names and types,
  exactly as `OpenSearch.cs` reads them:
  - `dir_places_query` (`text`, `flags`, `category`, `sim_name`, `query_start`): `parcel_id`, `name`, `for_sale` (bool), `auction` (bool), `dwell` (double 0).
  - `dir_popular_query`: `success=true`, empty `data` (popular places come later).
  - `dir_land_query` (`flags`, `type`, `price`, `area`, `query_start`): `parcel_id`, `name`, `auction`, `for_sale`, `sale_price` (int), `area` (int), `region_UUID`, `landing_point` as `"x/y/z"` in region coordinates.
  - `dir_classified_query` (`text`, `flags`, `category`, `query_start`): `classifiedid`, `name`, `classifiedflags` (int), `creation_date` (int), `expiration_date` (int), `priceforlisting` (int).
  - `classifieds_info_query` (`classifiedID`): one row with `classifieduuid`, `creatoruuid`, `creationdate`, `expirationdate`, `category`, `name`, `description`, `parceluuid`, `parentestate`, `snapshotuuid`, `simname`, `posglobal` (the stored `"<x, y, z>"` text), `parcelname`, `classifiedflags`, `priceforlisting`; an unknown ID gives empty `data`.
  - `dir_events_query`, `event_info_query`: `success=true`, empty `data` (plan 3 fills them).
  - An unknown method gives `success=false`, `errorMessage="Unknown search request"`, empty `data`. A body that doesn't read gives HTTP 400.
  - Over the rate limit gives HTTP 429.
  - Each value the module sends as a string is parsed leniently: a bad number counts as 0, and a negative `query_start` as 0.

- [ ] **Step 1: Write the failing tests.**
  - `Places_answer_has_the_fields_the_module_reads`: parse the XML and check names and types.
  - `Land_answer_has_landing_point_with_slashes`.
  - `Classified_info_row`.
  - `Popular_and_events_answer_empty`.
  - `Unknown_method_is_not_success`.
  - `Odd_input_answers_empty`: `flags="abc"`, `query_start="-5"`, `text=""`.
  - `Remote_address_is_rate_limited_loopback_is_not`.
  - `Economy_response_unchanged`.
- [ ] **Step 2: Run and see them fail.** `dotnet test --project Launcher/GridGate.Launcher.Tests -c Release -- --filter-class "*SearchQueryApiTests"`.
- [ ] **Step 3: Implement** the array writing, the limiter and the endpoint.
- [ ] **Step 4: Run them, then the whole Launcher unit project, and see them pass.**
- [ ] **Step 5: Commit** — `feat(search): the viewer's places, land and classifieds answers`.

### Task 7: Upkeep: restore at start, online check, classifieds

**Files:**
- Create: `Launcher/GridGate.Launcher.Core/Search/ClassifiedsReader.cs`
- Create: `Launcher/GridGate.Launcher/Search/SearchMaintenance.cs`
- Modify: `Launcher/GridGate.Launcher/Program.cs` (`AddHostedService<SearchMaintenance>()`)
- Test: `Launcher/GridGate.Launcher.IntegrationTests/SearchMaintenanceTests.cs`, `Launcher/GridGate.Launcher.IntegrationTests/ClassifiedsReaderTests.cs`

**Interfaces:**
- Consumes: `SearchStore`, `SearchIndex`, `IGridRegions.ListAsync`.
- Produces: `ClassifiedsReader(Func<LauncherSettings> settings, TimeProvider time)` with
  `Task<IReadOnlyList<ClassifiedEntry>?> ReadAsync(CancellationToken ct)`. It reads `robust.classifieds` where
  `expirationdate > now`, and returns `null` when Robust's database is unavailable, so the index keeps what it has.
- Consumes: `ClassifiedEntry` (Task 4).
- Produces: `SearchMaintenance : BackgroundService`, period **60 s** (pattern: `RegionEstateSync`) with a public
  `Task OnceAsync(CancellationToken ct)` for tests. At start, before the first tick, it loads the index from `SearchStore.LoadAllAsync`. Each tick:
  - read `IGridRegions.ListAsync`, ignoring `IsLink` rows; when `Available`, call `SetOnline`, `MarkOnlineAsync`, and
    `DropRegionsOfflineSinceAsync(now - 30 days)`, and remove those regions from the index;
  - read classifieds and `ReplaceClassifieds` when not null.
  It runs only where `PlanCatalog.RunsRobust`.

- [ ] **Step 1: Write the failing tests.**
  - `Index_is_restored_at_start`.
  - `Offline_region_is_hidden_then_back`: remove the region's row from Robust's `regions`, tick, hidden; put it back, tick, shown.
  - `Region_gone_30_days_is_dropped`: uses `FakeTimeProvider`.
  - `Expired_classified_left_out`.
  - `Latin1_classified_text_reads_right`: a name with "é" stored by Robust reads back as "é".
  - `Robust_down_keeps_what_we_have`.
- [ ] **Step 2: Run and see them fail.** `dotnet test --project Launcher/GridGate.Launcher.IntegrationTests -c Release -- --filter-class "*SearchMaintenanceTests"`.
- [ ] **Step 3: Implement** the reader and the service.
- [ ] **Step 4: Run and see them pass.**
- [ ] **Step 5: Commit** — `feat(search): restore, online check and classifieds`.

### Task 8: The region module, GridGateSearch

**Files:**
- Create: `addon-modules/GridGateSearch/GridGateSearch.csproj` (copy `GridGateMoney.csproj`'s shape; `RootNamespace` `GridGate.Region.Search`; explicit `<Compile Include>` for every file)
- Create: `addon-modules/GridGateSearch/AssemblyInfo.cs` (`Addin("GridGateSearch", …)`, `InternalsVisibleTo("GridGate.Search.Tests")`)
- Create: `addon-modules/GridGateSearch/GridGateSearchModule.cs`
- Create: `addon-modules/GridGateSearch/FlaggedObjects.cs`
- Create: `addon-modules/GridGateSearch/SearchFeedClient.cs` (BCL only)
- Create: `tests/GridGate.Search.Tests/GridGate.Search.Tests.csproj` (copy `tests/GridGate.Traffic.Tests`' shape), `tests/GridGate.Search.Tests/SearchModuleTests.cs`
- Modify: `GridGate.sln` (both projects, in the addon-modules and tests solution folders, with configuration blocks)
- Modify: `.github/workflows/gridgate-ci.yml` (add `dotnet test --project tests/GridGate.Search.Tests -c Release` in both places Traffic is tested, lines ~92-98 and ~188-194)

**Interfaces:**
- Consumes: `RegionFeed`, `ParcelFeed`, `ObjectFeed`, `FeedChecksum` (the module compiles `SearchFeedWire.cs` from Task 3; add it to the csproj).
- Produces:
  - `[Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "GridGateSearch")] public sealed class GridGateSearchModule : INonSharedRegionModule`.
    It is on only when `[GridGateSearch] ServiceURI` and `RegionKey` are both set; otherwise it logs once and stays off.
  - `internal TimeProvider Time { get; set; } = TimeProvider.System;` and `internal ISearchSender Sender { get; set; }` for tests.
  - Timer: created in `RegionLoaded`. First wake at `10 min + random(0..60 s)`, then every `10 min`. Wake work runs on the
    timer thread, wrapped so an exception is logged and never escapes (pattern: `GridGateTrafficModule`).
  - `FlaggedObjects` (a thread-safe set of `SceneObjectGroup`):
    - `OnSceneObjectLoaded` and `OnObjectAddedToScene` add the group when its root part has `PrimFlags.JointWheel` and it isn't an attachment.
    - `OnIncomingSceneObject` adds it on the same terms.
    - `OnObjectBeingRemovedFromScene` removes it.
    - `OnNewClient` subscribes `client.OnObjectIncludeInSearch`, which re-checks that object's flag after the scene applied it.
    - At each wake, entries whose group `IsDeleted` or whose flag is gone are dropped, which covers linking.
    - No code path loops over `Scene.Entities` or `GetSceneObjectGroups`.
  - Wake: build a `RegionFeed` from `scene.LandChannel.AllParcels()` (each `LandData`; `AccessLimited` = the parcel uses its
    access list or group access, read with the libomv `ParcelFlags.UseAccessList` / `UseAccessGroup` names) and the flagged
    set (name, description, owner, `AbsolutePosition`, the parcel at that position, sale price when `ObjectSaleType` isn't
    "not for sale"). Text is trimmed to `FeedLimits`. Take `RegionSettings.Maturity`, `RegionSettings.BlockShowInSearch`
    and `EstateSettings.PublicAccess`.
  - Compute `FeedChecksum.Of`. If it equals the last **successful** send, nothing is sent. Otherwise
    `Sender.SendAsync(feed)`, which records the checksum only on a 204.
  - `SearchFeedClient(Uri serviceUri, string regionKey)` implements `ISearchSender.SendAsync(RegionFeed, CancellationToken) -> Task<bool>`:
    POST `feed`, `Authorization: GridGateRegion <key>`, 10 s timeout, never throws. It logs a failure at most once an hour per region.
- In `bin/config-include` nothing changes: the launcher writes `[GridGateSearch]` (Task 2). Plain OpenSim builds without the section leave the module off.

- [ ] **Step 1: Write the failing tests** (xUnit v3, `SceneHelpers`, a fake sender, and `FakeTimeProvider`; the collection with `DisableParallelization = true`):
  - `Nothing_sent_before_ten_minutes`
  - `First_wake_sends_parcels_and_flagged_objects`
  - `Unflagged_object_is_not_sent`
  - `Unticking_removes_the_object`
  - `Deleted_object_is_dropped`
  - `Second_wake_unchanged_sends_nothing`
  - `Changed_parcel_name_sends_again`
  - `Failed_send_is_retried_next_wake`
  - `Off_without_settings`
  - `Feed_never_walks_all_objects`: a scene with 2,000 unflagged objects and a spy on `Scene.Entities` isn't practical, so instead assert that `FlaggedObjects` is the only source: an object flagged by setting `JointWheel` directly, without any event, isn't sent.
- [ ] **Step 2: Run and see them fail.** `dotnet test --project tests/GridGate.Search.Tests -c Release`.
- [ ] **Step 3: Implement** the module, `FlaggedObjects` and the client, then add both projects to `GridGate.sln` and the CI file.
- [ ] **Step 4: Run and see them pass,** then `dotnet build -c Release GridGate.sln` with no warnings.
- [ ] **Step 5: Commit** — `feat(search): regions send their parcels and search objects on a slow timer`.

### Task 9: End to end, and on the test VM

**Files:**
- Modify: `Launcher/GridGate.Launcher.IntegrationTests/GridGate.Launcher.IntegrationTests.csproj` (link `addon-modules/GridGateSearch/SearchFeedClient.cs`, the pattern at line 41)
- Create: `Launcher/GridGate.Launcher.IntegrationTests/SearchEndToEndTests.cs`
- Modify: `docs/opensim-search-notes.md` (a short "Since plan 1" section: what works now, what plans 2–4 add)

**Interfaces:**
- Consumes everything above.

- [ ] **Step 1: Write the failing test.** `Client_send_then_viewer_query_finds_it`: the real `SearchFeedClient` sends a feed to the real service with a real key, then an XML-RPC `dir_places_query` for the parcel's name returns its `parcel_id`. `Wrong_key_is_refused_end_to_end`.
- [ ] **Step 2: Run and see it fail, then fix anything it finds, and run it until it passes.** `dotnet test --project Launcher/GridGate.Launcher.IntegrationTests -c Release -- --filter-class "*SearchEndToEndTests"`.
- [ ] **Step 3: Check on the Debian 12 test VM** (install the branch package as in the VM notes). Start the grid with one
  region, tick "Show in search" on a parcel, wait 11 minutes, and search for it in Firestorm's Places tab. Expected: found,
  and the teleport works. Search a word in a classified: found. Stop the region: within 2 minutes the place is gone from
  results. Run the region start bench before and after the branch: no change beyond the bench's usual spread.
- [ ] **Step 4: Update the notes file and commit** — `test(search): end to end; notes on what search covers now`.
