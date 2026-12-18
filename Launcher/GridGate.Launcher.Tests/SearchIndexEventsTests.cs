using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Search;
using GridGate.Search.Wire;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class SearchIndexEventsTests
{
    private static readonly Guid R1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid R2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Poster = Guid.Parse("a1000000-0000-0000-0000-0000000000a1");

    private const uint PgOnly = DirFlags.IncludePG;
    private const uint All = DirFlags.IncludePG | DirFlags.IncludeMature | DirFlags.IncludeAdult;

    // Noon on a December day in Los Angeles (UTC-8).
    private static readonly DateTimeOffset NowUtc = new(2026, 12, 7, 20, 0, 0, TimeSpan.Zero);
    private static long Now => NowUtc.ToUnixTimeSeconds();

    private static EventRow Event(uint id, string title = "Dance", long? start = null, int minutes = 60, int category = 18,
        string description = "", long postedAt = 0, Guid? region = null, bool cancelled = false) =>
        new(id, Poster, title, description, "Club", category, start ?? Now + 3600, minutes, region ?? R1, Guid.NewGuid(), "Ballroom",
            10f, 20f, 30f, postedAt, cancelled, null, null);

    private static RegionFeed Region(Guid id, int maturity = 0) => new(id, "Region " + id.ToString()[^1], maturity, false, true, [], []);

    private static SearchIndex IndexWith(params EventRow[] events)
    {
        var index = new SearchIndex();
        index.ReplaceRegion(R1, Region(R1));
        index.SetOnline(new HashSet<Guid> { R1 });
        index.ReplaceEvents(events);
        return index;
    }

    private static uint[] Ids(IEnumerable<EventHit> hits) => hits.Select(h => h.Id).ToArray();

    [Fact]
    public void Upcoming_includes_in_progress()
    {
        var index = IndexWith(Event(1, start: Now - 600, minutes: 60), Event(2, start: Now + 7200));

        Assert.Equal([1u, 2u], Ids(index.Events("u||", PgOnly, Now, 0)));
    }

    [Fact]
    public void Ended_event_is_gone()
    {
        var index = IndexWith(Event(1, start: Now - 7200, minutes: 60), Event(2, start: Now - 60, minutes: 1));

        Assert.Empty(index.Events("u||", PgOnly, Now, 0));
        Assert.Null(index.Event(1, Now));
        Assert.Null(index.Event(2, Now));
    }

    [Fact]
    public void Day_filter_uses_grid_days()
    {
        var (today, tomorrow) = GridTime.Day(NowUtc, 0);
        var index = IndexWith(
            Event(1, start: tomorrow - 1800, minutes: 30), // last half hour of grid today
            Event(2, start: tomorrow, minutes: 30), // first minute of grid tomorrow
            Event(3, start: tomorrow - 600, minutes: 1200)); // runs across midnight

        Assert.Equal([1u, 3u], Ids(index.Events("0||", PgOnly, Now, 0)));
        Assert.Equal([3u, 2u], Ids(index.Events("1||", PgOnly, Now, 0)));
        Assert.Empty(index.Events("-1||", PgOnly, Now, 0));
        Assert.True(today < tomorrow);
    }

    [Fact]
    public void Same_hour_goes_by_posting_time()
    {
        var start = Now + 3600;
        var index = IndexWith(Event(1, start: start, postedAt: 300), Event(2, start: start, postedAt: 100),
            Event(3, start: start, postedAt: 100), Event(4, start: start - 60, postedAt: 900));

        Assert.Equal([4u, 2u, 3u, 1u], Ids(index.Events("u||", PgOnly, Now, 0)));
    }

    [Fact]
    public void Category_filters()
    {
        var index = IndexWith(Event(1, category: 18), Event(2, category: 22), Event(3, category: 18));

        Assert.Equal([1u, 3u], Ids(index.Events("u|18|", PgOnly, Now, 0)));
        Assert.Equal([2u], Ids(index.Events("u|22|", PgOnly, Now, 0)));
        Assert.Equal([1u, 2u, 3u], Ids(index.Events("u|0|", PgOnly, Now, 0)));
    }

    [Fact]
    public void Words_match_title_or_description()
    {
        var index = IndexWith(Event(1, title: "Jazz night"), Event(2, title: "Dance", description: "live jazz band"),
            Event(3, title: "Quiet reading"));

        Assert.Equal([1u, 2u], Ids(index.Events("u||jazz", PgOnly, Now, 0)));
        Assert.Equal([1u], Ids(index.Events("u||jazz night", PgOnly, Now, 0)));
    }

    [Fact]
    public void Maturity_comes_from_the_region()
    {
        var index = new SearchIndex();
        index.ReplaceRegion(R1, Region(R1));
        index.ReplaceRegion(R2, Region(R2, maturity: 2));
        index.SetOnline(new HashSet<Guid> { R1, R2 });
        index.ReplaceEvents([Event(1, region: R1), Event(2, region: R2)]);

        Assert.Equal([1u], Ids(index.Events("u||", PgOnly, Now, 0)));
        var both = index.Events("u||", All, Now, 0);
        Assert.Equal([0, 2], both.Select(h => h.Flags).ToArray());
        Assert.Equal(2, index.Event(2, Now)!.Flags);
    }

    [Fact]
    public void Offline_region_hides_its_events()
    {
        var index = IndexWith(Event(1));
        Assert.True(index.IsOnline(R1));

        index.SetOnline(new HashSet<Guid>());
        Assert.False(index.IsOnline(R1));
        Assert.Empty(index.Events("u||", PgOnly, Now, 0));
        Assert.Null(index.Event(1, Now));

        index.SetOnline(new HashSet<Guid> { R1 });
        Assert.Equal([1u], Ids(index.Events("u||", PgOnly, Now, 0)));
    }

    [Fact]
    public void Region_without_a_stored_copy_and_cancelled_events_are_left_out()
    {
        var index = IndexWith(Event(1, region: R2), Event(2, cancelled: true), Event(3));
        index.SetOnline([new GridRegion(R1, "Alpha", 1000, 1000), new GridRegion(R2, "Beta", 1001, 1000)]);

        Assert.Equal([3u], Ids(index.Events("u||", PgOnly, Now, 0)));
    }

    [Fact]
    public void Global_position_adds_the_region_corner()
    {
        var index = IndexWith(Event(1));
        index.SetOnline([new GridRegion(R1, "Alpha", 1000, 1001)]);

        var hit = Assert.Single(index.Events("u||", PgOnly, Now, 0));
        Assert.Equal((1000 * 256 + 10f, 1001 * 256 + 20f, 30f), (hit.GlobalX, hit.GlobalY, hit.GlobalZ));
        var info = index.Event(1, Now)!;
        Assert.Equal((hit.GlobalX, hit.GlobalY, hit.GlobalZ), (info.GlobalX, info.GlobalY, info.GlobalZ));
        Assert.Equal("Alpha", info.RegionName);
        Assert.Equal("Discussion", info.CategoryName);
    }

    [Fact]
    public void Unknown_category_is_called_miscellaneous()
    {
        var index = IndexWith(Event(1, category: 99));

        Assert.Equal("Miscellaneous", index.Event(1, Now)!.CategoryName);
    }

    [Fact]
    public void Category_name_comes_from_the_viewer_category_not_from_the_kinds()
    {
        var index = new SearchIndex();
        index.ReplaceRegion(R1, Region(R1));
        index.SetOnline(new HashSet<Guid> { R1 });
        index.ReplaceEvents([Event(1, category: 23)]);

        Assert.Equal("Nightlife/Entertainment", index.Event(1, Now)!.CategoryName);
    }

    [Fact]
    public void Paging_returns_101_rows_from_start()
    {
        var index = IndexWith([.. Enumerable.Range(1, 250).Select(i => Event((uint)i, start: Now + 60 * i))]);

        var first = index.Events("u||", PgOnly, Now, 0);
        Assert.Equal(101, first.Count);
        var second = index.Events("u||", PgOnly, Now, 100);
        Assert.Equal(101, second.Count);
        Assert.Equal(101u, second[0].Id);
        Assert.Equal(50, index.Events("u||", PgOnly, Now, 200).Count);
    }

    [Fact]
    public void Events_on_regions_that_block_search_or_are_closed_are_hidden()
    {
        var index = new SearchIndex();
        index.ReplaceRegion(R1, Region(R1));
        index.ReplaceRegion(R2, new RegionFeed(R2, "Blocked", 0, true, true, [], []));
        var closed = Guid.Parse("20000000-0000-0000-0000-000000000003");
        index.ReplaceRegion(closed, new RegionFeed(closed, "Closed", 0, false, false, [], []));
        index.SetOnline(new HashSet<Guid> { R1, R2, closed });
        index.ReplaceEvents([Event(1, region: R1), Event(2, region: R2), Event(3, region: closed)]);

        Assert.Equal([1u], Ids(index.Events("u||", PgOnly, Now, 0)));
        Assert.Null(index.Event(2, Now));
        Assert.Null(index.Event(3, Now));
        Assert.Equal(["Dance"], index.Web(WebKind.Events, "", 0, Now, 0, 10).Select(h => h.Name).ToArray());

        // Search is turned back on: the same events show.
        index.ReplaceRegion(R2, Region(R2));
        Assert.Equal([1u, 2u], Ids(index.Events("u||", PgOnly, Now, 0)));
    }
}
