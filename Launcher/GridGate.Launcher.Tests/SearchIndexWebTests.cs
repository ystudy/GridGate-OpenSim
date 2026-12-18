using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Search;
using GridGate.Search.Wire;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class SearchIndexWebTests
{
    private static readonly Guid R1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid R2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid R3 = Guid.Parse("20000000-0000-0000-0000-000000000003");

    private const long Now = 1_800_000_000;

    private static int _next;

    private static Guid NextId() => Guid.Parse($"30000000-0000-0000-0000-{Interlocked.Increment(ref _next):D12}");

    private static ParcelFeed Parcel(string name, uint flags = DirFlags.ShowInSearch, bool accessLimited = false, Guid? id = null,
        int area = 512, int price = 0, string description = "") =>
        new(id ?? NextId(), name, description, flags, 0, area, price, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 100, 110, 25,
            Guid.Empty, accessLimited, Guid.NewGuid());

    private static ObjectFeed Object(string name, Guid? parcel = null, int price = 0, string description = "") =>
        new(NextId(), parcel ?? Guid.Empty, name, description, Guid.NewGuid(), 10, 20, 30, price);

    private static RegionFeed Region(Guid id, ParcelFeed[]? parcels = null, ObjectFeed[]? objects = null, int maturity = 0,
        bool block = false, bool open = true) =>
        new(id, "Region " + id.ToString()[^1], maturity, block, open, parcels ?? [], objects ?? []);

    private static SearchIndex IndexWith(params RegionFeed[] feeds)
    {
        var index = new SearchIndex();
        foreach (var f in feeds) index.ReplaceRegion(f.RegionId, f);
        index.SetOnline(new HashSet<Guid>(feeds.Select(f => f.RegionId)));
        return index;
    }

    private static ClassifiedEntry Classified(string name, string pos, string sim, int flags = 0) =>
        new(NextId(), Guid.NewGuid(), 1000, 2000, 1, name, "", Guid.Empty, 1, Guid.Empty, sim, pos, "", flags, 0);

    [Fact]
    public void Objects_on_public_parcels_of_listable_regions_are_found()
    {
        var parcel = Parcel("Plaza");
        var index = IndexWith(Region(R1, [parcel], [Object("Red Lantern", parcel.ParcelId, price: 50, description: "glows")]));

        var hit = Assert.Single(index.Web(WebKind.Objects, "lantern", 2, Now, 0, 10));
        Assert.Equal("Red Lantern", hit.Name);
        Assert.Equal("glows", hit.Description);
        Assert.Equal("Region 1", hit.RegionName);
        Assert.Equal((10f, 20f, 30f), (hit.X, hit.Y, hit.Z));
        Assert.Equal(50, hit.SalePrice);
        Assert.Equal(WebKind.Objects, hit.Kind);
    }

    [Fact]
    public void Object_without_a_price_has_no_sale_price_and_unknown_parcel_uses_the_region()
    {
        var index = IndexWith(Region(R1, objects: [Object("Free Lamp")], maturity: 1));

        Assert.Empty(index.Web(WebKind.Objects, "lamp", 0, Now, 0, 10));
        var hit = Assert.Single(index.Web(WebKind.Objects, "lamp", 1, Now, 0, 10));
        Assert.Null(hit.SalePrice);
        Assert.Equal(1, hit.Rating);
    }

    [Fact]
    public void Objects_on_access_limited_parcels_or_blocked_regions_are_not_found()
    {
        var limited = Parcel("Private", accessLimited: true);
        var open = Parcel("Open");
        var index = IndexWith(
            Region(R1, [limited], [Object("Secret lamp", limited.ParcelId)]),
            Region(R2, [open], [Object("Blocked lamp", open.ParcelId)], block: true),
            Region(R3, [open], [Object("Closed lamp", open.ParcelId)], open: false));

        Assert.Empty(index.Web(WebKind.Objects, "lamp", 2, Now, 0, 10));
        Assert.Equal(0, index.Counts().Objects);
    }

    [Fact]
    public void Offline_region_objects_are_not_found()
    {
        var index = IndexWith(Region(R1, objects: [Object("Lamp")]));
        index.SetOnline(new HashSet<Guid>());

        Assert.Empty(index.Web(WebKind.Objects, "lamp", 2, Now, 0, 10));
    }

    [Fact]
    public void Object_rating_is_its_parcels()
    {
        var parcel = Parcel("Club", DirFlags.ShowInSearch | DirFlags.MatureContent);
        var index = IndexWith(Region(R1, [parcel], [Object("Disco ball", parcel.ParcelId)], maturity: 1));

        Assert.Empty(index.Web(WebKind.Objects, "disco", 0, Now, 0, 10));
        var hit = Assert.Single(index.Web(WebKind.Objects, "disco", 1, Now, 0, 10));
        Assert.Equal(1, hit.Rating);
    }

    [Fact]
    public void Objects_rank_by_name_match()
    {
        var index = IndexWith(Region(R1, objects:
            [Object("Big lamp stand"), Object("Lamp"), Object("Lamp post"), Object("Chair", description: "near the lamp")]));

        var names = index.Web(WebKind.Objects, "lamp", 2, Now, 0, 10).Select(h => h.Name).ToArray();
        Assert.Equal(["Lamp", "Lamp post", "Big lamp stand", "Chair"], names);
    }

    [Fact]
    public void Web_places_carry_region_name_and_landing_point()
    {
        var index = IndexWith(Region(R1, [Parcel("Sunny Beach", description: "sand and sea")]));
        index.SetOnline([new GridRegion(R1, "Alpha", 1000, 1000)]);

        var hit = Assert.Single(index.Web(WebKind.Places, "beach", 0, Now, 0, 10));
        Assert.Equal("Sunny Beach", hit.Name);
        Assert.Equal("sand and sea", hit.Description);
        Assert.Equal("Alpha", hit.RegionName);
        Assert.Equal((100f, 110f, 25f), (hit.X, hit.Y, hit.Z));
        Assert.Null(hit.StartUtc);
        Assert.Null(hit.SalePrice);
    }

    [Fact]
    public void Web_land_carries_price_and_area()
    {
        var index = IndexWith(Region(R1, [Parcel("Plot", DirFlags.ForSaleParcel, area: 1024, price: 300)]));

        var hit = Assert.Single(index.Web(WebKind.Land, "", 0, Now, 0, 10));
        Assert.Equal((300, 1024), (hit.SalePrice, hit.Area));
        Assert.Equal("Region 1", hit.RegionName);
        Assert.Equal((100f, 110f, 25f), (hit.X, hit.Y, hit.Z));
        Assert.Empty(index.Web(WebKind.Land, "castle", 0, Now, 0, 10));
    }

    [Fact]
    public void Web_classifieds_take_region_and_point_from_posglobal()
    {
        var index = IndexWith(Region(R1));
        index.SetOnline([new GridRegion(R1, "Alpha", 1001, 1000)]);
        index.ReplaceClassifieds([
            Classified("Inside", "<256300, 256100, 25>", "Stale Name"),
            Classified("Outside", "<512300, 256100, 40>", "Faraway", flags: DirDefaults.Mature)]);

        var inside = Assert.Single(index.Web(WebKind.Classifieds, "inside", 0, Now, 0, 10));
        Assert.Equal("Alpha", inside.RegionName);
        Assert.Equal((44f, 100f, 25f), (inside.X, inside.Y, inside.Z));
        Assert.Equal(0, inside.Rating);

        Assert.Empty(index.Web(WebKind.Classifieds, "outside", 0, Now, 0, 10));
        var outside = Assert.Single(index.Web(WebKind.Classifieds, "outside", 1, Now, 0, 10));
        Assert.Equal("Faraway", outside.RegionName);
        Assert.Equal((44f, 100f, 40f), (outside.X, outside.Y, outside.Z));
        Assert.Equal(1, outside.Rating);
    }

    [Fact]
    public void Web_pages_with_start_and_count()
    {
        var index = IndexWith(Region(R1, [.. Enumerable.Range(1, 30).Select(i => Parcel($"Place {i:D2}"))]));

        Assert.Equal(5, index.Web(WebKind.Places, "", 0, Now, 25, 26).Count);
        Assert.Equal(26, index.Web(WebKind.Places, "", 0, Now, 0, 26).Count);
        Assert.Empty(index.Web(WebKind.Places, "", 0, Now, 40, 10));
    }

    [Fact]
    public void Web_events_are_those_in_progress_or_to_come()
    {
        var index = IndexWith(Region(R1));
        index.ReplaceEvents([
            Event(1, "Past", Now - 7200),
            Event(2, "Running", Now - 600),
            Event(3, "Later jazz", Now + 3600, description: "live")]);

        var all = index.Web(WebKind.Events, "", 0, Now, 0, 10);
        Assert.Equal(["Running", "Later jazz"], all.Select(h => h.Name).ToArray());
        var later = all[1];
        Assert.Equal((Now + 3600, 60, "Club"), (later.StartUtc, later.Minutes, later.KindName));
        Assert.Equal((10f, 20f, 30f), (later.X, later.Y, later.Z));
        Assert.Equal("Region 1", later.RegionName);
        Assert.Single(index.Web(WebKind.Events, "live", 0, Now, 0, 10));
    }

    [Fact]
    public void Counts_reflect_only_listed_rows()
    {
        var listed = Parcel("Listed");
        var hidden = Parcel("Hidden", DirFlags.ForSaleParcel | DirFlags.ShowInSearch, accessLimited: true);
        var sale = Parcel("Sale", DirFlags.ForSaleParcel, price: 5);
        var index = IndexWith(
            Region(R1, [listed, hidden, sale], [Object("Lamp", listed.ParcelId), Object("Vase")]),
            Region(R2, [Parcel("Blocked")], [Object("Blocked lamp")], block: true));
        index.ReplaceClassifieds([Classified("Ad", "<1, 1, 1>", "X")]);
        index.ReplaceEvents([Event(1, "Gig", Now + 60), Event(2, "Over", Now - 7200), Event(3, "Blocked gig", Now + 60, R2)]);

        Assert.Equal(new SearchCounts(Places: 1, Land: 1, Objects: 2, Classifieds: 1, Events: 1), index.Counts(Now));
    }

    [Fact]
    public void Regions_list_online_regions_and_stored_copies()
    {
        var index = new SearchIndex();
        index.ReplaceRegion(R1, Region(R1));
        index.ReplaceRegion(R2, Region(R2));
        index.SetOnline([new GridRegion(R2, "Beta", 1, 1), new GridRegion(R3, "Gamma", 2, 2)]);

        var states = index.Regions().ToDictionary(s => s.Id);
        Assert.Equal(3, states.Count);
        Assert.Equal((false, true), (states[R1].Online, states[R1].HasCopy));
        Assert.Equal(("Beta", true, true), (states[R2].Name, states[R2].Online, states[R2].HasCopy));
        Assert.Equal(("Gamma", true, false), (states[R3].Name, states[R3].Online, states[R3].HasCopy));
    }

    private static EventRow Event(uint id, string title, long start, Guid? region = null, string description = "") =>
        new(id, Guid.NewGuid(), title, description, "Club", 18, start, 60, region ?? R1, Guid.NewGuid(), "Ballroom",
            10f, 20f, 30f, 0, false, null, null);

    private static class DirDefaults
    {
        public const int Mature = DirFlags.ClassifiedMatureFlag;
    }
}
