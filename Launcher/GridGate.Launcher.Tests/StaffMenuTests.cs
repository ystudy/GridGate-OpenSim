using GridGate.Launcher.Core.Security;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Navigation;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>What the staff menu shows each role on each plan (design 2026-11-05-gridgate-menu-looks-workflows §1).</summary>
public sealed class StaffMenuTests
{
    private static LauncherSettings On(OwnerPlan plan) => TestSettings.Create() with { Plan = plan };

    private static string[] Top(StaffRole role, OwnerPlan plan, bool canApprove = false) =>
        StaffMenu.For(role, On(plan), canApprove).Select(g => g.IsSingle ? g.SingleText : g.Text).ToArray();

    private static string[] Inside(StaffRole role, OwnerPlan plan, string group, bool canApprove = false) =>
        StaffMenu.For(role, On(plan), canApprove).Single(g => g.Text == group).Items.Select(i => i.Text).ToArray();

    [Theory]
    [InlineData(OwnerPlan.Local)]
    [InlineData(OwnerPlan.SimplePublic)]
    [InlineData(OwnerPlan.GridAsset)]
    public void Owner_on_a_grid_plan(OwnerPlan plan)
    {
        Assert.Equal(["Home", "World", "People", "Guest pages", "Security", "Settings", "You"], Top(StaffRole.Owner, plan, canApprove: true));
        Assert.Equal(["Regions", "Estates", "Hypergrid links", "OAR library", "Recently deleted"], Inside(StaffRole.Owner, plan, "World"));
        Assert.Equal(["Find a person", "Sign-ups", "Sign-up and bots", "Tickets", "Groups", "Takedowns", "Events", "Staff"], Inside(StaffRole.Owner, plan, "People", canApprove: true));
        Assert.Equal(["All guest pages", "Splash page", "Front page", "Legal pages", "Page wording", "Languages", "Inventory backups", "Starter avatars", "Password reset"], Inside(StaffRole.Owner, plan, "Guest pages"));
        // The Region Servers page is the Grid Asset Server's own (search plan 2): its pairing code and its waiting regions.
        Assert.Equal(plan == OwnerPlan.GridAsset
            ? ["All settings", "Plan", "Network", "Database", "Region defaults", "Search", "Email server", "Money", "Region Servers", "Logs"]
            : ["All settings", "Plan", "Network", "Database", "Region defaults", "Search", "Email server", "Money", "Logs"], Inside(StaffRole.Owner, plan, "Settings"));
        Assert.Equal(["Sessions", "Two-factor", "Email notices"], Inside(StaffRole.Owner, plan, "You"));
    }

    [Fact]
    public void Admin_on_a_grid_plan()
    {
        Assert.Equal(["Home", "World", "People", "Guest pages", "Settings", "You"], Top(StaffRole.Admin, OwnerPlan.Local, canApprove: true));
        Assert.Equal(["All guest pages", "Splash page", "Front page"], Inside(StaffRole.Admin, OwnerPlan.Local, "Guest pages"));
        Assert.Equal(["Find a person", "Sign-ups", "Tickets", "Groups", "Takedowns", "Events"], Inside(StaffRole.Admin, OwnerPlan.Local, "People", canApprove: true));
        Assert.Equal(["Find a person", "Tickets", "Groups", "Takedowns", "Events"], Inside(StaffRole.Admin, OwnerPlan.Local, "People"));
    }

    [Fact]
    public void Supervisor_who_cannot_approve_sees_Hypergrid_People_and_their_own_menu()
    {
        Assert.Equal(["Hypergrid links", "People", "Money", "You"], Top(StaffRole.Supervisor, OwnerPlan.Local));
        Assert.Equal(["Find a person", "Tickets", "Events"], Inside(StaffRole.Supervisor, OwnerPlan.Local, "People"));
        var world = StaffMenu.For(StaffRole.Supervisor, On(OwnerPlan.Local), false).Single(g => g.Text == "World");
        Assert.Equal("/hypergrid", world.SingleHref);
    }

    [Fact]
    public void Supervisor_who_may_approve_gets_a_People_dropdown()
    {
        Assert.Equal(["Find a person", "Sign-ups", "Tickets", "Events"], Inside(StaffRole.Supervisor, OwnerPlan.Local, "People", canApprove: true));
        var signUps = StaffMenu.For(StaffRole.Supervisor, On(OwnerPlan.Local), true).Single(g => g.Text == "People").Items[1];
        Assert.True(signUps.Badge);
    }

    [Theory]
    [InlineData(OwnerPlan.RegionServer)]
    [InlineData(OwnerPlan.Connected)]
    public void Owner_without_a_guest_side(OwnerPlan plan)
    {
        Assert.Equal(["Home", "World", "Security", "Settings", "You"], Top(StaffRole.Owner, plan, canApprove: true));
        Assert.Equal(["Regions", "OAR library", "Recently deleted"], Inside(StaffRole.Owner, plan, "World"));
        Assert.Equal(["Sessions", "Two-factor"], Inside(StaffRole.Owner, plan, "You"));
        Assert.False(StaffMenu.For(StaffRole.Owner, On(plan), true)[0].Items[0].Badge);
    }

    [Theory]
    [InlineData(StaffRole.Owner)]
    [InlineData(StaffRole.Admin)]
    [InlineData(StaffRole.Supervisor)]
    public void Every_dropdown_lists_its_own_hub_page(StaffRole role)
    {
        // With scripts on, a dropdown's heading only opens it (Bootstrap's data-bs-toggle stops the link), so the hub page the
        // heading points at must also be an item, or the menu has no way to it.
        foreach (var plan in Enum.GetValues<OwnerPlan>())
            foreach (var canApprove in new[] { false, true })
                foreach (var g in StaffMenu.For(role, On(plan), canApprove).Where(g => !g.IsSingle))
                    Assert.True(g.Items.Any(i => i.Href == g.Href), $"{role} on {plan}: {g.Text} has no item for {g.Href}");
    }

    [Fact]
    public void Admin_on_a_region_server()
    {
        Assert.Equal(["Home", "World", "Settings", "You"], Top(StaffRole.Admin, OwnerPlan.RegionServer));
    }

    [Fact]
    public void Region_server_settings_have_its_money_page()
    {
        var money = StaffMenu.For(StaffRole.Admin, On(OwnerPlan.RegionServer), false).Single(g => g.Text == "Settings").Items.Single(i => i.Text == "Money");
        Assert.Equal("/advanced/money", money.Href);
        var pairing = StaffMenu.For(StaffRole.Admin, On(OwnerPlan.RegionServer), false).Single(g => g.Text == "Settings").Items.Single(i => i.Text == "Pairing");
        Assert.Equal("/advanced/pairing", pairing.Href);
        Assert.DoesNotContain("Pairing", Inside(StaffRole.Owner, OwnerPlan.GridAsset, "Settings"));
        Assert.DoesNotContain("Money", Inside(StaffRole.Owner, OwnerPlan.Connected, "Settings"));
    }

    [Fact]
    public void Search_settings_are_in_the_menu_only_where_there_is_a_robust()
    {
        var search = StaffMenu.For(StaffRole.Admin, On(OwnerPlan.Local), false).Single(g => g.Text == "Settings").Items.Single(i => i.Text == "Search");
        Assert.Equal("/advanced/search", search.Href);
        Assert.Contains("Search", Inside(StaffRole.Admin, OwnerPlan.GridAsset, "Settings"));
        Assert.DoesNotContain("Search", Inside(StaffRole.Admin, OwnerPlan.RegionServer, "Settings"));
        Assert.DoesNotContain("Search", Inside(StaffRole.Admin, OwnerPlan.Connected, "Settings"));
        Assert.DoesNotContain("Search", Inside(StaffRole.Supervisor, OwnerPlan.Local, "Settings"));
    }

    [Fact]
    public void Only_one_badge_shows()
    {
        foreach (var role in new[] { StaffRole.Owner, StaffRole.Admin, StaffRole.Supervisor })
            Assert.Single(StaffMenu.For(role, On(OwnerPlan.Local), true).SelectMany(g => g.Items), i => i.Badge);
    }

    [Fact]
    public void A_single_link_is_not_marked_on_a_hub_it_does_not_link_to()
    {
        // A supervisor's World group is the one Hypergrid links link (the admin's Guest pages group has two items now: Splash
        // page and Front page).
        var groups = StaffMenu.For(StaffRole.Supervisor, On(OwnerPlan.Local), false);
        var world = groups.Single(g => g.Text == "World");
        Assert.True(world.IsSingle);
        Assert.Null(StaffMenu.Active(groups, world.Href));
        Assert.Equal("World", StaffMenu.Active(groups, world.Items[0].Href)!.Text);
    }

    [Theory]
    [InlineData("/", "Home")]
    [InlineData("/regions/region/abc", "World")]
    [InlineData("/estates/estate", "World")]
    [InlineData("/people/1234", "People")]
    [InlineData("/security/legal", "Guest pages")]
    [InlineData("/security/email/wording", "Settings")]
    [InlineData("/security/bots", "People")]
    [InlineData("/advanced/password-reset", "Guest pages")]
    [InlineData("/security", "Security")]
    [InlineData("/advanced/plan", "Settings")]
    [InlineData("/advanced/module/x", "Settings")]
    [InlineData("/logs", "Settings")]
    [InlineData("/profile/emails", "You")]
    public void The_page_marks_its_group_active(string path, string group)
    {
        var groups = StaffMenu.For(StaffRole.Owner, On(OwnerPlan.Local), true);
        Assert.Equal(group, StaffMenu.Active(groups, path)!.Text);
    }
}
