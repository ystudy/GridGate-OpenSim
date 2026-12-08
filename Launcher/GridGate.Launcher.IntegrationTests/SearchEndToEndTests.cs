using System.Text;
using System.Xml.Linq;
using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Search;
using GridGate.Region.Search;
using GridGate.Search.Wire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

/// <summary>
/// The region module's real feed client (compiled in from addon-modules/GridGateSearch) against the launcher's real search
/// service over HTTP on a real database: what a region sends is what a viewer's query finds.
/// </summary>
[Collection(GridCollection.Name)]
public sealed class SearchEndToEndTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>, IAsyncDisposable
{
    private const string Key = "search-key-for-program-one-00000000000000000000";
    private static readonly Guid RegionId = Guid.Parse("a1000000-0000-0000-0000-0000000000a1");
    private static readonly Guid ParcelId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid InfoId = Guid.Parse("00000000-0000-0300-8000-000080000000");

    private WebApplication? _app;
    private readonly HttpClient _http = new();
    private int _port;
    private EventStore? _events;
    private EventReloads? _reloads;
    private SearchIndex? _index;
    private WebApplicationFactory<Program>? _site;
    private string? _siteRoot;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (_site is not null) await _site.DisposeAsync();
        if (_app is not null) await _app.DisposeAsync();
        if (_siteRoot is not null) try { Directory.Delete(_siteRoot, true); } catch (IOException) { }
    }

    private sealed class OnlineRegions(params Guid[] ids) : IGridRegions
    {
        public Task<GridRegionList> ListAsync(CancellationToken ct) =>
            Task.FromResult(new GridRegionList([.. ids.Select(i => new GridRegion(i, "R", 0, 0, false))], true));
    }

    /// <summary>The launcher's two search endpoints on a real port, over a fresh database, with the region marked online as Robust's map would.</summary>
    private async Task StartAsync()
    {
        var db = await maria.FreshAsync();
        await db.EnsureSearchSchemaAsync();
        await ClassifiedsReaderTests.MakeTableAsync(db);
        var settings = db.Settings with
        {
            Programs = [new ProgramSettings("p1", 9001, 9101)],
            Regions = [new RegionSettings("p1", "One", RegionId)],
            Search = new SearchSettings(new() { ["p1"] = Key }),
        };
        var time = TimeProvider.System;
        var store = new SearchStore(() => settings, time);
        var index = _index = new SearchIndex();
        _events = new EventStore(() => settings, time);
        _reloads = new EventReloads(_events, index, time, () => settings);

        var builder = WebApplication.CreateSlimBuilder();
        _port = MoneyMariaDb.FreePort();
        builder.WebHost.UseUrls($"http://127.0.0.1:{_port}");
        builder.Services.AddSingleton<Func<LauncherSettings>>(() => settings);
        builder.Services.AddSingleton<ISearchStore>(store);
        builder.Services.AddSingleton(index);
        builder.Services.AddSingleton(new GridGate.Launcher.Search.SearchFeedStats());
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(new SearchRateLimiter(time));
        builder.Services.AddLogging();
        _app = builder.Build();
        SearchFeedApi.Map(_app);
        SearchQueryApi.Map(_app);
        await _app.StartAsync(Ct);

        // Robust's map says the region is online: one maintenance pass marks it so.
        var maintenance = new SearchMaintenance(store, index, new OnlineRegions(RegionId),
            new ClassifiedsReader(() => settings, time), time, NullLogger<SearchMaintenance>.Instance);
        await maintenance.OnceAsync(Ct);
    }

    private SearchFeedClient Client(string key) => new(new Uri($"http://127.0.0.1:{_port}/search/v1/"), key, fingerprint: null);

    private static RegionFeed Feed(string parcelName) =>
        new(RegionId, "One", 0, false, true,
            [new ParcelFeed(ParcelId, parcelName, "good beer", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, InfoId)], []);

    private async Task<string> PlacesAsync(string text)
    {
        var body = new StringBuilder("<?xml version=\"1.0\"?><methodCall><methodName>dir_places_query</methodName><params><param><value><struct>");
        foreach (var (n, v) in new[] { ("text", text), ("flags", DirFlags.IncludePG.ToString()), ("category", "-1"), ("sim_name", ""), ("query_start", "0") })
            body.Append($"<member><name>{n}</name><value><string>{System.Security.SecurityElement.Escape(v)}</string></value></member>");
        body.Append("</struct></value></param></params></methodCall>");
        using var response = await _http.PostAsync($"http://127.0.0.1:{_port}/search/v1/query", new StringContent(body.ToString(), Encoding.UTF8, "text/xml"), Ct);
        Assert.True(response.IsSuccessStatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private async Task<string[]> EventNamesAsync()
    {
        var body = new StringBuilder("<?xml version=\"1.0\"?><methodCall><methodName>dir_events_query</methodName><params><param><value><struct>");
        foreach (var (n, v) in new[] { ("text", "u|0|"), ("flags", DirFlags.IncludePG.ToString()), ("query_start", "0") })
            body.Append($"<member><name>{n}</name><value><string>{System.Security.SecurityElement.Escape(v)}</string></value></member>");
        body.Append("</struct></value></param></params></methodCall>");
        using var response = await _http.PostAsync($"http://127.0.0.1:{_port}/search/v1/query", new StringContent(body.ToString(), Encoding.UTF8, "text/xml"), Ct);
        Assert.True(response.IsSuccessStatusCode);
        return [.. XDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).Descendants("member")
            .Where(m => m.Element("name")!.Value == "name").Select(m => m.Element("value")!.Value.Trim())];
    }

    private static string[] ParcelIds(string xml) =>
        [.. XDocument.Parse(xml).Descendants("member")
            .Where(m => m.Element("name")!.Value == "parcel_id")
            .Select(m => m.Element("value")!.Value.Trim())];

    [Fact]
    public async Task Client_send_then_viewer_query_finds_it()
    {
        await StartAsync();
        using var client = Client(Key);

        Assert.Empty(ParcelIds(await PlacesAsync("lighthouse")));
        Assert.True(await client.SendAsync(Feed("Lighthouse Cafe"), Ct));

        Assert.Equal([InfoId.ToString()], ParcelIds(await PlacesAsync("lighthouse")));
    }

    [Fact]
    public async Task Wrong_key_is_refused_end_to_end()
    {
        await StartAsync();
        string? why = null;
        using var client = new SearchFeedClient(new Uri($"http://127.0.0.1:{_port}/search/v1/"), "not-the-key", fingerprint: null, w => why = w);

        Assert.False(await client.SendAsync(Feed("Lighthouse Cafe"), Ct));

        Assert.Equal("HTTP 401", why);
        Assert.Empty(ParcelIds(await PlacesAsync("lighthouse")));
    }

    // Not through the website: this host serves only the feed and query endpoints, so the event goes in and comes down through the
    // store. The resident page save path is covered by MyEventsTests, the staff page by StaffEventsTests.
    [Fact]
    public async Task A_stored_event_is_found_by_the_viewer_query_until_it_is_taken_down()
    {
        await StartAsync();
        using var client = Client(Key);
        var poster = Guid.NewGuid();
        var feed = new RegionFeed(RegionId, "One", 0, false, true,
            [new ParcelFeed(ParcelId, "Lighthouse Cafe", "good beer", 0x1000, 0, 512, 0, Guid.Empty, poster, Guid.Empty, false, 1, 2, 3, Guid.Empty, false, InfoId)], []);
        Assert.True(await client.SendAsync(feed, Ct));

        // The place comes from the region's feed, as the posting form's list does; the event is then stored and search reloaded.
        var place = Assert.Single(await _events!.PlacesAsync(poster, [], Ct));
        Assert.Equal("Lighthouse Cafe", place.ParcelName);
        var start = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        var id = await _events.AddAsync(new EventRow(0, poster, "Beer night", "Come along", "Club", 23, start, 60, place.RegionId,
            place.ParcelId, place.ParcelName, place.X, place.Y, place.Z, 0, false, null, null), Ct);
        await _reloads!.ReloadAsync(Ct);
        Assert.Equal(["Beer night"], await EventNamesAsync());

        // Staff take it down: the viewer's list no longer has it.
        Assert.True(await _events.TakeDownAsync(id, "Test Admin", "not allowed", Ct));
        await _reloads.ReloadAsync(Ct);
        Assert.Empty(await EventNamesAsync());
    }

    /// <summary>The real launcher website, in process, reading the same index the feed endpoint above fills (the feed is not behind its own network rule here).</summary>
    private HttpClient SiteClient()
    {
        _siteRoot = Path.Combine(Path.GetTempPath(), "gg-search-e2e-" + Guid.NewGuid().ToString("N"));
        var paths = new LauncherPaths(Path.Combine(_siteRoot, "data"), Path.Combine(_siteRoot, "program"), null);
        var store = new SettingsStore(paths.SettingsFile);
        var seed = store.LoadOrCreate();
        store.Save(seed with
        {
            GridName = "Avalon",
            SetupToken = null,
            Setup = seed.Setup with { OwnerCreated = true, Finished = true, Owner = new OwnerInfo("Test", "Owner", Guid.NewGuid()) },
        });
        var index = _index!;
        _site = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("GRIDGATE_DATA", paths.Data);
            b.UseSetting("GRIDGATE_OPENSIM", paths.OpenSimProgram);
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<SearchIndex>();
                services.AddSingleton(index);
                // The search copy is filled by the feed endpoint, not by the website's own regular pass.
                services.RemoveAll<IHostedService>();
            });
        });
        return _site.CreateClient();
    }

    // The whole chain for an object: a region's flagged object goes through the real feed client and endpoint into MariaDB and the
    // index, and a signed-out visitor to the grid's /search page finds it, as a General listing.
    [Fact]
    public async Task A_flagged_object_sent_by_a_region_is_found_on_the_search_page()
    {
        await StartAsync();
        using var client = Client(Key);
        var feed = new RegionFeed(RegionId, "One", 0, false, true,
            [new ParcelFeed(ParcelId, "Lighthouse Cafe", "good beer", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, InfoId)],
            [new ObjectFeed(Guid.NewGuid(), ParcelId, "Zeppelin lamp", "", Guid.NewGuid(), 10, 20, 30, 0)]);
        Assert.True(await client.SendAsync(feed, Ct));

        using var site = SiteClient();
        using var response = await site.GetAsync("/search?kind=objects&q=zeppelin", Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.True(response.IsSuccessStatusCode, $"/search answered {(int)response.StatusCode}");
        Assert.Contains("Zeppelin lamp", html);
        Assert.Contains("hop://", html);
    }
}
