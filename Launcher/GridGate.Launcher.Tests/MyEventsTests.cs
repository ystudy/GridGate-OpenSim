using System.Net;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using GridGate.Launcher.Core.Grid;
using GridGate.Search.Wire;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>A resident's Events pages: the list, the post / edit form, cancel and copy forward.</summary>
public sealed class MyEventsTests : IAsyncLifetime
{
    private static readonly Guid Me = TestAuth.GuestId;
    private static readonly Guid Other = Guid.Parse("06000000-0000-0000-0000-0000000000aa");
    private static readonly Guid Sunset = Guid.Parse("50000000-0000-0000-0000-000000000001");
    private static readonly Guid Rocky = Guid.Parse("50000000-0000-0000-0000-000000000002");
    private static readonly Guid Gone = Guid.Parse("50000000-0000-0000-0000-000000000003");
    private static readonly Guid Club = Guid.Parse("90000000-0000-0000-0000-000000000001");
    private static readonly Guid Cottage = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid Hall = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    private static readonly Guid Other1 = Guid.Parse("a0000000-0000-0000-0000-000000000003");
    private static readonly Guid Elsewhere = Guid.Parse("a0000000-0000-0000-0000-000000000004");

    // Noon in Los Angeles (UTC-8) on 10 December 2030.
    private static readonly DateTimeOffset Now = new(2030, 12, 10, 20, 0, 0, TimeSpan.Zero);

    private readonly FakeEventStore _store;
    private readonly LauncherFactory _f;

    public MyEventsTests()
    {
        _store = new FakeEventStore(() => _f!.Time.GetUtcNow());
        _f = new LauncherFactory(s => s with { SetupToken = null, Setup = s.Setup with { OwnerCreated = true, Finished = true } })
        {
            Before = TestAuth.Apply,
            ExtraServices = services =>
            {
                services.RemoveAll<IEventStore>();
                services.AddSingleton<IEventStore>(_store);
            },
        };
    }

    public ValueTask InitializeAsync()
    {
        TestAuth.AddStaff(_f.Robust);
        _f.Time.SetUtcNow(Now);
        _store.Parcels.AddRange(
        [
            new EventPlace(Sunset, "Sunset", Cottage, "Cottage", 10, 20, 30, Me, Guid.Empty, false),
            new EventPlace(Rocky, "Rocky", Hall, "Club house", 11, 21, 31, Club, Club, true),
            new EventPlace(Sunset, "Sunset", Other1, "Someone else's", 1, 2, 3, Other, Guid.Empty, false),
            new EventPlace(Gone, "Gone", Elsewhere, "Offline plot", 1, 2, 3, Me, Guid.Empty, false),
        ]);
        var index = _f.Services.GetRequiredService<SearchIndex>();
        foreach (var r in new[] { Sunset, Rocky })
            index.ReplaceRegion(r, new RegionFeed(r, "R", 0, false, true, [], []));
        index.SetOnline(new HashSet<Guid> { Sunset, Rocky });
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _f.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> GuestAsync()
    {
        var client = _f.CreateClient(new() { AllowAutoRedirect = false });
        using var r = await client.GetAsync("/__test/guest-signin", Ct);
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        return client;
    }

    private static async Task<IHtmlDocument> DocAsync(HttpClient client, string url) =>
        new HtmlParser().ParseDocument(await client.GetStringAsync(url, Ct));

    private static string Token(IHtmlDocument doc) => doc.QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string token, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = token;
        return client.PostAsync(url, new FormUrlEncodedContent(form), Ct);
    }

    /// <summary>A start one day on at 6 pm grid time, an hour and a half, in the Cottage, unless <paramref name="with"/> says otherwise.</summary>
    private static Dictionary<string, string> Form(Action<Dictionary<string, string>>? with = null)
    {
        var form = new Dictionary<string, string>
        {
            ["Title"] = "Dance night", ["Description"] = "Come along", ["Kind"] = "Club", ["Date"] = "2030-12-11", ["Time"] = "18:00",
            ["Hours"] = "1", ["Minutes"] = "30", ["ParcelId"] = Cottage.ToString(),
        };
        with?.Invoke(form);
        return form;
    }

    private async Task<HttpResponseMessage> SaveAsync(HttpClient client, Dictionary<string, string> form, string url = "/guest/events/edit")
    {
        var token = Token(await DocAsync(client, "/guest/events/edit"));
        return await PostAsync(client, url, token, form);
    }

    /// <summary>The form's places as "Region — Parcel": each option under its region's group.</summary>
    private static IEnumerable<string> PlaceChoices(IHtmlDocument doc) =>
        doc.QuerySelectorAll("select[name=ParcelId] optgroup option").Select(o => o.ParentElement!.GetAttribute("label") + " — " + o.TextContent.Trim());

    private static string Error(IHtmlDocument doc) => doc.QuerySelector("#event-error")?.TextContent.Trim() ?? "";

    private EventRow Mine(string title = "Dance", long? start = null, int minutes = 60, Guid? poster = null, bool cancelled = false, string? takenDownBy = null) =>
        new(0, poster ?? Me, title, "About it", "Club", 23, start ?? Now.AddDays(1).ToUnixTimeSeconds(), minutes, Sunset, Cottage, "Cottage",
            10, 20, 30, 0, cancelled, takenDownBy, takenDownBy is null ? null : "no");

    private long Listed() => _f.Services.GetRequiredService<SearchIndex>().Events("u||", DirFlags.IncludePG, Now.ToUnixTimeSeconds(), 0).Count;

    [Fact]
    public async Task Signed_out_goes_to_sign_in()
    {
        using var client = _f.CreateClient(new() { AllowAutoRedirect = false });
        foreach (var url in new[] { "/guest/events", "/guest/events/edit" })
        {
            using var r = await client.GetAsync(url, Ct);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.Equal("/guest/sign-in", r.Headers.Location is { IsAbsoluteUri: true } u ? u.AbsolutePath : r.Headers.Location?.OriginalString.Split('?')[0]);
        }
    }

    [Fact]
    public async Task Form_lists_owned_and_group_land()
    {
        _f.Groups.SetLandGroups(Me, Club);
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit");

        Assert.Equal(["Rocky — Club house", "Sunset — Cottage"], PlaceChoices(doc));
        Assert.Equal(["Community", "Club", "Fair", "Sale", "RPG", "Meeting", "Open House", "Class", "Other"],
            doc.QuerySelectorAll("select[name=Kind] option").Select(o => o.TextContent.Trim()));
        Assert.Equal(96, doc.QuerySelectorAll("select[name=Time] option").Length);
        Assert.Null(doc.QuerySelector("#event-groups-down"));
    }

    [Fact]
    public async Task Default_kinds_show_translated()
    {
        using var client = await GuestAsync();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("de");

        var doc = await DocAsync(client, "/guest/events/edit");

        var options = doc.QuerySelectorAll("select[name=Kind] option");
        Assert.Equal(SearchSettings.DefaultKinds.Select(k => k.Name), options.Select(o => o.GetAttribute("value")));
        Assert.Equal("Gemeinschaft", options[0].TextContent.Trim());
        Assert.All(options, o => Assert.DoesNotContain("EventKind.", o.TextContent));
        Assert.DoesNotContain(options, o => o.TextContent.Trim() == o.GetAttribute("value") && o.GetAttribute("value") == "Community");
    }

    [Fact]
    public async Task Custom_kind_shows_as_typed()
    {
        _f.Store.Save(_f.Store.LoadOrCreate() with
        {
            Search = _f.Store.LoadOrCreate().Search with { EventKinds = [new EventKind("Dance Party", 23, "Nightlife/Entertainment"), new EventKind("Class", 26, "Education")] },
        });
        using var client = await GuestAsync();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("de");

        var doc = await DocAsync(client, "/guest/events/edit");

        var options = doc.QuerySelectorAll("select[name=Kind] option");
        Assert.Equal("Dance Party", options[0].TextContent.Trim());
        Assert.Equal("Dance Party", options[0].GetAttribute("value"));
        Assert.Equal("Kurs", options[1].TextContent.Trim());
    }

    [Fact]
    public async Task An_event_whose_kind_was_removed_asks_for_a_kind()
    {
        var mine = _store.Seed(Mine() with { Kind = "Retired kind" });
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit/" + mine.Id);

        var pick = doc.QuerySelector("select[name=Kind] option[disabled]")!;
        Assert.Equal("Pick a kind", pick.TextContent.Trim());
        Assert.NotNull(pick.GetAttribute("selected"));
        Assert.DoesNotContain(doc.QuerySelectorAll("select[name=Kind] option[selected]"), o => o.GetAttribute("disabled") is null);

        // Saving without choosing sends no kind.
        using var r = await PostAsync(client, "/guest/events/edit/" + mine.Id, Token(doc), Form(f => f.Remove("Kind")));
        var after = new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Pick one of the kinds in the list.", Error(after));
        Assert.Equal("Retired kind", Assert.Single(_store.Rows).Kind);
    }

    [Fact]
    public async Task Places_are_grouped_by_region()
    {
        _store.Parcels.Add(new EventPlace(Sunset, "Sunset", Guid.NewGuid(), "Beach", 5, 5, 5, Me, Guid.Empty, false));
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit");

        var groups = doc.QuerySelectorAll("select[name=ParcelId] optgroup");
        Assert.Equal(["Sunset"], groups.Select(g => g.GetAttribute("label")));
        Assert.Equal(["Beach", "Cottage"], groups[0].QuerySelectorAll("option").Select(o => o.TextContent.Trim()));
    }

    [Fact]
    public async Task A_few_places_need_no_filter_box()
    {
        AddParcels(Pages.Guest.EventEditModel.PlaceFilterFrom - 1);
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit");

        Assert.Equal(Pages.Guest.EventEditModel.PlaceFilterFrom, doc.QuerySelectorAll("select[name=ParcelId] option").Length);
        Assert.Null(doc.QuerySelector("#event-place-filter"));
    }

    [Fact]
    public async Task Many_places_get_a_filter_box_and_still_save()
    {
        var far = AddParcels(2000);
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit");

        var box = doc.QuerySelector("#event-place-filter");
        Assert.NotNull(box);
        Assert.Equal("Find a place by region or parcel name", box.GetAttribute("placeholder"));
        Assert.Equal("No place matches", box.GetAttribute("data-none"));
        Assert.Equal("event-place", box.GetAttribute("aria-controls"));
        Assert.NotNull(doc.QuerySelector("script[src^='/js/place-filter.js']"));
        Assert.Equal(2001, doc.QuerySelectorAll("select[name=ParcelId] option").Length);

        using var r = await PostAsync(client, "/guest/events/edit", Token(doc), Form(f => f["ParcelId"] = far.ToString()));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal(far, Assert.Single(_store.Rows).ParcelId);
    }

    /// <summary>Gives the guest <paramref name="count"/> more parcels on Rocky; returns the last one's id.</summary>
    private Guid AddParcels(int count)
    {
        var last = Guid.Empty;
        for (var i = 0; i < count; i++)
        {
            last = Guid.NewGuid();
            _store.Parcels.Add(new EventPlace(Rocky, "Rocky", last, $"Plot {i:D4}", 1, 2, 3, Me, Guid.Empty, false));
        }
        return last;
    }

    [Fact]
    public async Task Plain_group_member_gets_no_group_land()
    {
        // A member of the group whose roles lack the powers: the groups service names no land group for them.
        _f.Groups.SetLandGroups(Me);
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit");

        Assert.Equal(["Sunset — Cottage"], PlaceChoices(doc));
    }

    [Fact]
    public async Task Groups_service_down_lists_owned_land_and_says_so()
    {
        _f.Groups.SetLandGroups(Me, Club);
        _f.Groups.FailAfter(0);
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit");

        Assert.Equal(["Sunset — Cottage"], PlaceChoices(doc));
        Assert.NotNull(doc.QuerySelector("#event-groups-down"));
    }

    [Fact]
    public async Task No_parcels_says_how_events_work()
    {
        _store.Parcels.Clear();
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit");

        Assert.NotNull(doc.QuerySelector("#event-no-land"));
        Assert.Null(doc.QuerySelector("select[name=ParcelId]"));
        Assert.Null(doc.QuerySelector("#event-title"));
    }

    [Fact]
    public async Task Save_lists_the_event_and_reloads_search()
    {
        using var client = await GuestAsync();
        Assert.Equal(0, Listed());

        using var r = await SaveAsync(client, Form());

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/guest/events", r.Headers.Location?.OriginalString);
        var row = Assert.Single(_store.Rows);
        Assert.Equal((Me, "Dance night", "Come along", "Club", 23, Cottage, Sunset, "Cottage"),
            (row.PosterId, row.Title, row.Description, row.Kind, row.Category, row.ParcelId, row.RegionId, row.ParcelName));
        Assert.Equal((10f, 20f, 30f, 90), (row.X, row.Y, row.Z, row.Minutes));
        // 18:00 on 11 December in Los Angeles is 02:00 UTC on the 12th.
        Assert.Equal(new DateTimeOffset(2030, 12, 12, 2, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), row.StartUtc);
        Assert.Equal(1, Listed());
        var list = await DocAsync(client, "/guest/events");
        Assert.Contains("Dance night", list.Body!.TextContent);
        Assert.Contains("1 of 10 upcoming events", list.Body.TextContent);
    }

    [Fact]
    public async Task Editing_changes_the_event_and_reloads_search()
    {
        var mine = _store.Seed(Mine());
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events/edit/" + mine.Id));

        var doc = await DocAsync(client, "/guest/events/edit/" + mine.Id);
        Assert.Equal("Dance", doc.QuerySelector("input[name=Title]")!.GetAttribute("value"));
        Assert.Equal("2030-12-11", doc.QuerySelector("input[name=Date]")!.GetAttribute("value"));
        using var r = await PostAsync(client, "/guest/events/edit/" + mine.Id, token, Form(f => f["Title"] = "Renamed"));

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var row = Assert.Single(_store.Rows);
        Assert.Equal((mine.Id, "Renamed"), (row.Id, row.Title));
        Assert.Equal(1, Listed());
    }

    [Fact]
    public async Task Past_start_is_refused()
    {
        using var client = await GuestAsync();

        using var r = await SaveAsync(client, Form(f => (f["Date"], f["Time"]) = ("2030-12-10", "11:45")));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal("The event must start in the future.", Error(doc));
        Assert.Equal("Dance night", doc.QuerySelector("input[name=Title]")!.GetAttribute("value")); // the fields stay
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task Start_more_than_a_year_ahead_is_refused()
    {
        using var client = await GuestAsync();

        using var r = await SaveAsync(client, Form(f => f["Date"] = "2031-12-12"));

        Assert.Equal("The event can start at most one year from now.", Error(new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct))));
        Assert.Empty(_store.Rows);
    }

    [Theory]
    [InlineData("192", "0")] // eight days
    [InlineData("0", "10")]
    [InlineData("0", "0")]
    public async Task Length_out_of_range_is_refused(string hours, string minutes)
    {
        using var client = await GuestAsync();

        using var r = await SaveAsync(client, Form(f => (f["Hours"], f["Minutes"]) = (hours, minutes)));

        Assert.Equal("An event lasts from 15 minutes up to 7 days.", Error(new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct))));
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task Seven_days_exactly_is_allowed()
    {
        using var client = await GuestAsync();

        using var r = await SaveAsync(client, Form(f => (f["Hours"], f["Minutes"]) = ("168", "0")));

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal(10080, Assert.Single(_store.Rows).Minutes);
    }

    [Fact]
    public async Task Bad_text_is_refused_with_its_own_words()
    {
        using var client = await GuestAsync();

        using var r = await SaveAsync(client, Form(f => f["Title"] = "ab"));

        Assert.Equal("The title needs at least 3 characters.", Error(new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct))));
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task Eleventh_upcoming_event_is_refused()
    {
        for (var i = 0; i < 10; i++) _store.Seed(Mine("Event " + i, start: Now.AddDays(2 + i).ToUnixTimeSeconds()));
        using var client = await GuestAsync();

        using var r = await SaveAsync(client, Form());

        Assert.Equal("You already have 10 upcoming events. Cancel one or wait for one to end.", Error(new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct))));
        Assert.Equal(10, _store.Rows.Count);
        Assert.Contains("10 of 10 upcoming events", (await DocAsync(client, "/guest/events")).Body!.TextContent);
    }

    [Fact]
    public async Task Parcel_no_longer_yours_is_refused_on_save()
    {
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events/edit"));
        _store.Parcels.RemoveAll(p => p.ParcelId == Cottage);

        using var r = await PostAsync(client, "/guest/events/edit", token, Form());

        Assert.Equal("You can no longer hold events on that parcel. Pick another place.", Error(new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct))));
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task Parcel_on_an_offline_region_is_refused()
    {
        using var client = await GuestAsync();

        using var r = await SaveAsync(client, Form(f => f["ParcelId"] = Elsewhere.ToString()));

        Assert.Equal("You can no longer hold events on that parcel. Pick another place.", Error(new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct))));
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task Someone_elses_event_is_404()
    {
        var theirs = _store.Seed(Mine("Theirs", poster: Other));
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events"));

        using var edit = await client.GetAsync("/guest/events/edit/" + theirs.Id, Ct);
        using var copy = await client.GetAsync("/guest/events/edit?copy=" + theirs.Id, Ct);
        using var save = await PostAsync(client, "/guest/events/edit/" + theirs.Id, token, Form());
        using var cancel = await PostAsync(client, "/guest/events?handler=cancel", token, new() { ["id"] = theirs.Id.ToString() });
        using var copyPost = await PostAsync(client, "/guest/events?handler=copy", token, new() { ["id"] = theirs.Id.ToString() });

        Assert.All(new[] { edit, copy, save, cancel, copyPost }, r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Equal("Theirs", Assert.Single(_store.Rows).Title);
        Assert.False(Assert.Single(_store.Rows).Cancelled);
    }

    [Fact]
    public async Task Taken_down_event_is_404_to_edit_and_ended_or_cancelled_go_back_to_the_list()
    {
        var down = _store.Seed(Mine("Down", takenDownBy: "Test Admin"));
        var cancelled = _store.Seed(Mine("Cancelled", cancelled: true));
        var ended = _store.Seed(Mine("Ended", start: Now.AddDays(-2).ToUnixTimeSeconds()));
        using var client = await GuestAsync();

        using var a = await client.GetAsync("/guest/events/edit/" + down.Id, Ct);
        using var b = await client.GetAsync("/guest/events/edit/" + cancelled.Id, Ct);
        using var c = await client.GetAsync("/guest/events/edit/" + ended.Id, Ct);

        Assert.Equal(HttpStatusCode.NotFound, a.StatusCode);
        Assert.Equal((HttpStatusCode.Redirect, "/guest/events"), (b.StatusCode, b.Headers.Location?.OriginalString));
        Assert.Equal((HttpStatusCode.Redirect, "/guest/events"), (c.StatusCode, c.Headers.Location?.OriginalString));
    }

    [Fact]
    public async Task List_shows_states_upcoming_first_and_only_30_days_of_the_past()
    {
        _store.Seed(Mine("Soon", start: Now.AddDays(1).ToUnixTimeSeconds()));
        _store.Seed(Mine("Later", start: Now.AddDays(3).ToUnixTimeSeconds()));
        _store.Seed(Mine("Dropped", start: Now.AddDays(2).ToUnixTimeSeconds(), cancelled: true));
        _store.Seed(Mine("Pulled", start: Now.AddDays(4).ToUnixTimeSeconds(), takenDownBy: "Test Admin"));
        _store.Seed(Mine("Last week", start: Now.AddDays(-7).ToUnixTimeSeconds()));
        _store.Seed(Mine("Long ago", start: Now.AddDays(-45).ToUnixTimeSeconds()));
        _store.Seed(Mine("Not mine", poster: Other));
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events");

        var rows = doc.QuerySelectorAll("#my-events tbody tr").ToList();
        Assert.Equal(["Soon", "Dropped", "Later", "Pulled", "Last week"], rows.Select(r => r.QuerySelector(".event-title")!.TextContent.Trim()));
        Assert.Equal(["Listed", "Cancelled", "Listed", "Taken down by staff", "Ended"], rows.Select(r => r.QuerySelector(".event-state")!.TextContent.Trim()));
        Assert.Contains("2 of 10 upcoming events", doc.Body!.TextContent);
        // Only an upcoming, listed event can be edited or cancelled; every row can be copied.
        Assert.Equal([true, false, true, false, false], rows.Select(r => r.QuerySelector("a.event-edit") is not null));
        Assert.Equal([true, false, true, false, false], rows.Select(r => r.QuerySelector("form[action$='handler=cancel']") is not null));
        Assert.Equal([true, true, true, false, true], rows.Select(r => r.QuerySelector("form[action$='handler=copy']") is not null));
    }

    [Fact]
    public async Task Times_are_grid_time_with_a_local_time_hook()
    {
        _store.Seed(Mine(start: new DateTimeOffset(2030, 12, 12, 2, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()));
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events");

        var time = doc.QuerySelector("#my-events time[data-local]")!;
        Assert.Equal("2030-12-12T02:00:00Z", time.GetAttribute("datetime"));
        Assert.Contains("2030-12-11 18:00", time.TextContent);
        Assert.Contains(doc.QuerySelectorAll("script"), s => s.GetAttribute("src")!.StartsWith("/js/local-time.js", StringComparison.Ordinal));
        // The "grid time" words belong to the grid time, so the script puts "your time" after them, not between the two.
        var label = time.NextElementSibling!;
        Assert.Equal("grid time", label.TextContent.Trim());
        Assert.True(label.ClassList.Contains("grid-time-label"));
        var script = await client.GetStringAsync("/js/local-time.js", Ct);
        Assert.Contains("grid-time-label", script);
    }

    [Fact]
    public async Task Cancel_removes_it_from_search()
    {
        var mine = _store.Seed(Mine());
        await _f.Services.GetRequiredService<GridGate.Launcher.Search.EventReloads>().ReloadAsync(Ct);
        Assert.Equal(1, Listed());
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events"));

        using var r = await PostAsync(client, "/guest/events?handler=cancel", token, new() { ["id"] = mine.Id.ToString() });

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.True(Assert.Single(_store.Rows).Cancelled);
        Assert.Equal(0, Listed());
        Assert.Contains("Cancelled", (await DocAsync(client, "/guest/events")).QuerySelector(".event-state")!.TextContent);
    }

    [Fact]
    public async Task Copy_forward_fills_a_week_later()
    {
        var mine = _store.Seed(Mine("Weekly", start: new DateTimeOffset(2030, 12, 12, 2, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), minutes: 150));
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events"));

        using var r = await PostAsync(client, "/guest/events?handler=copy", token, new() { ["id"] = mine.Id.ToString() });

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/guest/events/edit?copy=" + mine.Id, r.Headers.Location?.OriginalString);
        var doc = await DocAsync(client, r.Headers.Location!.OriginalString);
        Assert.Equal("Weekly", doc.QuerySelector("input[name=Title]")!.GetAttribute("value"));
        Assert.Equal("2030-12-18", doc.QuerySelector("input[name=Date]")!.GetAttribute("value"));
        Assert.Equal("18:00", doc.QuerySelector("select[name=Time] option[selected]")!.GetAttribute("value"));
        Assert.Equal(("2", "30"), (doc.QuerySelector("input[name=Hours]")!.GetAttribute("value"), doc.QuerySelector("input[name=Minutes]")!.GetAttribute("value")));
        Assert.Equal(Cottage.ToString(), doc.QuerySelector("select[name=ParcelId] option[selected]")!.GetAttribute("value"));
        Assert.Single(_store.Rows); // nothing saved yet
        // Saving it posts a new event; it does not change the old one.
        using var save = await PostAsync(client, "/guest/events/edit", Token(doc), Form(f => f["Date"] = "2030-12-18"));
        Assert.Equal(2, _store.Rows.Count);
    }

    [Fact]
    public async Task Copy_forward_of_an_event_weeks_ago_fills_the_next_week_still_to_come()
    {
        // 6 pm grid time on 12 November: four weeks on is 6 pm on 10 December, later today (it is noon).
        var old = _store.Seed(Mine("Weekly", start: new DateTimeOffset(2030, 11, 13, 2, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()));
        // 11 am grid time on 3 December: a week on is 11 am today, already past, so it is the week after.
        var morning = _store.Seed(Mine("Morning", start: new DateTimeOffset(2030, 12, 3, 19, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()));
        using var client = await GuestAsync();

        var a = await DocAsync(client, "/guest/events/edit?copy=" + old.Id);
        var b = await DocAsync(client, "/guest/events/edit?copy=" + morning.Id);

        Assert.Equal("2030-12-10", a.QuerySelector("input[name=Date]")!.GetAttribute("value"));
        Assert.Equal("18:00", a.QuerySelector("select[name=Time] option[selected]")!.GetAttribute("value"));
        Assert.Equal("2030-12-17", b.QuerySelector("input[name=Date]")!.GetAttribute("value"));
        Assert.Equal("11:00", b.QuerySelector("select[name=Time] option[selected]")!.GetAttribute("value"));
    }

    [Fact]
    public async Task List_says_so_when_the_search_database_is_down()
    {
        _store.Down = new TimeoutException("down");
        using var client = await GuestAsync();

        using var r = await client.GetAsync("/guest/events", Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Events can't be reached right now. Try again in a minute.", doc.QuerySelector("#events-unavailable")!.TextContent.Trim());
        Assert.NotNull(doc.QuerySelector("#avatar-tabs"));
    }

    [Fact]
    public async Task Form_says_so_when_the_search_database_is_down_on_open_and_on_save()
    {
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events/edit"));
        _store.Down = new TimeoutException("down");

        using var open = await client.GetAsync("/guest/events/edit", Ct);
        using var save = await PostAsync(client, "/guest/events/edit", token, Form());

        foreach (var r in new[] { open, save })
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var doc = new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct));
            Assert.NotNull(doc.QuerySelector("#event-unavailable"));
            Assert.Null(doc.QuerySelector("#event-title"));
        }
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task Cancel_says_so_when_the_search_database_is_down()
    {
        var mine = _store.Seed(Mine());
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events"));
        _store.Down = new TimeoutException("down");

        using var r = await PostAsync(client, "/guest/events?handler=cancel", token, new() { ["id"] = mine.Id.ToString() });

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        _store.Down = null;
        var doc = await DocAsync(client, "/guest/events");
        Assert.Contains("Events can't be reached right now.", doc.QuerySelector(".error-box")?.TextContent ?? "");
        Assert.Null(doc.QuerySelector(".notice"));
    }

    [Fact]
    public async Task A_save_whose_reload_fails_still_counts_as_saved()
    {
        using var client = await GuestAsync();
        var token = Token(await DocAsync(client, "/guest/events/edit"));
        _store.CurrentDown = new TimeoutException("down");

        using var r = await PostAsync(client, "/guest/events/edit", token, Form());

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/guest/events", r.Headers.Location?.OriginalString);
        Assert.Single(_store.Rows);
    }

    [Fact]
    public async Task Copy_from_a_parcel_no_longer_held_makes_the_resident_pick_a_place()
    {
        var mine = _store.Seed(Mine());
        _store.Parcels.RemoveAll(p => p.ParcelId == Cottage);
        _store.Parcels.Add(new EventPlace(Rocky, "Rocky", Hall, "Club house", 1, 2, 3, Me, Guid.Empty, false));
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events/edit?copy=" + mine.Id);

        var chosen = doc.QuerySelector("select[name=ParcelId] option[selected]")!;
        Assert.Equal("", chosen.GetAttribute("value"));
        Assert.True(chosen.HasAttribute("disabled"));
        Assert.Equal("Pick a place", chosen.TextContent.Trim());
        Assert.Equal(["Rocky — Club house"], PlaceChoices(doc));
    }

    [Fact]
    public async Task Markup_in_the_title_shows_as_text()
    {
        _store.Seed(Mine("<b>Bold</b> & <script>alert(1)</script>"));
        using var client = await GuestAsync();

        var list = await DocAsync(client, "/guest/events");

        Assert.Equal("<b>Bold</b> & <script>alert(1)</script>", list.QuerySelector(".event-title")!.TextContent.Trim());
        Assert.Null(list.QuerySelector(".event-title b"));
        Assert.Empty(list.QuerySelectorAll("#my-events script"));
    }

    [Fact]
    public async Task Events_tab_is_on_the_avatar_tabs()
    {
        using var client = await GuestAsync();

        var doc = await DocAsync(client, "/guest/events");

        Assert.Contains(doc.QuerySelectorAll("#avatar-tabs a"), a => a.GetAttribute("href") == "/guest/events");
        Assert.Equal("avatar-tab-events", doc.QuerySelector("#avatar-tabs a[aria-current=page]")!.Id);
        Assert.Equal("avatar-tab-events", (await DocAsync(client, "/guest/events/edit")).QuerySelector("#avatar-tabs a[aria-current=page]")!.Id);
        Assert.Contains(doc.QuerySelectorAll("a"), a => a.GetAttribute("href") == "/guest/events");
        Assert.Contains((await DocAsync(client, "/guest")).QuerySelectorAll("#avatar-things a"), a => a.GetAttribute("href") == "/guest/events");
    }

    [Theory]
    [InlineData(OwnerPlan.RegionServer)]
    [InlineData(OwnerPlan.Connected)]
    public async Task Pages_are_404_on_a_region_server_plan(OwnerPlan plan)
    {
        await using var f = new LauncherFactory(s => s with
        {
            Plan = plan,
            Connected = plan == OwnerPlan.Connected ? new ConnectedGrid("osgrid", "OSGrid", "http://login.osgrid.org/", "http://login.osgrid.org/", "http://grid.osgrid.org/", "http://gatekeeper.osgrid.org:8002/") : null,
            SetupToken = null,
            Setup = s.Setup with { OwnerCreated = true, Finished = true },
        })
        { Before = TestAuth.Apply };
        TestAuth.AddStaff(f.Robust);
        using var client = f.CreateClient(new() { AllowAutoRedirect = false });
        using var signIn = await client.GetAsync("/__test/guest-signin", Ct);

        foreach (var url in new[] { "/guest/events", "/guest/events/edit" })
        {
            using var r = await client.GetAsync(url, Ct);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
    }
}
