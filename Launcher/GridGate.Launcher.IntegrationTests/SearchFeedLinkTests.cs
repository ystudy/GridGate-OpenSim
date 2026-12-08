using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Money;
using GridGate.Launcher.Search;
using GridGate.Search.Wire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

/// <summary>
/// A paired Region Server's region sends its search copy to the Grid Asset Server's link host over pinned HTTPS, with the
/// server's key: the real link host, on real money and search databases, with Robust's region list in the robust database.
/// Money is Off, as on a grid that runs search without money.
/// </summary>
[Collection(GridCollection.Name)]
public sealed class SearchFeedLinkTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>, IAsyncDisposable
{
    private const string HostA = "192.168.1.20";
    private const string HostB = "192.168.1.30";
    private const string KeyA = "the-key-of-paired-region-server-a-000000000000000";
    private const string KeyB = "the-key-of-paired-region-server-b-000000000000000";
    private const string LocalKey = "search-key-for-program-one-00000000000000000000";
    private static readonly Guid ServerA = Guid.Parse("a5000000-0000-0000-0000-0000000000a5");
    private static readonly Guid ServerB = Guid.Parse("b5000000-0000-0000-0000-0000000000b5");
    private static readonly Guid Own = Guid.Parse("0e000000-0000-0000-0000-00000000000e");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gg-search-link-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _logs = new();
    private MoneyServiceHost? _host;
    private WebApplication? _web;
    private HttpClient? _http;
    private MoneyTestDatabase _db = null!;
    private LauncherSettings _settings = null!;
    private readonly SearchIndex _index = new();
    private readonly FakeTimeProvider _failureClock = new(DateTimeOffset.UtcNow);
    private MoneyAuthFailures Failures { get; set; } = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public async ValueTask DisposeAsync()
    {
        _http?.Dispose();
        if (_host is not null) await _host.StopAsync(CancellationToken.None);
        if (_web is not null) await _web.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>
    /// The link host with search's feed mapped on it. Servers A and B are paired at their own addresses from port 9000; the
    /// grid's own region <see cref="Own"/> is run by local program p1, which has a search key.
    /// </summary>
    private async Task StartAsync()
    {
        _db = await maria.FreshAsync();
        await _db.EnsureSchemaAsync();
        await _db.EnsureSearchSchemaAsync();
        var port = MoneyMariaDb.FreePort();
        _settings = _db.Settings with
        {
            Plan = OwnerPlan.GridAsset,
            MoneyPort = port,
            Programs = [new ProgramSettings("p1", 8004, 8011)],
            Regions = [new RegionSettings("p1", "Home", Own, UdpPort: 8004)],
            Search = new SearchSettings(new() { ["p1"] = LocalKey }),
            Money = new MoneySettings(PairedServers:
            [
                new PairedServer(ServerA, HostA, Hash(KeyA), DateTimeOffset.UtcNow, 9000, "machine-a"),
                new PairedServer(ServerB, HostB, Hash(KeyB), DateTimeOffset.UtcNow, 9000, "machine-b"),
            ]),
        };
        var dbSettings = _settings;
        var time = TimeProvider.System;
        var loggers = LoggerFactory.Create(b => b.AddProvider(new MoneyServiceTests.QueueLoggerProvider(_logs)).SetMinimumLevel(LogLevel.Trace));
        var presence = new PresenceCheck(MoneyConnections.Robust(() => dbSettings));
        var ledger = new MoneyLedger(MoneyConnections.Money(() => dbSettings), () => _settings.Money, () => MoneyMode.Off,
            presence.IsLocalUserAsync, presence.IsKnownVisitorAsync, time);
        Directory.CreateDirectory(_dir);
        var cert = MoneyCertificate.LoadOrCreate(Path.Combine(_dir, MoneyCertificate.FileName), time);
        var fingerprint = MoneyCertificate.Fingerprint(cert);
        Failures = new MoneyAuthFailures(_failureClock, loggers.CreateLogger<MoneyAuthFailures>());
        var pins = new RegionPins(MoneyConnections.Money(() => dbSettings), new RegionHosts(MoneyConnections.Robust(() => dbSettings)), time);
        var store = new SearchStore(() => dbSettings, time);
        var status = new MoneyStatus();
        _host = new MoneyServiceHost(ledger, presence, () => _settings, () => MoneyMode.Off, () => true, () => cert, Failures, loggers, status,
            pins: pins, extra: app => SearchFeedApi.MapLink(app, () => _settings, pins, Failures, store, _index, new SearchFeedStats(), loggers.CreateLogger("search")));
        await _host.StartAsync(Ct);
        for (var tries = 1; !status.ServiceRunning && tries < 5; tries++)
        {
            port = MoneyMariaDb.FreePort();
            _settings = _settings with { MoneyPort = port };
            await _host.StartAsync(Ct);
        }
        Assert.True(status.ServiceRunning, "The link didn't start: " + status.ServiceError);
        _http = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = (_, c, _, _) => c is not null && MoneyCertificate.Fingerprint(X509CertificateLoader.LoadCertificate(c.GetRawCertData())) == fingerprint },
        }) { BaseAddress = new Uri($"https://127.0.0.1:{port}/") };
    }

    private static RegionFeed Feed(Guid region, string parcel = "Lighthouse Cafe", int objects = 0) =>
        new(region, "Far", 0, false, true,
            [new ParcelFeed(Guid.NewGuid(), parcel, "good beer", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, Guid.NewGuid())],
            [.. Enumerable.Range(0, objects).Select(i => new ObjectFeed(Guid.NewGuid(), Guid.Empty, "Chair " + i, new string('d', 200), Guid.Empty, 1, 2, 3, 0))]);

    private static HttpRequestMessage FeedRequest(RegionFeed feed, string key) => new(HttpMethod.Post, SearchFeedApi.Path)
    {
        Content = new StringContent(JsonSerializer.Serialize(feed, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"),
        Headers = { Authorization = new AuthenticationHeaderValue("GridGateRegion", key) },
    };

    private async Task<HttpStatusCode> Send(RegionFeed feed, string key)
    {
        using var resp = await _http!.SendAsync(FeedRequest(feed, key), Ct);
        return resp.StatusCode;
    }

    private int Hits(Guid region, string text)
    {
        _index.SetOnline(new HashSet<Guid> { region });
        return _index.Places(text, DirFlags.IncludePG, 0, 0).Count;
    }

    [Fact]
    public async Task Paired_server_sends_its_region()
    {
        await StartAsync();
        var region = Guid.NewGuid();
        await _db.AddRegion(region, HostA, 9000);

        Assert.Equal(HttpStatusCode.NoContent, await Send(Feed(region), KeyA));

        Assert.Equal(1, Hits(region, "lighthouse"));
        Assert.Equal("server:" + ServerA.ToString("N"), await _db.Text($"SELECT key_id FROM `search`.`search_regions` WHERE region_id = '{region}'"));
    }

    [Fact]
    public async Task Waiting_region_is_taken_for_search_not_money()
    {
        await StartAsync();
        var region = Guid.NewGuid();
        await _db.AddRegion(region, HostA, 9000);

        Assert.Equal(HttpStatusCode.NoContent, await Send(Feed(region), KeyA));
        Assert.Equal(1, await _db.Scalar($"SELECT COUNT(*) FROM `money`.`region_pins` WHERE region_id = '{region}' AND waiting = 1 AND server_id = '{ServerA:N}'"));

        using var health = new HttpRequestMessage(HttpMethod.Post, "money/v1/health")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            Headers = { Authorization = new AuthenticationHeaderValue("GridGateRegion", KeyA) },
        };
        using var resp = await _http!.SendAsync(health, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(0, (int)JsonNode.Parse(await resp.Content.ReadAsStringAsync(Ct))!["regions"]!);
    }

    [Fact]
    public async Task Moved_region_is_refused_for_search()
    {
        await StartAsync();
        var region = Guid.NewGuid();
        await _db.AddRegion(region, HostA, 9000);
        Assert.Equal(HttpStatusCode.NoContent, await Send(Feed(region), KeyA));

        // Now Robust lists it at B; it stays pinned to A until the owner approves the move.
        await _db.AddRegion(region, HostB, 9000);

        Assert.Equal(HttpStatusCode.Forbidden, await Send(Feed(region, "Moved Cafe"), KeyB));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Feed(region, "Moved Cafe"), KeyA));
        Assert.Equal(0, Hits(region, "moved"));
        Assert.Equal(ServerA.ToString("N"), await _db.Text($"SELECT server_id FROM `money`.`region_pins` WHERE region_id = '{region}'"));
    }

    [Fact]
    public async Task Own_region_is_refused_for_a_server_key()
    {
        await StartAsync();
        // A paired server re-registers the grid's own region at its address.
        await _db.AddRegion(Own, HostA, 9000);

        Assert.Equal(HttpStatusCode.Forbidden, await Send(Feed(Own), KeyA));

        Assert.Equal(0, Hits(Own, "lighthouse"));
        Assert.Equal(0, await _db.Scalar("SELECT COUNT(*) FROM `money`.`region_pins`"));
    }

    [Fact]
    public async Task Local_program_key_is_refused_on_the_link()
    {
        await StartAsync();
        await _db.AddRegion(Own, "127.0.0.1", 8004);

        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Feed(Own), LocalKey));

        Assert.Equal(0, Hits(Own, "lighthouse"));
    }

    [Fact]
    public async Task Server_key_is_refused_on_the_web_port()
    {
        await StartAsync();
        var region = Guid.NewGuid();
        await _db.AddRegion(region, HostA, 9000);
        var settings = _settings;
        var builder = WebApplication.CreateSlimBuilder();
        var port = MoneyMariaDb.FreePort();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddSingleton<Func<LauncherSettings>>(() => settings);
        builder.Services.AddSingleton<ISearchStore>(new SearchStore(() => settings, TimeProvider.System));
        builder.Services.AddSingleton(_index);
        builder.Services.AddSingleton(new SearchFeedStats());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddLogging();
        _web = builder.Build();
        SearchFeedApi.Map(_web);
        await _web.StartAsync(Ct);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };

        using var resp = await http.SendAsync(FeedRequest(Feed(region), KeyA), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal(0, Hits(region, "lighthouse"));
    }

    [Fact]
    public async Task Bad_key_counts_as_a_failure()
    {
        await StartAsync();
        var region = Guid.NewGuid();
        await _db.AddRegion(region, HostA, 9000);
        Assert.Equal(0, Failures.Tracked);

        for (var i = 0; i < MoneyAuthFailures.Limit; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(Feed(region), "not-a-key"));
        Assert.Equal(1, Failures.Tracked);

        // Past the limit a wrong key waits as it does for money; the right key never does.
        var watch = Stopwatch.StartNew();
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Feed(region), "not-a-key"));
        Assert.True(watch.Elapsed >= MoneyAuthFailures.SlowDown - TimeSpan.FromMilliseconds(50), $"answered after {watch.Elapsed}");
        Assert.Equal(HttpStatusCode.NoContent, await Send(Feed(region), KeyA));
        Assert.DoesNotContain(_logs, l => l.Contains("not-a-key"));
    }

    [Fact]
    public async Task Big_copy_within_limits_is_taken_on_the_link()
    {
        await StartAsync();
        var region = Guid.NewGuid();
        await _db.AddRegion(region, HostA, 9000);
        var feed = Feed(region, objects: 4000);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(feed, JsonSerializerOptions.Web).Length > 900_000);

        Assert.Equal(HttpStatusCode.NoContent, await Send(feed, KeyA));

        Assert.Equal(1, Hits(region, "lighthouse"));
        Assert.Equal(4000, await _db.Scalar($"SELECT COUNT(*) FROM `search`.`search_objects` WHERE region_id = '{region}'"));
    }
}
