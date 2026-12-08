using System.Net;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Endpoints;
using GridGate.Search.Wire;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>
/// The public /search page (search plan 4): the text search over places, land, events, classifieds and objects, 25 rows a page,
/// with the maturity rule of spec section 9: signed out General only, a resident their preference, staff everything, and General
/// only when the preference cannot be read.
/// </summary>
public sealed class SearchPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Pg = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Mature = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Adult = Guid.Parse("20000000-0000-0000-0000-000000000003");

    private static int _next;

    private static Guid NextId() => Guid.Parse($"31000000-0000-0000-0000-{Interlocked.Increment(ref _next):D12}");

    private static ParcelFeed Parcel(string name, uint flags = DirFlags.ShowInSearch, int area = 512, int price = 0, string description = "",
        float landingX = 100.7f, float landingY = 110.2f, float landingZ = 25.9f) =>
        new(NextId(), name, description, flags, 0, area, price, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, landingX, landingY, landingZ,
            Guid.Empty, false, Guid.NewGuid());

    private static RegionFeed Region(Guid id, int maturity, ParcelFeed[]? parcels = null, ObjectFeed[]? objects = null) =>
        new(id, "Region " + id.ToString()[^1], maturity, false, true, parcels ?? [], objects ?? []);

    private static ObjectFeed Object(string name, Guid? parcel = null) =>
        new(NextId(), parcel ?? Guid.Empty, name, "", Guid.NewGuid(), 10, 20, 30, 0);

    private static EventRow Event(uint id, string title, long start, Guid region, string kind = "Club") =>
        new(id, Guid.NewGuid(), title, "", kind, 23, start, 60, region, Guid.NewGuid(), "Ballroom", 10f, 20f, 30f, 0, false, null, null);

    private static ClassifiedEntry Classified(string name, int flags = 0) =>
        new(NextId(), Guid.NewGuid(), 1000, 2000, 1, name, "", Guid.Empty, 1, Guid.Empty, "Region 1", "<100, 100, 25>", "", flags, 0);

    /// <summary>Three regions (General, Moderate, Adult), each with a "lighthouse" in every kind, the classifieds being General and Moderate.</summary>
    private static LauncherFactory Filled(Func<LauncherSettings, LauncherSettings>? settings = null)
    {
        var f = WorldMapApiTests.Factory(settings);
        var index = f.Services.GetRequiredService<SearchIndex>();
        var start = f.Time.GetUtcNow().ToUnixTimeSeconds() + 3600;
        var regions = new[] { (Pg, 0, "General"), (Mature, 1, "Moderate"), (Adult, 2, "Adult") };
        foreach (var (id, maturity, label) in regions)
        {
            var parcel = Parcel($"Lighthouse {label}");
            var forSale = Parcel($"Lighthouse land {label}", DirFlags.ForSaleParcel, area: 1024, price: 300);
            index.ReplaceRegion(id, Region(id, maturity, [parcel, forSale], [Object($"Lighthouse lamp {label}", parcel.ParcelId)]));
        }
        index.SetOnline(new HashSet<Guid>([Pg, Mature, Adult]));
        index.ReplaceEvents(regions.Select((r, i) => Event((uint)i + 1, $"Lighthouse party {r.Item3}", start, r.Item1)).ToList());
        index.ReplaceClassifieds([Classified("Lighthouse ad General"), Classified("Lighthouse ad Moderate", DirFlags.ClassifiedMatureFlag)]);
        return f;
    }

    private static async Task<IHtmlDocument> PageAsync(HttpClient client, string url)
    {
        using var r = await client.GetAsync(url, Ct);
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{url} answered {(int)r.StatusCode}");
        return new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct));
    }

    private static List<string> Names(IHtmlDocument page) =>
        [.. page.QuerySelectorAll("#search-results .search-name").Select(n => n.TextContent.Trim())];

    private static string KindQuery(WebKind kind) => kind.ToString().ToLowerInvariant();

    [Theory]
    [InlineData(WebKind.Places, "Lighthouse General")]
    [InlineData(WebKind.Land, "Lighthouse land General")]
    [InlineData(WebKind.Events, "Lighthouse party General")]
    [InlineData(WebKind.Classifieds, "Lighthouse ad General")]
    [InlineData(WebKind.Objects, "Lighthouse lamp General")]
    public async Task Signed_out_sees_general_only_in_every_kind(WebKind kind, string general)
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), $"/search?q=lighthouse&kind={KindQuery(kind)}");

        Assert.Equal([general], Names(page));
        Assert.DoesNotContain("Moderate", page.QuerySelector("#search-results")!.TextContent);
        Assert.DoesNotContain("Adult", page.QuerySelector("#search-results")!.TextContent);
    }

    [Theory]
    [InlineData(0, new[] { "Lighthouse General" })]
    [InlineData(1, new[] { "Lighthouse General", "Lighthouse Moderate" })]
    [InlineData(2, new[] { "Lighthouse General", "Lighthouse Moderate", "Lighthouse Adult" })]
    public async Task Signed_in_resident_gets_their_preference(int max, string[] expected)
    {
        await using var f = Filled();
        f.MaturityPrefs.Set(TestAuth.GuestId, max);
        var page = await PageAsync(await WorldMapApiTests.ResidentAsync(f), "/search?q=lighthouse");

        Assert.Equal(expected.Order().ToList(), Names(page).Order().ToList());
    }

    [Fact]
    public async Task Staff_see_everything()
    {
        await using var f = Filled();
        f.MaturityPrefs.Set(TestAuth.SupervisorId, 0);
        var page = await PageAsync(await WorldMapApiTests.StaffAsync(f), "/search?q=lighthouse");

        Assert.Equal(3, Names(page).Count);
    }

    [Fact]
    public async Task Preference_read_failing_falls_back_to_general()
    {
        await using var f = Filled();
        f.MaturityPrefs.Down = true;
        var page = await PageAsync(await WorldMapApiTests.ResidentAsync(f), "/search?q=lighthouse");

        Assert.Equal(["Lighthouse General"], Names(page));
    }

    [Fact]
    public async Task Each_row_has_a_teleport_link()
    {
        await using var f = Filled();
        var start = WorldMapApi.TeleportStart(f.Store.LoadOrCreate());
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=lighthouse");

        Assert.Equal(start + "Region%201/100/110/25", page.QuerySelector("#search-results a.search-teleport")!.GetAttribute("href"));
        Assert.All(page.QuerySelectorAll("#search-results .search-row"), row => Assert.NotNull(row.QuerySelector("a.search-teleport")));
    }

    [Fact]
    public async Task Events_show_grid_time_and_kind()
    {
        await using var f = Filled();
        var start = f.Time.GetUtcNow().AddHours(1);
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=lighthouse&kind=events");

        var row = page.QuerySelector("#search-results .search-row")!;
        Assert.Equal(GridTime.ToGrid(start).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            row.QuerySelector("time")!.TextContent.Trim());
        Assert.Contains("grid time", row.TextContent);
        Assert.Contains("Club", row.QuerySelector(".search-kind")!.TextContent);
    }

    [Fact]
    public async Task Land_shows_price_and_area()
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=lighthouse&kind=land");

        var text = page.QuerySelector("#search-results .search-row")!.TextContent;
        Assert.Contains("300", text);
        Assert.Contains("1,024", text);
    }

    [Theory]
    [InlineData("/search?q=[QUERY]")]
    [InlineData("/search?q=%5BSEARCH_TEXT%5D")]
    [InlineData("/search")]
    public async Task Placeholder_query_is_treated_as_empty(string url)
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), url);

        Assert.NotNull(page.QuerySelector("form#search-form input[name=q]"));
        Assert.Null(page.QuerySelector("#search-results"));
        Assert.DoesNotContain("[QUERY]", page.QuerySelector("main")!.InnerHtml);
        Assert.DoesNotContain("SEARCH_TEXT", page.QuerySelector("main")!.InnerHtml);
        Assert.Equal("", page.QuerySelector("input[name=q]")!.GetAttribute("value") ?? "");
    }

    [Fact]
    public async Task Query_text_is_encoded_and_capped()
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=" + Uri.EscapeDataString("<script>alert(1)</script>" + new string('x', 500)));

        Assert.Null(page.QuerySelector("main script"));
        Assert.True(page.QuerySelector("input[name=q]")!.GetAttribute("value")!.Length <= 100);
    }

    [Fact]
    public async Task Paging_shows_next_when_there_are_more()
    {
        await using var f = WorldMapApiTests.Factory();
        var index = f.Services.GetRequiredService<SearchIndex>();
        index.ReplaceRegion(Pg, Region(Pg, 0, [.. Enumerable.Range(1, 26).Select(i => Parcel($"Lighthouse {i:D2}"))]));
        index.SetOnline(new HashSet<Guid>([Pg]));
        var client = WorldMapApiTests.Client(f);

        var first = await PageAsync(client, "/search?q=lighthouse");
        Assert.Equal(25, Names(first).Count);
        Assert.Equal("/search?q=lighthouse&page=2", first.QuerySelector("a#search-next")!.GetAttribute("href"));
        Assert.Null(first.QuerySelector("a#search-previous"));

        var second = await PageAsync(client, "/search?q=lighthouse&page=2");
        Assert.Single(Names(second));
        Assert.Null(second.QuerySelector("a#search-next"));
        Assert.NotNull(second.QuerySelector("a#search-previous"));
    }

    [Fact]
    public async Task A_place_without_a_landing_point_teleports_to_the_region_alone()
    {
        await using var f = WorldMapApiTests.Factory();
        var index = f.Services.GetRequiredService<SearchIndex>();
        index.ReplaceRegion(Pg, Region(Pg, 0, [Parcel("Lighthouse bare", landingX: 0, landingY: 0, landingZ: 0), Parcel("Lighthouse set")]));
        index.SetOnline(new HashSet<Guid>([Pg]));
        var start = WorldMapApi.TeleportStart(f.Store.LoadOrCreate());
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=lighthouse");

        var links = page.QuerySelectorAll("#search-results .search-row")
            .ToDictionary(r => r.QuerySelector(".search-name")!.TextContent.Trim(), r => r.QuerySelector("a.search-teleport")!.GetAttribute("href"));
        Assert.Equal(start + "Region%201", links["Lighthouse bare"]);
        Assert.Equal(start + "Region%201/100/110/25", links["Lighthouse set"]);
    }

    [Fact]
    public async Task Land_without_a_landing_point_teleports_to_the_region_alone()
    {
        await using var f = WorldMapApiTests.Factory();
        var index = f.Services.GetRequiredService<SearchIndex>();
        index.ReplaceRegion(Pg, Region(Pg, 0, [Parcel("Lighthouse land", DirFlags.ForSaleParcel, price: 5, landingX: 0, landingY: 0, landingZ: 0)]));
        index.SetOnline(new HashSet<Guid>([Pg]));
        var start = WorldMapApi.TeleportStart(f.Store.LoadOrCreate());
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?kind=land");

        Assert.Equal(start + "Region%201", page.QuerySelector("#search-results a.search-teleport")!.GetAttribute("href"));
    }

    [Theory]
    [InlineData("events", "Lighthouse party General")]
    [InlineData("land", "Lighthouse land General")]
    public async Task Land_and_events_can_be_listed_without_words(string kind, string general)
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?kind=" + kind);

        Assert.Equal([general], Names(page));
        Assert.Null(page.QuerySelector("#search-prompt"));
    }

    [Theory]
    [InlineData("places")]
    [InlineData("classifieds")]
    [InlineData("objects")]
    [InlineData("bogus")]
    public async Task Other_kinds_without_words_still_ask_for_a_word(string kind)
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?kind=" + kind);

        Assert.NotNull(page.QuerySelector("#search-prompt"));
        Assert.Null(page.QuerySelector("#search-results"));
    }

    [Fact]
    public async Task The_placeholder_with_land_or_events_lists_by_default_order()
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=[QUERY]&kind=events");

        Assert.Equal(["Lighthouse party General"], Names(page));
    }

    [Fact]
    public async Task The_last_allowed_page_has_no_next_link()
    {
        await using var f = WorldMapApiTests.Factory();
        var index = f.Services.GetRequiredService<SearchIndex>();
        index.ReplaceRegion(Pg, Region(Pg, 0, [.. Enumerable.Range(1, 400 * 25 + 1).Select(i => Parcel($"Lighthouse {i:D5}"))]));
        index.SetOnline(new HashSet<Guid>([Pg]));

        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=lighthouse&page=400");

        Assert.Equal(25, Names(page).Count);
        Assert.Null(page.QuerySelector("a#search-next"));
        Assert.NotNull(page.QuerySelector("a#search-previous"));
    }

    [Fact]
    public async Task A_page_past_the_end_still_offers_previous()
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search?q=lighthouse&page=5");

        Assert.NotNull(page.QuerySelector("#search-none"));
        Assert.Equal("/search?q=lighthouse&page=4", page.QuerySelector("a#search-previous")!.GetAttribute("href"));
        Assert.Null(page.QuerySelector("a#search-next"));
    }

    [Fact]
    public async Task A_resident_who_still_has_to_accept_the_Terms_searches_as_a_visitor()
    {
        await using var f = Filled(s => s with { Legal = WorldMapApiTests.Terms(1) });
        f.MaturityPrefs.Set(TestAuth.GuestId, 2);
        var page = await PageAsync(await WorldMapApiTests.ResidentAsync(f), "/search?q=lighthouse");

        Assert.Equal(["Lighthouse General"], Names(page));
    }

    [Fact]
    public async Task Objects_note_and_featured_link_are_there()
    {
        await using var f = Filled();
        var page = await PageAsync(WorldMapApiTests.Client(f), "/search");

        Assert.NotNull(page.QuerySelector(".search-objects-note"));
        Assert.Equal("/featured", page.QuerySelector("a.search-featured-link")!.GetAttribute("href"));
    }

    [Fact]
    public async Task Not_there_on_a_region_server()
    {
        await using var f = WorldMapApiTests.Factory(s => s with { Plan = OwnerPlan.RegionServer });
        using var r = await WorldMapApiTests.Client(f).GetAsync("/search?q=lighthouse", Ct);

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("PG", 0)]
    [InlineData("M", 1)]
    [InlineData("A", 2)]
    [InlineData("zzz", 1)]
    public void Access_prefs_map_to_a_rating(string? prefs, int expected) => Assert.Equal(expected, MaturityPrefs.RatingOf(prefs));
}
