using System.Net;
using System.Text.Json;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Money;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>
/// The grid's Region Servers page (<c>/region-servers</c>; search plan 2): the pairing code, the paired servers and the
/// regions waiting for the owner, on a Grid Asset Server in every money mode.
/// </summary>
public sealed class RegionServersPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly HtmlParser Parser = new();

    private static readonly Guid Sam = Guid.Parse("d0000000-0000-0000-0000-0000000000d5");
    private static readonly Guid Jo = Guid.Parse("d0000000-0000-0000-0000-0000000000d6");
    private static readonly Guid Welcome = Guid.Parse("e0000000-0000-0000-0000-000000000001");
    private static readonly Guid NeonPier = Guid.Parse("e0000000-0000-0000-0000-000000000002");
    private static readonly Guid Market = Guid.Parse("e0000000-0000-0000-0000-000000000003");
    private static readonly Guid Harbour = Guid.Parse("e0000000-0000-0000-0000-000000000005");
    private static readonly Guid Pond = Guid.Parse("e0000000-0000-0000-0000-000000000007");
    private static readonly Guid Cove = Guid.Parse("e0000000-0000-0000-0000-000000000011");
    private static readonly Guid Reef = Guid.Parse("e0000000-0000-0000-0000-000000000012");
    private static readonly Guid Lagoon = Guid.Parse("e0000000-0000-0000-0000-000000000013");

    private static string KeyOf(Guid server) => "server:" + server.ToString("N");

    /// <summary>A Grid Asset Server (or another plan), its money in <paramref name="mode"/>, with the link started in <paramref name="started"/> unless null.</summary>
    private static LauncherFactory Make(OwnerPlan plan = OwnerPlan.GridAsset, MoneyMode mode = MoneyMode.Off, MoneyMode? started = MoneyMode.Off,
        FakeAlerts? alerts = null, Func<MoneySettings, MoneySettings>? money = null, Func<LauncherSettings, LauncherSettings>? more = null)
    {
        var f = new LauncherFactory(s => (more ?? (x => x))(s with
        {
            SetupToken = null,
            Plan = plan,
            Setup = s.Setup with { WorldNamed = true, OwnerCreated = true, Finished = true, Owner = new OwnerInfo("Test", "Owner", TestAuth.OwnerId) },
            Money = money?.Invoke(new MoneySettings(Mode: mode)) ?? new MoneySettings(Mode: mode),
            MoneyPort = 0,
        }))
        {
            Before = TestAuth.Apply,
            ExtraServices = services =>
            {
                services.RemoveAll<IMoneyBooks>();
                services.AddSingleton<IMoneyBooks>(new FakeBooks());
                services.RemoveAll<IMoneyAlerts>();
                services.AddSingleton<IMoneyAlerts>(alerts ?? new FakeAlerts());
                services.RemoveAll<MoneyGate>();
                services.AddSingleton(sp => new MoneyGate(sp.GetRequiredService<Func<LauncherSettings>>(), MoneyGate.Open));
            },
        };
        TestAuth.AddStaff(f.Robust);
        var status = f.Services.GetRequiredService<MoneyStatus>();
        if (started is { } m) status.Started(m);
        else status.ServiceRunning = false;
        return f;
    }

    private static LauncherFactory MakeServers(Func<MoneySettings, MoneySettings>? money = null, MoneyMode mode = MoneyMode.Play) =>
        Make(mode: mode, started: mode, money: money);

    /// <summary>
    /// A Grid Asset Server running Welcome and Pond (program p1), with Sam's server (10.0.0.5) and Jo's (10.0.0.6) paired.
    /// Market Square is pinned to Jo's server but now registers from Sam's.
    /// </summary>
    private static LauncherFactory MakeGrid(FakeAlerts? alerts = null, MoneyMode mode = MoneyMode.Play)
    {
        var f = Make(mode: mode, started: mode, alerts: alerts,
            money: m => m with
            {
                PairedServers =
                [
                    new PairedServer(Sam, "10.0.0.5", new string('A', 64), DateTimeOffset.UtcNow),
                    new PairedServer(Jo, "10.0.0.6", new string('B', 64), DateTimeOffset.UtcNow),
                ],
            },
            more: s => s with { Programs = [new ProgramSettings("p1", 9000, 9001)], Regions = [new RegionSettings("p1", "Welcome", Welcome), new RegionSettings("p1", "Pond", Pond)] });
        f.MoneyRegions.States.AddRange(
        [
            new RegionState(Welcome, "Welcome", "127.0.0.1", 9000, "p1", RegionStatus.Verified),
            new RegionState(NeonPier, "Neon Pier", "10.0.0.5", 9000, KeyOf(Sam), RegionStatus.Verified),
            new RegionState(Market, "Market Square", "10.0.0.5", 9001, KeyOf(Sam), RegionStatus.Moved, KeyOf(Jo)),
            new RegionState(Harbour, "Harbour", "10.0.0.6", 9000, KeyOf(Jo), RegionStatus.NeedsUpdate),
        ]);
        f.MoneyRegions.Keys[KeyOf(Sam)] = new KeyHeard(2, DateTime.UtcNow, RegionStatus.Verified);
        f.MoneyRegions.Keys[KeyOf(Jo)] = new KeyHeard(1, DateTime.UtcNow, RegionStatus.NeedsUpdate);
        return f;
    }

    private static LauncherFactory MakeGridWithWaiting()
    {
        var f = MakeGrid();
        f.MoneyRegions.States.AddRange(
        [
            new RegionState(Cove, "Cove", "10.0.0.5", 9002, KeyOf(Sam), RegionStatus.Waiting, FirstSeen: new DateTime(2026, 11, 17, 9, 30, 0, DateTimeKind.Utc)),
            new RegionState(Reef, "Reef", "10.0.0.5", 9003, KeyOf(Sam), RegionStatus.Waiting),
            new RegionState(Lagoon, "Lagoon", "10.0.0.6", 9002, KeyOf(Jo), RegionStatus.Waiting),
        ]);
        return f;
    }

    private static async Task<HttpClient> SignedInAsync(LauncherFactory f, string role = "owner")
    {
        var c = f.CreateClient(new() { AllowAutoRedirect = false });
        (await c.GetAsync("/__test/signin?role=" + role, Ct)).Dispose();
        return c;
    }

    private static async Task<IHtmlDocument> PageAsync(HttpClient c, string url)
    {
        using var r = await c.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return Parser.ParseDocument(await r.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>Posts a handler of <c>/region-servers</c>; the antiforgery token comes from <paramref name="tokenPage"/> (a page that exists on every plan).</summary>
    private static async Task<HttpResponseMessage> PostAsync(HttpClient c, string page, string handler, Dictionary<string, string> fields, string tokenPage = "/region-servers")
    {
        var doc = await PageAsync(c, tokenPage);
        var token = doc.QuerySelector("input[name=__RequestVerificationToken]")?.GetAttribute("value");
        Assert.NotNull(token);
        var form = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = token };
        return await c.PostAsync($"{page}?handler={handler}", new FormUrlEncodedContent(form), Ct);
    }

    private static async Task<IHtmlDocument> ParseAsync(HttpResponseMessage r) => Parser.ParseDocument(await r.Content.ReadAsStringAsync(Ct));

    private static List<JsonElement> Audit(LauncherFactory f)
    {
        var path = Path.Combine(f.Paths.Logs, "audit.log");
        if (!File.Exists(path)) return [];
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(s).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
    }

    private static string MainText(IHtmlDocument d) => d.QuerySelector("main")!.TextContent;

    private static string? ErrorText(IHtmlDocument d) => d.QuerySelector(".alert-danger")?.TextContent;

    private static List<string> Results(LauncherFactory f, string action) =>
        Audit(f).Where(a => a.GetProperty("action").GetString() == action).Select(a => a.GetProperty("result").GetString()!).ToList();

    private static List<string> Targets(LauncherFactory f, string action) =>
        Audit(f).Where(a => a.GetProperty("action").GetString() == action).Select(a => a.GetProperty("target").GetString()!).ToList();

    [Theory]
    [InlineData(MoneyMode.Off)]
    [InlineData(MoneyMode.Gloebit)]
    [InlineData(MoneyMode.Play)]
    public async Task Region_servers_page_shows_in_every_money_mode(MoneyMode mode)
    {
        await using var f = MakeGrid(mode: mode);

        var doc = await PageAsync(await SignedInAsync(f, "admin"), "/region-servers");

        Assert.NotNull(doc.QuerySelector("#money-servers"));
        Assert.NotNull(doc.QuerySelector("form[action*='handler=PairingCode']"));
        Assert.Contains("10.0.0.5", doc.QuerySelector("#money-paired")!.TextContent);
        Assert.Null(doc.QuerySelector(".alert-danger"));
        // The money status of a server means something only while the grid's money is on.
        Assert.Equal(mode == MoneyMode.Play, doc.QuerySelector($"#money-server-{Sam}")!.TextContent.Contains("money protocol 2"));
    }

    [Fact]
    public async Task Region_servers_page_shows_with_money_off()
    {
        await using var f = MakeServers(mode: MoneyMode.Off);
        var c = await SignedInAsync(f);

        using var made = await PostAsync(c, "/region-servers", "PairingCode", []);

        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var after = await ParseAsync(made);
        Assert.NotNull(after.QuerySelector("#money-pairing-code code"));
        Assert.Contains("port " + f.Grid.CurrentSettings().MoneyPort, after.QuerySelector("#link-port")!.TextContent);
    }

    [Fact]
    public async Task Page_is_404_off_grid_asset()
    {
        foreach (var plan in new[] { OwnerPlan.Local, OwnerPlan.SimplePublic, OwnerPlan.RegionServer })
        {
            await using var f = Make(plan: plan, mode: MoneyMode.Play);
            using var r = await (await SignedInAsync(f)).GetAsync("/region-servers", Ct);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
    }

    [Fact]
    public async Task Link_not_running_says_so_and_changes_nothing()
    {
        await using var f = Make(started: null);
        var c = await SignedInAsync(f);

        var doc = await PageAsync(c, "/region-servers");
        Assert.Contains("The link to Region Servers isn't running; see the launcher log.", ErrorText(doc));
        Assert.Null(doc.QuerySelector("form[action*='handler=PairingCode']"));

        using var r = await PostAsync(c, "/region-servers", "PairingCode", []);

        Assert.Contains("The link to Region Servers isn't running; see the launcher log.", ErrorText(await ParseAsync(r)));
        Assert.Null(f.Services.GetRequiredService<MoneyPairing>().PendingUntil);
        Assert.Empty(Results(f, "money-pairing-code"));
    }

    [Fact]
    public async Task Pairing_code_is_refused_off_grid_asset()
    {
        await using var f = Make(plan: OwnerPlan.Local, mode: MoneyMode.Play, started: MoneyMode.Play);

        using var r = await PostAsync(await SignedInAsync(f), "/region-servers", "PairingCode", [], tokenPage: "/money");

        Assert.Contains("Region Servers pair only with a Grid Asset Server.", ErrorText(await ParseAsync(r)));
        Assert.Null(f.Services.GetRequiredService<MoneyPairing>().PendingUntil);
    }

    [Fact]
    public async Task Pairing_code_needs_admin()
    {
        await using var f = MakeServers();
        var supervisor = await SignedInAsync(f, "supervisor");

        using (var page = await supervisor.GetAsync("/region-servers", Ct))
            Assert.True(page.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Redirect, page.StatusCode.ToString());
        Assert.Null(f.Services.GetRequiredService<MoneyPairing>().PendingUntil);

        using var made = await PostAsync(await SignedInAsync(f, "admin"), "/region-servers", "PairingCode", []);

        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        Assert.NotNull(f.Services.GetRequiredService<MoneyPairing>().PendingUntil);
    }

    [Fact]
    public async Task Confirm_and_approve_move_need_owner()
    {
        await using var f = MakeGridWithWaiting();
        var admin = await SignedInAsync(f, "admin");

        var doc = await PageAsync(admin, "/region-servers");
        Assert.Empty(doc.QuerySelectorAll("form[action*='handler=ConfirmRegions'], form[action*='handler=ApproveMove'], form[action*='handler=KeepOff']"));
        using var confirm = await PostAsync(admin, "/region-servers", "ConfirmRegions", new() { ["Server"] = Sam.ToString() });
        using var approve = await PostAsync(admin, "/region-servers", "ApproveMove", new() { ["Region"] = Market.ToString(), ["Server"] = Sam.ToString() });

        Assert.Equal(HttpStatusCode.Forbidden, confirm.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
        Assert.DoesNotContain(f.MoneyRegions.Calls, x => x.StartsWith("confirm") || x.StartsWith("approve"));
    }

    [Fact]
    public async Task Audit_names_unchanged()
    {
        await using var f = MakeGridWithWaiting();
        var owner = await SignedInAsync(f);

        using (await PostAsync(owner, "/region-servers", "PairingCode", [])) { }
        using (await PostAsync(owner, "/region-servers", "PairingCancel", [])) { }
        using (await PostAsync(owner, "/region-servers", "ConfirmRegions", new() { ["Server"] = Sam.ToString() })) { }
        using (await PostAsync(owner, "/region-servers", "ApproveMove", new() { ["Region"] = Market.ToString(), ["Server"] = Sam.ToString() })) { }
        using (await PostAsync(owner, "/region-servers", "RemoveServer", new() { ["Server"] = Jo.ToString() })) { }

        var actions = Audit(f).Select(a => a.GetProperty("action").GetString()).Where(a => a != "request").ToList();
        Assert.Equal(["money-pairing-code", "money-pairing-cancel", "money-region-confirm", "money-region-move", "money-pairing-remove"], actions);
    }

    [Fact]
    public async Task Servers_list_each_ones_status_and_protocol()
    {
        await using var f = MakeGrid();

        var doc = await PageAsync(await SignedInAsync(f, "admin"), "/region-servers");

        Assert.Contains("Verified", doc.QuerySelector($"#money-server-{Sam}")!.TextContent);
        Assert.Contains("money protocol 2", doc.QuerySelector($"#money-server-{Sam}")!.TextContent);
        Assert.Contains("Needs an update", doc.QuerySelector($"#money-server-{Jo}")!.TextContent);
        Assert.Contains("money protocol 1", doc.QuerySelector($"#money-server-{Jo}")!.TextContent);
    }

    [Fact]
    public async Task Region_list_down_is_said_and_the_page_stays()
    {
        await using var f = MakeGrid();
        f.MoneyRegions.Down = true;

        var doc = await PageAsync(await SignedInAsync(f, "admin"), "/region-servers");

        Assert.NotNull(doc.QuerySelector("#money-regions-down"));
        Assert.NotNull(doc.QuerySelector("form[action*='handler=PairingCode']"));
    }

    [Fact]
    public async Task Money_page_links_waiting_rows()
    {
        await using var f = MakeGridWithWaiting();
        var doc = await PageAsync(await SignedInAsync(f), "/money");

        foreach (var id in new[] { Market, Cove, Reef, Lagoon })
        {
            var row = doc.QuerySelector($"#money-region-{id}")!;
            Assert.Equal($"/region-servers#money-region-{id}", row.QuerySelector("a[href^='/region-servers']")?.GetAttribute("href"));
            Assert.Empty(row.QuerySelectorAll("form"));
        }
        Assert.Null(doc.QuerySelector($"#money-region-{NeonPier} a[href^='/region-servers']"));
        Assert.Null(doc.QuerySelector("#money-servers"));
        Assert.Empty(doc.QuerySelectorAll("form[action*='handler=ConfirmRegions'], form[action*='handler=ApproveMove'], form[action*='handler=PairingCode']"));
    }

    [Fact]
    public async Task Staff_menu_lists_region_servers_for_admins_on_grid_asset()
    {
        await using var f = MakeGrid();
        var admin = await PageAsync(await SignedInAsync(f, "admin"), "/region-servers");
        var supervisor = await PageAsync(await SignedInAsync(f, "supervisor"), "/money");

        Assert.NotNull(admin.QuerySelector("nav a[href='/region-servers']"));
        Assert.Null(supervisor.QuerySelector("nav a[href='/region-servers']"));
    }

    [Fact]
    public async Task Pairing_code_shown_once_and_audited_without_it()
    {
        await using var f = MakeServers();
        var c = await SignedInAsync(f);

        using var made = await PostAsync(c, "/region-servers", "PairingCode", []);
        var code = (await ParseAsync(made)).QuerySelector("#money-pairing-code code")?.TextContent.Trim();

        Assert.NotNull(code);
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", code);
        var line = Assert.Single(Audit(f), a => a.GetProperty("action").GetString() == "money-pairing-code");
        Assert.DoesNotContain(code!.Replace("-", ""), line.GetRawText().Replace("-", ""));
        var again = await PageAsync(c, "/region-servers");
        Assert.Null(again.QuerySelector("#money-pairing-code"));
        Assert.NotNull(again.QuerySelector("#money-pairing-waiting"));
        Assert.DoesNotContain(code, again.DocumentElement.OuterHtml);
    }

    [Fact]
    public async Task Remove_paired_server_is_admin_only_and_audited()
    {
        var id = Guid.NewGuid();
        await using var f = MakeServers(
            money: m => m with { PairedServers = [new PairedServer(id, "192.168.1.20", new string('A', 64), DateTimeOffset.UtcNow)] });
        var c = await SignedInAsync(f);
        Assert.Contains("192.168.1.20", (await PageAsync(c, "/region-servers")).QuerySelector("#money-paired")!.TextContent);

        using (var seen = await (await SignedInAsync(f, "supervisor")).GetAsync("/region-servers", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, seen.StatusCode);

        using var r = await PostAsync(c, "/region-servers", "RemoveServer", new() { ["Server"] = id.ToString() });

        Assert.Empty(f.Grid.CurrentSettings().Money.PairedServers ?? []);
        Assert.Contains(Audit(f), a => a.GetProperty("action").GetString() == "money-pairing-remove" && a.GetProperty("target").GetString() == "192.168.1.20");
    }

    [Fact]
    public async Task Moved_region_shows_approve_and_keep_off_to_the_owner_only()
    {
        var alerts = new FakeAlerts();
        var at = DateTime.UtcNow;
        alerts.Open.Add(new MoneyAlert(4, AlertKind.RegionMoved, AlertLevel.Notice, KeyOf(Sam), Market, null, 1, at, at));
        await using var f = MakeGrid(alerts: alerts);
        var owner = await SignedInAsync(f);

        var row = (await PageAsync(owner, "/region-servers")).QuerySelector($"#money-region-{Market}")!;
        var approve = row.QuerySelector("form[action*='handler=ApproveMove']");
        Assert.NotNull(approve);
        Assert.Equal(Market.ToString(), approve.QuerySelector("input[name=Region]")?.GetAttribute("value"));
        Assert.Equal(Sam.ToString(), approve.QuerySelector("input[name=Server]")?.GetAttribute("value"));
        Assert.NotNull(row.QuerySelector("form[action*='handler=KeepOff']"));

        foreach (var role in new[] { "admin", "supervisor" })
        {
            var c = await SignedInAsync(f, role);
            if (role == "admin") Assert.Empty((await PageAsync(c, "/region-servers")).QuerySelector($"#money-region-{Market}")!.QuerySelectorAll("form"));
            using var a = await PostAsync(c, "/region-servers", "ApproveMove", new() { ["Region"] = Market.ToString(), ["Server"] = Sam.ToString() }, "/money");
            using var k = await PostAsync(c, "/region-servers", "KeepOff", new() { ["Region"] = Market.ToString() }, "/money");
            Assert.Equal(HttpStatusCode.Forbidden, a.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, k.StatusCode);
        }
        Assert.DoesNotContain(f.MoneyRegions.Calls, x => x.StartsWith("approve"));
        Assert.Single(alerts.Open);

        // Keeping it off changes no pin: it only clears the notice and is audited.
        using (var kept = await PostAsync(owner, "/region-servers", "KeepOff", new() { ["Region"] = Market.ToString() }))
            Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.DoesNotContain(f.MoneyRegions.Calls, x => x.StartsWith("approve"));
        Assert.Contains("clear 4 Test Owner", alerts.Calls);

        // A region that isn't waiting for a move can't be approved.
        using (var stale = await PostAsync(owner, "/region-servers", "ApproveMove", new() { ["Region"] = Welcome.ToString(), ["Server"] = Sam.ToString() }))
            Assert.NotNull(ErrorText(await ParseAsync(stale)));
        Assert.DoesNotContain(f.MoneyRegions.Calls, x => x.StartsWith("approve"));

        using var ok = await PostAsync(owner, "/region-servers", "ApproveMove", new() { ["Region"] = Market.ToString(), ["Server"] = Sam.ToString() });

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains($"approve {Market} {Sam}", f.MoneyRegions.Calls);
        Assert.Equal(["kept off", "approved"], Results(f, "money-region-move"));
        Assert.All(Targets(f, "money-region-move"), t => Assert.Equal("Market Square", t));
    }

    [Fact]
    public async Task Waiting_regions_show_a_confirm_button_to_the_owner_only()
    {
        await using var f = MakeGridWithWaiting();

        var doc = await PageAsync(await SignedInAsync(f), "/region-servers");

        var sam = doc.QuerySelector($"#money-server-{Sam} form[action*='handler=ConfirmRegions']")!;
        Assert.Equal(Sam.ToString(), sam.QuerySelector("input[name=Server]")?.GetAttribute("value"));
        Assert.Equal("Confirm its 2 regions", sam.QuerySelector("button")!.TextContent.Trim());
        Assert.Equal("Confirm its region", doc.QuerySelector($"#money-server-{Jo} form[action*='handler=ConfirmRegions'] button")!.TextContent.Trim());
        // A server with nothing waiting has no button.
        await using var clear = MakeGrid();
        Assert.Null((await PageAsync(await SignedInAsync(clear), "/region-servers")).QuerySelector("form[action*='handler=ConfirmRegions']"));
        // The region rows say what they wait for, and offer no keep-off.
        var row = doc.QuerySelector($"#money-region-{Cove}")!;
        Assert.Contains("Cove", row.TextContent);
        Assert.Contains("Waiting for you to confirm: first seen at Region Server at 10.0.0.5 on 2026-11-17 09:30 UTC", row.TextContent);
        Assert.Empty(row.QuerySelectorAll("form"));
        // A region whose first sight isn't known still says where it waits.
        Assert.Contains("Waiting for you to confirm: first seen at Region Server at 10.0.0.5", doc.QuerySelector($"#money-region-{Reef}")!.TextContent);
        Assert.DoesNotContain(" on 20", doc.QuerySelector($"#money-region-{Reef}")!.TextContent);

        Assert.Empty((await PageAsync(await SignedInAsync(f, "admin"), "/region-servers")).QuerySelectorAll("form[action*='handler=ConfirmRegions']"));
    }

    [Fact]
    public async Task Confirming_one_region_is_audited_as_one_region()
    {
        await using var f = MakeGridWithWaiting();

        using var ok = await PostAsync(await SignedInAsync(f), "/region-servers", "ConfirmRegions", new() { ["Server"] = Jo.ToString() });

        Assert.Equal(["1 region"], Results(f, "money-region-confirm"));
    }

    [Fact]
    public async Task Confirming_regions_is_audited_and_refused_to_admins()
    {
        await using var f = MakeGridWithWaiting();
        foreach (var role in new[] { "admin", "supervisor" })
        {
            using var denied = await PostAsync(await SignedInAsync(f, role), "/region-servers", "ConfirmRegions", new() { ["Server"] = Sam.ToString() }, "/money");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        Assert.DoesNotContain(f.MoneyRegions.Calls, x => x.StartsWith("confirm"));
        var owner = await SignedInAsync(f);

        // A server that isn't paired, or has nothing waiting, confirms nothing.
        using (var gone = await PostAsync(owner, "/region-servers", "ConfirmRegions", new() { ["Server"] = Guid.NewGuid().ToString() }))
            Assert.NotNull(ErrorText(await ParseAsync(gone)));
        f.MoneyRegions.States.RemoveAll(r => r.Status == RegionStatus.Waiting && r.KeyId == KeyOf(Jo));
        using (var none = await PostAsync(owner, "/region-servers", "ConfirmRegions", new() { ["Server"] = Jo.ToString() }))
            Assert.NotNull(ErrorText(await ParseAsync(none)));
        Assert.DoesNotContain(f.MoneyRegions.Calls, x => x.StartsWith("confirm"));

        using var ok = await PostAsync(owner, "/region-servers", "ConfirmRegions", new() { ["Server"] = Sam.ToString() });

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains($"confirm {Sam}", f.MoneyRegions.Calls);
        Assert.Equal(["2 regions"], Results(f, "money-region-confirm"));
        Assert.Equal(["10.0.0.5"], Targets(f, "money-region-confirm"));
    }

    [Fact]
    public async Task Removing_a_server_no_longer_touches_the_money_database()
    {
        await using var f = MakeGrid();
        f.MoneyRegions.Down = true; // every money call fails; the page's own region list reads fail too, so removal must not need them
        var owner = await SignedInAsync(f);
        f.MoneyRegions.Calls.Clear();

        using var r = await PostAsync(owner, "/region-servers", "RemoveServer", new() { ["Server"] = Sam.ToString() });

        Assert.DoesNotContain(f.Grid.CurrentSettings().Money.PairedServers!, p => p.Id == Sam);
        Assert.DoesNotContain("pins were kept", await r.Content.ReadAsStringAsync(Ct));
        Assert.Contains(Audit(f), a => a.GetProperty("action").GetString() == "money-pairing-remove");
    }

    [Fact]
    public async Task Approved_move_is_audited_even_when_its_notice_cant_be_cleared()
    {
        var alerts = new FakeAlerts { ClearDown = true };
        var at = DateTime.UtcNow;
        alerts.Open.Add(new MoneyAlert(4, AlertKind.RegionMoved, AlertLevel.Notice, KeyOf(Sam), Market, null, 1, at, at));
        await using var f = MakeGrid(alerts: alerts);

        using var r = await PostAsync(await SignedInAsync(f), "/region-servers", "ApproveMove", new() { ["Region"] = Market.ToString(), ["Server"] = Sam.ToString() });

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains($"approve {Market} {Sam}", f.MoneyRegions.Calls);
        Assert.Contains("clear 4 Test Owner", alerts.Calls);
        Assert.Equal(["approved"], Results(f, "money-region-move"));
        Assert.Contains("couldn't be cleared", MainText(await ParseAsync(r)));
    }
}
