# Search plan 3: Events — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Residents post events on the website, and the viewer's Events tab, event details and the map's event markers
show them, for the first release (spec §8.3): free, no bids, same hour ordered by posting time.

**Architecture:** Events live in a new `search_events` table in the search database, written by the website and read
into `SearchIndex` as an immutable snapshot (the classifieds pattern). `SearchMaintenance` reloads them every minute and
the website asks for a reload after each write. `SearchQueryApi` answers `dir_events_query` and `event_info_query` from
the index. Times are stored as UTC Unix seconds and shown in grid time (US Pacific). Residents post under
`/guest/events`; staff take events down on `/people/events`, written to the audit log.

**Tech Stack:** C# / .NET 10, Razor Pages, MySqlConnector on MariaDB, xUnit v3, AngleSharp page tests.

**Spec:** `docs/superpowers/specs/2026-12-06-search-design.md` §7 (events), §8.3 (first release), §6.4 (answers).

**The search plans:** plan 3 of 4. Plans 1 and 2 are on this branch. Plan 4 adds the `/search` page and the Search
settings page, which will make the event kinds and the per-person limit editable. **This plan touches no money code.**

## Global Constraints

- First release only: no bid, fee or payment code, no money calls. The table keeps a `bid INT NOT NULL DEFAULT 0` column
  so the second release needs no rewrite (spec §8.3); nothing reads or writes it yet.
- Same-hour order: start time, then posting time (`posted_at`), then event id (spec §7.3, first release).
- An event is in search until it **ends** (start + length). The poster's own list keeps it for **30 days** after it ends,
  then the row is deleted (spec §7.4).
- Length at most **7 days** (10080 minutes), at least 15 minutes *(my call)*.
- At most **10 upcoming events per person** (spec §7.4); the limit lives in `SearchSettings.EventLimit`, default 10.
- Kinds and their viewer category (spec §7.2), kept in `SearchSettings.EventKinds`, default list exactly:
  Community → 18 Discussion, Club → 23 Nightlife/Entertainment, Fair → 27 Arts and Culture, Sale → 22 Commercial,
  RPG → 24 Games/Contests, Meeting → 18 Discussion, Open House → 22 Commercial, Class → 26 Education, Other → 29 Miscellaneous.
  `event_info_query`'s `category` is the viewer category's English name as listed here.
- Who posts: a signed-in resident at the guest door (`GuestSignIn.Read(User)`); hypergrid visitors can't sign in there.
- Where: a parcel on one of this grid's online regions, owned by the poster, or group-owned land where one of the
  poster's roles in that group has **both** `LandChangeIdentity` and `FindPlaces` (change name/description and search
  settings, spec §7.2). The teleport point is the parcel's landing point, copied when the event is saved.
- Maturity comes from the region (`search_regions.maturity`): 0 General, 1 Moderate, 2 Adult. The viewer's flag bits
  (`DirFlags.IncludePG/IncludeMature/IncludeAdult`) are applied as for places; event flags sent to the viewer are
  0 General, 1 Mature, 2 Adult.
- Grid time is `America/Los_Angeles` (the zone `TimeZoneInfo` resolves on Windows and Debian with .NET 10).
- Every visible resident-page string is a `T["..."]` key, added to `ResidentText.resx` and all five translation files
  (`TranslationsTests`, `ResidentTextScanTests`). Staff pages stay English.
- Events exist only where `PlanCatalog.RunsRobust` is true; elsewhere the pages are 404 (as all guest pages) and the
  store does nothing.
- No GridGate bugs or finding ids in public docs or commit messages. Commits end with the attribution line.

## Rulings (decided while planning; the owner may overturn)

1. **"The existing resident-text scan" (spec §7.2) does not exist at run time**: `ResidentTextScanTests` is a build-time
   check for hard-coded English. Event text gets its own check instead, `EventText.Check`: title 3–60 characters,
   description up to 1000, no control characters except line breaks in the description, trimmed. Cost if wrong: a
   word filter can be added later in one place.
2. **Takedown:** the takedown case flow is built around inventory items with evidence copies and put-back. Events get a
   lighter staff action instead: Owner or Admin takes an event down on `/people/events` with a reason, the event leaves
   search at once, the poster sees "Taken down by staff" on their list, and the audit log gets `takedown-event` (covered
   by `TakedownRules.IsTakedownAudit`'s `takedown-` prefix). Cost if wrong: linking it to a case later is additive.
3. **Kinds and the limit** are settings with defaults now and become editable on plan 4's Search settings page.
4. **Where a poster may post** is read from the stored parcel copies (`search_parcels`), which can lag a region's last
   send by up to 10 minutes. The form re-checks at save time against the same data. Cost if wrong: a parcel sold minutes
   ago can still get one event; staff can take it down.
5. **A region that goes offline** hides its events (as for places); they come back with the region.
6. **Event ids** are `INT UNSIGNED AUTO_INCREMENT`, because the viewer's event id is a 32-bit number.

## Review Focus

- A viewer asking for "today" just after midnight UTC but before midnight Pacific: the day filter must use grid days,
  not UTC days (test in Task 3).
- An event that started an hour ago and runs three hours shows under "in progress and upcoming" (`u`) and under today;
  one that ended a minute ago shows nowhere in search but still in the poster's list (Task 3, Task 5).
- A poster whose group role lost the land powers after posting: editing re-checks and refuses the old parcel with a plain
  message; the event itself stays until it ends (Task 5).
- The daylight-saving switch days: an event at 01:30 on the November change day must keep the time typed (the first,
  daylight 01:30), and a time that doesn't exist in March (02:30) is refused (Task 1).
- Text with markup or script in the title shows as text on every page and goes to the viewer unchanged but within the
  limits (Task 5 page test).

---

### Task 1: Grid time, event kinds and event text

**Files:**
- Create: `Launcher/GridGate.Launcher.Core/Search/GridTime.cs`, `Launcher/GridGate.Launcher.Core/Search/EventRules.cs`
- Modify: `Launcher/GridGate.Launcher.Core/Search/SearchSettings.cs`
- Test: `Launcher/GridGate.Launcher.Tests/EventRulesTests.cs`

**Interfaces (produces):**
- `static class GridTime`: `TimeZoneInfo Zone`; `DateTimeOffset ToGrid(DateTimeOffset utc)`;
  `DateTimeOffset? FromGrid(DateOnly date, TimeOnly time)` (null for a time that doesn't exist; an ambiguous time takes
  the earlier, daylight, offset); `(long StartUnix, long EndUnix) Day(DateTimeOffset nowUtc, int offsetDays)` (the grid
  day `offsetDays` from today, as UTC Unix seconds, 23 or 25 hours long on change days); `string ViewerDate(long unix)`
  (`"MM/dd hh:mm tt"`, invariant culture, grid time; what the event list's `date` shows).
- `sealed record EventKind(string Name, int Category, string CategoryName)`.
- `SearchSettings` gains `List<EventKind>? EventKinds = null` and `int EventLimit = 10`, with `IReadOnlyList<EventKind> Kinds`
  (never null, the default list from Global Constraints when null or empty) and `static IReadOnlyList<EventKind> DefaultKinds`.
- `static class EventText`: `const int TitleMax = 60, DescriptionMax = 1000`; `EventTextResult Check(string? title, string? description)`
  where `sealed record EventTextResult(bool Ok, string Title, string Description, string? ErrorKey)` and `ErrorKey` is one
  of `Events.TitleShort`, `Events.TitleLong`, `Events.DescriptionLong`, `Events.BadCharacters`.
- `static class EventLength`: `const int MinMinutes = 15, MaxMinutes = 10080`.

- [ ] **Step 1: Write the failing tests** in `EventRulesTests`:
  `Grid_time_is_pacific` (2026-07-01 12:00 UTC → 05:00 grid), `Day_follows_grid_midnight_not_utc`
  (now = 2026-12-08 03:00 UTC is still Dec 7 in grid time; `Day(now, 0)` starts at 2026-12-07 08:00 UTC),
  `Day_on_the_november_change_is_25_hours` (2026-11-01), `Missing_spring_time_is_refused`
  (`FromGrid(2027-03-14, 02:30)` is null), `Repeated_autumn_time_takes_daylight` (`FromGrid(2026-11-01, 01:30)` = 08:30 UTC),
  `Viewer_date_format` (`"12/07 05:00 PM"` for 2026-12-08 01:00 UTC), `Default_kinds_are_the_spec_list` (names, categories
  and category names exactly as in Global Constraints), `Settings_without_kinds_use_the_defaults`,
  `Text_check_trims_and_limits` (cases for each `ErrorKey`, a description keeps `\n`, a title with `\t` is refused,
  `<b>x</b>` passes unchanged).
- [ ] **Step 2: Run** `dotnet test Launcher/GridGate.Launcher.Tests --filter-class *EventRulesTests` → fails to compile.
- [ ] **Step 3: Implement** the four types; `GridTime.Zone` = `TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles")`.
- [ ] **Step 4: Run** the same command → all pass; then the whole `GridGate.Launcher.Tests` project (settings JSON tests).
- [ ] **Step 5: Commit** `feat(search): grid time, event kinds and the event text check`.

### Task 2: The events table and store

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Search/SearchSchema.cs` (table, grant, `Version = 2`, `state` upsert)
- Create: `Launcher/GridGate.Launcher.Core/Search/EventStore.cs`
- Test: `Launcher/GridGate.Launcher.IntegrationTests/EventStoreTests.cs`, update `SearchSchemaTests.cs`

**Interfaces (produces):**
- Table `search_events`: `event_id INT UNSIGNED AUTO_INCREMENT PRIMARY KEY, poster_id CHAR(36) NOT NULL, title VARCHAR(60) NOT NULL,
  description TEXT NOT NULL, kind VARCHAR(40) NOT NULL, category INT NOT NULL, start_utc BIGINT NOT NULL, minutes INT NOT NULL,
  region_id CHAR(36) NOT NULL, parcel_id CHAR(36) NOT NULL, parcel_name VARCHAR(255) NOT NULL, landing_x FLOAT, landing_y FLOAT,
  landing_z FLOAT, posted_at BIGINT NOT NULL, bid INT NOT NULL DEFAULT 0, cancelled TINYINT NOT NULL DEFAULT 0,
  taken_down_by VARCHAR(80) NULL, taken_down_reason VARCHAR(255) NULL, INDEX (poster_id), INDEX (start_utc)`.
  `searchuser` gets `SELECT, INSERT, UPDATE, DELETE ON search_events`.
- `sealed record EventRow(uint Id, Guid PosterId, string Title, string Description, string Kind, int Category, long StartUtc,
  int Minutes, Guid RegionId, Guid ParcelId, string ParcelName, float X, float Y, float Z, long PostedAt, bool Cancelled,
  string? TakenDownBy, string? TakenDownReason)` with `long EndUtc => StartUtc + Minutes * 60L` and `bool Listed => !Cancelled && TakenDownBy is null`.
- `interface IEventStore` / `sealed class EventStore(Func<LauncherSettings>, TimeProvider)`:
  `Task<uint> AddAsync(EventRow e, ct)` (ignores `Id`, `PostedAt` = now), `Task<bool> UpdateAsync(EventRow e, ct)` (by id and
  poster; keeps `posted_at`), `Task<bool> CancelAsync(uint id, Guid poster, ct)`, `Task<bool> TakeDownAsync(uint id, string by, string reason, ct)`,
  `Task<EventRow?> GetAsync(uint id, ct)`, `Task<IReadOnlyList<EventRow>> ByPosterAsync(Guid poster, ct)`,
  `Task<int> UpcomingCountAsync(Guid poster, long nowUnix, ct)` (listed, not ended), `Task<IReadOnlyList<EventRow>> CurrentAsync(long nowUnix, ct)`
  (listed and not ended), `Task<IReadOnlyList<EventRow>> AllNotPurgedAsync(ct)`, `Task<int> PurgeEndedBeforeAsync(long cutoffUnix, ct)`.
- `sealed record EventPlace(Guid RegionId, string RegionName, Guid ParcelId, string ParcelName, float X, float Y, float Z, Guid OwnerId, Guid GroupId, bool GroupOwned)`;
  `Task<IReadOnlyList<EventPlace>> PlacesAsync(Guid owner, IReadOnlyCollection<Guid> groups, ct)` on the same store
  (parcels from `search_parcels` joined to `search_regions` by owner, or group-owned with the group in `groups`, by region then parcel name).

- [ ] **Step 1: Write the failing tests** (they run against the integration tests' MariaDB like `SearchStoreTests`):
  `Schema_creates_the_events_table_and_grants_it`, `Added_event_reads_back`, `Update_by_another_poster_changes_nothing`,
  `Cancelled_and_taken_down_events_are_not_current`, `Upcoming_count_skips_ended_and_cancelled`,
  `Purge_drops_only_events_ended_before_the_cutoff`, `Places_are_owned_or_group_land`.
- [ ] **Step 2: Run** `dotnet test Launcher/GridGate.Launcher.IntegrationTests --filter-class *EventStoreTests` → fails.
- [ ] **Step 3: Implement**; the schema stays safe to run on every start (`CREATE TABLE IF NOT EXISTS`, `state` row updated
  to `'2'` with `INSERT ... ON DUPLICATE KEY UPDATE`).
- [ ] **Step 4: Run** the filter, then `--filter-class *Search*` → all pass.
- [ ] **Step 5: Commit** `feat(search): a table for events`.

### Task 3: Events in the index

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Search/SearchIndex.cs`, `Launcher/GridGate.Launcher/Search/SearchMaintenance.cs`,
  DI in `Launcher/GridGate.Launcher/Program.cs`
- Create: `Launcher/GridGate.Launcher/Search/EventReloads.cs`
- Test: `Launcher/GridGate.Launcher.Tests/SearchIndexEventsTests.cs`, `SearchMaintenanceTests.cs`

**Interfaces:**
- Consumes `EventRow`, `IEventStore.CurrentAsync`, `GridTime.Day`.
- `SearchIndex.SetOnline(IReadOnlyCollection<GridRegion> online)` overload: also keeps each region's map corner and name
  (the old `IReadOnlySet<Guid>` overload stays for existing callers). Region maturity comes from the region's stored feed.
- `void ReplaceEvents(IReadOnlyList<EventRow> current)`; `sealed record EventHit(uint Id, Guid PosterId, string Name, long StartUtc,
  int Flags, float GlobalX, float GlobalY, float GlobalZ)`;
  `sealed record EventInfo(EventRow Row, string RegionName, int Flags, string CategoryName, float GlobalX, float GlobalY, float GlobalZ)`.
- `IReadOnlyList<EventHit> Events(string query, uint flags, long nowUnix, int start)` where `query` is the viewer's text
  `"<day>|<category>|<words>"`: `u` = in progress or upcoming (`EndUtc > now`); a number = that grid day relative to today
  (events overlapping that day and not ended); category 0 = any; words matched with `SearchText.Rank` on title and
  description (any rank). Order: `StartUtc`, `PostedAt`, `Id`. Page of `PageRows` from `start`. Offline regions and
  events whose region has no stored feed are left out.
- `EventInfo? Event(uint id, long nowUnix)` (null when not listed, ended, or region offline).
- Global position = region corner × 256 + landing point.
- `sealed class EventReloads(IEventStore, SearchIndex, TimeProvider)`: `Task ReloadAsync(ct)` (reads `CurrentAsync`, calls
  `ReplaceEvents`); the website calls it after each write. `SearchMaintenance.OnceAsync` calls it every tick and purges
  rows that ended more than 30 days ago once an hour.

- [ ] **Step 1: Write the failing tests:** `Upcoming_includes_in_progress`, `Ended_event_is_gone`,
  `Day_filter_uses_grid_days` (the Review Focus case), `Same_hour_goes_by_posting_time`, `Category_filters`,
  `Words_match_title_or_description`, `Maturity_comes_from_the_region` (Adult region's event hidden without `IncludeAdult`,
  flag 2 with it), `Offline_region_hides_its_events`, `Global_position_adds_the_region_corner`, `Paging_returns_101_rows_from_start`;
  in `SearchMaintenanceTests`: `Tick_reloads_events` and `Old_events_are_purged`.
- [ ] **Step 2: Run** `dotnet test Launcher/GridGate.Launcher.Tests --filter-class *SearchIndexEventsTests` → fails.
- [ ] **Step 3: Implement**; events go in the snapshot already ordered, so a query is one pass like `Classifieds`.
- [ ] **Step 4: Run** the filter, then all `*Search*` tests in both test projects → pass.
- [ ] **Step 5: Commit** `feat(search): events in the search index`.

### Task 4: Answers to the viewer

**Files:**
- Modify: `Launcher/GridGate.Launcher/Search/SearchQueryApi.cs`
- Test: `Launcher/GridGate.Launcher.Tests/SearchQueryApiTests.cs`

**Interfaces:** consumes `SearchIndex.Events`, `SearchIndex.Event`, `GridTime.ViewerDate`, `TimeProvider`.

- `dir_events_query` rows: `owner_id` (poster), `name`, `event_id`, `date` (`GridTime.ViewerDate`), `unix_time`
  (start), `event_flags`, `landing_point` (`"x,y,z"` global metres, whole numbers, comma separated: the map markers read
  it this way, `OpenSearch.cs` "Events use a comma separator").
- `event_info_query` (param `eventID`) one row: `event_id`, `creator` (poster id), `name`, `category` (the category name),
  `description`, `date`, `dateUTC` (start), `duration` (minutes), `covercharge` 0, `coveramount` 0, `simname` (region
  name), `globalposition` (`"<x, y, z>"`, `Vector3.TryParse` form), `eventflags`. An unknown, bad or ended id gives an empty
  `data` (the module then says "Couldn't find this event.").
- `dir_popular_query` keeps its empty answer.

- [ ] **Step 1: Write the failing tests:** `Events_list_has_the_fields_the_module_reads`, `Event_markers_get_a_comma_landing_point`
  (query text `"u|0"`, flags `0x1000000 | 163840` as the module sends), `Event_info_row`, `Unknown_event_is_empty`,
  `Odd_event_text_answers_empty_not_a_fault` (`""`, `"x|y"`, `"|||"`); remove `dir_events_query` and `event_info_query` from
  `Popular_and_events_answer_empty` (rename it `Popular_answers_empty`).
- [ ] **Step 2: Run** `--filter-class *SearchQueryApiTests` → fails.
- [ ] **Step 3: Implement** the two arms with the existing `Rows`, `Text`, `Flags`, `Start` helpers; `eventID` parsed as `uint`.
- [ ] **Step 4: Run** → pass.
- [ ] **Step 5: Commit** `feat(search): the viewer's Events tab and event details`.

### Task 5: Posting events on the website

**Files:**
- Modify: `Launcher/GridGate.Launcher.Core/Groups/GridGroups.cs` (`IGridGroups.LandGroupsOfAsync`)
- Create: `Launcher/GridGate.Launcher/Pages/Guest/Events.cshtml(.cs)` (`/guest/events`, class `MyEventsModel`),
  `Launcher/GridGate.Launcher/Pages/Guest/EventEdit.cshtml(.cs)` (`/guest/events/edit/{id:int?}`, class `EventEditModel`),
  `Launcher/GridGate.Launcher/wwwroot/js/local-time.js`
- Modify: `Pages/Shared/_AvatarTabs.cshtml` (an Events tab, `ViewData["AvatarTab"] = "events"`), `Pages/Guest/Index.cshtml`
  (a link in "your things"), `Resources/ResidentText*.resx` (six files)
- Test: `Launcher/GridGate.Launcher.Tests/MyEventsTests.cs`, `GridGate.Launcher.IntegrationTests/GridGroupsTests.cs`,
  existing `AccountPagesLookTests`/`LayoutTests` updated for the new tab

**Interfaces:**
- `Task<IReadOnlyList<Guid>> LandGroupsOfAsync(Guid principal, CancellationToken ct)`: groups where one of the principal's
  roles has both `LandChangeIdentity` and `FindPlaces` in `os_groups_roles.Powers`, joined through `os_groups_rolemembership`.
  The two bit values are copied into a `GroupPowerBits` constants class and pinned by a test against `bin/OpenMetaverse.dll`'s
  `GroupPowers`, the way `DirFlags` is pinned.
- `MyEventsModel`: lists the poster's events (upcoming first, then ended up to 30 days, each with state: listed, cancelled,
  taken down by staff, ended), with handlers `OnPostCancelAsync(uint id)` and `OnPostCopyAsync(uint id)` (copy forward:
  opens the edit form filled with the same details one week later, unsaved). Shows "x of 10 upcoming events".
- `EventEditModel`: fields title, description, kind (select from `SearchSettings.Kinds`), date, start time (grid time,
  15-minute steps), length (hours and minutes), place (select from `EventStore.PlacesAsync(principal, LandGroupsOfAsync(principal))`,
  shown as "Region — Parcel"). On save: `EventText.Check`, length within `EventLength`, start not in the past, start at most
  one year ahead *(my call)*, the place still in the poster's list, under the limit for a new event; then store, then
  `EventReloads.ReloadAsync`. Errors show with `T[ErrorKey]` above the form, the fields kept. Editing someone else's or a
  taken-down event gives 404.
- Every time is shown in grid time with a `<time datetime="…Z" data-local>` element; `local-time.js` adds the visitor's
  own time next to it ("your time: …") with `toLocaleString`.
- When the groups service can't be read, the form lists owned parcels only and says group land couldn't be checked
  (`Common.ServiceDown`-style key).
- When the poster has no parcels, the form says so and explains that events are held on land they own or their group's
  land, instead of an empty select.

- [ ] **Step 1: Write the failing tests** (`LauncherFactory` with `TestAuth.Apply`, fake Robust, AngleSharp, fake
  `IEventStore`/`IGridGroups`): `Signed_out_goes_to_sign_in`, `Form_lists_owned_and_group_land`,
  `Plain_group_member_gets_no_group_land`, `Save_lists_the_event_and_reloads_search`, `Past_start_is_refused`,
  `Eight_day_length_is_refused`, `Eleventh_upcoming_event_is_refused`, `Parcel_no_longer_yours_is_refused_on_save`,
  `Someone_elses_event_is_404`, `Cancel_removes_it_from_search`, `Copy_forward_fills_a_week_later`,
  `Markup_in_the_title_shows_as_text`, `Events_tab_is_on_the_avatar_tabs`, `Pages_are_404_on_a_region_server_plan`;
  integration: `Land_groups_need_both_powers`, `Group_power_bits_match_openmetaverse`.
- [ ] **Step 2: Run** `--filter-class *MyEventsTests` → fails.
- [ ] **Step 3: Implement** the pages, keys (English master plus the five translations, marked as AI drafts like the others),
  tab and link.
- [ ] **Step 4: Run** the filter, then the whole `GridGate.Launcher.Tests` project (translations, text scan, layout tests) → pass.
- [ ] **Step 5: Commit** `feat(search): residents post events on the website`.

### Task 6: Staff take-down, docs and the end-to-end check

**Files:**
- Create: `Launcher/GridGate.Launcher/Pages/People/Events.cshtml(.cs)` (`/people/events`, Owner and Admin)
- Modify: `Launcher/GridGate.Launcher/Navigation/StaffMenu.cs` ("Events" under People, after Takedowns),
  `T/StaffMenuTests.cs`, `docs/opensim-search-notes.md` ("Since plan 3"), `docs/superpowers/specs/2026-12-06-search-design.md`
  (a short note under §7.4 that rulings 1 and 2 of this plan replace "resident-text scan" and "takedown flow")
- Test: `Launcher/GridGate.Launcher.Tests/StaffEventsTests.cs`,
  `Launcher/GridGate.Launcher.IntegrationTests/SearchEndToEndTests.cs` (one more case)

**Interfaces:** consumes `IEventStore.AllNotPurgedAsync`, `TakeDownAsync`, `EventReloads`, `AuditLog.Write`.

- The staff page lists current and upcoming events (title, poster name, place, grid time, state) with a Take down form
  (reason required, up to 255 characters). Taking down writes `takedown-event` with target `event <id> "<title>"` and the
  reason as the result, then reloads search. Moderators see the list without the button *(my call)*.
- End-to-end: a region's feed is sent (plan 1 helpers), an event is posted on that region's parcel through the page, and
  `dir_events_query` over XML-RPC returns it; after take-down it doesn't.

- [ ] **Step 1: Write the failing tests:** `Staff_take_down_hides_the_event_and_is_audited`, `Moderator_sees_no_take_down_button`,
  `Residents_cannot_open_the_staff_page`, the updated `StaffMenuTests`, `An_event_posted_on_the_website_is_found_in_the_viewer`.
- [ ] **Step 2: Run** them → fail.
- [ ] **Step 3: Implement**; update the docs (plain words, what works, nothing about GridGate's own bugs).
- [ ] **Step 4: Run** `GridGate.Launcher.Tests` whole and `GridGate.Launcher.IntegrationTests --filter-class *Search*` → pass.
- [ ] **Step 5: Commit** `feat(search): staff take events down; docs for events`.

## Owner's check (after the plan, on the VM)

Upgrade the VM to the branch build, then in Firestorm: the Events tab lists a posted event under "In progress and
upcoming" and under its day; its details show the right time, category and region and the Teleport button works; the
world map's event markers show it; an Adult-region event is hidden with Adult unticked.
