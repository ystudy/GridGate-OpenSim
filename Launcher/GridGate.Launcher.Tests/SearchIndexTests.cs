using GridGate.Launcher.Core.Search;
using GridGate.Search.Wire;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class SearchIndexTests
{
    private static readonly Guid R1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid R2 = Guid.Parse("20000000-0000-0000-0000-000000000002");

    private const uint All = DirFlags.IncludePG | DirFlags.IncludeMature | DirFlags.IncludeAdult;
    private const uint Listed = DirFlags.ShowInSearch;
    private const uint ForSale = DirFlags.ForSaleParcel;
    private const uint AnyType = 0xFFFFFFFF;

    private static int _next;

    private static ParcelFeed Parcel(string name, uint flags = Listed, string description = "", int category = 0,
        int area = 512, int price = 0, Guid authBuyer = default, bool accessLimited = false) =>
        new(Guid.Parse($"30000000-0000-0000-0000-{Interlocked.Increment(ref _next):D12}"), name, description, flags,
            category, area, price, authBuyer, Guid.NewGuid(), Guid.Empty, false, 128, 128, 25, Guid.Empty, accessLimited, Guid.NewGuid());

    private static RegionFeed Region(Guid id, params ParcelFeed[] parcels) =>
        new(id, "Region " + id.ToString()[^1], 0, false, true, parcels, []);

    private static SearchIndex IndexWith(RegionFeed feed)
    {
        var index = new SearchIndex();
        index.ReplaceRegion(feed.RegionId, feed);
        index.SetOnline(new HashSet<Guid> { feed.RegionId });
        return index;
    }

    private static string[] Names(IEnumerable<PlaceHit> hits) => hits.Select(h => h.Name).ToArray();

    [Fact]
    public void Restore_does_not_overwrite_a_region_that_has_sent()
    {
        var index = new SearchIndex();
        index.ReplaceRegion(R1, Region(R1, Parcel("New")));
        index.SetOnline(new HashSet<Guid> { R1, R2 });

        Assert.False(index.AddRegionIfAbsent(R1, Region(R1, Parcel("Old"))));
        Assert.True(index.AddRegionIfAbsent(R2, Region(R2, Parcel("Other"))));

        Assert.Equal(["New", "Other"], Names(index.Places("", All, -1, 0)).Order().ToArray());
    }

    [Fact]
    public void Exact_name_ranks_first()
    {
        var index = IndexWith(Region(R1,
            Parcel("Beach Bar", description: "sand"),
            Parcel("Sandy Shores"),
            Parcel("Big Sand Castle"),
            Parcel("Sand")));

        Assert.Equal(["Sand", "Sandy Shores", "Big Sand Castle", "Beach Bar"], Names(index.Places("sand", All, -1, 0)));
    }

    [Fact]
    public void Places_found_by_accent_free_text()
    {
        var index = IndexWith(Region(R1, Parcel("Café Rouge"), Parcel("The Pub")));

        Assert.Equal(["Café Rouge"], Names(index.Places("CAFE", All, -1, 0)));
        Assert.Equal(["The Pub"], Names(index.Places("pub", All, -1, 0)));
    }

    [Fact]
    public void Hidden_without_show_in_search()
    {
        var index = IndexWith(Region(R1, Parcel("Shown"), Parcel("Private", flags: 0)));

        Assert.Equal(["Shown"], Names(index.Places("", All, -1, 0)));
    }

    [Fact]
    public void Hidden_when_region_blocks_search()
    {
        var index = IndexWith(Region(R1, Parcel("Shown")) with { BlockSearch = true });

        Assert.Empty(index.Places("", All, -1, 0));
    }

    [Fact]
    public void Hidden_when_estate_not_public()
    {
        var index = IndexWith(Region(R1, Parcel("Shown")) with { PublicAccess = false });

        Assert.Empty(index.Places("", All, -1, 0));
    }

    [Fact]
    public void Hidden_when_access_limited()
    {
        var index = IndexWith(Region(R1, Parcel("Open"), Parcel("Members only", accessLimited: true)));

        Assert.Equal(["Open"], Names(index.Places("", All, -1, 0)));
    }

    [Fact]
    public void Adult_hidden_without_adult_flag()
    {
        var index = IndexWith(Region(R1,
            Parcel("General"),
            Parcel("Moderate", flags: Listed | DirFlags.MatureContent),
            Parcel("Adult", category: 2)));

        Assert.Equal(["General", "Moderate"], Names(index.Places("", DirFlags.IncludePG | DirFlags.IncludeMature, -1, 0)));
        Assert.Equal(["Adult"], Names(index.Places("", DirFlags.IncludeAdult, -1, 0)));
        Assert.Equal(["Adult", "General", "Moderate"], Names(index.Places("", All, -1, 0)));
        Assert.Equal(["General"], Names(index.Places("", 0, -1, 0))); // an old viewer sending no maturity bit sees General only
    }

    [Fact]
    public void Adult_region_makes_every_parcel_adult()
    {
        var index = IndexWith(Region(R1, Parcel("Anything")) with { Maturity = 2 });

        Assert.Empty(index.Places("", DirFlags.IncludePG | DirFlags.IncludeMature, -1, 0));
        Assert.Single(index.Places("", DirFlags.IncludeAdult, -1, 0));
    }

    [Fact]
    public void Category_filters_places()
    {
        var index = IndexWith(Region(R1, Parcel("Shop", category: 11), Parcel("Park", category: 9)));

        Assert.Equal(["Park"], Names(index.Places("", All, 9, 0)));
        Assert.Equal(2, index.Places("", All, -1, 0).Count);
        Assert.Equal(2, index.Places("", All, 0, 0).Count);
    }

    [Fact]
    public void Offline_region_hidden()
    {
        var index = new SearchIndex();
        index.ReplaceRegion(R1, Region(R1, Parcel("One")));
        index.ReplaceRegion(R2, Region(R2, Parcel("Two")));

        Assert.Empty(index.Places("", All, -1, 0)); // nothing is online until the first check

        index.SetOnline(new HashSet<Guid> { R2 });
        Assert.Equal(["Two"], Names(index.Places("", All, -1, 0)));

        index.SetOnline(new HashSet<Guid> { R1, R2 });
        Assert.Equal(["One", "Two"], Names(index.Places("", All, -1, 0)));
    }

    [Fact]
    public void A_new_copy_replaces_the_region_and_removal_drops_it()
    {
        var index = IndexWith(Region(R1, Parcel("Old one"), Parcel("Old two")));

        index.ReplaceRegion(R1, Region(R1, Parcel("New")));
        Assert.Equal(["New"], Names(index.Places("", All, -1, 0)));

        index.RemoveRegion(R1);
        Assert.Empty(index.Places("", All, -1, 0));
    }

    [Fact]
    public void Pages_of_100_with_a_101st_row()
    {
        var parcels = Enumerable.Range(0, 150).Select(i => Parcel($"Place {i:D3}")).ToArray();
        var index = IndexWith(Region(R1, parcels));

        var first = index.Places("place", All, -1, 0);
        Assert.Equal(101, first.Count);
        Assert.Equal("Place 000", first[0].Name);
        Assert.Equal("Place 100", first[100].Name);

        var second = index.Places("place", All, -1, 100);
        Assert.Equal(50, second.Count);
        Assert.Equal("Place 100", second[0].Name);

        Assert.Empty(index.Places("place", All, -1, 1000));
        Assert.Equal(101, index.Places("place", All, -1, -5).Count); // a negative start reads as 0
    }

    [Fact]
    public void Place_hit_says_for_sale()
    {
        var index = IndexWith(Region(R1, Parcel("Plot", flags: Listed | ForSale, price: 100)));

        var hit = Assert.Single(index.Places("plot", All, -1, 0));
        Assert.True(hit.ForSale);
        Assert.False(hit.Auction);
    }

    [Fact]
    public void Land_for_sale_with_auth_buyer_hidden()
    {
        var index = IndexWith(Region(R1,
            Parcel("Open sale", flags: ForSale, price: 500), // no "Show in search" needed for land sales
            Parcel("Sold to one person", flags: ForSale, price: 500, authBuyer: Guid.NewGuid()),
            Parcel("Not for sale", flags: Listed)));

        var hit = Assert.Single(index.Land(All | DirFlags.NameSort | DirFlags.SortAsc, AnyType, 0, 0, 0));
        Assert.Equal("Open sale", hit.Name);
        Assert.Equal(500, hit.SalePrice);
        Assert.Equal(512, hit.Area);
        Assert.Equal(R1, hit.RegionId);
        Assert.Equal((128f, 128f, 25f), (hit.X, hit.Y, hit.Z));
    }

    [Fact]
    public void Land_hidden_on_closed_blocked_or_offline_regions()
    {
        var sale = Parcel("Plot", flags: ForSale, price: 1);
        Assert.Empty(IndexWith(Region(R1, sale) with { PublicAccess = false }).Land(All, AnyType, 0, 0, 0));
        Assert.Empty(IndexWith(Region(R1, sale) with { BlockSearch = true }).Land(All, AnyType, 0, 0, 0));

        var offline = new SearchIndex();
        offline.ReplaceRegion(R1, Region(R1, sale));
        Assert.Empty(offline.Land(All, AnyType, 0, 0, 0));
    }

    [Fact]
    public void Land_hidden_when_access_limited()
    {
        var index = IndexWith(Region(R1,
            Parcel("Open plot", flags: ForSale, price: 10),
            Parcel("Members plot", flags: ForSale, price: 10, accessLimited: true)));

        Assert.Equal("Open plot", Assert.Single(index.Land(All, AnyType, 0, 0, 0)).Name);
    }

    [Fact]
    public void Land_filtered_by_price_and_area()
    {
        var index = IndexWith(Region(R1,
            Parcel("Cheap small", flags: ForSale, price: 100, area: 256),
            Parcel("Cheap big", flags: ForSale, price: 200, area: 4096),
            Parcel("Dear big", flags: ForSale, price: 9000, area: 8192)));
        const uint sort = All | DirFlags.NameSort | DirFlags.SortAsc;

        Assert.Equal(["Cheap big", "Cheap small"],
            index.Land(sort | DirFlags.LimitByPrice, AnyType, 1000, 0, 0).Select(h => h.Name));
        Assert.Equal(["Cheap big", "Dear big"],
            index.Land(sort | DirFlags.LimitByArea, AnyType, 0, 1024, 0).Select(h => h.Name));
        Assert.Equal(["Cheap big"],
            index.Land(sort | DirFlags.LimitByPrice | DirFlags.LimitByArea, AnyType, 1000, 1024, 0).Select(h => h.Name));
        Assert.Equal(3, index.Land(sort, AnyType, 1000, 1024, 0).Count); // limits apply only with their flags
    }

    [Fact]
    public void Land_ordered_by_the_sort_flags()
    {
        var index = IndexWith(Region(R1,
            Parcel("A", flags: ForSale, price: 300, area: 1024),
            Parcel("B", flags: ForSale, price: 100, area: 512),
            Parcel("C", flags: ForSale, price: 200, area: 4096)));

        string[] Order(uint f) => index.Land(All | f, AnyType, 0, 0, 0).Select(h => h.Name).ToArray();
        Assert.Equal(["B", "C", "A"], Order(DirFlags.PricesSort | DirFlags.SortAsc));
        Assert.Equal(["A", "C", "B"], Order(DirFlags.PricesSort));
        Assert.Equal(["B", "A", "C"], Order(DirFlags.AreaSort | DirFlags.SortAsc));
        Assert.Equal(["C", "B", "A"], Order(DirFlags.PerMeterSort | DirFlags.SortAsc)); // 0.05, 0.195, 0.29 per m²
        Assert.Equal(["C", "B", "A"], Order(DirFlags.NameSort));
    }

    [Fact]
    public void Land_maturity_applies()
    {
        var index = IndexWith(Region(R1, Parcel("Plot", flags: ForSale, price: 1)) with { Maturity = 1 });

        Assert.Empty(index.Land(DirFlags.IncludePG, AnyType, 0, 0, 0));
        Assert.Single(index.Land(DirFlags.IncludeMature, AnyType, 0, 0, 0));
    }

    [Fact]
    public void Land_auction_only_search_finds_nothing()
    {
        var index = IndexWith(Region(R1, Parcel("Plot", flags: ForSale, price: 1)));

        Assert.Empty(index.Land(All, DirFlags.TypeAuction, 0, 0, 0));
        Assert.Single(index.Land(All, DirFlags.TypeEstate, 0, 0, 0));
        Assert.Single(index.Land(All, DirFlags.TypeMainland | DirFlags.TypeEstate, 0, 0, 0));
    }

    private static ClassifiedEntry Classified(string name, int price, int created, int category = 1, int flags = 0,
        string description = "") =>
        new(Guid.NewGuid(), Guid.NewGuid(), created, created + 7 * 86400, category, name, description, Guid.NewGuid(), 1,
            Guid.Empty, "Region 1", "<128, 128, 25>", "Parcel", flags, price);

    private const uint AllClassifieds = DirFlags.ClassifiedPG | DirFlags.ClassifiedMature | DirFlags.ClassifiedAdult;

    [Fact]
    public void Classifieds_order_by_price_then_newest()
    {
        var index = new SearchIndex();
        index.ReplaceClassifieds([
            Classified("Old cheap", 50, 1000),
            Classified("Big spender", 500, 1000),
            Classified("New cheap", 50, 2000),
        ]);

        Assert.Equal(["Big spender", "New cheap", "Old cheap"],
            index.Classifieds("", AllClassifieds, 0, 0).Select(h => h.Name));
    }

    [Fact]
    public void Classifieds_filtered_by_text_category_and_maturity()
    {
        var shoes = Classified("Shoe sale", 10, 1000, category: 1, description: "Boots and heels");
        var rental = Classified("Skybox rental", 10, 1000, category: 2);
        var mature = Classified("Night club", 10, 1000, category: 1, flags: DirFlags.ClassifiedMatureFlag);
        var index = new SearchIndex();
        index.ReplaceClassifieds([shoes, rental, mature]);

        Assert.Equal(["Shoe sale"], index.Classifieds("BOOTS", AllClassifieds, 0, 0).Select(h => h.Name));
        Assert.Equal(["Skybox rental"], index.Classifieds("", AllClassifieds, 2, 0).Select(h => h.Name));
        Assert.DoesNotContain("Night club", index.Classifieds("", DirFlags.ClassifiedPG, 0, 0).Select(h => h.Name));
        Assert.Contains("Night club", index.Classifieds("", DirFlags.ClassifiedMature, 0, 0).Select(h => h.Name));
        Assert.DoesNotContain("Night club", index.Classifieds("", 0, 0, 0).Select(h => h.Name));

        var hit = index.Classifieds("shoe", AllClassifieds, 0, 0).Single();
        Assert.Equal((shoes.Id, 1000, 1000 + 7 * 86400, 10), (hit.Id, hit.CreationDate, hit.ExpirationDate, hit.PriceForListing));
        Assert.Equal(shoes, index.Classified(shoes.Id));
        Assert.Null(index.Classified(Guid.NewGuid()));
    }

    [Fact]
    public void Classifieds_replaced_as_a_whole()
    {
        var index = new SearchIndex();
        index.ReplaceClassifieds([Classified("First", 1, 1)]);
        index.ReplaceClassifieds([Classified("Second", 1, 1)]);

        Assert.Equal(["Second"], index.Classifieds("", AllClassifieds, 0, 0).Select(h => h.Name));
    }

    // Values read once from bin/OpenMetaverse.dll (OpenMetaverse 0.9.4.0) by reflection over
    // OpenMetaverse.DirectoryManager.DirFindFlags, .SearchTypeFlags, .ClassifiedQueryFlags, .ClassifiedFlags and
    // OpenMetaverse.ParcelFlags on 2026-12-06. Launcher.Tests has no OpenMetaverse reference, so they are pinned here.
    [Fact]
    public void DirFlags_match_libomv()
    {
        Assert.Equal(0x1000000u, DirFlags.IncludePG);
        Assert.Equal(0x2000000u, DirFlags.IncludeMature);
        Assert.Equal(0x4000000u, DirFlags.IncludeAdult);
        Assert.Equal(0x80u, DirFlags.ForSale);
        Assert.Equal(0x8000u, DirFlags.SortAsc);
        Assert.Equal(0x10000u, DirFlags.PricesSort);
        Assert.Equal(0x20000u, DirFlags.PerMeterSort);
        Assert.Equal(0x40000u, DirFlags.AreaSort);
        Assert.Equal(0x80000u, DirFlags.NameSort);
        Assert.Equal(0x100000u, DirFlags.LimitByPrice);
        Assert.Equal(0x200000u, DirFlags.LimitByArea);
        Assert.Equal(0x20u, DirFlags.DateEvents);

        // SearchTypeFlags (Any is -1, sent as 4294967295)
        Assert.Equal(0x2u, DirFlags.TypeAuction);
        Assert.Equal(0x8u, DirFlags.TypeMainland);
        Assert.Equal(0x10u, DirFlags.TypeEstate);

        // ClassifiedQueryFlags and ClassifiedFlags
        Assert.Equal(0x4u, DirFlags.ClassifiedPG);
        Assert.Equal(0x8u, DirFlags.ClassifiedMature);
        Assert.Equal(0x40u, DirFlags.ClassifiedAdult);
        Assert.Equal(0x2, DirFlags.ClassifiedMatureFlag);

        // ParcelFlags: ShowDirectory, MaturePublish, ForSale
        Assert.Equal(0x1000u, DirFlags.ShowInSearch);
        Assert.Equal(0x40000u, DirFlags.MatureContent);
        Assert.Equal(0x4u, DirFlags.ForSaleParcel);
    }

    [Fact]
    public void Rating_rule_is_the_listed_parcels_rule()
    {
        Assert.Equal(0, DirFlags.RatingOf(0, 0, 0));
        Assert.Equal(1, DirFlags.RatingOf(0, 0, DirFlags.MatureContent));
        Assert.Equal(2, DirFlags.RatingOf(0, 2, 0));
        Assert.Equal(2, DirFlags.RatingOf(2, 0, 0));
    }
}

public sealed class SearchIndexSpeed(ITestOutputHelper output)
{
    private static readonly string[] Words =
    [
        "café", "pub", "beach", "sand", "castle", "garden", "mall", "shoes", "club", "night", "forest", "sky", "island",
        "harbour", "market", "studio", "gallery", "dance", "music", "school", "church", "farm", "rental", "skybox", "home",
        "lounge", "bar", "park", "lake", "river", "mountain", "village", "city", "tower", "museum", "library", "store",
        "boutique", "fashion", "hair", "skin", "mesh", "texture", "build", "sandbox", "welcome", "hub", "plaza", "théâtre", "jardin",
    ];

    [Fact(Explicit = true)]
    public void Answers_under_10ms_p99()
    {
        var rng = new Random(42);
        string Phrase(int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => Words[rng.Next(Words.Length)]));
        Guid Id() => new(Enumerable.Range(0, 16).Select(_ => (byte)rng.Next(256)).ToArray());

        var index = new SearchIndex();
        var regions = new HashSet<Guid>();
        for (var r = 0; r < 200; r++)
        {
            var regionId = Id();
            regions.Add(regionId);
            var parcels = Enumerable.Range(0, 250).Select(_ =>
            {
                var flags = (rng.Next(10) < 8 ? DirFlags.ShowInSearch : 0u)
                    | (rng.Next(10) == 0 ? DirFlags.ForSaleParcel : 0u)
                    | (rng.Next(8) == 0 ? DirFlags.MatureContent : 0u);
                return new ParcelFeed(Id(), Phrase(rng.Next(1, 4)), Phrase(rng.Next(0, 12)), flags, rng.Next(0, 14),
                    rng.Next(1, 65) * 256, rng.Next(0, 20000), Guid.Empty, Id(), Guid.Empty, false, 128, 128, 25, Guid.Empty,
                    rng.Next(20) == 0, Id());
            }).ToList();
            var objects = Enumerable.Range(0, 250).Select(_ =>
                new ObjectFeed(Id(), Guid.Empty, Phrase(rng.Next(1, 4)), Phrase(rng.Next(0, 10)), Id(), 10, 10, 10, rng.Next(0, 500)))
                .ToList();
            index.ReplaceRegion(regionId, new RegionFeed(regionId, $"Region {r}", rng.Next(0, 3), false, true, parcels, objects));
        }
        index.SetOnline(regions);
        index.ReplaceClassifieds(Enumerable.Range(0, 1000).Select(i => new ClassifiedEntry(Id(), Id(), i, i + 1000,
            rng.Next(1, 10), Phrase(rng.Next(1, 4)), Phrase(rng.Next(0, 12)), Id(), 1, Guid.Empty, "Region", "<1, 2, 3>",
            "Parcel", rng.Next(0, 3), rng.Next(0, 1000))).ToList());

        const uint all = DirFlags.IncludePG | DirFlags.IncludeMature | DirFlags.IncludeAdult;
        uint[] landSorts = [DirFlags.NameSort, DirFlags.PricesSort, DirFlags.AreaSort, DirFlags.PerMeterSort | DirFlags.SortAsc];
        var queries = Enumerable.Range(0, 1000).Select<int, Action>(i => (i % 10) switch
        {
            < 5 => () => index.Places(Phrase(rng.Next(1, 3)), all, -1, 0),
            5 => () => index.Places("", all, -1, rng.Next(0, 3) * 100),
            6 => () => index.Places(Words[rng.Next(Words.Length)][..3], DirFlags.IncludePG, rng.Next(0, 14), 0),
            7 or 8 => () => index.Land(all | landSorts[rng.Next(landSorts.Length)] | DirFlags.LimitByPrice, uint.MaxValue,
                rng.Next(1000, 20000), 0, 0),
            _ => () => index.Classifieds(Phrase(1), all, 0, 0),
        }).ToArray();

        foreach (var q in queries.Take(100)) q(); // warm up
        var times = new double[queries.Length];
        var sw = new System.Diagnostics.Stopwatch();
        for (var i = 0; i < queries.Length; i++)
        {
            sw.Restart();
            queries[i]();
            times[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        var p99 = times[(int)Math.Ceiling(times.Length * 0.99) - 1];
        output.WriteLine($"p50 {times[times.Length / 2]:F2} ms, p99 {p99:F2} ms, max {times[^1]:F2} ms");
        Assert.True(p99 < 10, $"p99 was {p99:F2} ms");
    }
}
