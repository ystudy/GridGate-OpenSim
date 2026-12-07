using GridGate.Launcher.Core.Search;
using Microsoft.Extensions.Time.Testing;
using MySqlConnector;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

[Collection(GridCollection.Name)]
public sealed class EventStoreTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>
{
    private static readonly Guid Poster = Guid.Parse("a1000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("b2000000-0000-0000-0000-0000000000b2");
    private static readonly Guid Region = Guid.Parse("c3000000-0000-0000-0000-0000000000c3");
    private static readonly Guid Parcel = Guid.Parse("d4000000-0000-0000-0000-0000000000d4");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private long Now => _clock.GetUtcNow().ToUnixTimeSeconds();

    private async Task<(EventStore Store, MoneyTestDatabase Db)> StartAsync()
    {
        var db = await maria.FreshAsync();
        await db.EnsureSearchSchemaAsync();
        return (new EventStore(() => db.Settings, _clock), db);
    }

    private EventRow Event(string title = "Dance night", long? start = null, int minutes = 60, Guid? poster = null) =>
        new(0, poster ?? Poster, title, "Come and dance", "Music", 18, start ?? Now + 3600, minutes, Region, Parcel, "Ballroom", 10.5f, 20.5f, 30.5f, 0, false, null, null);

    [Fact]
    public async Task Schema_creates_the_events_table_and_grants_it()
    {
        var (_, db) = await StartAsync();
        await using var conn = await db.OpenSearch(Ct);

        await using var insert = new MySqlCommand("INSERT INTO search_events (poster_id, title, description, kind, category, start_utc, minutes, region_id, parcel_id, parcel_name, posted_at) " +
            "VALUES (UUID(), 't', 'd', 'Music', 18, 1, 60, UUID(), UUID(), 'p', 1)", conn);
        Assert.Equal(1, await insert.ExecuteNonQueryAsync(Ct));
        Assert.Equal("2", await db.Text("SELECT value FROM `search`.`state` WHERE name = 'schema_version'"));
    }

    [Fact]
    public async Task Added_event_reads_back()
    {
        var (store, _) = await StartAsync();

        var id = await store.AddAsync(Event(), Ct);

        var e = await store.GetAsync(id, Ct);
        Assert.NotNull(e);
        Assert.Equal(id, e.Id);
        Assert.Equal(Poster, e.PosterId);
        Assert.Equal("Dance night", e.Title);
        Assert.Equal("Come and dance", e.Description);
        Assert.Equal("Music", e.Kind);
        Assert.Equal(18, e.Category);
        Assert.Equal(Now + 3600, e.StartUtc);
        Assert.Equal(60, e.Minutes);
        Assert.Equal(Now + 7200, e.EndUtc);
        Assert.Equal(Region, e.RegionId);
        Assert.Equal(Parcel, e.ParcelId);
        Assert.Equal("Ballroom", e.ParcelName);
        Assert.Equal((10.5f, 20.5f, 30.5f), (e.X, e.Y, e.Z));
        Assert.Equal(Now, e.PostedAt);
        Assert.True(e.Listed);
        Assert.Null(await store.GetAsync(id + 99, Ct));
        Assert.Equal([id], (await store.ByPosterAsync(Poster, Ct)).Select(x => x.Id));
        Assert.Empty(await store.ByPosterAsync(Other, Ct));
    }

    [Fact]
    public async Task Update_by_another_poster_changes_nothing()
    {
        var (store, _) = await StartAsync();
        var id = await store.AddAsync(Event(), Ct);
        _clock.Advance(TimeSpan.FromMinutes(5));

        Assert.False(await store.UpdateAsync(Event("Hijacked", poster: Other) with { Id = id }, Ct));
        Assert.Equal("Dance night", (await store.GetAsync(id, Ct))!.Title);

        Assert.True(await store.UpdateAsync(Event("Dance night 2", minutes: 90) with { Id = id, Kind = "Art", Category = 22 }, Ct));
        var e = (await store.GetAsync(id, Ct))!;
        Assert.Equal("Dance night 2", e.Title);
        Assert.Equal(90, e.Minutes);
        Assert.Equal("Art", e.Kind);
        Assert.Equal(22, e.Category);
        Assert.Equal(Now - 300, e.PostedAt);

        Assert.True(await store.TakeDownAsync(id, "staff", "rude", Ct));
        Assert.False(await store.UpdateAsync(Event("After takedown") with { Id = id }, Ct));
    }

    [Fact]
    public async Task A_second_take_down_keeps_the_first_name_and_reason()
    {
        var (store, _) = await StartAsync();
        var id = await store.AddAsync(Event(), Ct);

        Assert.True(await store.TakeDownAsync(id, "first staff", "spam", Ct));
        Assert.False(await store.TakeDownAsync(id, "second staff", "other words", Ct));

        var row = (await store.GetAsync(id, Ct))!;
        Assert.Equal("first staff", row.TakenDownBy);
        Assert.Equal("spam", row.TakenDownReason);
    }

    [Fact]
    public async Task Cancelled_and_taken_down_events_are_not_current()
    {
        var (store, _) = await StartAsync();
        var live = await store.AddAsync(Event("Live one", start: Now - 600), Ct);
        var cancelled = await store.AddAsync(Event("Cancelled one"), Ct);
        var down = await store.AddAsync(Event("Down one"), Ct);

        Assert.False(await store.CancelAsync(cancelled, Other, Ct));
        Assert.True(await store.CancelAsync(cancelled, Poster, Ct));
        Assert.True(await store.TakeDownAsync(down, "staff", "spam", Ct));
        Assert.False(await store.CancelAsync(down, Poster, Ct));

        Assert.Equal([live], (await store.CurrentAsync(Now, Ct)).Select(e => e.Id));
        var gone = (await store.GetAsync(down, Ct))!;
        Assert.False(gone.Listed);
        Assert.Equal("staff", gone.TakenDownBy);
        Assert.Equal("spam", gone.TakenDownReason);
        Assert.True((await store.GetAsync(cancelled, Ct))!.Cancelled);
        Assert.Equal(3, (await store.AllNotPurgedAsync(Ct)).Count);
    }

    [Fact]
    public async Task Upcoming_count_skips_ended_and_cancelled()
    {
        var (store, _) = await StartAsync();
        await store.AddAsync(Event("Ended", start: Now - 7200, minutes: 60), Ct);
        var cancelled = await store.AddAsync(Event("Cancelled"), Ct);
        await store.CancelAsync(cancelled, Poster, Ct);
        await store.AddAsync(Event("Running", start: Now - 600), Ct);
        await store.AddAsync(Event("Later"), Ct);
        await store.AddAsync(Event("Someone else's", poster: Other), Ct);

        Assert.Equal(2, await store.UpcomingCountAsync(Poster, Now, Ct));
        Assert.Equal(1, await store.UpcomingCountAsync(Other, Now, Ct));
    }

    [Fact]
    public async Task Purge_drops_only_events_ended_before_the_cutoff()
    {
        var (store, _) = await StartAsync();
        var old = await store.AddAsync(Event("Old", start: Now - 10 * 86400), Ct);
        var recent = await store.AddAsync(Event("Recent", start: Now - 3600), Ct);
        var soon = await store.AddAsync(Event("Soon"), Ct);

        Assert.Equal(1, await store.PurgeEndedBeforeAsync(Now - 86400, Ct));

        Assert.Null(await store.GetAsync(old, Ct));
        Assert.Equal([recent, soon], (await store.AllNotPurgedAsync(Ct)).Select(e => e.Id).Order());
    }

    [Fact]
    public async Task Places_are_owned_or_group_land()
    {
        var (store, db) = await StartAsync();
        var group = Guid.Parse("e5000000-0000-0000-0000-0000000000e5");
        var otherGroup = Guid.Parse("f6000000-0000-0000-0000-0000000000f6");
        var region2 = Guid.Parse("c3000000-0000-0000-0000-0000000000c4");
        await db.Sql($"INSERT INTO `search`.`search_regions` (region_id, key_id, name, maturity, block_search, public_access, checksum, received_at, last_online) VALUES " +
            $"('{Region}', 'k', 'Alpha', 1, 0, 1, 'c', 1, 1), ('{region2}', 'k', 'Beta', 2, 0, 1, 'c', 1, 1)");
        await db.Sql("INSERT INTO `search`.`search_parcels` (parcel_id, region_id, name, owner_id, group_id, is_group_owned, landing_x, landing_y, landing_z) VALUES " +
            $"(UUID(), '{region2}', 'Zeta mine', '{Poster}', '{Guid.Empty}', 0, 1, 2, 3), " +
            $"(UUID(), '{Region}', 'Mine', '{Poster}', '{Guid.Empty}', 0, 4, 5, 6), " +
            $"(UUID(), '{Region}', 'Group land', '{Other}', '{group}', 1, 7, 8, 9), " +
            $"(UUID(), '{Region}', 'Other group', '{Other}', '{otherGroup}', 1, 0, 0, 0), " +
            $"(UUID(), '{Region}', 'Not mine', '{Other}', '{Guid.Empty}', 0, 0, 0, 0), " +
            $"(UUID(), '{Region}', 'Group deeded but not group owned', '{Other}', '{group}', 0, 0, 0, 0)");

        var places = await store.PlacesAsync(Poster, [group], Ct);

        Assert.Equal(["Group land", "Mine", "Zeta mine"], places.Select(p => p.ParcelName));
        Assert.Equal(["Alpha", "Alpha", "Beta"], places.Select(p => p.RegionName));
        Assert.Equal((Region, 4f, 5f, 6f, Poster, false), (places[1].RegionId, places[1].X, places[1].Y, places[1].Z, places[1].OwnerId, places[1].GroupOwned));
        Assert.True(places[0].GroupOwned);
        Assert.Equal(group, places[0].GroupId);
        Assert.Equal(["Mine", "Zeta mine"], (await store.PlacesAsync(Poster, [], Ct)).Select(p => p.ParcelName));
    }

    /// <summary>
    /// Most owners never set a landing point (OpenSim sends 0, 0, 0), so the place takes the point inside the parcel that its
    /// info id names (here x 132, y 252 m: the 4 m cell's corner), moved to the middle of that cell.
    /// </summary>
    [Fact]
    public async Task A_parcel_without_a_landing_point_gets_a_point_inside_it()
    {
        var (store, db) = await StartAsync();
        const string info = "000000000000e803840000" + "00fc000000"; // bytes: region handle, x 0x84 = 132, y 0xfc = 252
        await db.Sql("INSERT INTO `search`.`search_regions` (region_id, key_id, name, maturity, block_search, public_access, checksum, received_at, last_online) VALUES " +
            $"('{Region}', 'k', 'Alpha', 1, 0, 1, 'c', 1, 1)");
        await db.Sql("INSERT INTO `search`.`search_parcels` (parcel_id, region_id, name, owner_id, group_id, is_group_owned, landing_x, landing_y, landing_z, info_id) VALUES " +
            $"(UUID(), '{Region}', 'No landing point', '{Poster}', '{Guid.Empty}', 0, 0, 0, 0, '{Guid.ParseExact(info, "N")}'), " +
            $"(UUID(), '{Region}', 'With landing point', '{Poster}', '{Guid.Empty}', 0, 4, 5, 6, '{Guid.ParseExact(info, "N")}')");

        var places = await store.PlacesAsync(Poster, [], Ct);

        Assert.Equal((134f, 254f, 0f), (places[0].X, places[0].Y, places[0].Z));
        Assert.Equal((4f, 5f, 6f), (places[1].X, places[1].Y, places[1].Z));
    }
}
