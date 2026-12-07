# Search plan 2: Region Servers, with one pairing for search and money — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Regions on paired Region Servers are in search, sent over the same pinned HTTPS link and the same pairing that
money uses, and pairing works whatever the grid's money mode is (Off, Play or Gloebit).

**Architecture:** The money service's HTTPS host (`MoneyServiceHost`, port `MoneyPort`, self-signed `MoneyCertificate`,
`MoneyNetworkFilter`) becomes the grid's **link** to its Region Servers. On a Grid Asset Server it runs in every money mode;
its money endpoints keep answering as they do with money off. Pairing moves out of the Money pages onto a **Region
Servers** page on the grid side and a **Pairing** page on the Region Server. The same host takes search sends from paired
servers at `/search/v1/feed`, checked against the server's ports and region pins. Waiting regions are accepted for search;
moved regions are not. A Region Server writes `[GridGateSearch]` with the grid's link address, its pairing key and the
certificate fingerprint. The search module pins that certificate the way the money module does.

**Tech Stack:** C# / .NET 10, ASP.NET minimal APIs and Razor Pages, Kestrel HTTPS, MySqlConnector on MariaDB, OpenSim
region modules, xUnit v3 on Microsoft.Testing.Platform.

**Spec:** `docs/superpowers/specs/2026-12-06-search-design.md` (§6.1, §6.3). Background with exact names and line numbers:
`.superpowers/sdd/plan2-research.md` in the worktree (local, git-ignored), which implementers may read.

**Owner's choice (2026-12-07):** approach A, one shared pairing. **This plan changes money's trust code (the host, pairing,
the money database's start-up). It needs the owner's approved safety review before it ships, like every money change.**

**The search plans:** plan 2 of 4. Plan 1 (feed and answers) is on this branch. Plan 3 adds events, plan 4 the `/search`
page and Search settings (which will show refused sends and unpaired servers).

## Global Constraints

- A search key never crosses computers over plain HTTP. Region Server sends go only to the link host over HTTPS pinned to
  the published fingerprint (spec §6.3).
- One pairing serves money and search. Servers that are already paired keep working without pairing again: same
  `PairedServer` records, same keys, same pins, same `/money/v1/pair` and `/money/v1/health` paths.
- Money behaviour with money **on** doesn't change. With money Off or Gloebit on a Grid Asset Server, every money endpoint
  except pair and health answers exactly as it does today when the mode is Off.
- A paired server's key may send search data only for regions Robust lists at that server's host and port range
  (`RegionKeyGrant.ServerHost`, `FromPort`, `ToPort`). It never covers the grid's own regions. For search, a region
  pinned to the server counts as covered whether its pin is waiting or confirmed. A region pinned to another server
  (moved) does not count until the owner approves the move (spec §6.3).
- The web port's `/search/v1/feed` keeps taking local program keys only. Paired-server keys are accepted only on the link
  host.
- Pages: owner-only and admin-only rules, audit action names (`money-pairing-code`, `money-pair`,
  `money-region-confirm`, `money-region-move`, …) and their texts' meaning move with the handlers unchanged. Only page
  names and wording change from "money" to "Region Servers" and "pairing".
- Plain words in pages and logs. Commit messages name no finding ids and no GridGate bugs. They end with
  `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- Region-module files use only BCL types where the launcher or the tests also compile them (as in plan 1).

## Review Focus

1. **Money off on a Grid Asset Server after an upgrade:** the link host starts, the money database is prepared, and a
   payment call from a region answers as it does with money off today, never with an error. Tests: Task 1
   `Link_runs_with_money_off_on_grid_asset`, `Payment_with_money_off_answers_off`.
2. **A server claiming another server's region:** a region pinned to server A and now listed at server B is refused for B
   and still taken from A. Tests: Task 4 `Moved_region_is_refused_for_search`.
3. **A brand-new region on a paired server:** it is accepted for search on its first send, before the owner confirms it
   for money, and money still doesn't cover it. Tests: Task 4 `Waiting_region_is_taken_for_search_not_money`.
4. **A wrong certificate between the Region Server and the grid:** the module refuses to send, and logs it on the next
   wake, not every second. Tests: Task 5 `Feed_refuses_a_certificate_that_isnt_pinned`.
5. **Grid owners who restrict the website to admin networks:** viewers on Region Servers' regions still get search
   answers. Tests: Task 5 `Search_query_is_reachable_outside_admin_networks`.

---

### Task 1: The link host runs on a Grid Asset Server in every money mode

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Money/MoneyPlace.cs` (add `LinkHere`)
- Modify: `Launcher/GridGate.Launcher/Money/MoneyServiceHost.cs` (start condition; `Action<IEndpointRouteBuilder>? extra`)
- Modify: `Launcher/GridGate.Launcher.Core/Money/MoneyStartup.cs` (prepare the money database when the link runs)
- Modify: `Launcher/GridGate.Launcher/Money/MoneyApi.cs` (`PairAsync` takes any mode on a Grid Asset Server)
- Modify: `Launcher/GridGate.Launcher.Core/Config/GridConfigWriter.cs` (publish port and fingerprint when the link runs)
- Modify: `Launcher/GridGate.Launcher/Program.cs` (wiring)
- Test: `MoneyServerConfigTests`, `GridConfigWriterTests`, IntegrationTests `MoneyPairServiceTests`, `MoneyServiceTests`

**Interfaces:**
- Produces: `MoneyPlace.LinkHere(LauncherSettings s, MoneyGate gate) : bool`, true when `ServiceHere(s, gate)` or
  `s.Plan == OwnerPlan.GridAsset`.
- Produces: `MoneyServiceHost` takes `Func<bool> runs` instead of reading `effective() == Off` to decide whether to start
  (`effective` still feeds `MoneyApi.Context.Mode`), plus an optional `Action<IEndpointRouteBuilder>? extra`, called after
  `MoneyApi.Map` so Task 4 can add the search feed. The log line says "The grid link is listening on …" when money's own
  mode is Off, and keeps today's money wording otherwise.
- Produces: grid info publishes `gridgate_money_port` and `gridgate_money_fingerprint` whenever `LinkHere` is true;
  `gridgate_money` and `economy` stay as they are today.

- [ ] **Step 1: Write the failing tests.**
  - `Link_runs_with_money_off_on_grid_asset` (MoneyServerConfigTests): GridAsset + money Off → the host starts and listens on
    every address. Local + money Off → it doesn't start. GridAsset + Gloebit → it starts.
  - `Grid_info_publishes_the_link_with_money_off` (GridConfigWriterTests): GridAsset + Off → Robust INI has
    `gridgate_money_port` and `gridgate_money_fingerprint`. SimplePublic + Off → neither.
  - `Pairing_works_with_money_off` (MoneyPairServiceTests): GridAsset, mode Off, a code issued → `/money/v1/pair` answers
    `ok`, and the `PairedServer` is saved with its waiting pins.
  - `Payment_with_money_off_answers_off` (MoneyServiceTests): GridAsset, mode Off, a valid program key → `/money/v1/transfer`
    gives the same answer it gives today with money Off, and `/money/v1/health` answers `ok`.
  - `Money_database_is_prepared_on_grid_asset_with_money_off` (IntegrationTests, `MoneyStartup`): the schema exists afterwards.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement.** `MoneyStartup.PrepareAsync` gets a `bool link` (or the settings decide it) and prepares when
  `effective != Off || link`. `Program.cs` passes `() => MoneyPlace.LinkHere(settings(), gate)`. `PairAsync` drops its
  `Mode is Play or Real` check and keeps `Plan == GridAsset`.
- [ ] **Step 4: Run them, then all of `GridGate.Launcher.Tests` and the IntegrationTests `Money*` and `RegionPins*` classes, and see them pass.**
- [ ] **Step 5: Commit** — `feat(grid): the Region Server link runs on a Grid Asset Server whatever its money mode`.

### Task 2: The Region Server pairs on its own Pairing page

**Files:**
- Create: `Launcher/GridGate.Launcher/Pages/Advanced/Pairing.cshtml(.cs)` (`PairingModel`)
- Modify: `Launcher/GridGate.Launcher/Pages/Advanced/Money.cshtml(.cs)` (keeps Gloebit; links to Pairing)
- Modify: `Launcher/GridGate.Launcher.Core/Money/MoneyPairClient.cs` (`PairAsync` takes any grid money mode)
- Modify: `Launcher/GridGate.Launcher/Navigation/StaffMenu.cs` (an admin "Pairing" entry on Region Servers)
- Test: `RegionServerPairingPageTests` (new, from the pairing cases of `RegionServerMoneyPageTests`), `MoneyPairClientTests`

**Interfaces:**
- Consumes: `IMoneyPairClient.PairAsync`, `CheckAsync`; `PairState`.
- Produces: `/advanced/pairing` with handlers `OnPostPairAsync`, `OnPostCheckAsync`, `OnPostUnpair`, moved from
  `Advanced/Money` with their audit names, settings writes and region restarts unchanged. It answers 404 unless
  `Plan == RegionServer`. The help text says pairing lets the grid list this server's regions in search and, when the
  grid's money is on, take payments.
- `MoneyPairClient.PairAsync` no longer refuses grid money Off or Gloebit. It refuses only when `MoneyPort` or
  `MoneyFingerprint` isn't published: "The Grid Asset Server's GridGate is too old to pair. Update it first."

- [ ] **Step 1: Write the failing tests.**
  - `Pairing_page_pairs_with_grid_money_off`: a fake join with Money Off plus port and fingerprint → pairing saved.
  - `Pairing_page_is_404_off_region_servers`.
  - `Money_page_links_to_pairing`.
  - The moved pairing cases still pass on the new page.
  - `Pair_client_pairs_when_grid_money_is_off` (MoneyPairClientTests, against the real link host with mode Off).
- [ ] **Step 2: Run and see them fail.**
- [ ] **Step 3: Implement.** Move the code; don't copy it.
- [ ] **Step 4: Run them, then all of `GridGate.Launcher.Tests`, and see them pass.**
- [ ] **Step 5: Commit** — `feat(grid): a Region Server pairs on its own Pairing page, whatever the grid's money mode`.

### Task 3: The grid side's Region Servers page

**Files:**
- Create: `Launcher/GridGate.Launcher/Pages/RegionServers/Index.cshtml(.cs)` (`RegionServersModel`), plus the moved
  partial for waiting and moved regions
- Modify: `Launcher/GridGate.Launcher/Pages/Money/Index.cshtml(.cs)` (the `money-servers` panel and its handlers move out)
- Modify: `Launcher/GridGate.Launcher/Navigation/StaffMenu.cs` ("Region Servers" for staff on GridAsset)
- Test: `RegionServersPageTests` (new; the server cases of `MoneyPageTests` and `MoneyPageAuthTests` move here)

**Interfaces:**
- Consumes: `MoneyPairing`, `IMoneyRegions` (`WaitingAsync`, `ConfirmWaitingAsync`, `ApproveMoveAsync`, `AllAsync`),
  `Settings.Money.PairedServers`.
- Produces: `/region-servers`, shown when `Plan == GridAsset` in every money mode. Handlers moved from `Money/Index`
  unchanged in who may use them and what they audit: `OnPostPairingCodeAsync`, `OnPostPairingCancelAsync`,
  `OnPostRemoveServerAsync`, `OnPostConfirmRegionsAsync` (owner), `OnPostApproveMoveAsync` (owner) and `OnPostKeepOffAsync`.
  The guard is `Plan == GridAsset` and the link host running. Its error reads "Region Servers pair only with a Grid Asset
  Server." (and "The link to Region Servers isn't running; see the launcher log." when the host failed).
- The `/money` page keeps its per-region money states. Each Waiting or Moved row links to `/region-servers`.
- Wording: "Confirm" says what confirming does. Regions are in search as soon as they're paired; confirming lets them take
  payments when money is on.

- [ ] **Step 1: Write the failing tests.**
  - `Region_servers_page_shows_with_money_off`.
  - `Pairing_code_needs_admin`.
  - `Confirm_and_approve_move_need_owner`.
  - `Audit_names_unchanged`.
  - `Page_is_404_off_grid_asset`.
  - `Money_page_links_waiting_rows`.
  - The moved cases still pass.
- [ ] **Step 2: Run and see them fail.**
- [ ] **Step 3: Implement.** Move the code; don't copy it.
- [ ] **Step 4: Run them, then all of `GridGate.Launcher.Tests`, and see them pass.**
- [ ] **Step 5: Commit** — `feat(grid): Region Servers get their own page, shown in every money mode`.

### Task 4: Search takes paired servers' sends on the link host

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Money/RegionKeyRing.cs` (`ForPairedServers`)
- Modify: `Launcher/GridGate.Launcher.Core/Money/RegionPins.cs` (`CoveredAsync(..., includeWaiting)`)
- Modify: `Launcher/GridGate.Launcher/Search/SearchFeedApi.cs` (a second map for the link host)
- Modify: `Launcher/GridGate.Launcher/Program.cs` (pass `SearchFeedApi.MapLink` as the host's `extra`)
- Test: `RegionKeyRingTests`, IntegrationTests `RegionPinsTests`, `SearchFeedLinkTests` (new, real link host and both databases)

**Interfaces:**
- Produces: `RegionKeyRing.ForPairedServers(LauncherSettings s) : RegionKeyRing`, with the paired-server grants only, built
  as in `FromSettings`.
- Produces: `RegionPins.CoveredAsync(PairedServer server, int fromPort, int toPort, IReadOnlySet<Guid> ownRegions,
  CancellationToken ct, bool raiseMoves = false, bool pinNew = true, bool includeWaiting = false)`. With `includeWaiting`,
  regions pinned to this server count even while waiting. New regions are pinned as waiting, as today.
- Produces: `SearchFeedApi.MapLink(IEndpointRouteBuilder app, Func<LauncherSettings> settings, RegionPins pins,
  MoneyAuthFailures failures, ISearchStore store, SearchIndex index, ILogger log)` maps `POST /search/v1/feed` on the link
  host:
  - authenticate with `ForPairedServers`. A bad key gets 401, `failures.RecordFailure(remoteIp)` and the same delay money uses;
  - resolve the grant with `CoveredAsync(..., raiseMoves: false, pinNew: true, includeWaiting: true)`;
  - 403 when the copy's region isn't covered; 503 when Robust or the money database can't be read;
  - otherwise the same body limit, checks, store and index steps as the web-port feed, shared rather than copied.
  The stored `key_id` is the grant's `KeyId` (`server:<id>`).
- The web-port `Map` keeps `ForSearch` (local program keys) unchanged.

- [ ] **Step 1: Write the failing tests.**
  - `Paired_server_sends_its_region` (SearchFeedLinkTests): 204, the region is indexed, and `key_id` is `server:<id>`.
  - `Waiting_region_is_taken_for_search_not_money`: a first-seen region is accepted. `/money/v1/health` for the same key
    still counts 0 regions.
  - `Moved_region_is_refused_for_search`: pinned to A and listed at B → 403 for B's key, 204 for A's.
  - `Own_region_is_refused_for_a_server_key`.
  - `Local_program_key_is_refused_on_the_link`.
  - `Server_key_is_refused_on_the_web_port`.
  - `Bad_key_counts_as_a_failure`.
  - `Big_copy_within_limits_is_taken_on_the_link`: about 1 MB, over the host's 16 KiB default.
  - RegionPinsTests: `Covered_with_waiting_includes_waiting_pins`, `Covered_without_waiting_is_unchanged`.
- [ ] **Step 2: Run and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run them, then all of `GridGate.Launcher.Tests` and the IntegrationTests `Search*`, `Money*` and `RegionPins*` classes, and see them pass.**
- [ ] **Step 5: Commit** — `feat(search): paired Region Servers send their regions over the grid link`.

### Task 5: Region Servers write the search settings, and the module pins the certificate

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Plans/GridJoin.cs`, `Settings/LauncherSettings.cs` (`JoinedGrid.WebPort`, key `gridgate_web_port`)
- Modify: `Launcher/GridGate.Launcher.Core/Config/GridConfigWriter.cs` (publish the web port; `SearchSection` Region Server branch)
- Modify: `addon-modules/GridGateSearch/SearchFeedClient.cs`, `GridGateSearchModule.cs` (`ServiceFingerprint`)
- Modify: `Launcher/GridGate.Launcher/Security/AdminNetworkFilter.cs` (`/search/v1/query` exempt)
- Test: `GridJoinTests`, `GridConfigWriterTests`, `AdminNetworkFilterTests` (or where its cases live),
  `tests/GridGate.Search.Tests/SearchModuleTests.cs` (or a new `SearchFeedClientTests`)

**Interfaces:**
- Produces: grid info key `gridgate_web_port`, published on GridAsset. `JoinedGrid` gets `int? WebPort = null` at the end
  of its parameters. An older grid without the key still parses, with null.
- Produces: `SearchSection` on `Plan == RegionServer` with `s.Join` set:
  - `[Search] Module=OpenSimSearch` and `[Search] SearchURL=http://{join.Host}:{join.WebPort}/search/v1/query`, only when
    `WebPort` is known;
  - `[DataSnapshot] index_sims=false`;
  - when paired, by the same test as `RegionServerMoney` (`Pairing.Key` non-empty, `Pairing.GridHost == join.Host`,
    `join.MoneyPort` set, `join.MoneyFingerprint == Pairing.Fingerprint`): `[GridGateSearch]
    ServiceURI=https://{join.Host}:{join.MoneyPort}/search/v1/`, `RegionKey={Pairing.Key}`,
    `ServiceFingerprint={Pairing.Fingerprint}`;
  - not paired: no `[GridGateSearch]` keys, so the module logs that the feed is off.
- Produces: `SearchFeedClient(Uri serviceUri, string regionKey, string? fingerprint, Action<string>? failed = null)`:
  - an `https` URI needs a fingerprint and checks the certificate as `MoneyServiceClient` does (SHA-256 of the raw
    certificate, case-insensitive; chain and name errors ignored);
  - `http` is allowed only to a loopback address;
  - otherwise the module logs once that the feed is off.
- `AdminNetworkFilter` lets `/search/v1/query` through, like the other public paths. `/search/v1/feed` on the web port
  stays behind the filter.

- [ ] **Step 1: Write the failing tests.**
  - `Join_reads_the_web_port`, and `Older_grid_without_web_port_still_joins`.
  - `Region_server_search_section_when_paired`, `Region_server_search_section_when_not_paired`, and
    `Region_server_without_web_port_leaves_search_url`.
  - `Feed_refuses_a_certificate_that_isnt_pinned`: a local TLS listener with another certificate → no send; the failure
    callback fires once per wake.
  - `Feed_sends_over_pinned_https`.
  - `Plain_http_to_another_computer_is_refused`.
  - `Search_query_is_reachable_outside_admin_networks`.
- [ ] **Step 2: Run and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run them, then `GridGate.Launcher.Tests` and `GridGate.Search.Tests` in full, and see them pass.**
- [ ] **Step 5: Commit** — `feat(search): Region Servers point their regions at the grid's search, over a pinned link`.

### Task 6: From pairing to a search result, end to end; the two parked fixes; notes

**Files:**
- Create: IntegrationTests `SearchRegionServerEndToEndTests`
- Modify: `addon-modules/GridGateSearch/GridGateSearchModule.cs` (the parked fixes)
- Modify: `docs/opensim-search-notes.md`, `docs/SECURITY-NOTES.md` (the link port is open on a Grid Asset Server in every money mode)

**Interfaces:**
- Consumes everything above.

- [ ] **Step 1: Write the failing tests.**
  - `Region_server_region_is_found_after_pairing`:
    1. a Grid Asset Server's link host with money Off;
    2. `MoneyPairClient.PairAsync` from a Region Server's settings;
    3. `GridConfigWriter` output for the Region Server, whose `[GridGateSearch]` values feed a `SearchFeedClient` sending a
       copy for a region Robust lists at the server;
    4. `/search/v1/query` `dir_places_query` on the web port finds its "Show in search" parcel.
  - `Parcel_without_info_id_is_skipped_not_the_copy` (SearchModuleTests): a region at 0,0 whose parcel's `InfoId` comes out
    empty → that parcel is left out, the rest of the copy is sent.
- [ ] **Step 2: Run and see them fail.**
- [ ] **Step 3: Implement the module fix.**
  - Skip such a parcel and log a warning once per region.
  - Remove the dead `StartPoint` fallback for `InfoId` and its comment.
  - Write the notes: which port a Region Server must reach (`MoneyPort`, own network only, as money), and that money Off
    no longer hides pairing.
- [ ] **Step 4: Run all four test projects in Release and see them pass:** `GridGate.Launcher.Tests`,
  `GridGate.Launcher.IntegrationTests` (with `GRIDGATE_MARIADB_BIN`), `GridGate.Search.Tests` and the solution build with no
  new warnings.
- [ ] **Step 5: Commit** — `test(search): a Region Server's region is found after pairing; one odd parcel no longer blocks a copy`.

**After the plan (controller and owner):** the money safety review of Tasks 1–4. Then a two-computer check: the owner's
Windows PC as a Region Server joined to the VM's grid with money Off, pairing on the new pages, and a place on it found in
Firestorm.
