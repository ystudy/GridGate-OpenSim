# In-viewer search: what V7 has today

Date: 2026-11-06. Status: findings from reading the code and the config templates. Nothing here was tested on the VM unless it says so.

## In short

On the owner's own grid, only **People** and **Groups** search work today. Places, Popular places, Land, Events and Classifieds come back empty, because no search web service is set up. The viewer side is already built (OpenSimSearch); what's missing is the service behind it.

## The four pieces

### 1. BasicSearchModule — core OpenSim, on

- **Covers:** the People and Groups tabs of the viewer's Search window.
- **How:** it answers the viewer's "find" request itself. People come from Robust's user accounts (`UserAccountService.GetUserAccounts`, with a short cache); groups from the groups service's `FindGroups`. No web service is needed.
- **Where:** `OpenSim/Region/CoreModules/Framework/Search/BasicSearchModule.cs`. Turned on by `SearchModule = "BasicSearchModule"` in `Grid.ini` and `GridHypergrid.ini`.

### 2. DataSnapshot — core OpenSim, half on

- **Covers:** nothing visible on its own. It is the data feed an outside search engine reads.
- **How:** every `default_snapshot_period` (300 s), or after `max_changes_before_update` (10) changes, each region writes an XML snapshot of its parcels, objects and land for sale. It serves the snapshot on its HTTP port and announces itself to every address in `data_services`, so a search engine knows to come and collect it.
- **Today:** the region template (`bin/config-include/Proto/Robust/OpenSim.ini`, `[DataSnapshot]`) has `index_sims=True` and `data_exposure=all`. `data_services` points at outworldz.com, which the launcher comments out (`GridConfigWriter.ThirdParties`). So snapshots are made, and nobody is told about them.
- **Where:** `OpenSim/Region/OptionalModules/DataSnapshot/DataSnapshotManager.cs`.

### 3. OpenSimSearch — add-on, built, off on our own grid

- **Covers:** the rest of the Search window: Places, Popular places, Land (for sale, auctions, price and area), Events (list and details), Classifieds (list and details), and the land-for-sale and event markers on the world map.
- **How:** a messenger only. Each viewer query becomes an XML-RPC call to the web service at `[Search] SearchURL`: `dir_places_query`, `dir_popular_query`, `dir_land_query`, `dir_events_query`, `dir_classified_query`, `event_info_query`, `classifieds_info_query`. That service keeps the database, which it fills by collecting the DataSnapshot feeds.
- **Turns on** only when `[Search] Module` is `OpenSimSearch` (the default) and `SearchURL` isn't empty.
- **Today, own grid:** the template's `SearchURL=https://outworldz.com/Search/query.php` is commented out by the launcher, so `SearchURL` is empty and the module stays off.
- **Today, connected to OSGrid:** the launcher copies the preset's whole `[Search]` section (`GridConfigWriter.PresetSections`), `Module="OpenSimSearch"` and `SearchURL=http://search.osgrid.org/v2/query.php`, so it's on and uses OSGrid's search.
- **Where:** `addon-modules/OpenSimSearch/Modules/SearchModule/OpenSearch.cs`, about 700 lines. Upstream: `kcozens/OpenSimSearch`.

### 4. jOpenSimSearch — add-on, built, off on our own grid

- **Covers:** the same Search tabs as OpenSimSearch. It also pushes data itself: it tells the jOpenSim website when a region goes online or offline, asks it to refresh the region's data (`init_SearchDataUpdate`, `searchDataUpdate`), watches avatars entering parcels, and adds a `search update` console command.
- **How:** the same XML-RPC calls, aimed at jOpenSim's PHP pages (`com_opensim`), which no longer exist (see `docs/jopensim-notes.md`).
- **Turns on** when `SearchURL` is set, `[DataSnapshot] index_sims` is true and `default_snapshot_period` has a value. It never looks at `[Search] Module`.
- **Where:** `addon-modules/jOpenSimSearch/Modules/jOpenSimSearch/jOpenSimSearch.cs`, about 1,000 lines. Removed in Phase 3 of the work list. Removed on 2026-11-12; see `docs/wifi-diva-removal-log.md`.

### Not a search module: jOpenSimProfile

`addon-modules/jOpenSimProfile` is a single `.cs` file with no project; it isn't built or loaded. Profiles, picks and classifieds are stored by OpenSim's own `UserProfilesService` through Robust (`[UserProfiles] ProfileServiceURL`). Classifieds only show up in Search if a search service collects them.

## A likely problem on OSGrid (not tested)

Because jOpenSimSearch ignores `[Search] Module`, a region connected to OSGrid probably loads **both** search modules: OSGrid's template sets `SearchURL`, `index_sims=true` and a snapshot period. Both would answer the same viewer queries, and jOpenSimSearch would send its jOpenSim-only calls to `search.osgrid.org`, which would answer with errors. To check on the VM: connect a region to OSGrid and look for `[jOpenSimSearch] Search module is activated` next to `[SEARCH] OpenSimSearch module is active` in its log. Deleting jOpenSimSearch in Phase 3 removes the problem either way.

## What a full search needs

- Keep OpenSimSearch (viewer side) and BasicSearchModule (people and groups).
- Provide a search web service that collects the regions' DataSnapshot feeds, stores places, parcels, land for sale, events and classifieds, and answers the `dir_*` and `*_info_query` calls.
- Point `[Search] SearchURL` and `[DataSnapshot] data_services` at it.
- Optionally `[LoginService] SearchURL` in Robust, for the viewer's web search tab.
- Posting ads and events from GridGate writes into the same database.

The work list's Later section already recommends that GridGate provide this service itself, with no PHP, the same on Windows and Debian. It also notes the safety rules: public data only, rate limited, and only known simulators may register.

## Since plan 1

- **What works now:** Places, Land for sale and Classifieds search work for regions that run on the Robust computer. Each region sends a copy of all its parcels, plus its objects marked "Show in search", to the launcher's own search service, and the viewer's Search window asks that service; no outside website is needed.
- **How often regions send:** every 10 minutes when something changed, and every 6 hours regardless.
- **Offline regions:** a region that is off disappears from results within about a minute, and its copy is removed after 30 days offline.
- **Coming in plan 4:** the `/search` web page, the viewer's search tab and the Search settings in the admin pages (these are described under "Since plan 4" below). Paid listings come in a later money release.

## Region Servers (plan 2)

- **In search once paired:** a Region Server's regions are in the grid's search as soon as the server is paired with the grid, whatever the grid's money mode. Pairing no longer needs money on: money Off or Gloebit does not hide it. Pair on the grid's **Region Servers** page (make a code) and the Region Server's **Pairing** page (type it in). One pairing serves money and search.
- **Which port the Region Server must reach:** the grid's money port (`MoneyPort`, shown on the grid's Region Servers page), over HTTPS. It is the same port money uses, and it is open on a Grid Asset Server in every money mode. As for money, only computers on the grid's own network can reach it. Each region sends its copy there with the pairing's key, and checks the grid's certificate against the one it saw when it paired. Viewers' searches go to the grid's web port, which the Region Server reads from the grid when it joins.
- **Which regions count:** only regions the grid lists at that Region Server's address and ports. A region that is waiting for the owner's confirmation is already in search. A region that moved from another server stays out until the owner approves the move under **Waiting for you** on the Region Servers page.
- **Odd parcels:** a parcel that has no id to open it by is left out of its region's copy, with one warning in the region's log, so the rest of the copy still arrives.

## Since plan 3 (events)

- **What residents can do:** a signed-in resident posts an event on the grid's website, under **Events** in their guest pages (`/guest/events`). They pick a kind (Community, Club, Fair, Sale, RPG, Meeting, Open House, Class or Other), a title, a description, a start in grid time (Pacific time) and a length, and the parcel it happens on. They can change an event that has not ended, cancel it, or copy it forward to a week later (or, for an older event, the first week still to come). Visitors from other grids cannot post.
- **Where an event can be:** a parcel on one of this grid's regions that is online, that the poster owns, or group land where one of their roles in that group can both change the parcel's name and description and set its search settings. The teleport point is the parcel's landing point when the event was saved, or a point inside the parcel when the owner never set one. The list of parcels comes from the regions' last copy, which can be up to 10 minutes old.
- **Limits:** a title of 3 to 60 characters, a description up to 1000, a length from 15 minutes to 7 days, a start within one year, and at most 10 upcoming events per person. Start times are in steps of 15 minutes.
- **What the viewer shows:** the Events tab lists events in progress and upcoming, and each day's events, with their details and a Teleport button. The world map's event markers show them too. An event takes its maturity from its region, so it is hidden when that maturity is not ticked in the viewer. An event stays in search until it ends. If its region goes offline, it is hidden until the region is back.
- **What staff can do:** Everyone on staff can open **People, Events** (`/people/events`) and see every event that has not ended, with its poster, place and grid time. Owner and Admin can take one down with a reason of up to 255 characters; other staff see no button. It leaves search at once, the poster sees "Taken down by staff" on their list, and the audit log gets a `takedown-event` entry, which also shows in the poster's history on their People page. An event that is cancelled or already taken down cannot be taken down again; the first name and reason stay. This is a lighter action than a takedown case, which is about inventory items.
- **How long it is kept:** the poster's own list keeps an event for 30 days after it ends, then it is deleted.
- **Not yet:** paid or featured listings (a later money release). The kinds and the 10-event limit are edited on the Search settings page (see below).

## Since plan 4 (the /search page and Search settings)

- **The `/search` page:** a public page on the grid's website, in the same style as the other public pages, where anyone can search places, land for sale, events, classifieds and objects. Pick a kind, type some words and press Search. Land for sale and events can also be listed without any words (open `/search?kind=land` or `/search?kind=events`, or pick the kind and press Search with the box empty); the other kinds ask for a word. A place or land for sale whose parcel has no landing point set teleports to the region itself, not to a point in it. It lists 25 rows a page with Previous and Next. Each row has a Teleport link (a `hop://` address). It is the only place where objects show: the viewer's own Search window has no objects tab. An object shows only if its owner marked it "Show in search" and its region and parcel are public. The page works without script, and it is open to every address, not only the admin network. It is there on plans with a guest side (not on a Region Server or a Connected Server).
- **Who sees what:** a visitor who is not signed in sees General listings only. A signed-in resident sees what their account's maturity preference allows (PG is General, M is General and Moderate, A is all three; an account with no preference counts as M). Staff signed in at the staff door see everything. If a resident's preference can't be read, the page shows General only. Events on a region that blocks search, or whose estate is closed to the public, are hidden here and in the viewer, like that region's places; the poster still sees them on their own list.
- **Featured places** stays as it is: the picture directory of places, sorted by visits. The two pages link to each other.
- **The viewer's web search tab:** on plans with a guest side, Robust's `[LoginService] SearchURL` is set to `http://<grid address>:<web port>/search?q=[QUERY]`. Viewers that replace `[QUERY]` with the typed words open the page with those words searched. If the viewer leaves `[QUERY]` (or any word in capital letters in square brackets) as it is, the page treats it as nothing typed and opens the empty search. The viewer's own browser has its own sign-in, so it usually counts as a visitor and shows General listings. A signed-in resident who still has to accept the Terms is searched as a visitor on `/search` (General only) until they accept.
- **Search settings (`/advanced/search`):** under Settings, "Search" in the staff menu, on plans that run Robust. Owner and Admin can view and edit it. It sets the event kinds (1 to 30 kinds, each name 1 to 40 characters and unique, each tied to one of the viewer's event categories: Discussion, Sports, Live Music, Commercial, Nightlife/Entertainment, Games/Contests, Pageants, Education, Arts and Culture, Charity/Support Groups, Miscellaneous) and the number of upcoming events one person may have (1 to 100, default 10). Changing kinds never rewrites events already posted: an event keeps the kind name it was saved with, and if its kind was renamed or removed its edit form asks the poster to pick a kind. The nine default kinds are shown in the resident's language while their names are unchanged; a renamed or added kind shows exactly as typed. The page also has a status card: regions sending data, online regions that have never sent a copy (with a link to Region Servers on a Grid Asset Server plan, or a note to restart the region on other plans), sends refused since the launcher started (by reason, with the time of the last), the last send per region, and how many places, objects, classifieds and events are listed. Every change is written to the audit log.
- **To check on the test VM:** that Firestorm's web search tab opens `/search`, replaces `[QUERY]` with what was typed, and follows a `hop://` Teleport link. If it doesn't, objects can't be found from inside the viewer, and the owner must know before an object fee is offered.
