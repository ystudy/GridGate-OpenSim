using System.Text;
using System.Xml.Linq;
using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Config;
using GridGate.Launcher.Core.Ini;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Money;
using GridGate.Launcher.Search;
using GridGate.Region.Search;
using GridGate.Search.Wire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

/// <summary>
/// A Region Server on a grid whose money is Off, from pairing to a viewer's search: it pairs on the link, the config the
/// launcher writes for it holds the address, key and certificate pin, the region module's real client sends the copy over
/// that pinned link, and a query on the web port finds the parcel.
/// </summary>
[Collection(GridCollection.Name)]
public sealed class SearchRegionServerEndToEndTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>, IAsyncDisposable
{
    private const string ServerHost = "192.168.1.20";
    private static readonly Guid RegionId = Guid.Parse("c1000000-0000-0000-0000-0000000000c1");
    private static readonly Guid ParcelId = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid InfoId = Guid.Parse("00000000-0000-0300-8000-000080000001");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gg-search-rs-e2e-" + Guid.NewGuid().ToString("N"));
    private MoneyServiceHost? _host;
    private WebApplication? _web;
    private readonly HttpClient _http = new();
    private int _linkPort;
    private int _webPort;
    private string _fingerprint = "";
    private LauncherSettings _grid = null!;
    private MoneyPairing _pairing = null!;
    private MoneyTestDatabase _db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (_host is not null) await _host.StopAsync(CancellationToken.None);
        if (_web is not null) await _web.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class FakeJoin(JoinedGrid answer) : IGridJoinClient
    {
        public Task<JoinedGrid> ReadAsync(string host, int port, CancellationToken ct) => Task.FromResult(answer);
    }

    /// <summary>The Grid Asset Server: money Off, the link host with search's feed on it, and the web port's query endpoint.</summary>
    private async Task StartGridAsync()
    {
        _db = await maria.FreshAsync();
        await _db.EnsureSchemaAsync();
        await _db.EnsureSearchSchemaAsync();
        _linkPort = MoneyMariaDb.FreePort();
        _webPort = MoneyMariaDb.FreePort();
        _grid = _db.Settings with { Plan = OwnerPlan.GridAsset, MoneyPort = _linkPort, Money = new MoneySettings(Mode: MoneyMode.Off) };
        var dbSettings = _grid;
        var time = TimeProvider.System;
        var presence = new PresenceCheck(MoneyConnections.Robust(() => dbSettings));
        var ledger = new MoneyLedger(MoneyConnections.Money(() => dbSettings), () => _grid.Money, () => MoneyMode.Off,
            presence.IsLocalUserAsync, presence.IsKnownVisitorAsync, time);
        Directory.CreateDirectory(_dir);
        var cert = MoneyCertificate.LoadOrCreate(Path.Combine(_dir, MoneyCertificate.FileName), time);
        _fingerprint = MoneyCertificate.Fingerprint(cert);
        _pairing = new MoneyPairing(time);
        var failures = new MoneyAuthFailures(time, NullLogger<MoneyAuthFailures>.Instance);
        var pins = new RegionPins(MoneyConnections.Money(() => dbSettings), new RegionHosts(MoneyConnections.Robust(() => dbSettings)), time);
        var store = new SearchStore(() => dbSettings, time);
        var index = new SearchIndex();
        var status = new MoneyStatus();
        _host = new MoneyServiceHost(ledger, presence, () => _grid, () => MoneyMode.Off, () => true, () => cert, failures, NullLoggerFactory.Instance, status,
            _pairing, change => _grid = change(_grid), pins,
            extra: app => SearchFeedApi.MapLink(app, () => _grid, pins, failures, store, index, new SearchFeedStats(), NullLogger.Instance));
        await _host.StartAsync(Ct);
        Assert.True(status.ServiceRunning, "The link didn't start: " + status.ServiceError);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{_webPort}");
        builder.Services.AddSingleton<Func<LauncherSettings>>(() => _grid);
        builder.Services.AddSingleton<ISearchStore>(store);
        builder.Services.AddSingleton(index);
        builder.Services.AddSingleton(new SearchFeedStats());
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(new SearchRateLimiter(time));
        builder.Services.AddLogging();
        _web = builder.Build();
        SearchQueryApi.Map(_web);
        await _web.StartAsync(Ct);

        // Robust lists the Region Server's region at its address, and its map says it is online.
        await _db.AddRegion(RegionId, ServerHost, 8004);
        var maintenance = new SearchMaintenance(store, index, new OnlineRegions(RegionId),
            new ClassifiedsReader(() => dbSettings, time), time, NullLogger<SearchMaintenance>.Instance);
        await maintenance.OnceAsync(Ct);
    }

    private sealed class OnlineRegions(params Guid[] ids) : GridGate.Launcher.Core.Grid.IGridRegions
    {
        public Task<GridGate.Launcher.Core.Grid.GridRegionList> ListAsync(CancellationToken ct) =>
            Task.FromResult(new GridGate.Launcher.Core.Grid.GridRegionList([.. ids.Select(i => new GridGate.Launcher.Core.Grid.GridRegion(i, "R", 0, 0, false))], true));
    }

    /// <summary>The config the launcher writes for the Region Server's program, read back as the region module reads it.</summary>
    private static IniDocument WrittenConfig(string root, LauncherSettings regionServer)
    {
        var paths = new LauncherPaths(Path.Combine(root, "data"), Path.Combine(root, "program"), null);
        var bin = RepoBin();
        var rt = paths.RuntimeOpenSim;
        Directory.CreateDirectory(Path.Combine(rt, "config-include", "Proto", "Robust"));
        File.Copy(Path.Combine(bin, "Robust.HG.ini.proto"), Path.Combine(rt, "Robust.HG.ini.proto"));
        File.Copy(Path.Combine(bin, "config-include", "FlotsamCache.ini.example"), Path.Combine(rt, "config-include", "FlotsamCache.ini.example"));
        foreach (var f in new[] { "GridCommon.ini", "OpenSim.ini" })
            File.Copy(Path.Combine(bin, "config-include", "Proto", "Robust", f), Path.Combine(rt, "config-include", "Proto", "Robust", f));
        var osgrid = Path.Combine(rt, "config-include", "Proto", "OsGrid");
        Directory.CreateDirectory(osgrid);
        foreach (var f in Directory.EnumerateFiles(Path.Combine(bin, "config-include", "Proto", "OsGrid")))
            File.Copy(f, Path.Combine(osgrid, Path.GetFileName(f)));
        new GridConfigWriter(paths).Write(regionServer, []);
        return IniDocument.Load(Path.Combine(paths.RegionDir("Region1"), "OpenSim.ini"));
    }

    private static string RepoBin()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GridGate.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("GridGate.sln not found"), "bin");
    }

    private async Task<string[]> FoundAsync(string text)
    {
        var body = new StringBuilder("<?xml version=\"1.0\"?><methodCall><methodName>dir_places_query</methodName><params><param><value><struct>");
        foreach (var (n, v) in new[] { ("text", text), ("flags", DirFlags.IncludePG.ToString()), ("category", "-1"), ("sim_name", ""), ("query_start", "0") })
            body.Append($"<member><name>{n}</name><value><string>{System.Security.SecurityElement.Escape(v)}</string></value></member>");
        body.Append("</struct></value></param></params></methodCall>");
        using var response = await _http.PostAsync($"http://127.0.0.1:{_webPort}/search/v1/query", new StringContent(body.ToString(), Encoding.UTF8, "text/xml"), Ct);
        Assert.True(response.IsSuccessStatusCode);
        return [.. XDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).Descendants("member")
            .Where(m => m.Element("name")!.Value == "parcel_id")
            .Select(m => m.Element("value")!.Value.Trim())];
    }

    [Fact]
    public async Task Region_server_region_is_found_after_pairing()
    {
        await StartGridAsync();

        // 1. Pairing, with the grid's money Off.
        var join = new JoinedGrid("127.0.0.1", 8002, 8003, "Avalon", "http://127.0.0.1:8002/", "1.0", false, 8004, 8011,
            MoneyMode.Off, _linkPort, _fingerprint, null, _webPort);
        var rs = new LauncherSettings
        {
            Db = new DatabaseSecrets("r", "b", "o"),
            Console = new ConsoleSecrets("u", "p"),
            MachineId = "rs",
            Plan = OwnerPlan.RegionServer,
            Hostname = ServerHost,
            Join = join,
            Programs = [new ProgramSettings("Region1", 8004, 8011)],
            Regions = [new RegionSettings("Region1", "Far", RegionId, 1000, 1001, UdpPort: 8004)],
            Setup = new SetupState(OwnerCreated: true, Owner: new OwnerInfo("Ann", "Lee", Guid.NewGuid())),
        };
        var (code, _) = _pairing.Issue();
        var outcome = await new MoneyPairClient(new FakeJoin(join), TimeProvider.System).PairAsync(rs, PairingCode.Show(code), Ct);
        Assert.Null(outcome.Error);
        var paired = rs with { Money = rs.Money with { Pairing = outcome.Pairing } };

        // 2. The Region Server's own config carries what its region module needs.
        var ini = WrittenConfig(_dir, paired);
        Assert.Equal($"https://127.0.0.1:{_linkPort}/search/v1/", ini.Get("GridGateSearch", "ServiceURI"));
        Assert.Equal($"http://127.0.0.1:{_webPort}/search/v1/query", ini.Get("Search", "SearchURL"));
        using var client = new SearchFeedClient(new Uri(ini.Get("GridGateSearch", "ServiceURI")!), ini.Get("GridGateSearch", "RegionKey")!,
            ini.Get("GridGateSearch", "ServiceFingerprint"));

        // 3. Its region's copy, sent over the pinned link, 4. found by a viewer's query on the web port.
        Assert.Empty(await FoundAsync("lighthouse"));
        var feed = new RegionFeed(RegionId, "Far", 0, false, true,
            [new ParcelFeed(ParcelId, "Lighthouse Cafe", "good beer", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, InfoId)], []);
        Assert.True(await client.SendAsync(feed, Ct));

        Assert.Equal([InfoId.ToString()], await FoundAsync("lighthouse"));
    }
}
