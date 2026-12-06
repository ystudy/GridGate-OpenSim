using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class SearchKeysTests
{
    private static readonly Guid R1 = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid R2 = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid R3 = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid Gone = Guid.Parse("10000000-0000-0000-0000-000000000009");

    private static LauncherSettings TwoPrograms() => TestSettings.Create() with
    {
        Programs = [new ProgramSettings("p1", 8004, 8011), new ProgramSettings("p2", 8005, 8012)],
        Regions =
        [
            new RegionSettings("p1", "One", R1, UdpPort: 8004),
            new RegionSettings("p1", "Two", R2, UdpPort: 8006),
            new RegionSettings("p2", "Three", R3, UdpPort: 8005),
            new RegionSettings("p1", "Deleted", Gone, UdpPort: 8007, DeletedAt: DateTimeOffset.UnixEpoch),
        ],
    };

    [Fact]
    public void Each_program_gets_its_own_key()
    {
        var after = SearchKeys.EnsureProgramKeys(TwoPrograms());

        Assert.Equal(2, after.Search.Keys.Count);
        Assert.Matches("^[A-Za-z0-9]{48}$", after.Search.Keys["p1"]);
        Assert.Matches("^[A-Za-z0-9]{48}$", after.Search.Keys["p2"]);
        Assert.NotEqual(after.Search.Keys["p1"], after.Search.Keys["p2"]);
    }

    [Fact]
    public void Keys_survive_a_second_call()
    {
        var first = SearchKeys.EnsureProgramKeys(TwoPrograms());

        Assert.Same(first, SearchKeys.EnsureProgramKeys(first));
    }

    [Fact]
    public void Stale_keys_are_dropped_and_kept_ones_stay()
    {
        var first = SearchKeys.EnsureProgramKeys(TwoPrograms());
        var p1 = first.Search.Keys["p1"];

        var after = SearchKeys.EnsureProgramKeys(first with { Programs = [new ProgramSettings("p1", 8004, 8011)] });

        Assert.Equal(p1, after.Search.Keys["p1"]);
        Assert.False(after.Search.Keys.ContainsKey("p2"));
    }

    [Theory]
    [InlineData(OwnerPlan.RegionServer)]
    [InlineData(OwnerPlan.Connected)]
    public void Region_server_gets_no_keys(OwnerPlan plan)
    {
        var s = TwoPrograms() with { Plan = plan };

        Assert.Same(s, SearchKeys.EnsureProgramKeys(s));
        Assert.Empty(s.Search.Keys);
    }

    [Fact]
    public void Search_ring_covers_only_that_programs_regions()
    {
        var s = SearchKeys.EnsureProgramKeys(TwoPrograms());

        var ring = RegionKeyRing.ForSearch(s);

        Assert.True(ring.TryAuthenticate(s.Search.Keys["p1"], out var grant));
        Assert.Equal("p1", grant!.KeyId);
        Assert.Equal(new HashSet<Guid> { R1, R2 }, grant.Regions.ToHashSet());
        Assert.DoesNotContain(R3, grant.Regions);
        Assert.DoesNotContain(Gone, grant.Regions);
        Assert.False(ring.TryAuthenticate(null, out _));
        Assert.False(ring.TryAuthenticate("nope", out _));
    }

    [Fact]
    public void Search_and_money_keys_are_different()
    {
        var s = MoneyKeys.EnsureProgramKeys(SearchKeys.EnsureProgramKeys(TwoPrograms() with { Money = new MoneySettings(Mode: MoneyMode.Play) }));

        Assert.Equal(2, s.Money.Keys.Count);
        Assert.Empty(s.Search.Keys.Values.Intersect(s.Money.Keys.Values));
        // A search key is no money key, and the other way round.
        Assert.False(RegionKeyRing.FromSettings(s).TryAuthenticate(s.Search.Keys["p1"], out _));
        Assert.False(RegionKeyRing.ForSearch(s).TryAuthenticate(s.Money.Keys["p1"], out _));
    }

    [Fact]
    public void Printing_settings_hides_the_keys()
    {
        var s = SearchKeys.EnsureProgramKeys(TwoPrograms());

        Assert.DoesNotContain(s.Search.Keys["p1"], s.Search.ToString());
        Assert.DoesNotContain(s.Search.Keys["p1"], s.ToString());
    }
}
