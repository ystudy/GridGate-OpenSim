using System.Globalization;
using GridGate.Launcher.Core.Grid;
using GridGate.Search.Wire;

namespace GridGate.Launcher.Core.Search;

/// <summary>A row of Robust's <c>classifieds</c> table.</summary>
public sealed record ClassifiedEntry(Guid Id, Guid CreatorId, int CreationDate, int ExpirationDate, int Category, string Name,
    string Description, Guid ParcelId, int ParentEstate, Guid SnapshotId, string SimName, string PosGlobal, string ParcelName,
    int Flags, int PriceForListing);

/// <summary>A listed place; <see cref="InfoId"/> is the id the viewer opens it with (the region's handle and a point in the parcel).</summary>
public sealed record PlaceHit(Guid ParcelId, Guid RegionId, string Name, bool ForSale, bool Auction, Guid InfoId);

/// <summary>
/// Land for sale; <see cref="X"/>, <see cref="Y"/>, <see cref="Z"/> is the landing point in region coordinates, and
/// <see cref="InfoId"/> the id the viewer opens it with.
/// </summary>
public sealed record LandHit(Guid ParcelId, Guid RegionId, string Name, bool ForSale, bool Auction, int SalePrice, int Area,
    float X, float Y, float Z, Guid InfoId);

public sealed record ClassifiedHit(Guid Id, string Name, int Flags, int CreationDate, int ExpirationDate, int PriceForListing);

/// <summary>An event in a search list; <see cref="Flags"/> is 0 General, 1 Mature, 2 Adult, and the global position is in metres on the grid.</summary>
public sealed record EventHit(uint Id, Guid PosterId, string Name, long StartUtc, int Flags, float GlobalX, float GlobalY, float GlobalZ);

/// <summary>An event's full details for its page in the viewer; <see cref="CategoryName"/> is the viewer category's English name.</summary>
public sealed record EventInfo(EventRow Row, string RegionName, int Flags, string CategoryName, float GlobalX, float GlobalY, float GlobalZ);

/// <summary>What a web search looks through.</summary>
public enum WebKind { Places, Land, Events, Classifieds, Objects }

/// <summary>
/// A row of the public web search. <see cref="X"/>, <see cref="Y"/>, <see cref="Z"/> are region coordinates for a teleport;
/// <see cref="Rating"/> is 0 General, 1 Moderate, 2 Adult. <see cref="StartUtc"/>, <see cref="Minutes"/> and
/// <see cref="KindName"/> (the event's stored kind) are set for events only; <see cref="SalePrice"/> for land and for objects
/// that have a price; <see cref="Area"/> for land. <see cref="Description"/> is the whole stored text.
/// </summary>
public sealed record WebHit(WebKind Kind, string Name, string Description, string RegionName, float X, float Y, float Z, int Rating,
    long? StartUtc, int? Minutes, string? KindName, int? SalePrice, int? Area);

/// <summary>How many rows of each kind are listed right now (online and public).</summary>
public sealed record SearchCounts(int Places, int Land, int Objects, int Classifieds, int Events);

/// <summary>A region as search sees it: on Robust's map now, and whether the index holds a copy of its feed.</summary>
public sealed record RegionSearchState(Guid Id, string Name, bool Online, bool HasCopy);

/// <summary>
/// Every region's places, land for sale and objects, and the grid's classifieds, held in memory for the viewer's search.
/// Writers build a new immutable snapshot under a lock and swap it in; queries read the current snapshot and never lock.
/// Text is folded once on write, so a query only folds its own text.
/// </summary>
public sealed class SearchIndex
{
    /// <summary>The most rows a query returns: a page of 100 and one more, so the viewer knows there's another page.</summary>
    public const int PageRows = 101;

    /// <summary>The furthest an event query's day may be from today, in grid days; the viewer only asks for days near today.</summary>
    public const int MaxEventDays = 366;

    private const uint AnyType = uint.MaxValue;

    private sealed record PlaceEntry(PlaceHit Hit, int Category, int Rating, string Name, string[] NameWords, string[] DescWords,
        string Description, float X, float Y, float Z);

    private sealed record LandEntry(LandHit Hit, int Rating, string Name, double PerMeter, string[] NameWords, string Description);

    private sealed record ObjectEntry(ObjectFeed Feed, Guid RegionId, int Rating, string Name, string[] NameWords, string[] DescWords);

    /// <summary>
    /// One region's copy: its places and land already cut to what search may list, and the objects that may be listed (on
    /// a parcel open to everyone). <see cref="Listable"/> is whether the region lets search list anything of it.
    /// </summary>
    private sealed record RegionData(PlaceEntry[] Places, LandEntry[] Land, ObjectEntry[] Objects, string Name, int Maturity, bool Listable);

    private sealed record ClassifiedData(ClassifiedEntry Entry, ClassifiedHit Hit, string Name, string[] NameWords, string[] DescWords);

    private sealed record EventEntry(EventHit Hit, EventInfo Info, int Rating, string Name, string[] NameWords, string[] DescWords);

    /// <summary>A region's name and map corner (in map squares) as Robust's map has them.</summary>
    private sealed record Corner(string Name, int X, int Y);

    private sealed record Snapshot(PlaceEntry[] Places, LandEntry[] Land, ObjectEntry[] Objects, ClassifiedData[] Classifieds,
        IReadOnlyDictionary<Guid, ClassifiedEntry> ClassifiedsById, EventEntry[] Events, IReadOnlyDictionary<uint, EventEntry> EventsById,
        IReadOnlyDictionary<Guid, string> RegionNames, IReadOnlyDictionary<(int X, int Y), string> Tiles);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, RegionData> _regions = [];
    private HashSet<Guid> _online = [];
    private Dictionary<Guid, Corner> _corners = [];
    private IReadOnlyList<EventRow> _eventRows = [];
    private IReadOnlyList<EventKind> _kinds = SearchSettings.DefaultKinds;
    private volatile Snapshot _snapshot = new([], [], [], [], new Dictionary<Guid, ClassifiedEntry>(), [], new Dictionary<uint, EventEntry>(),
        new Dictionary<Guid, string>(), new Dictionary<(int X, int Y), string>());

    /// <summary>A region's new copy replaces its old one completely.</summary>
    public void ReplaceRegion(Guid regionId, RegionFeed feed)
    {
        var data = Build(regionId, feed);
        lock (_gate)
        {
            _regions[regionId] = data;
            RebuildRegions();
        }
    }

    /// <summary>
    /// Adds a region's stored copy when the index holds none for it (the restore at start); a region that has already sent keeps
    /// its newer copy. Checked and set under the writer lock, so a send can't land in between. Returns whether it was added.
    /// </summary>
    public bool AddRegionIfAbsent(Guid regionId, RegionFeed feed)
    {
        var data = Build(regionId, feed);
        lock (_gate)
        {
            if (!_regions.TryAdd(regionId, data)) return false;
            RebuildRegions();
            return true;
        }
    }

    public void RemoveRegion(Guid regionId)
    {
        lock (_gate)
        {
            if (_regions.Remove(regionId)) RebuildRegions();
        }
    }

    /// <summary>The regions on Robust's map; the others stay stored but are hidden. Nothing is online until the first call.</summary>
    public void SetOnline(IReadOnlySet<Guid> online)
    {
        lock (_gate)
        {
            _online = [.. online];
            RebuildRegions();
        }
    }

    /// <summary>
    /// The same, and each region's name and map corner too (the corner places its events on the grid). A region that Robust's map
    /// no longer lists loses its corner.
    /// </summary>
    public void SetOnline(IReadOnlyCollection<GridRegion> online)
    {
        lock (_gate)
        {
            _online = [.. online.Select(r => r.Id)];
            _corners = online.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => new Corner(g.First().Name, g.First().X, g.First().Y));
            RebuildRegions();
        }
    }

    /// <summary>Whether the region is on Robust's map right now.</summary>
    public bool IsOnline(Guid regionId)
    {
        lock (_gate) return _online.Contains(regionId);
    }

    /// <summary>
    /// The events that have not ended and were not cancelled or taken down. <paramref name="kinds"/> gives each event's viewer
    /// category its name (the default kinds when null).
    /// </summary>
    public void ReplaceEvents(IReadOnlyList<EventRow> current, IReadOnlyList<EventKind>? kinds = null)
    {
        lock (_gate)
        {
            _eventRows = current;
            _kinds = kinds ?? SearchSettings.DefaultKinds;
            RebuildRegions();
        }
    }

    public void ReplaceClassifieds(IReadOnlyList<ClassifiedEntry> all)
    {
        var data = all
            .Select(c =>
            {
                var name = SearchText.Fold(c.Name);
                return new ClassifiedData(c,
                    new ClassifiedHit(c.Id, c.Name, c.Flags, c.CreationDate, c.ExpirationDate, c.PriceForListing),
                    name, SearchText.Words(name), SearchText.Words(SearchText.Fold(c.Description)));
            })
            .OrderByDescending(c => c.Entry.PriceForListing)
            .ThenByDescending(c => c.Entry.CreationDate)
            .ThenBy(c => c.Entry.Id)
            .ToArray();
        var byId = new Dictionary<Guid, ClassifiedEntry>();
        foreach (var c in data) byId[c.Entry.Id] = c.Entry;
        lock (_gate)
        {
            _snapshot = _snapshot with { Classifieds = data, ClassifiedsById = byId };
        }
    }

    /// <summary>Listed places matching <paramref name="text"/>, by rank then name. A category of 0 or less is any.</summary>
    public IReadOnlyList<PlaceHit> Places(string text, uint flags, int category, int start)
    {
        start = Math.Max(0, start);
        var need = start + PageRows;
        var (q, qWords) = Query(text);
        // Places are kept in name order, so ranking is filling one bucket per rank in that order.
        var buckets = new List<PlaceHit>[4];
        for (var i = 0; i < 4; i++) buckets[i] = [];
        foreach (var p in _snapshot.Places)
        {
            if (category > 0 && p.Category != category) continue;
            if (!DirFlags.Allows(flags, p.Rating)) continue;
            var rank = SearchText.Rank(q, qWords, p.Name, p.NameWords, p.DescWords);
            if (rank is not { } r || buckets[r].Count >= need) continue;
            buckets[r].Add(p.Hit);
        }
        return buckets.SelectMany(b => b).Skip(start).Take(PageRows).ToList();
    }

    /// <summary>Land for sale, within the price and area limits the flags ask for, ordered by the sort flags.</summary>
    public IReadOnlyList<LandHit> Land(uint flags, uint type, int price, int area, int start)
    {
        start = Math.Max(0, start);
        // Every parcel is on an estate; there are no auctions, so an auction-only search finds nothing.
        if (type != AnyType && (type & DirFlags.TypeAuction) != 0 && (type & (DirFlags.TypeMainland | DirFlags.TypeEstate)) == 0)
            return [];
        var byPrice = (flags & DirFlags.LimitByPrice) != 0;
        var byArea = (flags & DirFlags.LimitByArea) != 0;
        // Every match is collected and sorted on each query, unlike places: land for sale is a small part of a grid's parcels
        // (only those for sale to anyone), so this stays far inside the answer-time budget, and the sort order comes from the
        // viewer's flags, so no one order could be kept ready.
        var matches = new List<LandEntry>();
        foreach (var l in _snapshot.Land)
        {
            if (!DirFlags.Allows(flags, l.Rating)) continue;
            if (byPrice && l.Hit.SalePrice > price) continue;
            if (byArea && l.Hit.Area < area) continue;
            matches.Add(l);
        }
        var asc = (flags & DirFlags.SortAsc) != 0;
        Comparison<LandEntry> key =
            (flags & DirFlags.NameSort) != 0 ? (a, b) => 0
            : (flags & DirFlags.PricesSort) != 0 ? (a, b) => a.Hit.SalePrice.CompareTo(b.Hit.SalePrice)
            : (flags & DirFlags.AreaSort) != 0 ? (a, b) => a.Hit.Area.CompareTo(b.Hit.Area)
            : (flags & DirFlags.PerMeterSort) != 0 ? (a, b) => a.PerMeter.CompareTo(b.PerMeter)
            : (a, b) => 0;
        matches.Sort((a, b) =>
        {
            var c = key(a, b);
            if (c == 0) c = ByName(a.Name, a.Hit.Name, a.Hit.ParcelId, a.Hit.RegionId, b.Name, b.Hit.Name, b.Hit.ParcelId, b.Hit.RegionId);
            return asc ? c : -c;
        });
        return matches.Skip(start).Take(PageRows).Select(l => l.Hit).ToList();
    }

    /// <summary>Classifieds matching <paramref name="text"/>, highest price paid first, then newest. A category of 0 or less is any.</summary>
    public IReadOnlyList<ClassifiedHit> Classifieds(string text, uint flags, int category, int start)
    {
        start = Math.Max(0, start);
        var (q, qWords) = Query(text);
        var hits = new List<ClassifiedHit>();
        foreach (var c in _snapshot.Classifieds)
        {
            if (category > 0 && c.Entry.Category != category) continue;
            if (!DirFlags.AllowsClassified(flags, c.Entry.Flags)) continue;
            if (SearchText.Rank(q, qWords, c.Name, c.NameWords, c.DescWords) is null) continue;
            hits.Add(c.Hit);
            if (hits.Count >= start + PageRows) break;
        }
        return hits.Skip(start).ToList();
    }

    /// <summary>
    /// Events matching the viewer's <c>"day|category|words"</c> text, soonest first. The day is <c>u</c> (in progress or still to
    /// come) or a number of grid days from today, at most <see cref="MaxEventDays"/> either way; any other day finds nothing.
    /// A category of 0 is any; the words match title or description.
    /// </summary>
    public IReadOnlyList<EventHit> Events(string query, uint flags, long nowUnix, int start)
    {
        start = Math.Max(0, start);
        var parts = (query ?? "").Split('|', 3);
        long from = long.MinValue, to = long.MaxValue;
        var day = parts[0].Trim();
        if (int.TryParse(day, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset))
        {
            if (Math.Abs((long)offset) > MaxEventDays) return [];
            (from, to) = GridTime.Day(DateTimeOffset.FromUnixTimeSeconds(nowUnix), offset);
        }
        else if (!day.Equals("u", StringComparison.OrdinalIgnoreCase)) return [];
        var category = parts.Length > 1 && int.TryParse(parts[1], out var c) ? c : 0;
        var (q, qWords) = Query(parts.Length > 2 ? parts[2] : "");
        var hits = new List<EventHit>();
        foreach (var e in _snapshot.Events)
        {
            if (e.Info.Row.EndUtc <= nowUnix) continue;
            if (e.Hit.StartUtc >= to || e.Info.Row.EndUtc <= from) continue;
            if (category > 0 && e.Info.Row.Category != category) continue;
            if (!DirFlags.Allows(flags, e.Rating)) continue;
            if (SearchText.Rank(q, qWords, e.Name, e.NameWords, e.DescWords) is null) continue;
            hits.Add(e.Hit);
            if (hits.Count >= start + PageRows) break;
        }
        return hits.Skip(start).ToList();
    }

    /// <summary>One event's details, or null when it is not listed, has ended, or its region is offline.</summary>
    public EventInfo? Event(uint id, long nowUnix) =>
        _snapshot.EventsById.TryGetValue(id, out var e) && e.Info.Row.EndUtc > nowUnix ? e.Info : null;

    /// <summary>
    /// What the public web search shows for <paramref name="kind"/>: rows from <paramref name="start"/>, at most
    /// <paramref name="count"/>, none rated above <paramref name="maxRating"/> (0 General, 1 Moderate, 2 Adult). Places and
    /// objects go by rank then name, land by rank then name too (the viewer's default order when there is no text), classifieds
    /// and events in their usual order. <paramref name="nowUnix"/> matters to events only: those in progress or still to come.
    /// </summary>
    public IReadOnlyList<WebHit> Web(WebKind kind, string text, int maxRating, long nowUnix, int start, int count)
    {
        start = Math.Max(0, start);
        if (count <= 0) return [];
        var need = start + count;
        var snap = _snapshot;
        var (q, qWords) = Query(text);
        string RegionName(Guid id) => snap.RegionNames.GetValueOrDefault(id, "");
        switch (kind)
        {
            case WebKind.Places:
                return Ranked(snap.Places.Where(p => p.Rating <= maxRating), p => SearchText.Rank(q, qWords, p.Name, p.NameWords, p.DescWords), need)
                    .Skip(start).Take(count)
                    .Select(p => new WebHit(WebKind.Places, p.Hit.Name, p.Description, RegionName(p.Hit.RegionId), p.X, p.Y, p.Z, p.Rating,
                        null, null, null, null, null))
                    .ToList();
            case WebKind.Objects:
                return Ranked(snap.Objects.Where(o => o.Rating <= maxRating), o => SearchText.Rank(q, qWords, o.Name, o.NameWords, o.DescWords), need)
                    .Skip(start).Take(count)
                    .Select(o => new WebHit(WebKind.Objects, o.Feed.Name, o.Feed.Description, RegionName(o.RegionId), o.Feed.X, o.Feed.Y, o.Feed.Z,
                        o.Rating, null, null, null, o.Feed.SalePrice > 0 ? o.Feed.SalePrice : null, null))
                    .ToList();
            case WebKind.Land:
                var matches = new List<(LandEntry Land, int Rank)>();
                foreach (var l in snap.Land)
                {
                    if (l.Rating > maxRating) continue;
                    if (SearchText.Rank(q, qWords, l.Name, l.NameWords, []) is { } r) matches.Add((l, r));
                }
                matches.Sort((a, b) =>
                {
                    var c = a.Rank.CompareTo(b.Rank);
                    return c != 0 ? c : ByName(a.Land.Name, a.Land.Hit.Name, a.Land.Hit.ParcelId, a.Land.Hit.RegionId,
                        b.Land.Name, b.Land.Hit.Name, b.Land.Hit.ParcelId, b.Land.Hit.RegionId);
                });
                return matches.Skip(start).Take(count)
                    .Select(m => new WebHit(WebKind.Land, m.Land.Hit.Name, m.Land.Description, RegionName(m.Land.Hit.RegionId),
                        m.Land.Hit.X, m.Land.Hit.Y, m.Land.Hit.Z, m.Land.Rating, null, null, null, m.Land.Hit.SalePrice, m.Land.Hit.Area))
                    .ToList();
            case WebKind.Events:
                var events = new List<WebHit>();
                foreach (var e in snap.Events)
                {
                    if (e.Info.Row.EndUtc <= nowUnix || e.Rating > maxRating) continue;
                    if (SearchText.Rank(q, qWords, e.Name, e.NameWords, e.DescWords) is null) continue;
                    var row = e.Info.Row;
                    events.Add(new WebHit(WebKind.Events, row.Title, row.Description, e.Info.RegionName, row.X, row.Y, row.Z, e.Rating,
                        row.StartUtc, row.Minutes, row.Kind, null, null));
                    if (events.Count >= need) break;
                }
                return events.Skip(start).ToList();
            case WebKind.Classifieds:
                var ads = new List<WebHit>();
                foreach (var c in snap.Classifieds)
                {
                    var rating = (c.Entry.Flags & DirFlags.ClassifiedMatureFlag) != 0 ? 1 : 0;
                    if (rating > maxRating) continue;
                    if (SearchText.Rank(q, qWords, c.Name, c.NameWords, c.DescWords) is null) continue;
                    ads.Add(ClassifiedRow(c.Entry, rating, snap.Tiles));
                    if (ads.Count >= need) break;
                }
                return ads.Skip(start).ToList();
            default:
                return [];
        }
    }

    /// <summary>How many rows of each kind are listed right now; events are those that have not ended (at <paramref name="nowUnix"/>, the clock when null).</summary>
    public SearchCounts Counts(long? nowUnix = null)
    {
        var snap = _snapshot;
        var now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new SearchCounts(snap.Places.Length, snap.Land.Length, snap.Objects.Length, snap.Classifieds.Length,
            snap.Events.Count(e => e.Info.Row.EndUtc > now));
    }

    /// <summary>Every region that is on Robust's map now or has a stored copy, by name.</summary>
    public IReadOnlyList<RegionSearchState> Regions()
    {
        lock (_gate)
        {
            return _online.Concat(_regions.Keys).Distinct()
                .Select(id => new RegionSearchState(id,
                    _corners.TryGetValue(id, out var c) ? c.Name : _regions.TryGetValue(id, out var d) ? d.Name : id.ToString(),
                    _online.Contains(id), _regions.ContainsKey(id)))
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id)
                .ToList();
        }
    }

    public ClassifiedEntry? Classified(Guid id) => _snapshot.ClassifiedsById.GetValueOrDefault(id);

    private static (string Folded, string[] Words) Query(string? text)
    {
        var q = SearchText.Fold(text ?? "");
        return (q, SearchText.Words(q));
    }

    /// <summary>Rows that match, in the given (name) order, grouped by rank best first; stops collecting a rank at <paramref name="need"/> rows.</summary>
    private static List<T> Ranked<T>(IEnumerable<T> inNameOrder, Func<T, int?> rank, int need)
    {
        var buckets = new List<T>[4];
        for (var i = 0; i < 4; i++) buckets[i] = [];
        foreach (var row in inNameOrder)
        {
            if (rank(row) is not { } r || buckets[r].Count >= need) continue;
            buckets[r].Add(row);
        }
        return buckets.SelectMany(b => b).ToList();
    }

    /// <summary>
    /// A classified as a web row: <c>PosGlobal</c> is "&lt;x, y, z&gt;" in metres on the grid, so the region is the map square
    /// it lies in (the classified's own sim name when no online region has that corner) and x, y are the offsets in it.
    /// </summary>
    private static WebHit ClassifiedRow(ClassifiedEntry c, int rating, IReadOnlyDictionary<(int X, int Y), string> tiles)
    {
        double gx = 0, gy = 0, gz = 0;
        var parts = c.PosGlobal.Trim().Trim('<', '>').Split(',');
        if (parts.Length == 3
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var px)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var py)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var pz))
            (gx, gy, gz) = (px, py, pz);
        var tile = ((int)Math.Floor(gx / 256), (int)Math.Floor(gy / 256));
        var region = tiles.TryGetValue(tile, out var name) ? name : c.SimName;
        return new WebHit(WebKind.Classifieds, c.Name, c.Description, region, (float)(gx - tile.Item1 * 256.0), (float)(gy - tile.Item2 * 256.0),
            (float)gz, rating, null, null, null, null, null);
    }

    private static int ByName(string foldedA, string nameA, Guid idA, Guid regionA, string foldedB, string nameB, Guid idB, Guid regionB)
    {
        var c = string.CompareOrdinal(foldedA, foldedB);
        if (c == 0) c = string.CompareOrdinal(nameA, nameB);
        if (c == 0) c = idA.CompareTo(idB);
        // Two regions loaded from one OAR share parcel IDs.
        return c != 0 ? c : regionA.CompareTo(regionB);
    }

    private static RegionData Build(Guid regionId, RegionFeed feed)
    {
        var listable = !feed.BlockSearch && feed.PublicAccess;
        var places = new List<PlaceEntry>();
        var land = new List<LandEntry>();
        var objects = new List<ObjectEntry>();
        if (listable)
        {
            foreach (var p in feed.Parcels)
            {
                var name = SearchText.Fold(p.Name);
                var rating = DirFlags.RatingOf(feed.Maturity, p.Category, p.Flags);
                var forSale = (p.Flags & DirFlags.ForSaleParcel) != 0;
                if ((p.Flags & DirFlags.ShowInSearch) != 0 && !p.AccessLimited)
                    places.Add(new PlaceEntry(new PlaceHit(p.ParcelId, regionId, p.Name, forSale, false, p.InfoId), p.Category, rating,
                        name, SearchText.Words(name), SearchText.Words(SearchText.Fold(p.Description)),
                        p.Description, p.LandingX, p.LandingY, p.LandingZ));
                // Land for sale needs no "Show in search", as in Second Life, but must still be open to everyone.
                if (forSale && p.AuthBuyerId == Guid.Empty && !p.AccessLimited)
                    land.Add(new LandEntry(
                        new LandHit(p.ParcelId, regionId, p.Name, true, false, p.SalePrice, p.Area, p.LandingX, p.LandingY, p.LandingZ, p.InfoId),
                        rating, name, p.Area > 0 ? (double)p.SalePrice / p.Area : double.MaxValue, SearchText.Words(name), p.Description));
            }
            // An object is as public as its parcel; one on a parcel the feed doesn't list takes the region's maturity.
            var parcels = new Dictionary<Guid, ParcelFeed>();
            foreach (var p in feed.Parcels) parcels.TryAdd(p.ParcelId, p);
            foreach (var o in feed.Objects)
            {
                var parcel = parcels.GetValueOrDefault(o.ParcelId);
                if (parcel is { AccessLimited: true }) continue;
                var rating = parcel is null ? Math.Clamp(feed.Maturity, 0, 2) : DirFlags.RatingOf(feed.Maturity, parcel.Category, parcel.Flags);
                var name = SearchText.Fold(o.Name);
                objects.Add(new ObjectEntry(o, regionId, rating, name, SearchText.Words(name), SearchText.Words(SearchText.Fold(o.Description))));
            }
        }
        return new RegionData([.. places], [.. land], [.. objects], feed.Name, feed.Maturity, listable);
    }

    /// <summary>Called under the lock: the online regions' places (in name order) and land go into a new snapshot.</summary>
    private void RebuildRegions()
    {
        var places = new List<PlaceEntry>();
        var land = new List<LandEntry>();
        var objects = new List<ObjectEntry>();
        var names = new Dictionary<Guid, string>();
        foreach (var (id, data) in _regions)
        {
            if (!_online.Contains(id)) continue;
            places.AddRange(data.Places);
            land.AddRange(data.Land);
            objects.AddRange(data.Objects);
            names[id] = _corners.TryGetValue(id, out var corner) ? corner.Name : data.Name;
        }
        var tiles = new Dictionary<(int X, int Y), string>();
        foreach (var (id, corner) in _corners)
            if (_online.Contains(id)) tiles.TryAdd((corner.X, corner.Y), corner.Name);
        objects.Sort((a, b) => ByName(a.Name, a.Feed.Name, a.Feed.ObjectId, a.RegionId, b.Name, b.Feed.Name, b.Feed.ObjectId, b.RegionId));
        places.Sort((a, b) => ByName(a.Name, a.Hit.Name, a.Hit.ParcelId, a.Hit.RegionId, b.Name, b.Hit.Name, b.Hit.ParcelId, b.Hit.RegionId));
        var (events, eventsById) = BuildEvents();
        _snapshot = _snapshot with
        {
            Places = [.. places], Land = [.. land], Objects = [.. objects], Events = events, EventsById = eventsById,
            RegionNames = names, Tiles = tiles,
        };
    }

    /// <summary>Called under the lock: the listed events of online regions that have a stored copy and let search list them, in list order.</summary>
    private (EventEntry[], Dictionary<uint, EventEntry>) BuildEvents()
    {
        var list = new List<EventEntry>();
        foreach (var e in _eventRows.OrderBy(e => e.StartUtc).ThenBy(e => e.PostedAt).ThenBy(e => e.Id))
        {
            if (!e.Listed || !_online.Contains(e.RegionId) || !_regions.TryGetValue(e.RegionId, out var region) || !region.Listable) continue;
            var corner = _corners.GetValueOrDefault(e.RegionId);
            var rating = Math.Min(2, Math.Max(0, region.Maturity));
            var gx = (corner?.X ?? 0) * 256f + e.X;
            var gy = (corner?.Y ?? 0) * 256f + e.Y;
            var categoryName = _kinds.FirstOrDefault(k => k.Category == e.Category)?.CategoryName ?? "Miscellaneous";
            var name = SearchText.Fold(e.Title);
            list.Add(new EventEntry(new EventHit(e.Id, e.PosterId, e.Title, e.StartUtc, rating, gx, gy, e.Z),
                new EventInfo(e, corner?.Name ?? region.Name, rating, categoryName, gx, gy, e.Z), rating,
                name, SearchText.Words(name), SearchText.Words(SearchText.Fold(e.Description))));
        }
        var byId = new Dictionary<uint, EventEntry>();
        foreach (var e in list) byId[e.Info.Row.Id] = e;
        return ([.. list], byId);
    }
}
