# In-viewer search: design

Date: 2026-12-06. Status: design. The owner chose approach D and left the remaining calls to Claude; marked *(my call)* where made.

Background on what exists today: `docs/opensim-search-notes.md`. In short, only People and Groups work in the viewer's Search
window on a GridGate grid. The region side of the other tabs (OpenSimSearch, `addon-modules/OpenSimSearch`) is built, but
nothing answers its calls.

## 1. Why

Residents need to find places, land for sale, classifieds and events on their own grid, from the viewer's Search window, the
way they do in SL. Grid owners also want a way to earn a little for the grid by charging for advertising: listing an object
or a place in search, and bidding for a higher spot in the events list.

The owner's first requirement is **speed**: search must answer at once, and it must never slow down a region.

## 2. Goals

1. The viewer's **Places**, **Land sales**, **Classifieds** and **Events** tabs work, with results from **every region on the
   grid**, including regions on Region Servers.
2. **Objects** with "Show in search" ticked can be found too (see §9 for where they show).
3. Answers take **under 10 ms** inside the service, and **under 300 ms** from Enter to results in the viewer.
4. Regions do **nothing extra while they start**, and nothing in reaction to things happening on them. They send their search
   data on a slow timer, only when it changed.
5. Residents can **post events** on the website. Events are ordered by start time, and within the same hour by bid (bids come in the second release, §8.3).
6. The owner can set **fees** for listing objects and places (per week and per month), a minimum bid for events, and the
   existing classified fee. All of it sits on one admin **Search settings** page. This comes in a second release (§8.3).
7. With money off, everything is free and there is no bidding.

## 3. Not in this version

- **Popular places** and any traffic counting. OpenSim's parcel traffic ("dwell") is always 0 today; counting it is later
  work.
- Changes to **People** and **Groups** search: BasicSearchModule keeps answering them as today.
- Automatic repeating events (a "copy forward" button is in; see §7).
- Search for **non-GridGate regions** that join a grid (stock OpenSim). If wanted later, a DataSnapshot reader could be added
  just for them.
- **Connected Server** (regions on OSGrid and similar): it keeps using that grid's own search, as today. Nothing changes
  there.

## 4. Must not happen (anti-goals)

- A region **starts slower**, or **stutters**, because of search.
- The viewer's Search window **hangs** because the search service is slow or down.
- A resident is **charged without seeing the price** first and agreeing to it.
- Something that isn't public shows up: a parcel without "Show in search", a parcel or region closed to the public, or an
  Adult place shown to someone whose maturity setting doesn't allow it.
- A region can **list places for regions it doesn't run**.

## 5. Approaches considered

How parcel data gets from every region, on every computer, to the search service:

- **A. Regions send on change.** A region module sends all its parcels at start-up, then each parcel as it's edited. This is
  the freshest, but it does work at start-up and reacts to activity on the region. **Rejected by the owner** for that reason.
- **B. Each Region Server's launcher reads its own `land` table and sends it on.** No OpenSim code, but launchers would have
  to trust each other (new), changes arrive up to a minute late, and regions not run by a GridGate launcher would never show.
  Not chosen.
- **C. OpenSim's DataSnapshot.** Each region publishes an XML snapshot every few minutes, and the service fetches and parses
  it. Works with stock OpenSim, but it isn't purely timed: it hooks parcel edits, divides, joins and buys, rebuilds early
  after enough changes, and announces itself at start-up. Its object part loops over **every** object in the region on each
  snapshot to find the ones marked "Show in search". The service would also have to reach into every region. Not chosen.
- **D. Timed send, parcels and flagged objects only.** **Chosen by the owner.** See §6.

Search answers come from an **in-memory index** in the launcher, not from database queries. A grid has at most tens of
thousands of parcels, which is a few MB, so a lookup takes well under a millisecond. MariaDB FULLTEXT was set aside: it
skips short words like "art" or "pub" unless the server's token size is changed, and every search would cost a database
round trip.

## 6. How it fits together

```
 Region program (any computer)                    Launcher on the Robust computer
 ┌───────────────────────────┐   every ~10 min,   ┌────────────────────────────────────┐
 │ GridGateSearchFeed module │ ─ only if changed ▶│ Search service                     │
 │  - parcels of each region │   (region key)     │  - in-memory index                 │
 │  - flagged objects list   │                    │  - stored copy in its own tables   │
 └───────────────────────────┘                    │  - events, listings, bids          │
 ┌───────────────────────────┐   XML-RPC dir_*    │  - reads classifieds from Robust   │
 │ OpenSimSearch (2 s limit) │ ──────────────────▶│                                    │
 └───────────────────────────┘                    └────────────────────────────────────┘
        ▲ viewer Search window                       ▲ website: events, My search listings,
                                                       Search settings, /search page
```

### 6.1 Where the service runs

In the launcher, on the computer that runs Robust: plans **Local**, **Simple Public** and **Grid Asset Server**. A **Region
Server** runs no service; its regions send to its Grid Asset Server. A **Connected Server** is left as it is (§3).

The launcher writes `[Search] SearchURL` for every region to point at the service. `[DataSnapshot] index_sims` is turned
off on GridGate's own grids, so regions stop making snapshots nobody reads.

### 6.2 The region module: GridGateSearchFeed

A new region module in GridGate's OpenSim, one per region program, covering each region in it.

- **Timer:** it wakes every 10 minutes, with a random offset per region so a program's regions don't all send at once. The
  first send is about 10 minutes after the region is up. Nothing happens during start-up.
- **What it sends, per region:**
  - region ID, name and maturity, and whether the estate blocks search (`block_show_in_search`) or is closed to the public;
  - each parcel: ID, name, description, flags (including "Show in search"), category, area, sale price and whether it's for
    sale, owner and group, landing point, snapshot picture ID, and whether access is limited (access list or group only);
  - each object with "Show in search" ticked: ID, name, description, owner, parcel, position, and for-sale price if any.
- **Flagged objects without a full loop:** the module keeps a list of flagged objects. It is filled while the region loads
  its objects (a pass the region already makes) and kept current when an owner ticks or unticks "Show in search", or an
  object is deleted or leaves the region. Building it must not add a pass over every object. **Left to the builder:** which
  OpenSim hooks to use. The constraint is that the region never walks all its objects for search.
- **Only if changed:** the module keeps a checksum of what it last sent. If nothing changed, it sends nothing.
- **Service lost track:** if the service answers "unknown region, send everything" (for example after its tables were
  cleared), the module sends a full copy on its next wake, not at once.
- **Region stops:** it sends nothing. The service learns that a region is offline from Robust's grid map (§6.4).
- **Failures:** a failed send is retried on the next wake. A send never blocks the region's own threads: it runs on a
  background task with a short timeout.

### 6.3 Trust

The service accepts data for a region only from the program that runs it:

- **Regions on the Robust computer:** each region program presents its **program key**, as it does with the money service.
- **Region Servers:** they present the key they got from **pairing**, as with money. A paired server's regions are the ones
  Robust lists from that server's address and ports, and they are pinned the same way money pins them.
- **Waiting and moved regions** *(my call)*: search accepts a paired server's **new** regions at once, even while money
  still has them waiting for the owner's confirmation. Search data is public, and the owner already trusted the server by
  pairing it. A region **moved** to another server is different: search keeps taking it only from the server it is pinned
  to, until the owner approves the move, the same as money. So a server can never take over another server's listings.
- A key may only send for the regions its grant covers. Anything else is refused and counted on the Search settings page.

**Search must work with money off.** Today program keys are made when the money service runs on this computer, and pairing
lives on the Money page. **Left to the builder:** make program keys exist whenever the search service runs, and make pairing
usable for search with money off, for example by naming it "Region Servers" rather than money. One pairing serves both. An
unpaired Region Server's regions are simply not in search, and the Search settings page says so and links to pairing.

### 6.4 The search service

- **In-memory index**, rebuilt at launcher start from the service's own tables, then updated as regions send. Queries never
  touch the database.
- **Stored copy:** what regions send is also written to the service's own tables in the launcher's database, so a launcher
  restart doesn't empty search until every region's next send.
- **Online check:** every minute the service reads Robust's grid map. Places, land and objects on regions that aren't
  running are hidden, not deleted. They come back when the region does. A region gone from the map for **30 days** is
  dropped.
- **Classifieds** are read from Robust's `classifieds` table every minute. They are stored centrally already, so nothing has
  to send them. Expired classifieds (`expirationdate`) are left out.
- **Events and paid listings** live in the service's own tables (§7, §8).
- **Matching:** case- and accent-insensitive. Order: exact name, name starts with the words typed, whole word in the name,
  word in the description. Short words (2–3 letters) work.
- **What counts as public:** a parcel or object is listed only if its "Show in search" box is ticked, the region's estate
  doesn't block search, the estate is open to the public, and the parcel isn't limited to an access list or a group. It must
  also be paid up if a fee applies (§8). The viewer's maturity flags (General / Moderate / Adult) are always applied.
- **Answers to the viewer:** `dir_places_query`, `dir_land_query`, `dir_events_query`, `dir_classified_query`,
  `event_info_query`, `classifieds_info_query`, with the viewer's paging (`query_start`, 100 rows). Results are paged from
  the index; a full result list is never built. `dir_popular_query` answers with an empty list (§3).
- **Map markers:** OpenSimSearch's land-for-sale and event markers on the world map use the same answers. They come along at
  no extra cost.
- **Timeout:** OpenSimSearch waits 30 s today (`Req.Send(m_SearchServer, 30000)` in `OpenSearch.cs`). It changes to 2 s, so
  a slow or down service makes an empty result, not a hung Search window. This is the only change to OpenSimSearch; it
  applies on Connected Servers too, which is harmless.
- **Who may call** *(my call)*: the `dir_*` answers hold the same public data as the `/search` page, so reading needs no key.
  OpenSimSearch stays as it is apart from the timeout, and visitors on an unpaired Region Server's regions get normal
  results. Reads are rate limited per calling address. Only **sending** data (§6.2) needs a key.

## 7. Events

### 7.1 Who posts

Any resident of the grid, signed in on the website with their avatar account. Hypergrid visitors have no account here and
can't post. They can still see events in search.

### 7.2 What an event has

- **Title** and **description**, run through the existing resident-text scan.
- **Kind**, from a list the owner keeps on the Search settings page. It starts with: Community, Club, Fair, Sale, RPG,
  Meeting, Open House, Class, Other. Each kind maps to the closest of the viewer's fixed event categories (for example Club →
  Nightlife/Entertainment, Class → Education, Sale → Commercial), so the viewer's category filter still works.
- **Date, start time and length.** The length is at most **7 days**. Times are entered and shown in **grid time** (SL time,
  US Pacific, as in SL), with the poster's own local time shown next to them on the website.
- **Where:** a parcel the poster owns, or group land where the poster's role in that group has the land power to change the
  parcel's name, description and search settings, as in SL (usually owners and officers). Plain members of the group can't
  post there, so a big open group's land can't be flooded. The event's teleport point is that parcel's landing point.
  **Left to the builder:** reading the poster's group roles from Robust's groups service when the form lists their
  parcels (the stored parcel data from §6.2 has owner and group).
- **Maturity:** taken from the region, so a Moderate or Adult event never shows to people who filter those out.

### 7.3 Order and bidding

Bidding comes in the second release (§8.3). Until then, events in the same hour go by posting time.


- The list is ordered by **start time**. Within the **same hour**, the highest bid comes first; equal bids go by who posted
  first. Example: two Club events at 5 pm, A bids 100 and C bids 300, so C shows first and A second. A 6 pm event comes
  after both, whatever its bid.
- The **minimum bid** is the event base price on the Search settings page. It can be 0.
- The bid is **paid when the event is posted**. The poster can **raise** it later by paying the difference. There are no
  refunds if an event is cancelled, and the form says so before paying.
- With money off there is no bidding: events in the same hour go by posting time.

### 7.4 Lifetime and limits

- An event is listed until it **ends**, then removed from search automatically. The poster's own list keeps it for 30 days,
  so it can be copied forward.
- **Copy forward:** one click makes a new event with the same details a week later. The poster checks it and pays any bid
  again.
- At most **10 upcoming events per person** by default, set on the Search settings page.
- The poster can edit or cancel their event. Staff can take any event down, through the existing takedown flow, which is
  written to the audit log.

> **Note (plan 3):** two decisions made while planning events replace wording above. There is no "resident-text scan" at run time, so
> events get their own text check (title 3 to 60 characters, description up to 1000, no control characters). And the "takedown flow"
> is built around inventory items, so events get a lighter staff action: Owner or Admin takes an event down on `/people/events` with a
> reason, and the audit log gets `takedown-event`. Linking it to a takedown case later would be additive.

## 8. Fees and paid listings

### 8.1 What can cost money

| Listing | Price set as | Default |
|---|---|---|
| Objects ("Show in search") | per week and per month | 0 |
| Places (parcel "Show in search") | per week and per month | 0 |
| Events | minimum bid, plus the poster's own bid | 0 |
| Classifieds | the existing classified fee, as the minimum | as on the Money page today |
| Land for sale | always free | — |

- **Week and month prices are set separately**, so a month can be cheaper than four weeks. An empty box means that length
  isn't offered (for example monthly only). If both are empty or 0, that kind of listing is free.
- **A month is 30 days.**
- **Classifieds** keep SL's model, which the viewer already has: the poster chooses how much to pay, the fee setting is the
  minimum, and a higher payment ranks the classified higher in results. The region already charges this fee today.

### 8.2 Paying for a listing

- Ticking "Show in search" in the viewer never charges anything; the viewer shows no price there.
- When a fee applies, a ticked object or parcel is **not listed until its owner pays** on the website page **My search
  listings**. That page lists everything they have ticked, with its state (listed until …, not paid, region offline) and a
  Pay button with the week or month choice and the price.
- **Renewing early** adds the time to the end of the current listing.
- **No automatic renewal.** The page shows a renewal button from 3 days before the end. Nothing is taken from the wallet
  without the resident pressing Pay.
- **No refunds** for unticking or deleting early. The page says so before paying.
- A listing is tied to the object or parcel ID. A copy of an object is a new listing; a parcel that is split or joined keeps
  its listing only if its ID survives.
- **Free for staff:** the owner and staff (level 200 and up) can list without paying, for the grid's own welcome areas and
  info hubs.
- **When the owner turns a fee on** where it was 0, things already listed stay listed for 30 days, then need paying. *(My
  call; the owner may change it.)*
- All fees go to the grid's **Fees** account in the ledger, like upload and classified fees.

### 8.3 Two releases (owner's choice)

Charging for listings and bids is a **money change**, so it ships separately:

1. **First release: search, all free.** Places, land sales, classifieds, objects, events and the `/search` page. Every
   ticked object and parcel is listed, events are ordered by start time then posting time, and the Search settings page has
   no fee or bid fields. None of §8.1's prices, §8.2's paid listings, §7.3's bids, the staff exemption or the grace period
   is built. The classified fee keeps working as it does today.
2. **Second release: paid listings and bids.** Everything else in §8 and §7.3, together, so all the new money code gets
   **one safety check and the owner's approval** before it ships, like every money change. The first release's tables
   should leave room for it (a listing's paid-until date, an event's bid) without needing a later rewrite.

With money Off, fee fields are greyed out with a note saying money is off. Play coins and Gloebit follow the grid's money
mode as all other fees do; nothing here is tied to real coins.

## 9. Where objects show, and the /search page

OpenSimSearch has no viewer query for objects: its general find call (`DirFindQuery`) only forwards event searches. Objects
can't appear in the viewer's own Search tabs.

**Maturity on the web page:** people who aren't signed in see **General** listings only. Signed-in residents see what
their account's maturity preference allows. **Left to the builder:** where OpenSim keeps that preference for an account,
and whether the viewer's web search tab passes the viewer's maturity setting in the address. If it passes nothing, the tab
counts as not signed in (General only), and Moderate and Adult listings are still found in the viewer's own Search tabs.

They show on a **`/search` web page** on the grid's public website, in the same style as the other public pages. It searches
places, land for sale, events, classifieds and objects from the same index, with teleport links. Robust's `[LoginService]
SearchURL` points the viewer's **web search tab** at it, so residents can find objects in-world.

**To check on the test VM before charging for objects is approved:** that Firestorm (and the SL-style viewers GridGate
supports) show the web search tab on an OpenSim grid and open its teleport links. If they don't, the owner is told before
the object fee is offered, because people would be paying for a listing they can't see in-world.

**Decided while building (plan 4):**
- The viewer's web search address is `[LoginService] SearchURL = http://<grid address>:<web port>/search?q=[QUERY]`. OpenSim adds
  no parameters. A `q` that is only a bracketed placeholder (`[QUERY]`, or any capital letters or underscores in brackets)
  counts as empty, so a viewer that doesn't substitute still opens a working page. The viewer's own browser has its own
  sign-in, so it usually counts as signed out (General only). Whether Firestorm substitutes `[QUERY]` on an OpenSim grid is
  still the VM check above.
- Events on a region that blocks search, or that is closed to the public, are hidden in search and on `/search`, like that
  region's places (section 4). The poster still sees them on their own list.

## 10. Search settings page

An admin page, `/search/settings`, in the staff menu. It shows:

- from the second release: the fees and bid minimum (§8), editable by the **owner only**, since they are money; changes are
  written to the audit log;
- the event kinds list and their viewer category, the per-person event limit, editable by admins;
- a status card: regions sending data, regions not paired (with a link to pairing), refused sends, last send per region,
  number of places, objects, classifieds and events listed.

**Decided while building (plan 4):** the page is `/advanced/search`, not `/search/settings`, because `/search` is now a public
page and every other staff settings page is under `/advanced`. "Regions not paired" is shown as online regions that have never
sent a copy (whether a region is paired is known only on its own Region Server), with a link to Region Servers on a Grid Asset
Server plan or a note that the region needs restarting on other plans. "Refused sends" are counted since the launcher started,
by reason (wrong key, region not covered, invalid copy, too large), with the time of the last one.

## 11. Speed targets, to measure

- Service answer: under 10 ms at the 99th percentile with 50,000 parcels and 50,000 flagged objects in the index.
- Viewer, Enter to results: under 300 ms on the LAN.
- Region: no measurable change in start-up time on the region start benchmark (`/root/bench` on the test VM). A wake with
  nothing changed costs a checksum and no network call.

## 12. Left to the builder

- Which OpenSim hooks keep the flagged-object list current (§6.2).
- The wire format of the region module's send (JSON over HTTP is fine), and the service's table layout.
- How program keys and pairing work with money off (§6.3).
- How "closed to the public" is read for an estate.
- The website pages' exact layout, following the public website's existing style.
