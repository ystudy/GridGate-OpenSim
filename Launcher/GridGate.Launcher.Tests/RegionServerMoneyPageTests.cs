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

/// <summary>A Region Server's Money page (<c>/advanced/money</c>; money plan 3, task 6): the Gloebit app. Pairing is on its own page.</summary>
public sealed class RegionServerMoneyPageTests
{
    private static Task<IHtmlDocument> PostAsync(HttpClient c, string handler, Dictionary<string, string> fields) =>
        PostToAsync(c, "/advanced/money", handler, fields);

    // ---- Gloebit on a Region Server (money plan 4, task 5) ----

    private static readonly GloebitSettings GApp = new("sandbox", "0b9e3c2a-1111-4c5d-8e9f-0123456789ab", "7d3f9a10-2222-4b6c-9d8e-fedcba987654", "RS Owner");

    private static LauncherFactory GloebitGrid(GloebitSettings? app = null, IReadOnlyList<RegionSettings>? regions = null)
    {
        var f = Make(new FakePairClient(), regions: regions);
        f.Grid.UpdateSettings(s => s with { Join = s.Join! with { Money = MoneyMode.Gloebit }, Money = s.Money with { Gloebit = app } }, writeConfig: false);
        return f;
    }

    [Fact]
    public async Task Gloebit_grid_shows_the_app_form_not_pairing()
    {
        await using var f = GloebitGrid();

        var doc = await PageAsync(await SignedInAsync(f), "/advanced/money");

        Assert.Contains("The grid uses Gloebit.", MainText(doc));
        Assert.DoesNotContain("paired", doc.QuerySelector("h1")!.TextContent);
        Assert.NotNull(doc.QuerySelector("form[action*='handler=Gloebit']"));
        Assert.Null(doc.QuerySelector("form[action*='handler=Pair']"));
        Assert.Contains("These regions refuse payments until this computer's Gloebit app is saved.", MainText(doc));
    }

    [Fact]
    public async Task Region_server_saves_its_own_gloebit_app()
    {
        await using var f = GloebitGrid();
        var c = await SignedInAsync(f);

        var doc = await PostAsync(c, "Gloebit", new()
        {
            ["Environment"] = "sandbox", ["Key"] = GApp.Key, ["Secret"] = GApp.Secret, ["OwnerName"] = "RS Owner", ["OwnerEmail"] = "",
        });

        Assert.Equal(GApp, f.Grid.CurrentSettings().Money.Gloebit);
        Assert.Contains("Saved.", MainText(doc));
        var html = (await PageAsync(c, "/advanced/money")).DocumentElement.OuterHtml;
        Assert.DoesNotContain(GApp.Secret, html);
        Assert.DoesNotContain(GApp.Key, html);
        var line = Assert.Single(Audit(f), a => a.GetProperty("action").GetString() == "money-gloebit");
        Assert.DoesNotContain(GApp.Secret, line.GetRawText());
    }

    [Fact]
    public async Task Saving_the_gloebit_app_restarts_each_running_region_program_once()
    {
        await using var f = GloebitGrid(regions: ThreeRegions());

        var doc = await PostAsync(await SignedInAsync(f), "Gloebit", new()
        {
            ["Environment"] = "sandbox", ["Key"] = GApp.Key, ["Secret"] = GApp.Secret, ["OwnerName"] = "RS Owner", ["OwnerEmail"] = "",
        });

        Assert.Contains("Saved. Restarting this server's regions so they start Gloebit.", MainText(doc));
        var restarts = await RestartsAsync(f, 2);
        Assert.Equal(2, restarts.Length);
        Assert.Contains($"RegionPower Restart {FarC}", restarts);
    }

    [Fact]
    public async Task Saving_the_gloebit_app_with_no_region_running_says_when_it_starts()
    {
        await using var f = GloebitGrid(regions: ThreeRegions());
        f.Grid.ProgramStates["Near"] = GridGate.Launcher.Core.Processes.ProcessState.Stopped;
        f.Grid.ProgramStates["Far"] = GridGate.Launcher.Core.Processes.ProcessState.Stopped;

        var doc = await PostAsync(await SignedInAsync(f), "Gloebit", new()
        {
            ["Environment"] = "sandbox", ["Key"] = GApp.Key, ["Secret"] = GApp.Secret, ["OwnerName"] = "RS Owner", ["OwnerEmail"] = "",
        });

        Assert.Contains("Saved. This server's regions start Gloebit when they start.", MainText(doc));
        Assert.Empty(await RestartsAsync(f, 0));
    }

    [Fact]
    public async Task A_refused_gloebit_app_restarts_nothing()
    {
        await using var f = GloebitGrid(regions: ThreeRegions());

        var doc = await PostAsync(await SignedInAsync(f), "Gloebit", new()
        {
            ["Environment"] = "sandbox", ["Key"] = "", ["Secret"] = "", ["OwnerName"] = "RS Owner", ["OwnerEmail"] = "",
        });

        Assert.NotNull(doc.QuerySelector(".alert-danger"));
        Assert.Null(f.Grid.CurrentSettings().Money.Gloebit);
        Assert.Empty(await RestartsAsync(f, 0));
    }

    // ---- the owner's two-factor code for the Gloebit app ----

    private static Dictionary<string, string> AppFields(string? code = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["Environment"] = "sandbox", ["Key"] = GApp.Key, ["Secret"] = GApp.Secret, ["OwnerName"] = "RS Owner", ["OwnerEmail"] = "",
        };
        if (code is not null) fields["TwoFactorCode"] = code;
        return fields;
    }

    [Theory]
    [InlineData("")]
    [InlineData("000000")]
    public async Task Saving_the_gloebit_app_needs_a_right_two_factor_code(string code)
    {
        await using var f = GloebitGrid(regions: ThreeRegions());
        var c = await SignedInAsync(f);

        var doc = await PostAsync(c, "Gloebit", AppFields(code));

        Assert.Null(f.Grid.CurrentSettings().Money.Gloebit);
        Assert.NotNull(doc.QuerySelector(".alert-danger"));
        Assert.Empty(await RestartsAsync(f, 0));
        var line = Assert.Single(Audit(f), a => a.GetProperty("action").GetString() == "money-gloebit");
        Assert.StartsWith("refused", line.GetProperty("result").GetString());
        Assert.DoesNotContain(GApp.Secret, line.GetRawText());
        Assert.DoesNotContain(GApp.Secret, doc.DocumentElement.OuterHtml);
    }

    [Fact]
    public async Task Five_wrong_two_factor_codes_lock_the_owner_out_even_with_the_right_one()
    {
        await using var f = GloebitGrid(regions: ThreeRegions());
        var c = await SignedInAsync(f);
        for (var i = 0; i < 5; i++) await PostAsync(c, "Gloebit", AppFields("000000"));

        var doc = await PostAsync(c, "Gloebit", AppFields(OwnerTwoFactorKit.NextCode(f)));

        Assert.Null(f.Grid.CurrentSettings().Money.Gloebit);
        Assert.Contains("Too many attempts", MainText(doc));
    }

    [Fact]
    public async Task A_two_factor_code_that_was_used_does_not_save_a_second_time()
    {
        await using var f = GloebitGrid(regions: ThreeRegions());
        var c = await SignedInAsync(f);
        var code = OwnerTwoFactorKit.NextCode(f);
        await PostAsync(c, "Gloebit", AppFields(code));
        Assert.Equal(GApp, f.Grid.CurrentSettings().Money.Gloebit);
        f.Grid.UpdateSettings(s => s with { Money = s.Money with { Gloebit = null } }, writeConfig: false);

        await PostAsync(c, "Gloebit", AppFields(code));

        Assert.Null(f.Grid.CurrentSettings().Money.Gloebit);
    }

    [Fact]
    public async Task With_an_unreadable_two_factor_file_the_page_says_it_cant_be_checked_and_nothing_saves()
    {
        await using var f = GloebitGrid(regions: ThreeRegions());
        var c = await SignedInAsync(f, twoFactor: false);
        Directory.CreateDirectory(f.Paths.Security);
        File.WriteAllText(Path.Combine(f.Paths.Security, "twofactor.json"), "{ this is not json");

        var page = await PageAsync(c, "/advanced/money");
        var doc = await PostAsync(c, "Gloebit", AppFields("123456"));

        Assert.Contains("can't be checked right now", page.QuerySelector("#rs-gloebit-two-factor")!.TextContent);
        Assert.DoesNotContain("isn't on", page.QuerySelector("#rs-gloebit-two-factor")!.TextContent);
        Assert.Contains("can't be checked right now", doc.QuerySelector(".alert-danger")!.TextContent);
        Assert.Null(f.Grid.CurrentSettings().Money.Gloebit);
        var line = Assert.Single(Audit(f), a => a.GetProperty("action").GetString() == "money-gloebit");
        Assert.Equal("refused: two-factor can't be checked", line.GetProperty("result").GetString());
    }

    [Fact]
    public async Task Without_two_factor_the_owner_is_told_where_to_turn_it_on_and_nothing_saves()
    {
        await using var f = GloebitGrid(regions: ThreeRegions());
        var c = await SignedInAsync(f, twoFactor: false);

        var page = await PageAsync(c, "/advanced/money");
        var doc = await PostAsync(c, "Gloebit", AppFields("123456"));

        Assert.Null(page.QuerySelector("form[action*='handler=Gloebit'] button[type=submit]"));
        Assert.Null(page.QuerySelector("input[name=TwoFactorCode]"));
        Assert.NotNull(page.QuerySelector("a[href='/profile/two-factor']"));
        Assert.Null(f.Grid.CurrentSettings().Money.Gloebit);
        Assert.NotNull(doc.QuerySelector(".alert-danger"));
        Assert.Empty(await RestartsAsync(f, 0));
        var line = Assert.Single(Audit(f), a => a.GetProperty("action").GetString() == "money-gloebit");
        Assert.StartsWith("refused", line.GetProperty("result").GetString());
    }

    [Fact]
    public async Task The_gloebit_form_asks_for_the_code_and_never_shows_one_back()
    {
        await using var f = GloebitGrid();
        var c = await SignedInAsync(f);

        var page = await PageAsync(c, "/advanced/money");
        var input = page.QuerySelector("form[action*='handler=Gloebit'] input[name=TwoFactorCode]");
        var after = await PostAsync(c, "Gloebit", AppFields("654321"));

        Assert.NotNull(input);
        Assert.Equal("one-time-code", input!.GetAttribute("autocomplete"));
        Assert.DoesNotContain("654321", after.DocumentElement.OuterHtml);
    }

    [Fact]
    public async Task The_dashboard_shows_the_masked_key_and_time_when_this_servers_gloebit_app_changes()
    {
        await using var f = GloebitGrid();
        var c = await SignedInAsync(f);
        var before = await PageAsync(c, "/");
        Assert.Null(before.QuerySelector("#gloebit-app-changed"));
        await PostAsync(c, "Gloebit", AppFields());
        var at = f.Time.GetUtcNow();

        var doc = await PageAsync(c, "/");

        var text = doc.QuerySelector("#gloebit-app-changed")!.TextContent;
        Assert.Contains(GloebitRules.Masked(GApp.Key), text);
        Assert.Contains(at.ToString("yyyy-MM-dd HH:mm"), text);
        Assert.DoesNotContain(GApp.Key, doc.DocumentElement.OuterHtml);
        Assert.DoesNotContain(GApp.Secret, doc.DocumentElement.OuterHtml);
    }

    [Fact]
    public async Task Admin_cannot_save_this_servers_gloebit_app()
    {
        // Gloebit is real dollars: only this computer's owner sets its app (money design §9.1).
        await using var f = GloebitGrid(regions: ThreeRegions());
        var c = await SignedInAsync(f, "admin");
        var page = await PageAsync(c, "/advanced/money");
        var token = page.QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;

        using var r = await c.PostAsync("/advanced/money?handler=Gloebit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Environment"] = "sandbox", ["Key"] = GApp.Key, ["Secret"] = GApp.Secret, ["OwnerName"] = "RS Owner", ["OwnerEmail"] = "",
            ["__RequestVerificationToken"] = token,
        }), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Null(f.Grid.CurrentSettings().Money.Gloebit);
        Assert.Empty(await RestartsAsync(f, 0));
        var line = Assert.Single(Audit(f), a => a.GetProperty("action").GetString() == "money-gloebit");
        Assert.Equal("refused: the owner's", line.GetProperty("result").GetString());
    }

    [Fact]
    public async Task Admin_sees_no_gloebit_form()
    {
        await using var f = GloebitGrid();

        var doc = await PageAsync(await SignedInAsync(f, "admin"), "/advanced/money");

        Assert.Null(doc.QuerySelector("form[action*='handler=Gloebit']"));
        Assert.Contains("Only this computer's owner can save its Gloebit app.", MainText(doc));
    }

    [Fact]
    public async Task Coins_grid_has_no_gloebit_form()
    {
        await using var f = Make(new FakePairClient());

        Assert.Null((await PageAsync(await SignedInAsync(f), "/advanced/money")).QuerySelector("form[action*='handler=Gloebit']"));
    }
}
