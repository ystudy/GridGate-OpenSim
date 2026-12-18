# Search plan 4: the /search page and Search settings — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A public `/search` page finds places, land for sale, events, classifieds and objects from the search index, with
teleport links. The viewer's web search tab opens it. A staff **Search settings** page lets admins edit the event kinds and
the per-person event limit, and shows how search is doing. First release only (spec §8.3): free, no fee or bid fields.

**Architecture:** `SearchIndex` gains an objects query and one web-facing query (`Web`). Both read the same immutable
snapshot as the viewer answers and never touch the database. The `/search` Razor page is a plain GET form, like
`/featured`. A signed-in resident's maturity comes from Robust's `AgentPrefs` table. Robust's `[LoginService] SearchURL`
points at the page. The settings page lives at `/advanced/search` and edits `SearchSettings.EventKinds` and `EventLimit`
through the launcher's settings update. Its status card reads the index, the stored region copies and an in-memory
counter of refused sends.

**Tech Stack:** C# / .NET 10, Razor Pages, MySqlConnector on MariaDB, xUnit v3, AngleSharp page tests.

**Spec:** `docs/superpowers/specs/2026-12-06-search-design.md` §9 (/search page), §10 (Search settings), §6.4 (what counts
as public, matching), §7.2 (kinds), §4 (anti-goals), §8.3 (first release).

**The search plans:** plan 4 of 4. Plans 1–3 are on this branch (tip 92c8b752). **This plan touches no money code.**

## Global Constraints

- First release only: no fee, bid, price or payment fields anywhere, no money calls (spec §8.3).
- **Public means** (spec §6.4): a place needs "Show in search", its region not blocking search, its estate open to the
  public, and the parcel not limited to an access list or group. An **object** needs to be flagged, on an online region
  that is listable as above, and on a parcel that is not access-limited. Its rating is its parcel's rating
  (`DirFlags.RatingOf`), or the region's maturity when its parcel is unknown. Every query applies the maturity limit.
- **Maturity on the web page** (spec §9): signed out → General only. Signed-in resident → their `AgentPrefs.AccessPrefs`
  ("PG" → General, "M" → General+Moderate, "A" → all). No row means "M", OpenSim's default. Staff signed in at the staff
  door (any role) → all. Reading the preference failing → General only, and the page still answers.
- **Matching and order** reuse the index's rules (`SearchText.Rank`, the existing per-kind orders). The web page shows
  **25 rows per page** and fetches 26 to know whether there is a next page.
- `/search` is open to every address on plans with a guest side, but only that **exact path**. `/search/v1/feed` must stay
  behind the admin network list, and `/search/v1/query` keeps its own exemption (`AdminNetworkFilter.Exempt`).
- **Event kinds** (spec §7.2, §10): 1–30 kinds; name trimmed, 1–40 characters, no control characters, unique ignoring case.
  Each kind maps to one of the viewer's event categories, exactly this list (SL viewer's event categories):
  18 Discussion, 19 Sports, 20 Live Music, 22 Commercial, 23 Nightlife/Entertainment, 24 Games/Contests, 25 Pageants,
  26 Education, 27 Arts and Culture, 28 Charity/Support Groups, 29 Miscellaneous.
- **Event limit:** 1–100, default 10 (spec §7.4).
- Settings page: **Owner and Admin** may view and edit (spec §10: "editable by admins"). It sits in the staff menu under
  Settings as "Search", only where `PlanCatalog.RunsRobust` is true. Edits are audited by `AuditMiddleware` (staff POSTs)
  and also write `search-settings` audit entries naming what changed.
- Every visible resident or public page string is a `T["..."]` key in `ResidentText.resx` and all five translation files.
  Staff pages stay English.
- No GridGate bugs or finding ids in public docs or commit messages. Commits end with the attribution line.

## Rulings (decided while planning; the owner may overturn)

1. **The settings page is `/advanced/search`, not `/search/settings`** (spec §10). `/search` is now a public page, and
   every other staff settings page is under `/advanced`. A staff page under a public path would also complicate the
   network rule. Cost if wrong: a route change.
2. **`/search` and Featured places both stay.** Featured is the picture directory of places, sorted by visits. `/search`
   is the plain text search over all five kinds, and the only place objects show. Each page links to the other. Featured
   keeps its own maturity rule (Adult for signed-in only); `/search` follows spec §9. Cost if wrong: Featured's rule can be
   aligned later in one place.
3. **Events on regions that block search or are closed to the public are hidden** in search and on `/search`, like their
   places. Spec §4 lists "a region closed to the public" among things that must not show; plan 3 left this open. The
   poster still sees them on their own list. Cost if wrong: one filter line.
4. **Kind names:** the nine default kinds show translated on resident pages (`EventKind.<Name>` keys) while their name is
   unchanged. A renamed or added kind shows exactly as the owner typed it. The viewer gets the viewer category name, which
   the viewer translates itself.
5. **Editing kinds never rewrites events.** An event stores its kind name and category when saved. If its kind is renamed
   or removed, the poster's edit form preselects nothing and asks them to pick a kind ("Events.PickKind"), as for a place
   that is gone.
6. **Viewer web search URL:** `[LoginService] SearchURL = http://<grid address>:<web port>/search?q=[QUERY]`. OpenSim adds
   no parameters. SL-style viewers replace `[QUERY]` with the typed words; whether Firestorm does on an OpenSim grid is
   checked on the test VM (spec §9). A `q` that is only a bracketed placeholder (`[QUERY]`, or any `[A-Z_]+` in brackets)
   counts as empty, so a viewer that doesn't substitute still opens a working page. The viewer's own browser has its own
   sign-in, so it usually counts as signed out (General only), as spec §9 allows.
7. **"Regions not paired"** (spec §10) is shown as **online regions that have never sent a copy**, with a link to Region
   Servers (Grid Asset Server plan) or a note that the region needs restarting (other plans). Whether a region is paired
   is known only on its own Region Server. **"Refused sends"** counts since GridGate started, by reason (wrong key,
   region not covered, invalid copy, too large), with the time of the last one. Cost if wrong: the counts can move to a
   table later.
8. Not in this plan: a website form for posting classifieds (offered earlier, not in the spec, unanswered).

## Review Focus

- A signed-out visitor, and the viewer's web tab, must never see a Moderate or Adult row of any kind (Task 4 tests all five kinds).
- `/search/v1/feed` from outside the admin networks still gets 404 after `/search` is opened (Task 4).
- A `q` of `[QUERY]` (unsubstituted placeholder) shows the empty search form, not "no results for [QUERY]" (Task 4).
- An object on an access-limited parcel, or on a region that blocks search, never shows (Task 1).
- Saving the kinds list with a duplicate name (different case), an empty name or an unknown category is refused with the
  form kept as typed; nothing is saved (Task 3).

---

### Task 1: Index: objects, the web query, and events on non-public regions

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Search/SearchIndex.cs`
- Test: `Launcher/GridGate.Launcher.Tests/SearchIndexWebTests.cs` (new), `SearchIndexEventsTests.cs`

**Interfaces:**
- Produces:
  - `public enum WebKind { Places, Land, Events, Classifieds, Objects }`
  - `public sealed record WebHit(WebKind Kind, string Name, string Description, string RegionName, float X, float Y, float Z, int Rating, long? StartUtc, int? Minutes, string? KindName, int? SalePrice, int? Area)`.
    `X/Y/Z` are region coordinates for a teleport. `StartUtc`, `Minutes` and `KindName` are set for events only.
    `SalePrice` is set for land and for objects with a price. `Area` is set for land.
  - `public IReadOnlyList<WebHit> Web(WebKind kind, string text, int maxRating, int start, int count)`. Rows run from
    `start`, at most `count`. `maxRating` is 0, 1 or 2. Events are those in progress or to come at `nowUnix`, so there is
    an overload `Web(..., long nowUnix)` for events (or one signature with `nowUnix`; the implementer picks, tests use it).
  - `public SearchCounts Counts()` with `record SearchCounts(int Places, int Land, int Objects, int Classifieds, int Events)`:
    what is listed now (online, public).
  - `public IReadOnlyList<RegionSearchState> Regions()` with
    `record RegionSearchState(Guid Id, string Name, bool Online, bool HasCopy)`: every online region (from `SetOnline`)
    and every region with a stored copy.

- [ ] **Step 1: Write the failing tests** in `SearchIndexWebTests`:
  - `Objects_on_public_parcels_of_listable_regions_are_found`: a region with one object on a public parcel finds it by a
    word of its name, with the region name and position.
  - `Objects_on_access_limited_parcels_or_blocked_regions_are_not_found`: three objects (an access-limited parcel, a
    region with `BlockSearch`, a region with `PublicAccess = false`) give no hits.
  - `Object_rating_is_its_parcels`: an object on a parcel with `MatureContent` on a Moderate region is hidden at
    `maxRating` 0 and found at 1.
  - `Web_places_carry_region_name_and_landing_point`.
  - `Web_classifieds_take_region_and_point_from_posglobal`: a classified with `PosGlobal "<256300, 256100, 25>"` on a
    region whose corner is 1001,1000 gives `RegionName` from the corner and X 44, Y 100, Z 25. A classified whose region
    isn't online gives `RegionName` = its `SimName` and the point as stored, modulo 256.
  - `Web_pages_with_start_and_count`: 30 places, `start` 25 `count` 26 gives 5.
  - `Counts_reflect_only_listed_rows`.
  And in `SearchIndexEventsTests`: `Events_on_regions_that_block_search_or_are_closed_are_hidden` (both the viewer query
  and `Web`).
- [ ] **Step 2: Run them, expect FAIL** (`dotnet test Launcher/GridGate.Launcher.Tests --filter "FullyQualifiedName~SearchIndex"`).
- [ ] **Step 3: Implement.** Keep a listable-objects array in the snapshot, built in `RebuildRegions` like places, with
  folded name and words and the rating. `Build` needs each parcel's `AccessLimited` and rating by parcel id to judge
  objects. Hide events whose region copy is not listable in `BuildEvents` (Ruling 3). `Web` ranks with
  `SearchText.Rank` for text kinds. Land with text filters by name rank, and with empty text keeps the viewer's default
  order. Events keep list order.
- [ ] **Step 4: Run the search index tests, expect PASS.**
- [ ] **Step 5: Commit** `feat(search): objects and a web query in the search index; events follow their region's search setting`.

### Task 2: Kinds and limit rules, translated default kinds, kind-gone on edit

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Search/EventRules.cs`, `SearchSettings.cs`
- Modify: `Launcher/GridGate.Launcher/Pages/Guest/EventEdit.cshtml(.cs)`, `Pages/Guest/Events.cshtml`, the 6 `ResidentText*.resx`
- Test: `Launcher/GridGate.Launcher.Tests/EventRulesTests.cs`, `MyEventsTests.cs`

**Interfaces:**
- Produces:
  - `public static class ViewerEventCategories { public static IReadOnlyList<(int Id, string Name)> All; public static string? NameOf(int id); }`
    with exactly the Global Constraints list.
  - `public static class EventKindRules { public const int MaxKinds = 30, NameMax = 40, LimitMin = 1, LimitMax = 100; public static EventKindsResult Check(IReadOnlyList<(string Name, int Category)> kinds, int limit); }`
    `EventKindsResult(bool Ok, IReadOnlyList<EventKind> Kinds, string? Error)`. On success the kinds are trimmed and each
    `CategoryName` comes from `ViewerEventCategories`. Errors are English (staff page).
  - `public static string KindLabel(IStringLocalizer t, string kindName)`: `t["EventKind." + name]` for a default kind
    name, else the name itself. Put it where resident pages can reach it (e.g. a static helper in
    `Pages/Guest/EventEdit.cshtml.cs` or `Guests/`).
- [ ] **Step 1: Failing tests.**
  - `EventRulesTests`: `Kinds_are_trimmed_and_get_their_category_name`, `Duplicate_names_ignoring_case_are_refused`,
    `Empty_or_long_names_are_refused` (41 characters), `Unknown_category_is_refused` (21),
    `No_kinds_or_more_than_thirty_are_refused`, `Limit_outside_one_to_a_hundred_is_refused`,
    `Viewer_categories_are_the_eleven_listed` (ids and names exactly).
  - `MyEventsTests`: `Default_kinds_show_translated` (with culture `de`, the Kind select shows the German names, values
    stay the English names), `Custom_kind_shows_as_typed`, `An_event_whose_kind_was_removed_asks_for_a_kind` (edit form
    has a selected disabled "Pick a kind" option; saving without choosing gives `Events.BadKind`).
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.** Add resx keys `EventKind.Community` … `EventKind.Other` (9) and `Events.PickKind` in all six
  files. The edit form's Kind select uses `KindLabel` for text and the plain name for value. Events.cshtml shows `KindLabel`.
- [ ] **Step 4: Run the EventRules and MyEvents tests and `TranslationsTests`/`ResidentTextScanTests`, expect PASS.**
- [ ] **Step 5: Commit** `feat(search): rules for event kinds and limit; default kinds in the resident's language`.

### Task 3: Search settings page

**Files:**
- Create: `Launcher/GridGate.Launcher/Pages/Advanced/Search.cshtml(.cs)`, `Launcher/GridGate.Launcher/Search/SearchFeedStats.cs`
- Modify: `Navigation/StaffMenu.cs` (Settings group: `(admin && PlanCatalog.RunsRobust(s), new("Search", "/advanced/search", "/advanced/search"))`),
  `Pages/Advanced/Index.cshtml` (link card, if the hub lists settings pages), `Search/SearchFeedApi.cs` (count refusals),
  `Search/EventReloads.cs` callers (reload after a save, so kind category names update), DI registration.
- Test: `Launcher/GridGate.Launcher.Tests/SearchSettingsPageTests.cs` (new), `StaffMenuTests` (existing menu tests).

**Interfaces:**
- Consumes: `EventKindRules.Check`, `ViewerEventCategories.All`, `SearchIndex.Counts()`, `SearchIndex.Regions()`,
  `ISearchStore` (last send per region: add `Task<IReadOnlyList<(Guid RegionId, string Name, long ReceivedAt)>> SendsAsync(CancellationToken)` to the store),
  `EventReloads.ReloadAsync`.
- Produces: `public sealed class SearchFeedStats` (singleton): `void Refused(string reason)`, `IReadOnlyDictionary<string, int> Counts`, `DateTimeOffset? Last`.
  Reasons: `"key"`, `"region"`, `"invalid"`, `"too-large"`.

- [ ] **Step 1: Failing page tests** (`LauncherFactory`, staff sign-in as in `StaffEventsTests`):
  - `Owner_and_admin_see_the_page_other_staff_get_403_or_404` (match how other `/advanced` pages refuse lower roles).
  - `Not_there_on_a_region_server` (404, and no menu item).
  - `Shows_the_kinds_and_limit` (defaults: 9 rows, limit 10).
  - `Saving_kinds_and_limit_changes_settings_and_audits`: rename Club → Dance club, add "Workshop" → 26, limit 5. Settings
    hold them, an audit entry `search-settings` names the change, and the resident edit form now lists "Dance club".
  - `A_bad_list_is_refused_and_kept_as_typed` (duplicate "club"/"Club"): error shown, settings unchanged, typed rows still in the form.
  - `Status_card_counts_and_regions`: index with 2 places, 1 object, 1 event. One online region that sent and one online
    region that never sent; the card shows the counts, the sending region's last send time, and the other under "Not sending".
  - `Refused_sends_are_counted`: a feed POST with a wrong key raises the count shown.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.** Kinds are edited as rows (name text, category select, remove checkbox) plus blank rows to
  add, posted as indexed form fields. Saving uses the launcher's settings update and then `EventReloads.ReloadAsync`
  (a failure there is logged, not shown as a failed save). Write the audit entry through `AuditLog.Write` (`Core/Logs/AuditLog.cs`) with action
  `search-settings` and target such as `kinds: Club → Dance club, +Workshop; limit 10 → 5`. The status card lists the
  `SearchCounts`, regions sending (with last send, grid time), regions not sending (Ruling 7), and the refused counts.
- [ ] **Step 4: Run the page and menu tests, expect PASS.**
- [ ] **Step 5: Commit** `feat(search): a Search settings page for event kinds, the event limit and search status`.

### Task 4: The /search page

**Files:**
- Create: `Launcher/GridGate.Launcher/Pages/Search.cshtml(.cs)`, `Launcher/GridGate.Launcher.Core/Search/MaturityPrefs.cs`
- Modify: `Security/AdminNetworkFilter.cs` (exact `/search`), `Pages/Shared/_GuestLayout.cshtml` (Search link in the bar
  and the menu), `Pages/Featured.cshtml` (link to `/search`), the 6 resx files, `wwwroot/css/guest.css` if needed,
  DI registration.
- Test: `Launcher/GridGate.Launcher.Tests/SearchPageTests.cs` (new), `AccessTests` (existing admin-network tests).

**Interfaces:**
- Produces: `public interface IMaturityPrefs { Task<int> MaxRatingAsync(Guid avatar, CancellationToken ct); }`. Its
  `MaturityPrefs` reads `SELECT AccessPrefs FROM AgentPrefs WHERE PrincipalID = @id` over `GridDb.OpenRobustAsync`, with
  "PG" → 0, "A" → 2, anything else or no row → 1.
- Consumes: `SearchIndex.Web`, `WorldMapApi.TeleportStart(settings)` (`Endpoints/WorldMapApi.cs`) (the `hop://` start, as Featured uses), `_EventTime`
  partial, `WorldMapAccess`-style sign-in reading (guest and staff cookies), `GuestSideOnly`.

- [ ] **Step 1: Failing tests** (`SearchPageTests`, index filled directly; a fake `IMaturityPrefs`):
  - `Signed_out_sees_general_only_in_every_kind`: for each `WebKind`, one General and one Adult row matching "lighthouse";
    only the General one shows.
  - `Signed_in_resident_gets_their_preference`: "M" sees General+Moderate, "A" sees Adult too, "PG" General only.
  - `Staff_see_everything`.
  - `Preference_read_failing_falls_back_to_general` (the fake throws; the page answers 200).
  - `Each_row_has_a_teleport_link` (`hop://…/Region%20Name/x/y/z`, whole metres).
  - `Events_show_grid_time_and_kind`, `Land_shows_price_and_area`.
  - `Placeholder_query_is_treated_as_empty` (`/search?q=[QUERY]` shows the form, no result list, no "[QUERY]" text).
  - `Paging_shows_next_when_there_are_more` (26 hits → Next link to page 2).
  - `Not_there_on_a_region_server` (404).
  - `AccessTests`: `Search_page_is_public_but_its_feed_is_not` (`/search` exempt; `/search/v1/feed` and
    `/search/anything` not).
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.** The GET form has `q`, `kind` (`places|land|events|classifieds|objects`, default `places`)
  and `page`. It works without script and shows the kind as tabs or a select, in Featured's style. Rows show name,
  region, a short description (cut at 200 characters) and a Teleport button. The page has an intro line and a note that
  objects are only found here. Add the `Layout.MenuSearch` key and the `Search.*` keys in all six resx files.
- [ ] **Step 4: Run the page, filter and translation tests, expect PASS.**
- [ ] **Step 5: Commit** `feat(search): a public /search page for places, land, events, classifieds and objects`.

### Task 5: The viewer's web search tab

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Config/GridConfigWriter.cs` (the Robust.HG.ini block, near `TermsCheckURL`)
- Test: `Launcher/GridGate.Launcher.Tests/GridConfigWriterTests.cs`

- [ ] **Step 1: Failing tests:** `Robust_login_search_url_points_at_the_search_page` (`[LoginService] SearchURL` =
  `http://<grid address>:<web port>/search?q=[QUERY]`, using the same host and port as `TermsPageURL`), and
  `No_login_search_url_without_a_guest_side` (plans where `AdminRule.HasStaffPages` is false: the key stays commented out).
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement** inside the `AdminRule.HasStaffPages(s)` block, so the third-party scrub in `Finish` doesn't
  touch it (our host isn't a third party).
- [ ] **Step 4: Run `GridConfigWriterTests`, expect PASS.**
- [ ] **Step 5: Commit** `feat(search): the viewer's web search tab opens the grid's /search page`.

### Task 6: End-to-end check and docs

**Files:**
- Modify: `Launcher/GridGate.Launcher.IntegrationTests/SearchEndToEndTests.cs`, `docs/opensim-search-notes.md`
  ("Since plan 4"), the spec (a §9/§10 note recording Rulings 1, 3, 6, 7)
- Test: as above.

- [ ] **Step 1: Failing test** `A_flagged_object_sent_by_a_region_is_found_on_the_search_page`: a feed with one flagged
  object stored through the real feed endpoint and MariaDB shows on `/search?kind=objects&q=<word>` for a signed-out
  visitor (General region).
- [ ] **Step 2: Run, expect FAIL** (with `GRIDGATE_MARIADB_BIN` set).
- [ ] **Step 3: Make it pass** (wiring only; no new behaviour).
- [ ] **Step 4: Update the docs.** What `/search` shows and who sees what. The settings page. The web tab URL. The VM
  check left for the owner: does Firestorm's web search tab open `/search`, replace `[QUERY]`, and follow a `hop://`
  Teleport link?
- [ ] **Step 5: Run the full unit project (about 16 minutes) and the search integration tests, expect PASS; commit**
  `docs(search): the /search page, Search settings and the viewer's web tab`.
