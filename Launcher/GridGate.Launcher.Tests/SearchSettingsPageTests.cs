using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Search;
using GridGate.Search.Wire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>The staff Search settings page (<c>/advanced/search</c>): event kinds, the event limit and what search is doing.</summary>
public sealed class SearchSettingsPageTests : IAsyncLifetime
{
    private static readonly Guid Sender = Guid.Parse("50000000-0000-0000-0000-000000000001");
    private static readonly Guid Silent = Guid.Parse("50000000-0000-0000-0000-000000000002");
    private static readonly Guid Poster = Guid.Parse("07000000-0000-0000-0000-0000000000bb");

    // Noon in Los Angeles (UTC-8) on 10 December 2030.
    private static readonly DateTimeOffset Now = new(2030, 12, 10, 20, 0, 0, TimeSpan.Zero);

    private sealed class FakeSends : ISearchStore
    {
        public List<(Guid RegionId, string Name, long ReceivedAt)> Sends { get; } = [];
        public Task SaveRegionAsync(string keyId, RegionFeed feed, string checksum, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<(RegionFeed Feed, long LastOnline)>> LoadAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(RegionFeed, long)>>([]);
        public Task MarkOnlineAsync(IReadOnlyCollection<Guid> online, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<Guid>> DropRegionsOfflineSinceAsync(long cutoffUnix, CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);
        public Task<IReadOnlyList<(Guid RegionId, string Name, long ReceivedAt)>> SendsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(Guid, string, long)>>(Sends.ToList());
    }

    private readonly FakeSends _store = new();
    private readonly FakeEventStore _events;
    private readonly LauncherFactory _f;

    public SearchSettingsPageTests() : this(null) { }

    private SearchSettingsPageTests(OwnerPlan? plan)
    {
        _events = new FakeEventStore(() => _f!.Time.GetUtcNow());
        _f = Make(plan);
    }

    private LauncherFactory Make(OwnerPlan? plan) => new(s => s with
    {
        SetupToken = null,
        Setup = s.Setup with { OwnerCreated = true, Finished = true },
        Plan = plan,
        Programs = [new ProgramSettings("p1", 9001, 9101)],
        Regions = [new RegionSettings("p1", "Sunset", Sender)],
        Search = new SearchSettings(new() { ["p1"] = "search-key-for-region-one-0000000000000000000000" }),
    })
    {
        Before = TestAuth.Apply,
        ExtraServices = services =>
        {
            services.RemoveAll<ISearchStore>();
            services.AddSingleton<ISearchStore>(_store);
            services.RemoveAll<IEventStore>();
            services.AddSingleton<IEventStore>(_events);
        },
    };

    public ValueTask InitializeAsync()
    {
        TestAuth.AddStaff(_f.Robust);
        _f.Time.SetUtcNow(Now);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _f.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> SignedInAsync(string role)
    {
        var client = _f.CreateClient(new() { AllowAutoRedirect = false });
        using var r = await client.GetAsync("/__test/signin?role=" + role, Ct);
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        return client;
    }

    private static async Task<IHtmlDocument> DocAsync(HttpClient client, string url) =>
        new HtmlParser().ParseDocument(await client.GetStringAsync(url, Ct));

    /// <summary>Every field the form would send as it stands.</summary>
    private static Dictionary<string, string> FormOf(IHtmlDocument doc)
    {
        var form = new Dictionary<string, string>();
        var root = doc.QuerySelector("form#search-settings-form")!;
        foreach (var input in root.QuerySelectorAll("input[name]").Cast<IHtmlInputElement>())
        {
            if (input.Type == "checkbox") { if (input.IsChecked) form[input.Name!] = input.Value ?? ""; }
            else form[input.Name!] = input.Value ?? "";
        }
        foreach (var select in root.QuerySelectorAll("select[name]").Cast<IHtmlSelectElement>())
            form[select.Name!] = select.Value ?? "";
        return form;
    }

    private static async Task<(HttpResponseMessage Response, string Body)> SaveAsync(HttpClient client, Action<Dictionary<string, string>> edit)
    {
        var doc = await DocAsync(client, "/advanced/search");
        var form = FormOf(doc);
        edit(form);
        form["__RequestVerificationToken"] = doc.QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;
        var r = await client.PostAsync("/advanced/search", new FormUrlEncodedContent(form), Ct);
        return (r, await r.Content.ReadAsStringAsync(Ct));
    }

    private List<JsonElement> Audit(string action)
    {
        var path = Path.Combine(_f.Paths.Logs, "audit.log");
        if (!File.Exists(path)) return [];
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(s).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).Where(e => e.GetProperty("action").GetString() == action).ToList();
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin")]
    public async Task Owner_and_admin_see_the_page(string role)
    {
        using var client = await SignedInAsync(role);

        using var r = await client.GetAsync("/advanced/search", Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task A_supervisor_does_not_get_the_page()
    {
        using var client = await SignedInAsync("supervisor");

        using var r = await client.GetAsync("/advanced/search", Ct);

        Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
    }

    [Theory]
    [InlineData(OwnerPlan.RegionServer)]
    [InlineData(OwnerPlan.Connected)]
    public async Task Not_there_on_a_region_server(OwnerPlan plan)
    {
        await using var f = Make(plan);
        TestAuth.AddStaff(f.Robust);
        using var client = f.CreateClient(new() { AllowAutoRedirect = false });
        using (await client.GetAsync("/__test/signin?role=admin", Ct)) { }

        using var r = await client.GetAsync("/advanced/search", Ct);

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public async Task Shows_the_kinds_and_limit()
    {
        using var client = await SignedInAsync("admin");

        var doc = await DocAsync(client, "/advanced/search");

        var names = doc.QuerySelectorAll("input[name$='.Name']").Cast<IHtmlInputElement>().Select(i => i.Value).Where(v => v != "").ToList();
        Assert.Equal(SearchSettings.DefaultKinds.Select(k => k.Name), names);
        Assert.Equal(9, names.Count);
        Assert.Equal("10", ((IHtmlInputElement)doc.QuerySelector("input[name=Limit]")!).Value);
        Assert.Equal("23", FormOf(doc)["Rows[1].Category"]);
    }

    [Fact]
    public async Task Saving_kinds_and_limit_changes_settings_and_audits()
    {
        // One place the guest owns, so their event form shows.
        _events.Parcels.Add(new EventPlace(Sender, "Sunset", Guid.NewGuid(), "Cottage", 10, 20, 30, TestAuth.GuestId, Guid.Empty, false));
        var search = _f.Services.GetRequiredService<SearchIndex>();
        search.ReplaceRegion(Sender, new RegionFeed(Sender, "Sunset", 0, false, true, [], []));
        search.SetOnline(new HashSet<Guid> { Sender });
        using var client = await SignedInAsync("admin");

        var (r, _) = await SaveAsync(client, form =>
        {
            form["Rows[1].Name"] = "Dance club";
            form["Rows[9].Name"] = "Workshop";
            form["Rows[9].Category"] = "26";
            form["Limit"] = "5";
        });

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var s = _f.Grid.CurrentSettings().Search;
        Assert.Equal(5, s.EventLimit);
        Assert.Equal(10, s.Kinds.Count);
        Assert.Equal(new EventKind("Dance club", 23, "Nightlife/Entertainment"), s.Kinds[1]);
        Assert.Equal(new EventKind("Workshop", 26, "Education"), s.Kinds[9]);
        Assert.DoesNotContain(s.Kinds, k => k.Name == "Club");
        // The program keys stay.
        Assert.Single(s.Keys);

        var entry = Assert.Single(Audit("search-settings"));
        Assert.Equal("kinds: Club → Dance club, +Workshop; limit 10 → 5", entry.GetProperty("target").GetString());

        // The resident's event form now offers the new name.
        using var guest = _f.CreateClient(new() { AllowAutoRedirect = false });
        using (await guest.GetAsync("/__test/guest-signin", Ct)) { }
        var form = await DocAsync(guest, "/guest/events/edit");
        Assert.Contains("Dance club", form.Body!.TextContent);
        Assert.DoesNotContain("Club\n", form.Body.TextContent);
    }

    [Fact]
    public async Task Removing_a_row_drops_the_kind()
    {
        using var client = await SignedInAsync("admin");

        await SaveAsync(client, form => form["Rows[8].Remove"] = "true");

        var kinds = _f.Grid.CurrentSettings().Search.Kinds;
        Assert.Equal(8, kinds.Count);
        Assert.DoesNotContain(kinds, k => k.Name == "Other");
        Assert.Equal("kinds: -Other", Assert.Single(Audit("search-settings")).GetProperty("target").GetString());
    }

    [Fact]
    public async Task A_bad_list_is_refused_and_kept_as_typed()
    {
        using var client = await SignedInAsync("admin");

        var (r, body) = await SaveAsync(client, form =>
        {
            form["Rows[1].Name"] = "club";
            form["Rows[9].Name"] = "Club";
            form["Limit"] = "7";
        });

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("twice", body);
        var s = _f.Grid.CurrentSettings().Search;
        Assert.Equal(10, s.EventLimit);
        Assert.Equal("Club", s.Kinds[1].Name);
        Assert.Empty(Audit("search-settings"));
        var doc = new HtmlParser().ParseDocument(body);
        var form2 = FormOf(doc);
        Assert.Equal("club", form2["Rows[1].Name"]);
        Assert.Equal("Club", form2["Rows[9].Name"]);
        Assert.Equal("7", form2["Limit"]);
    }

    [Fact]
    public async Task A_limit_out_of_range_is_refused()
    {
        using var client = await SignedInAsync("admin");

        var (_, body) = await SaveAsync(client, form => form["Limit"] = "101");

        Assert.Contains("limit must be from 1 to 100", body);
        Assert.Equal(10, _f.Grid.CurrentSettings().Search.EventLimit);
    }

    [Fact]
    public async Task An_event_keeps_its_category_name_after_its_kind_is_removed()
    {
        _events.Seed(new EventRow(0, Poster, "Dance night", "About it", "Club", 23, Now.AddDays(1).ToUnixTimeSeconds(), 60, Sender,
            Guid.NewGuid(), "Cottage", 10, 20, 30, 0, false, null, null));
        var index = _f.Services.GetRequiredService<SearchIndex>();
        index.ReplaceRegion(Sender, new RegionFeed(Sender, "Sunset", 0, false, true, [], []));
        index.SetOnline(new HashSet<Guid> { Sender });
        await _f.Services.GetRequiredService<EventReloads>().ReloadAsync(Ct);
        Assert.Equal("Nightlife/Entertainment", index.Event(1, Now.ToUnixTimeSeconds())!.CategoryName);
        using var client = await SignedInAsync("admin");

        // Club is row 1; remove it.
        await SaveAsync(client, form => form["Rows[1].Remove"] = "true");
        await _f.Services.GetRequiredService<EventReloads>().ReloadAsync(Ct);

        Assert.DoesNotContain(_f.Grid.CurrentSettings().Search.Kinds, k => k.Name == "Club");
        Assert.Equal("Nightlife/Entertainment", index.Event(1, Now.ToUnixTimeSeconds())!.CategoryName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ten")]
    public async Task A_missing_or_non_numeric_limit_is_refused(string limit)
    {
        using var client = await SignedInAsync("admin");

        var (r, body) = await SaveAsync(client, form => { form["Limit"] = limit; form["Rows[1].Name"] = "Dance club"; });

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("limit must be from 1 to 100", body);
        Assert.Equal(10, _f.Grid.CurrentSettings().Search.EventLimit);
        Assert.Equal("Club", _f.Grid.CurrentSettings().Search.Kinds[1].Name);
        Assert.Empty(Audit("search-settings"));
        Assert.Equal("Dance club", FormOf(new HtmlParser().ParseDocument(body))["Rows[1].Name"]);
    }

    [Fact]
    public async Task The_limit_box_is_required()
    {
        using var client = await SignedInAsync("admin");

        var doc = await DocAsync(client, "/advanced/search");

        Assert.NotNull(doc.QuerySelector("input[name=Limit]")!.GetAttribute("required"));
    }

    [Fact]
    public async Task Clearing_an_existing_kinds_name_is_refused_and_kept_as_typed()
    {
        using var client = await SignedInAsync("admin");

        var (r, body) = await SaveAsync(client, form => { form["Rows[1].Name"] = "  "; form["Limit"] = "7"; });

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("tick Remove", body);
        Assert.Equal(10, _f.Grid.CurrentSettings().Search.EventLimit);
        Assert.Equal(9, _f.Grid.CurrentSettings().Search.Kinds.Count);
        Assert.Empty(Audit("search-settings"));
        Assert.Equal("7", FormOf(new HtmlParser().ParseDocument(body))["Limit"]);
    }

    [Fact]
    public async Task Status_card_counts_and_regions()
    {
        var index = _f.Services.GetRequiredService<SearchIndex>();
        var parcel = new ParcelFeed(Guid.NewGuid(), "The Pub", "good beer", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, Guid.NewGuid());
        var other = new ParcelFeed(Guid.NewGuid(), "The Shop", "wares", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, Guid.NewGuid());
        var obj = new ObjectFeed(Guid.NewGuid(), parcel.ParcelId, "Fountain", "wet", Guid.NewGuid(), 1, 2, 3, 0);
        index.ReplaceRegion(Sender, new RegionFeed(Sender, "Sunset", 0, false, true, [parcel, other], [obj]));
        index.SetOnline(new[]
        {
            new GridGate.Launcher.Core.Grid.GridRegion(Sender, "Sunset", 1000, 1000),
            new GridGate.Launcher.Core.Grid.GridRegion(Silent, "Quiet Cove", 1001, 1000),
        });
        _events.Seed(new EventRow(0, Poster, "Dance night", "About it", "Club", 23, Now.AddDays(1).ToUnixTimeSeconds(), 60, Sender,
            parcel.ParcelId, "Cottage", 10, 20, 30, 0, false, null, null));
        await _f.Services.GetRequiredService<EventReloads>().ReloadAsync(Ct);
        // 2030-12-10 11:30 in Los Angeles.
        _store.Sends.Add((Sender, "Sunset", new DateTimeOffset(2030, 12, 10, 19, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds()));
        using var client = await SignedInAsync("admin");

        var doc = await DocAsync(client, "/advanced/search");

        var card = doc.QuerySelector("#search-status")!;
        Assert.Equal("2", card.QuerySelector("[data-count=places]")!.TextContent.Trim());
        Assert.Equal("1", card.QuerySelector("[data-count=objects]")!.TextContent.Trim());
        Assert.Equal("1", card.QuerySelector("[data-count=events]")!.TextContent.Trim());
        var sending = card.QuerySelector("#search-sending")!.TextContent;
        Assert.Contains("Sunset", sending);
        Assert.Contains("2030-12-10 11:30", sending);
        Assert.DoesNotContain("Quiet Cove", sending);
        var notSending = card.QuerySelector("#search-not-sending")!.TextContent;
        Assert.Contains("Quiet Cove", notSending);
        Assert.DoesNotContain("Sunset", notSending);
    }

    [Fact]
    public async Task Refused_sends_are_counted()
    {
        using var client = await SignedInAsync("admin");
        var before = await DocAsync(client, "/advanced/search");
        Assert.Equal("0", before.QuerySelector("[data-refused=key]")!.TextContent.Trim());
        using var req = new HttpRequestMessage(HttpMethod.Post, "/search/v1/feed")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("GridGateRegion", "not-a-key");
        using var refused = await _f.CreateClient().SendAsync(req, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        var after = await DocAsync(client, "/advanced/search");

        Assert.Equal("1", after.QuerySelector("[data-refused=key]")!.TextContent.Trim());
        Assert.Equal("0", after.QuerySelector("[data-refused=too-large]")!.TextContent.Trim());
    }

    [Fact]
    public void Refused_counts_by_reason_and_remembers_the_last_time()
    {
        var stats = new SearchFeedStats(_f.Time);
        Assert.Null(stats.Last);
        stats.Refused("key");
        stats.Refused("key");
        stats.Refused("invalid");
        Assert.Equal(2, stats.Counts["key"]);
        Assert.Equal(1, stats.Counts["invalid"]);
        Assert.Equal(0, stats.Counts["region"]);
        Assert.Equal(0, stats.Counts["too-large"]);
        Assert.Equal(Now, stats.Last);
    }
}
