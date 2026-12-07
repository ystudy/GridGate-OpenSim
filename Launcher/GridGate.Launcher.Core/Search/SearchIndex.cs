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

    private sealed record PlaceEntry(PlaceHit Hit, int Category, int Rating, string Name, string[] NameWords, string[] DescWords);

    private sealed record LandEntry(LandHit Hit, int Rating, string Name, double PerMeter);

    private sealed record ObjectEntry(ObjectFeed Feed, string Name, string[] NameWords, string[] DescWords);

    /// <summary>One region's copy: its places and land already cut to what search may list, and all its objects.</summary>
    private sealed record RegionData(PlaceEntry[] Places, LandEntry[] Land, ObjectEntry[] Objects, string Name, int Maturity);

    private sealed record ClassifiedData(ClassifiedEntry Entry, ClassifiedHit Hit, string Name, string[] NameWords, string[] DescWords);

    private sealed record EventEntry(EventHit Hit, EventInfo Info, int Rating, string Name, string[] NameWords, string[] DescWords);

    /// <summary>A region's name and map corner (in map squares) as Robust's map has them.</summary>
    private sealed record Corner(string Name, int X, int Y);

    private sealed record Snapshot(PlaceEntry[] Places, LandEntry[] Land, ClassifiedData[] Classifieds,
        IReadOnlyDictionary<Guid, ClassifiedEntry> ClassifiedsById, EventEntry[] Events, IReadOnlyDictionary<uint, EventEntry> EventsById);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, RegionData> _regions = [];
    private HashSet<Guid> _online = [];
    private Dictionary<Guid, Corner> _corners = [];
    private IReadOnlyList<EventRow> _eventRows = [];
    private IReadOnlyList<EventKind> _kinds = SearchSettings.DefaultKinds;
    private volatile Snapshot _snapshot = new([], [], [], new Dictionary<Guid, ClassifiedEntry>(), [], new Dictionary<uint, EventEntry>());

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

    public ClassifiedEntry? Classified(Guid id) => _snapshot.ClassifiedsById.GetValueOrDefault(id);

    private static (string Folded, string[] Words) Query(string? text)
    {
        var q = SearchText.Fold(text ?? "");
        return (q, SearchText.Words(q));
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
        if (listable)
        {
            foreach (var p in feed.Parcels)
            {
                var name = SearchText.Fold(p.Name);
                var rating = DirFlags.RatingOf(feed.Maturity, p.Category, p.Flags);
                var forSale = (p.Flags & DirFlags.ForSaleParcel) != 0;
                if ((p.Flags & DirFlags.ShowInSearch) != 0 && !p.AccessLimited)
                    places.Add(new PlaceEntry(new PlaceHit(p.ParcelId, regionId, p.Name, forSale, false, p.InfoId), p.Category, rating,
                        name, SearchText.Words(name), SearchText.Words(SearchText.Fold(p.Description))));
                // Land for sale needs no "Show in search", as in Second Life, but must still be open to everyone.
                if (forSale && p.AuthBuyerId == Guid.Empty && !p.AccessLimited)
                    land.Add(new LandEntry(
                        new LandHit(p.ParcelId, regionId, p.Name, true, false, p.SalePrice, p.Area, p.LandingX, p.LandingY, p.LandingZ, p.InfoId),
                        rating, name, p.Area > 0 ? (double)p.SalePrice / p.Area : double.MaxValue));
            }
        }
        var objects = feed.Objects
            .Select(o =>
            {
                var name = SearchText.Fold(o.Name);
                return new ObjectEntry(o, name, SearchText.Words(name), SearchText.Words(SearchText.Fold(o.Description)));
            })
            .ToArray();
        return new RegionData([.. places], [.. land], objects, feed.Name, feed.Maturity);
    }

    /// <summary>Called under the lock: the online regions' places (in name order) and land go into a new snapshot.</summary>
    private void RebuildRegions()
    {
        var places = new List<PlaceEntry>();
        var land = new List<LandEntry>();
        foreach (var (id, data) in _regions)
        {
            if (!_online.Contains(id)) continue;
            places.AddRange(data.Places);
            land.AddRange(data.Land);
        }
        places.Sort((a, b) => ByName(a.Name, a.Hit.Name, a.Hit.ParcelId, a.Hit.RegionId, b.Name, b.Hit.Name, b.Hit.ParcelId, b.Hit.RegionId));
        var (events, eventsById) = BuildEvents();
        _snapshot = _snapshot with { Places = [.. places], Land = [.. land], Events = events, EventsById = eventsById };
    }

    /// <summary>Called under the lock: the listed events of online regions that have a stored copy, in list order.</summary>
    private (EventEntry[], Dictionary<uint, EventEntry>) BuildEvents()
    {
        var list = new List<EventEntry>();
        foreach (var e in _eventRows.OrderBy(e => e.StartUtc).ThenBy(e => e.PostedAt).ThenBy(e => e.Id))
        {
            if (!e.Listed || !_online.Contains(e.RegionId) || !_regions.TryGetValue(e.RegionId, out var region)) continue;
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
