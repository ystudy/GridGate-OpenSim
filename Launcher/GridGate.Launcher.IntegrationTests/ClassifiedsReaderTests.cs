using GridGate.Launcher.Core.Search;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

[Collection(GridCollection.Name)]
public sealed class ClassifiedsReaderTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    /// <summary>Robust's classifieds table as OpenSim's UserProfiles migration makes it (latin1).</summary>
    internal static async Task MakeTableAsync(MoneyTestDatabase db) => await db.Sql("""
        CREATE TABLE `robust`.`classifieds` (
          `classifieduuid` char(36) NOT NULL, `creatoruuid` char(36) NOT NULL, `creationdate` int(20) NOT NULL,
          `expirationdate` int(20) NOT NULL, `category` varchar(20) NOT NULL, `name` varchar(255) NOT NULL,
          `description` text NOT NULL, `parceluuid` char(36) NOT NULL, `parentestate` int(11) NOT NULL,
          `snapshotuuid` char(36) NOT NULL, `simname` varchar(255) NOT NULL, `posglobal` varchar(255) NOT NULL,
          `parcelname` varchar(255) NOT NULL, `classifiedflags` int(8) NOT NULL, `priceforlisting` int(5) NOT NULL,
          PRIMARY KEY (`classifieduuid`)
        ) ENGINE=InnoDB DEFAULT CHARSET=latin1;
        """);

    internal static Task AddAsync(MoneyTestDatabase db, Guid id, string name, long expires, string pos = "<1, 2, 3>") =>
        db.Sql($"INSERT INTO `robust`.`classifieds` VALUES ('{id}', '{Guid.Empty}', 1000, {expires}, '5', '{name}', 'desc', " +
            $"'{Guid.Empty}', 1, '{Guid.Empty}', 'Sim', '{pos}', 'Parcel', 4, 50)");

    [Fact]
    public async Task Expired_classified_left_out()
    {
        var db = await maria.FreshAsync();
        await MakeTableAsync(db);
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var live = Guid.NewGuid();
        await AddAsync(db, live, "Live", now + 100);
        await AddAsync(db, Guid.NewGuid(), "Expired", now - 1);
        await AddAsync(db, Guid.NewGuid(), "Just now", now);

        var read = await new ClassifiedsReader(() => db.Settings, _clock).ReadAsync(Ct);

        var c = Assert.Single(read!);
        Assert.Equal(live, c.Id);
        Assert.Equal(("Live", 5, "<1, 2, 3>", 50, 4), (c.Name, c.Category, c.PosGlobal, c.PriceForListing, c.Flags));
    }

    [Fact]
    public async Task Latin1_classified_text_reads_right()
    {
        var db = await maria.FreshAsync();
        await MakeTableAsync(db);
        await AddAsync(db, Guid.NewGuid(), "Caf\u00e9 \u00fcber", _clock.GetUtcNow().ToUnixTimeSeconds() + 100);

        var read = await new ClassifiedsReader(() => db.Settings, _clock).ReadAsync(Ct);

        Assert.Equal("Caf\u00e9 \u00fcber", Assert.Single(read!).Name);
    }

    [Fact]
    public async Task Robust_down_gives_null()
    {
        var db = await maria.FreshAsync();
        var down = db.Settings with { MariaDbPort = MoneyMariaDb.FreePort() };

        Assert.Null(await new ClassifiedsReader(() => down, _clock).ReadAsync(Ct));
    }
}
