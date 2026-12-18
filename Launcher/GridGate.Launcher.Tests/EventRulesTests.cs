using System.Text.Json;
using GridGate.Launcher.Core.Search;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class EventRulesTests
{
    [Fact]
    public void Grid_time_is_pacific()
    {
        var grid = GridTime.ToGrid(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTime(2026, 7, 1, 5, 0, 0), grid.DateTime);
        Assert.Equal(TimeSpan.FromHours(-7), grid.Offset);
    }

    [Fact]
    public void Day_follows_grid_midnight_not_utc()
    {
        var now = new DateTimeOffset(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);
        var (start, end) = GridTime.Day(now, 0);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), start);
        Assert.Equal(start + 24 * 3600, end);
        Assert.Equal(start + 24 * 3600, GridTime.Day(now, 1).StartUnix);
    }

    [Fact]
    public void Day_on_the_november_change_is_25_hours()
    {
        var now = new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero);
        var (start, end) = GridTime.Day(now, 0);
        Assert.Equal(25 * 3600, end - start);
    }

    [Fact]
    public void Day_on_the_march_change_is_23_hours()
    {
        var now = new DateTimeOffset(2027, 3, 14, 20, 0, 0, TimeSpan.Zero);
        var (start, end) = GridTime.Day(now, 0);
        Assert.Equal(23 * 3600, end - start);
    }

    [Fact]
    public void Missing_spring_time_is_refused()
    {
        Assert.Null(GridTime.FromGrid(new DateOnly(2027, 3, 14), new TimeOnly(2, 30)));
        Assert.NotNull(GridTime.FromGrid(new DateOnly(2027, 3, 14), new TimeOnly(3, 30)));
    }

    [Fact]
    public void Repeated_autumn_time_takes_daylight()
    {
        var t = GridTime.FromGrid(new DateOnly(2026, 11, 1), new TimeOnly(1, 30));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 8, 30, 0, TimeSpan.Zero), t);
    }

    [Fact]
    public void Viewer_date_format()
    {
        var unix = new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.Equal("12/07 05:00 PM", GridTime.ViewerDate(unix));
    }

    /// <summary>The same rules written out by hand, for a server without the time zone files.</summary>
    [Fact]
    public void Written_out_pacific_rules_match_the_existing_dates()
    {
        var zone = GridTime.PacificRules();

        Assert.Equal(TimeSpan.FromHours(-7), zone.GetUtcOffset(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero)));
        Assert.Equal(TimeSpan.FromHours(-8), zone.GetUtcOffset(new DateTimeOffset(2026, 12, 8, 3, 0, 0, TimeSpan.Zero)));
        // Clocks go back on 1 November 2026 at 02:00 daylight time (09:00 UTC) and forward on 14 March 2027 at 02:00 (10:00 UTC).
        Assert.Equal(TimeSpan.FromHours(-7), zone.GetUtcOffset(new DateTimeOffset(2026, 11, 1, 8, 59, 0, TimeSpan.Zero)));
        Assert.Equal(TimeSpan.FromHours(-8), zone.GetUtcOffset(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero)));
        Assert.Equal(TimeSpan.FromHours(-8), zone.GetUtcOffset(new DateTimeOffset(2027, 3, 14, 9, 59, 0, TimeSpan.Zero)));
        Assert.Equal(TimeSpan.FromHours(-7), zone.GetUtcOffset(new DateTimeOffset(2027, 3, 14, 10, 0, 0, TimeSpan.Zero)));
        Assert.True(zone.IsInvalidTime(new DateTime(2027, 3, 14, 2, 30, 0)));
        Assert.False(zone.IsInvalidTime(new DateTime(2027, 3, 14, 3, 30, 0)));
        Assert.True(zone.IsAmbiguousTime(new DateTime(2026, 11, 1, 1, 30, 0)));
        Assert.Equal(TimeSpan.FromHours(-7), zone.GetAmbiguousTimeOffsets(new DateTime(2026, 11, 1, 1, 30, 0)).Max());
    }

    [Fact]
    public void Written_out_pacific_rules_agree_with_the_system_zone_hour_by_hour()
    {
        var system = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var written = GridTime.PacificRules();
        for (var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero); at.Year < 2031; at = at.AddHours(1))
            Assert.Equal(system.GetUtcOffset(at), written.GetUtcOffset(at));
    }

    /// <summary>
    /// OpenSim's info id (Util.BuildFakeParcelID): bytes 0-7 the region handle, 8-9 x and 12-13 y in metres, low byte first.
    /// LandObject puts the corner of a 4 m land cell of the parcel there.
    /// </summary>
    private static Guid InfoId(ulong handle, ushort x, ushort y)
    {
        var b = new byte[16];
        BitConverter.TryWriteBytes(b.AsSpan(0, 8), handle);
        (b[8], b[9], b[12], b[13]) = ((byte)x, (byte)(x >> 8), (byte)y, (byte)(y >> 8));
        return Guid.ParseExact(Convert.ToHexString(b), "N");
    }

    [Fact]
    public void A_parcel_without_a_landing_point_lands_in_the_middle_of_the_cell_its_info_id_names()
    {
        var info = InfoId((256000UL << 32) | 256256UL, 132, 252);

        Assert.Equal((134f, 254f, 0f), EventLanding.Point(0, 0, 0, info));
        Assert.Equal((134f, 254f, 40f), EventLanding.Point(0, 0, 40, info));
        Assert.Equal((5f, 6f, 7f), EventLanding.Point(5, 6, 7, info));
        Assert.Equal((0f, 9f, 7f), EventLanding.Point(0, 9, 7, info));
        Assert.Equal((0f, 0f, 0f), EventLanding.Point(0, 0, 0, Guid.Empty));
        // A big region: positions above 255 m use the second byte.
        Assert.Equal((1022f, 770f, 0f), EventLanding.Point(0, 0, 0, InfoId(0, 1020, 768)));
    }

    [Fact]
    public void Default_kinds_are_the_spec_list()
    {
        var expected = new[]
        {
            ("Community", 18, "Discussion"), ("Club", 23, "Nightlife/Entertainment"), ("Fair", 27, "Arts and Culture"),
            ("Sale", 22, "Commercial"), ("RPG", 24, "Games/Contests"), ("Meeting", 18, "Discussion"),
            ("Open House", 22, "Commercial"), ("Class", 26, "Education"), ("Other", 29, "Miscellaneous"),
        };
        Assert.Equal(expected, SearchSettings.DefaultKinds.Select(k => (k.Name, k.Category, k.CategoryName)));
    }

    [Fact]
    public void Settings_without_kinds_use_the_defaults()
    {
        Assert.Same(SearchSettings.DefaultKinds, new SearchSettings().Kinds);
        Assert.Same(SearchSettings.DefaultKinds, new SearchSettings(EventKinds: new()).Kinds);
        var own = new SearchSettings(EventKinds: new() { new EventKind("Party", 23, "Nightlife/Entertainment") });
        Assert.Single(own.Kinds);
        Assert.Equal(10, new SearchSettings().EventLimit);

        // An old settings file without the new members still loads.
        var old = JsonSerializer.Deserialize<SearchSettings>("""{"ProgramKeys":{"a":"b"}}""")!;
        Assert.Equal(10, old.EventLimit);
        Assert.Equal(9, old.Kinds.Count);
        var round = JsonSerializer.Deserialize<SearchSettings>(JsonSerializer.Serialize(own))!;
        Assert.Equal("Party", Assert.Single(round.Kinds).Name);
        Assert.DoesNotContain("secret", new SearchSettings(new() { ["a"] = "secret" }).ToString());
    }

    [Fact]
    public void Text_check_trims_and_limits()
    {
        var ok = EventText.Check("  Dance night ", "Line one\nLine two");
        Assert.True(ok.Ok);
        Assert.Equal("Dance night", ok.Title);
        Assert.Equal("Line one\nLine two", ok.Description);
        Assert.Null(ok.ErrorKey);

        Assert.Equal("Events.TitleShort", EventText.Check("   ", "x").ErrorKey);
        Assert.Equal("Events.TitleShort", EventText.Check(null, "x").ErrorKey);
        Assert.Equal("Events.TitleShort", EventText.Check("ab", "x").ErrorKey);
        Assert.Equal("Events.TitleShort", EventText.Check(" a ", "x").ErrorKey);
        Assert.True(EventText.Check("abc", "x").Ok);
        Assert.Equal("Events.TitleLong", EventText.Check(new string('a', 61), "x").ErrorKey);
        Assert.True(EventText.Check(new string('a', 60), "x").Ok);
        Assert.Equal("Events.DescriptionLong", EventText.Check("Tea", new string('a', 1001)).ErrorKey);
        Assert.True(EventText.Check("Tea", new string('a', 1000)).Ok);
        Assert.Equal("Events.BadCharacters", EventText.Check("a\tb", "x").ErrorKey);
        Assert.Equal("Events.BadCharacters", EventText.Check("Tea", "a\u0007b").ErrorKey);

        var html = EventText.Check("<b>x</b>", "<i>y</i>");
        Assert.True(html.Ok);
        Assert.Equal("<b>x</b>", html.Title);

        var none = EventText.Check("Tea", null);
        Assert.True(none.Ok);
        Assert.Equal("", none.Description);
    }

    private static (string, int) K(string name, int cat = 23) => (name, cat);

    [Fact]
    public void Kinds_are_trimmed_and_get_their_category_name()
    {
        var r = EventKindRules.Check([("  Party  ", 23), ("Class", 26)], 10);
        Assert.True(r.Ok);
        Assert.Null(r.Error);
        Assert.Equal([("Party", 23, "Nightlife/Entertainment"), ("Class", 26, "Education")], r.Kinds.Select(k => (k.Name, k.Category, k.CategoryName)));
    }

    [Fact]
    public void Duplicate_names_ignoring_case_are_refused()
    {
        var r = EventKindRules.Check([K("Party"), K(" party ")], 10);
        Assert.False(r.Ok);
        Assert.Contains("twice", r.Error);
        Assert.Empty(r.Kinds);
    }

    [Fact]
    public void Empty_or_long_names_are_refused()
    {
        Assert.False(EventKindRules.Check([K("   ")], 10).Ok);
        Assert.False(EventKindRules.Check([K(new string('a', 41))], 10).Ok);
        Assert.True(EventKindRules.Check([K(new string('a', 40))], 10).Ok);
        Assert.False(EventKindRules.Check([K("bad	name")], 10).Ok);
    }

    [Fact]
    public void Unknown_category_is_refused()
    {
        Assert.False(EventKindRules.Check([K("Party", 21)], 10).Ok);
        Assert.False(EventKindRules.Check([K("Party", 0)], 10).Ok);
    }

    [Fact]
    public void No_kinds_or_more_than_thirty_are_refused()
    {
        Assert.False(EventKindRules.Check([], 10).Ok);
        Assert.True(EventKindRules.Check(Enumerable.Range(0, 30).Select(i => K("k" + i)).ToList(), 10).Ok);
        Assert.False(EventKindRules.Check(Enumerable.Range(0, 31).Select(i => K("k" + i)).ToList(), 10).Ok);
    }

    [Fact]
    public void Limit_outside_one_to_a_hundred_is_refused()
    {
        Assert.False(EventKindRules.Check([K("a")], 0).Ok);
        Assert.False(EventKindRules.Check([K("a")], 101).Ok);
        Assert.True(EventKindRules.Check([K("a")], 1).Ok);
        Assert.True(EventKindRules.Check([K("a")], 100).Ok);
    }

    [Fact]
    public void Viewer_categories_are_the_eleven_listed()
    {
        Assert.Equal(
        [
            (18, "Discussion"), (19, "Sports"), (20, "Live Music"), (22, "Commercial"), (23, "Nightlife/Entertainment"),
            (24, "Games/Contests"), (25, "Pageants"), (26, "Education"), (27, "Arts and Culture"),
            (28, "Charity/Support Groups"), (29, "Miscellaneous"),
        ], ViewerEventCategories.All);
        Assert.Equal("Sports", ViewerEventCategories.NameOf(19));
        Assert.Null(ViewerEventCategories.NameOf(21));
    }
}
