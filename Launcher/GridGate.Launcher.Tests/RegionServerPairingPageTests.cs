using System.Net;
using System.Text.Json;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

using static GridGate.Launcher.Tests.RegionServerRig;

namespace GridGate.Launcher.Tests;

/// <summary>The pairing client, faked for the Region Server's Pairing and Money pages.</summary>
internal sealed class FakePairClient : IMoneyPairClient
{
    public PairOutcome Next { get; set; } = new(new ServerPairing("192.168.1.5", new string('A', 64), "the-key", DateTimeOffset.UtcNow), null);
    /// <summary>Runs while the pairing is "in flight", before it answers.</summary>
    public Action? During { get; set; }
    public PairingHealth Health { get; set; } = PairingHealth.Ok;
    public List<string> Codes { get; } = [];

    public Task<PairOutcome> PairAsync(LauncherSettings s, string typedCode, CancellationToken ct)
    {
        Codes.Add(typedCode);
        During?.Invoke();
        return Task.FromResult(Next);
    }

    public Task<PairingHealth> CheckAsync(LauncherSettings s, CancellationToken ct) => Task.FromResult(Health);
}

/// <summary>What the Region Server's Pairing and Money page tests share.</summary>
internal static class RegionServerRig
{
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;
    internal static readonly HtmlParser Parser = new();
    internal static readonly Guid OwnerId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    internal const string Code = "7K2M-9QXD-4HTB-ZW3R";

    internal static JoinedGrid Avalon(string host = "192.168.1.5") =>
        new(host, 8002, 8003, "Avalon", $"http://{host}:8002/", LauncherVersion.Current, false, 8004, 8006,
            MoneyMode.Play, 8000, new string('A', 64), $"http://{host}:8001/economy/");

    internal static LauncherFactory Make(FakePairClient pair, OwnerPlan plan = OwnerPlan.RegionServer, ServerPairing? pairing = null,
        IReadOnlyList<RegionSettings>? regions = null)
    {
        var f = new LauncherFactory(s => s with
        {
            Regions = regions is null ? s.Regions : [.. regions],
            SetupToken = null,
            GridName = "Avalon",
            Plan = plan,
            Join = plan == OwnerPlan.RegionServer ? Avalon() : null,
            Setup = new SetupState(WorldNamed: true, OwnerCreated: true, RegionCreated: true, Finished: true, Owner: new OwnerInfo("Estate", "Owner", OwnerId)),
            Money = new MoneySettings(Pairing: pairing),
        })
        {
            Before = TestAuth.Apply,
            ExtraServices = services =>
            {
                services.RemoveAll<IMoneyPairClient>();
                services.AddSingleton<IMoneyPairClient>(pair);
                services.RemoveAll<MoneyGate>();
                services.AddSingleton(sp => new MoneyGate(sp.GetRequiredService<Func<LauncherSettings>>(), MoneyGate.Open));
            },
        };
        TestAuth.AddStaff(f.Robust);
        return f;
    }

    /// <summary>Signed in as <paramref name="role"/>; the owner has two-factor on unless <paramref name="twoFactor"/> is false.</summary>
    internal static async Task<HttpClient> SignedInAsync(LauncherFactory f, string role = "owner", bool twoFactor = true)
    {
        var c = f.CreateClient(new() { AllowAutoRedirect = false });
        (await c.GetAsync("/__test/signin?role=" + role, Ct)).Dispose();
        if (role == "owner" && twoFactor) OwnerTwoFactorKit.Enrol(f);
        return OwnerTwoFactorKit.Track(c, f);
    }

    internal static async Task<IHtmlDocument> PageAsync(HttpClient c, string url)
    {
        using var r = await c.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return Parser.ParseDocument(await r.Content.ReadAsStringAsync(Ct));
    }

    internal static async Task<IHtmlDocument> PostToAsync(HttpClient c, string page, string handler, Dictionary<string, string> fields)
    {
        var doc = await PageAsync(c, page);
        var token = doc.QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;
        // The Gloebit form asks for the owner's current two-factor code; a test that sets TwoFactorCode itself keeps its own.
        if (handler == "Gloebit" && !fields.ContainsKey("TwoFactorCode") && OwnerTwoFactorKit.CodeFor(c) is { } code)
            fields = new(fields) { ["TwoFactorCode"] = code };
        using var r = await c.PostAsync($"{page}?handler={handler}",
            new FormUrlEncodedContent(new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = token }), Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return Parser.ParseDocument(await r.Content.ReadAsStringAsync(Ct));
    }

    internal static List<JsonElement> Audit(LauncherFactory f)
    {
        var path = Path.Combine(f.Paths.Logs, "audit.log");
        if (!File.Exists(path)) return [];
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(s).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
    }

    internal static string MainText(IHtmlDocument d) => d.QuerySelector("main")!.TextContent;

    internal static readonly Guid NearA = Guid.Parse("60000000-0000-0000-0000-000000000001");
    internal static readonly Guid NearB = Guid.Parse("60000000-0000-0000-0000-000000000002");
    internal static readonly Guid FarC = Guid.Parse("60000000-0000-0000-0000-000000000003");

    /// <summary>Two regions in program Near, one in program Far.</summary>
    internal static IReadOnlyList<RegionSettings> ThreeRegions() =>
    [
        new RegionSettings("Near", "Near A", NearA, X: 1000, UdpPort: 9001),
        new RegionSettings("Near", "Near B", NearB, X: 1001, UdpPort: 9001),
        new RegionSettings("Far", "Far C", FarC, X: 1002, UdpPort: 9002),
    ];

    internal static string[] Restarts(LauncherFactory f) =>
        f.Grid.Snapshot().Where(c => c.StartsWith("RegionPower Restart ", StringComparison.Ordinal)).ToArray();

    /// <summary>Waits until <paramref name="count"/> region restarts were asked for, then a moment more for any extra one.</summary>
    internal static async Task<string[]> RestartsAsync(LauncherFactory f, int count)
    {
        for (var i = 0; i < 100 && Restarts(f).Length < count; i++) await Task.Delay(50, Ct);
        await Task.Delay(300, Ct);
        return Restarts(f);
    }
}

/// <summary>A Region Server's Pairing page (<c>/advanced/pairing</c>; search plan 2, task 2).</summary>
public sealed class RegionServerPairingPageTests
{
    private static Task<IHtmlDocument> PostAsync(HttpClient c, string handler, Dictionary<string, string> fields) =>
        PostToAsync(c, "/advanced/pairing", handler, fields);

    [Theory]
    [InlineData(OwnerPlan.Local)]
    [InlineData(OwnerPlan.GridAsset)]
    [InlineData(OwnerPlan.Connected)]
    public async Task Pairing_page_is_404_off_region_servers(OwnerPlan plan)
    {
        await using var f = Make(new FakePairClient(), plan);

        using var r = await (await SignedInAsync(f)).GetAsync("/advanced/pairing", Ct);

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public async Task Page_shows_not_paired_whatever_the_grids_money()
    {
        await using var f = Make(new FakePairClient());

        var text = MainText(await PageAsync(await SignedInAsync(f), "/advanced/pairing"));

        Assert.Contains("Not paired", text);
    }

    [Fact]
    public async Task Pairing_page_pairs_with_grid_money_off()
    {
        var pair = new FakePairClient();
        await using var f = Make(pair);
        f.Grid.UpdateSettings(s => s with { Join = s.Join! with { Money = MoneyMode.Off } }, writeConfig: false);
        var c = await SignedInAsync(f);

        Assert.NotNull((await PageAsync(c, "/advanced/pairing")).QuerySelector("form[action*='handler=Pair']"));
        var doc = await PostAsync(c, "Pair", new() { ["Code"] = Code });

        Assert.Contains("Paired.", MainText(doc));
        Assert.Equal("the-key", f.Grid.CurrentSettings().Money.Pairing?.Key);
    }

    [Fact]
    public async Task Pairing_page_pairs_with_a_gloebit_grid_too()
    {
        await using var f = Make(new FakePairClient());
        f.Grid.UpdateSettings(s => s with { Join = s.Join! with { Money = MoneyMode.Gloebit } }, writeConfig: false);

        var doc = await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        Assert.Contains("Paired.", MainText(doc));
        Assert.NotNull(f.Grid.CurrentSettings().Money.Pairing);
    }

    [Fact]
    public async Task Money_page_links_to_pairing()
    {
        await using var f = Make(new FakePairClient());

        var doc = await PageAsync(await SignedInAsync(f), "/advanced/money");

        Assert.NotNull(doc.QuerySelector("main a[href='/advanced/pairing']"));
        Assert.Null(doc.QuerySelector("form[action*='handler=Pair']"));
    }

    [Fact]
    public async Task Closed_gate_still_offers_pairing()
    {
        var f = new LauncherFactory(s => s with
        {
            SetupToken = null,
            Plan = OwnerPlan.RegionServer,
            Join = Avalon(),
            Setup = new SetupState(WorldNamed: true, OwnerCreated: true, RegionCreated: true, Finished: true, Owner: new OwnerInfo("Estate", "Owner", OwnerId)),
        })
        {
            Before = TestAuth.Apply,
            ExtraServices = services =>
            {
                services.RemoveAll<MoneyGate>();
                services.AddSingleton(sp => new MoneyGate(sp.GetRequiredService<Func<LauncherSettings>>(), MoneyGate.Closed));
            },
        };
        await using (f)
        {
            TestAuth.AddStaff(f.Robust);
            var doc = await PageAsync(await SignedInAsync(f), "/advanced/pairing");
            Assert.NotNull(doc.QuerySelector("form[action*='handler=Pair']"));
        }
    }

    [Fact]
    public async Task Pairing_saves_and_never_audits_the_code()
    {
        var pair = new FakePairClient();
        await using var f = Make(pair);

        var doc = await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        Assert.Contains("Paired.", MainText(doc));
        Assert.Equal([Code], pair.Codes);
        Assert.Equal("the-key", f.Grid.CurrentSettings().Money.Pairing?.Key);
        var line = Assert.Single(Audit(f), a => a.GetProperty("action").GetString() == "money-pair");
        Assert.Equal("ok", line.GetProperty("result").GetString());
        Assert.DoesNotContain(Code.Replace("-", ""), line.GetRawText().Replace("-", ""));
        Assert.DoesNotContain("the-key", line.GetRawText());
    }

    [Fact]
    public async Task Pairing_restarts_each_running_region_program_once()
    {
        await using var f = Make(new FakePairClient(), regions: ThreeRegions());

        var doc = await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        Assert.Contains("Paired. Restarting this server's regions so the grid lists them in its search, and they take payments when the grid's money is on.", MainText(doc));
        var restarts = await RestartsAsync(f, 2);
        Assert.Equal(2, restarts.Length);
        Assert.Contains($"RegionPower Restart {FarC}", restarts);
        Assert.Single(restarts, c => c == $"RegionPower Restart {NearA}" || c == $"RegionPower Restart {NearB}");
    }

    [Fact]
    public async Task Pairing_leaves_a_stopped_program_stopped()
    {
        await using var f = Make(new FakePairClient(), regions: ThreeRegions());
        f.Grid.ProgramStates["Far"] = GridGate.Launcher.Core.Processes.ProcessState.Stopped;

        await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        var only = Assert.Single(await RestartsAsync(f, 1));
        Assert.True(only == $"RegionPower Restart {NearA}" || only == $"RegionPower Restart {NearB}", only);
    }

    [Fact]
    public async Task Pairing_with_no_region_running_restarts_nothing_and_says_so()
    {
        await using var f = Make(new FakePairClient(), regions: ThreeRegions());
        f.Grid.ProgramStates["Near"] = GridGate.Launcher.Core.Processes.ProcessState.Stopped;
        f.Grid.ProgramStates["Far"] = GridGate.Launcher.Core.Processes.ProcessState.Stopped;

        var doc = await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        Assert.Contains("Paired. This server's regions are listed in the grid's search once they start, and take payments when the grid's money is on.", MainText(doc));
        Assert.Empty(await RestartsAsync(f, 0));
    }

    [Fact]
    public async Task A_refused_pairing_restarts_nothing()
    {
        var pair = new FakePairClient { Next = new(null, "The Grid Asset Server didn't accept this code.") };
        await using var f = Make(pair, regions: ThreeRegions());

        await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        Assert.Empty(await RestartsAsync(f, 0));
    }

    [Fact]
    public async Task Refused_code_saves_nothing()
    {
        var pair = new FakePairClient { Next = new(null, "The Grid Asset Server didn't accept this code.") };
        await using var f = Make(pair);

        var doc = await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        Assert.Contains("The Grid Asset Server didn't accept this code.", doc.QuerySelector(".alert-danger")!.TextContent);
        Assert.Null(f.Grid.CurrentSettings().Money.Pairing);
        Assert.Contains(Audit(f), a => a.GetProperty("action").GetString() == "money-pair" && a.GetProperty("result").GetString() == "refused");
    }

    [Fact]
    public async Task Paired_page_says_when()
    {
        await using var f = Make(new FakePairClient(), pairing: new ServerPairing("192.168.1.5", new string('A', 64), "k", new DateTimeOffset(2026, 11, 14, 0, 0, 0, TimeSpan.Zero)));

        Assert.Contains("Paired on 2026-11-14.", MainText(await PageAsync(await SignedInAsync(f), "/advanced/pairing")));
    }

    [Fact]
    public async Task Changed_certificate_asks_to_pair_again()
    {
        await using var f = Make(new FakePairClient(), pairing: new ServerPairing("192.168.1.5", new string('0', 64), "k", DateTimeOffset.UtcNow));

        Assert.Contains("The grid's certificate changed: pair again.", MainText(await PageAsync(await SignedInAsync(f), "/advanced/pairing")));
    }

    [Fact]
    public async Task Check_says_what_the_grid_answered()
    {
        var pair = new FakePairClient { Health = PairingHealth.Refused };
        await using var f = Make(pair, pairing: new ServerPairing("192.168.1.5", new string('A', 64), "k", DateTimeOffset.UtcNow));

        var doc = await PostAsync(await SignedInAsync(f), "Check", []);

        Assert.Contains("The grid no longer accepts this server's key. Pair again.", MainText(doc));
    }

    [Fact]
    public async Task Unpair_clears_the_pairing()
    {
        await using var f = Make(new FakePairClient(), pairing: new ServerPairing("192.168.1.5", new string('A', 64), "k", DateTimeOffset.UtcNow));

        var doc = await PostAsync(await SignedInAsync(f), "Unpair", []);

        Assert.Null(f.Grid.CurrentSettings().Money.Pairing);
        Assert.Contains("remove it on the Grid Asset Server's Region Servers page too", MainText(doc));
        Assert.Contains(Audit(f), a => a.GetProperty("action").GetString() == "money-unpair");
    }

    [Fact]
    public async Task Unpair_restarts_each_running_region_program_once()
    {
        await using var f = Make(new FakePairClient(), pairing: new ServerPairing("192.168.1.5", new string('A', 64), "k", DateTimeOffset.UtcNow),
            regions: ThreeRegions());
        f.Grid.ProgramStates["Far"] = GridGate.Launcher.Core.Processes.ProcessState.Stopped;

        var doc = await PostAsync(await SignedInAsync(f), "Unpair", []);

        Assert.Contains("Unpaired. Restarting this server's regions so they stop using its key;", MainText(doc));
        Assert.Contains("remove it on the Grid Asset Server's Region Servers page too", MainText(doc));
        var only = Assert.Single(await RestartsAsync(f, 1));
        Assert.True(only == $"RegionPower Restart {NearA}" || only == $"RegionPower Restart {NearB}", only);
    }

    [Fact]
    public async Task Stale_join_still_offers_pairing_and_saves_the_fresh_grid_info()
    {
        var fresh = Avalon() with { MoneyFingerprint = new string('B', 64) };
        var pair = new FakePairClient
        {
            Next = new(new ServerPairing("192.168.1.5", new string('B', 64), "the-key", DateTimeOffset.UtcNow), null, fresh),
        };
        await using var f = Make(pair);
        f.Grid.UpdateSettings(s => s with { Join = s.Join! with { Money = MoneyMode.Off, MoneyFingerprint = null } }, writeConfig: false);
        var c = await SignedInAsync(f);

        Assert.NotNull((await PageAsync(c, "/advanced/pairing")).QuerySelector("form[action*='handler=Pair']"));
        await PostAsync(c, "Pair", new() { ["Code"] = Code });

        var join = f.Grid.CurrentSettings().Join!;
        Assert.Equal(MoneyMode.Play, join.Money);
        Assert.Equal(new string('B', 64), join.MoneyFingerprint);
        Assert.Equal("192.168.1.5", join.Host);
    }

    [Fact]
    public async Task Re_point_during_pairing_saves_neither()
    {
        var pair = new FakePairClient { Next = new(new ServerPairing("192.168.1.5", new string('B', 64), "the-key", DateTimeOffset.UtcNow), null, Avalon()) };
        await using var f = Make(pair);
        var elsewhere = Avalon("192.168.1.9");
        pair.During = () => f.Grid.UpdateSettings(s => s with { Join = elsewhere }, writeConfig: false);

        var doc = await PostAsync(await SignedInAsync(f), "Pair", new() { ["Code"] = Code });

        Assert.Null(f.Grid.CurrentSettings().Money.Pairing);
        Assert.Equal(elsewhere, f.Grid.CurrentSettings().Join);
        Assert.Contains("The Grid Asset Server changed while pairing. Pair again.", doc.QuerySelector(".alert-danger")!.TextContent);
    }

    [Fact]
    public async Task Partial_coverage_is_said()
    {
        var pair = new FakePairClient { Health = PairingHealth.SomeRegions };
        await using var f = Make(pair, pairing: new ServerPairing("192.168.1.5", new string('A', 64), "k", DateTimeOffset.UtcNow));

        var doc = await PostAsync(await SignedInAsync(f), "Check", []);

        Assert.Contains("The grid has confirmed only some of this server's regions.", MainText(doc));
    }

    [Fact]
    public async Task No_regions_seen_is_said()
    {
        var pair = new FakePairClient { Health = PairingHealth.NoRegions };
        await using var f = Make(pair, pairing: new ServerPairing("192.168.1.5", new string('A', 64), "k", DateTimeOffset.UtcNow));

        var doc = await PostAsync(await SignedInAsync(f), "Check", []);

        Assert.Contains("The grid accepts this server's key but hasn't confirmed any of its regions.", MainText(doc));
    }

    [Fact]
    public async Task No_regions_confirmed_with_money_off_says_they_are_in_search_already()
    {
        var pair = new FakePairClient { Health = PairingHealth.NoRegions };
        await using var f = Make(pair, pairing: new ServerPairing("192.168.1.5", new string('A', 64), "k", DateTimeOffset.UtcNow));
        f.Grid.UpdateSettings(s => s with { Join = s.Join! with { Money = MoneyMode.Off } }, writeConfig: false);

        var text = MainText(await PostAsync(await SignedInAsync(f), "Check", []));

        Assert.Contains("If they're running, they're in the grid's search already; the grid's owner confirms them on its Region Servers page, which payments need.", text);
        Assert.Contains("check that this computer's address and first region port haven't changed since pairing.", text);
    }
}
