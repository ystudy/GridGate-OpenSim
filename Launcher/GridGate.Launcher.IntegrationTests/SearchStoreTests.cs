using GridGate.Launcher.Core.Search;
using GridGate.Search.Wire;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

[Collection(GridCollection.Name)]
public sealed class SearchStoreTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>
{
    private static readonly Guid A = Guid.Parse("a1000000-0000-0000-0000-0000000000a1");
    private static readonly Guid B = Guid.Parse("b2000000-0000-0000-0000-0000000000b2");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    private async Task<(SearchStore Store, MoneyTestDatabase Db)> StartAsync()
    {
        var db = await maria.FreshAsync();
        await db.EnsureSearchSchemaAsync();
        return (new SearchStore(() => db.Settings, _clock), db);
    }

    private static ParcelFeed Parcel(int n, string name = "Parcel") =>
        new(new Guid(n, 0, 0, new byte[8]), name + n, "desc", 0x1000, 3, 512, 77, new Guid(n, 2, 0, new byte[8]), new Guid(n, 3, 0, new byte[8]), new Guid(n, 4, 0, new byte[8]), true, 1.5f, 2.5f, 3.5f,
            new Guid(n, 5, 0, new byte[8]), true, new Guid(n, 7, 0, new byte[8]));

    private static ObjectFeed Obj(int n, Guid parcel) =>
        new(new Guid(n, 1, 0, new byte[8]), parcel, "Object" + n, "odesc", new Guid(n, 6, 0, new byte[8]), 10.5f, 20.5f, 30.5f, 5);

    private static RegionFeed Region(Guid id, ParcelFeed[] parcels, ObjectFeed[]? objects = null) =>
        new(id, "Region " + id.ToString()[..2], 1, false, true, parcels, objects ?? []);

    [Fact]
    public async Task A_new_copy_replaces_the_region()
    {
        var (store, _) = await StartAsync();

        await store.SaveRegionAsync("p1", Region(A, [Parcel(1), Parcel(2)], [Obj(1, Parcel(1).ParcelId)]), "c1", Ct);
        await store.SaveRegionAsync("p1", Region(A, [Parcel(3)]), "c2", Ct);

        var (feed, _) = Assert.Single(await store.LoadAllAsync(Ct));
        Assert.Equal(A, feed.RegionId);
        Assert.Equal(Parcel(3), Assert.Single(feed.Parcels));
        Assert.Empty(feed.Objects);
    }

    [Fact]
    public async Task Sends_say_when_each_regions_copy_last_arrived()
    {
        var (store, _) = await StartAsync();
        await store.SaveRegionAsync("p1", Region(A, [Parcel(1)]), "c1", Ct);
        var first = _clock.GetUtcNow().ToUnixTimeSeconds();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await store.SaveRegionAsync("p2", Region(B, [Parcel(2)]), "c2", Ct);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await store.SaveRegionAsync("p1", Region(A, [Parcel(3)]), "c3", Ct);

        var sends = (await store.SendsAsync(Ct)).ToDictionary(s => s.RegionId);

        Assert.Equal(2, sends.Count);
        Assert.Equal(first + 600, sends[A].ReceivedAt);
        Assert.Equal(first + 300, sends[B].ReceivedAt);
        Assert.Equal("Region " + A.ToString()[..2], sends[A].Name);
    }

    [Fact]
    public async Task Two_regions_do_not_touch_each_other()
    {
        var (store, db) = await StartAsync();

        await store.SaveRegionAsync("p1", Region(A, [Parcel(1)], [Obj(1, Parcel(1).ParcelId)]), "ca", Ct);
        await store.SaveRegionAsync("p2", Region(B, [Parcel(2)], [Obj(2, Parcel(2).ParcelId)]), "cb", Ct);
        await store.SaveRegionAsync("p1", Region(A, [Parcel(3)]), "ca2", Ct);

        var all = (await store.LoadAllAsync(Ct)).ToDictionary(r => r.Feed.RegionId, r => r.Feed);
        Assert.Equal([Parcel(3)], all[A].Parcels);
        Assert.Equal([Parcel(2)], all[B].Parcels);
        Assert.Equal([Obj(2, Parcel(2).ParcelId)], all[B].Objects);
        Assert.Equal("cb", await db.Text($"SELECT checksum FROM `search`.`search_regions` WHERE region_id = '{B}'"));
        Assert.Equal("p2", await db.Text($"SELECT key_id FROM `search`.`search_regions` WHERE region_id = '{B}'"));
    }

    [Fact]
    public async Task A_big_copy_round_trips()
    {
        var (store, _) = await StartAsync();
        var parcels = Enumerable.Range(1, 1200).Select(i => Parcel(i)).ToArray();
        var objects = Enumerable.Range(1, 1300).Select(i => Obj(i, parcels[i % 1200].ParcelId)).ToArray();

        await store.SaveRegionAsync("p1", Region(A, parcels, objects), "c", Ct);

        var (feed, _) = Assert.Single(await store.LoadAllAsync(Ct));
        Assert.Equal(parcels.OrderBy(p => p.ParcelId), feed.Parcels.OrderBy(p => p.ParcelId));
        Assert.Equal(objects.OrderBy(o => o.ObjectId), feed.Objects.OrderBy(o => o.ObjectId));
    }

    [Fact]
    public async Task A_failed_save_keeps_the_old_copy()
    {
        var (store, _) = await StartAsync();
        await store.SaveRegionAsync("p1", Region(A, [Parcel(1)]), "c1", Ct);

        // The second parcel's name is too long for its column, so the insert breaks after the old copy was already deleted: the delete must roll back.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.SaveRegionAsync("p1", Region(A, [Parcel(2), Parcel(3, new string('x', 400))]), "c2", Ct));

        var all = (await store.LoadAllAsync(Ct)).ToDictionary(r => r.Feed.RegionId, r => r.Feed);
        Assert.Equal([Parcel(1)], all[A].Parcels);
    }

    [Fact]
    public async Task Online_marks_and_drops_follow_last_online()
    {
        var (store, _) = await StartAsync();
        var t0 = _clock.GetUtcNow().ToUnixTimeSeconds();
        await store.SaveRegionAsync("p1", Region(A, [Parcel(1)]), "ca", Ct);
        await store.SaveRegionAsync("p2", Region(B, [Parcel(2)], [Obj(2, Parcel(2).ParcelId)]), "cb", Ct);

        _clock.Advance(TimeSpan.FromDays(2));
        await store.MarkOnlineAsync([A], Ct);
        var loaded = (await store.LoadAllAsync(Ct)).ToDictionary(r => r.Feed.RegionId, r => r.LastOnline);
        Assert.Equal(t0, loaded[B]);
        Assert.Equal(t0 + 2 * 86400, loaded[A]);

        await store.DropRegionsOfflineSinceAsync(t0 + 86400, Ct);

        var (left, _) = Assert.Single(await store.LoadAllAsync(Ct));
        Assert.Equal(A, left.RegionId);
        Assert.Equal([Parcel(1)], left.Parcels);
    }

    [Fact]
    public async Task Two_regions_may_store_the_same_parcel_id()
    {
        var (store, _) = await StartAsync();

        // Two regions loaded from the same OAR keep its parcel IDs.
        await store.SaveRegionAsync("p1", Region(A, [Parcel(1)]), "ca", Ct);
        await store.SaveRegionAsync("p2", Region(B, [Parcel(1)]), "cb", Ct);

        var all = (await store.LoadAllAsync(Ct)).ToDictionary(r => r.Feed.RegionId, r => r.Feed);
        Assert.Equal([Parcel(1)], all[A].Parcels);
        Assert.Equal([Parcel(1)], all[B].Parcels);
    }

    [Fact]
    public async Task Two_regions_may_store_the_same_object_id()
    {
        var (store, _) = await StartAsync();

        // A flagged object that moved from one region to another is in both copies until the first one resends.
        await store.SaveRegionAsync("p1", Region(A, [Parcel(1)], [Obj(1, Parcel(1).ParcelId)]), "ca", Ct);
        await store.SaveRegionAsync("p2", Region(B, [Parcel(2)], [Obj(1, Parcel(2).ParcelId)]), "cb", Ct);

        var all = (await store.LoadAllAsync(Ct)).ToDictionary(r => r.Feed.RegionId, r => r.Feed);
        Assert.Equal([Obj(1, Parcel(1).ParcelId)], all[A].Objects);
        Assert.Equal([Obj(1, Parcel(2).ParcelId)], all[B].Objects);
    }
}
