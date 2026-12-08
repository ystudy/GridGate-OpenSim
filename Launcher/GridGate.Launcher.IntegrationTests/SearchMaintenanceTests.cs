using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Search;
using GridGate.Search.Wire;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

[Collection(GridCollection.Name)]
public sealed class SearchMaintenanceTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>
{
    private static readonly Guid A = Guid.Parse("a1000000-0000-0000-0000-0000000000a1");
    private static readonly Guid B = Guid.Parse("b2000000-0000-0000-0000-0000000000b2");
    private const uint All = DirFlags.IncludePG | DirFlags.IncludeMature | DirFlags.IncludeAdult;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    private sealed class FakeRegions : IGridRegions
    {
        public List<GridRegion> Rows { get; } = [];
        public bool Available { get; set; } = true;
        public Task<GridRegionList> ListAsync(CancellationToken ct) =>
            Task.FromResult(Available ? new GridRegionList([.. Rows], true) : GridRegionList.Unavailable);
    }

    private sealed record Rig(SearchStore Store, SearchIndex Index, FakeRegions Regions, SearchMaintenance Service, MoneyTestDatabase Db,
        EventStore Events);

    private async Task<Rig> StartAsync()
    {
        var db = await maria.FreshAsync();
        await db.EnsureSearchSchemaAsync();
        await ClassifiedsReaderTests.MakeTableAsync(db);
        var store = new SearchStore(() => db.Settings, _clock);
        var index = new SearchIndex();
        var regions = new FakeRegions();
        var events = new EventStore(() => db.Settings, _clock);
        var service = new SearchMaintenance(store, index, regions, new ClassifiedsReader(() => db.Settings, _clock), _clock,
            NullLogger<SearchMaintenance>.Instance, null, new EventReloads(events, index, _clock), events);
        return new Rig(store, index, regions, service, db, events);
    }

    /// <summary>A store whose LoadAllAsync reads the stored copies, then waits for the test before returning them.</summary>
    private sealed class GatedStore(ISearchStore inner) : ISearchStore
    {
        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SaveRegionAsync(string keyId, RegionFeed feed, string checksum, CancellationToken ct) => inner.SaveRegionAsync(keyId, feed, checksum, ct);
        public async Task<IReadOnlyList<(RegionFeed Feed, long LastOnline)>> LoadAllAsync(CancellationToken ct)
        {
            var all = await inner.LoadAllAsync(ct);
            Read.SetResult();
            await Release.Task;
            return all;
        }
        public Task MarkOnlineAsync(IReadOnlyCollection<Guid> online, CancellationToken ct) => inner.MarkOnlineAsync(online, ct);
        public Task<IReadOnlyList<Guid>> DropRegionsOfflineSinceAsync(long cutoffUnix, CancellationToken ct) => inner.DropRegionsOfflineSinceAsync(cutoffUnix, ct);
        public Task<IReadOnlyList<(Guid RegionId, string Name, long ReceivedAt)>> SendsAsync(CancellationToken ct) => inner.SendsAsync(ct);
    }

    private static RegionFeed Region(Guid id, string parcel) =>
        new(id, "Region " + id.ToString()[..2], 1, false, true,
            [new ParcelFeed(Guid.Parse("30000000-0000-0000-0000-000000000001"), parcel, "", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(),
                Guid.Empty, false, 1, 2, 3, Guid.Empty, false, Guid.NewGuid())], []);

    private static GridRegion Row(Guid id, bool link = false) => new(id, "R", 0, 0, link);

    private static string[] Names(SearchIndex index) => index.Places("", All, -1, 0).Select(h => h.Name).ToArray();

    [Fact]
    public async Task Index_is_restored_at_start()
    {
        var r = await StartAsync();
        await r.Store.SaveRegionAsync("k", Region(A, "Alpha"), "c", Ct);
        r.Regions.Rows.Add(Row(A));

        Assert.Empty(Names(r.Index));
        await r.Service.RestoreAsync(Ct);
        // Restored but nothing is online until Robust has been asked.
        Assert.Empty(Names(r.Index));
        await r.Service.OnceAsync(Ct);

        Assert.Equal(["Alpha"], Names(r.Index));
    }

    [Fact]
    public async Task Offline_region_is_hidden_then_back()
    {
        var r = await StartAsync();
        await r.Store.SaveRegionAsync("k", Region(A, "Alpha"), "c", Ct);
        await r.Service.RestoreAsync(Ct);
        r.Regions.Rows.Add(Row(A));
        await r.Service.OnceAsync(Ct);
        Assert.Equal(["Alpha"], Names(r.Index));

        r.Regions.Rows.Clear();
        await r.Service.OnceAsync(Ct);
        Assert.Empty(Names(r.Index));
        Assert.Single(await r.Store.LoadAllAsync(Ct)); // hidden, not deleted

        r.Regions.Rows.Add(Row(A));
        await r.Service.OnceAsync(Ct);
        Assert.Equal(["Alpha"], Names(r.Index));
    }

    [Fact]
    public async Task A_hypergrid_link_does_not_count_as_online()
    {
        var r = await StartAsync();
        await r.Store.SaveRegionAsync("k", Region(A, "Alpha"), "c", Ct);
        await r.Service.RestoreAsync(Ct);
        r.Regions.Rows.Add(Row(A, link: true));

        await r.Service.OnceAsync(Ct);

        Assert.Empty(Names(r.Index));
    }

    [Fact]
    public async Task Region_gone_30_days_is_dropped()
    {
        var r = await StartAsync();
        await r.Store.SaveRegionAsync("k", Region(A, "Alpha"), "ca", Ct);
        await r.Store.SaveRegionAsync("k", Region(B, "Beta"), "cb", Ct);
        await r.Service.RestoreAsync(Ct);
        r.Regions.Rows.AddRange([Row(A), Row(B)]);
        await r.Service.OnceAsync(Ct);
        Assert.Equal(["Alpha", "Beta"], Names(r.Index));

        // B leaves the map.
        r.Regions.Rows.RemoveAll(x => x.Id == B);
        _clock.Advance(TimeSpan.FromDays(29));
        await r.Service.OnceAsync(Ct);
        Assert.Equal(2, (await r.Store.LoadAllAsync(Ct)).Count);

        _clock.Advance(TimeSpan.FromDays(2));
        await r.Service.OnceAsync(Ct);

        var (left, _) = Assert.Single(await r.Store.LoadAllAsync(Ct));
        Assert.Equal(A, left.RegionId);
        // Gone from the index too: back on the map it shows nothing until it sends again.
        r.Regions.Rows.Add(Row(B));
        await r.Service.OnceAsync(Ct);
        Assert.Equal(["Alpha"], Names(r.Index));
    }

    [Fact]
    public async Task Expired_classified_left_out()
    {
        var r = await StartAsync();
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        await ClassifiedsReaderTests.AddAsync(r.Db, Guid.NewGuid(), "Live ad", now + 100);
        await ClassifiedsReaderTests.AddAsync(r.Db, Guid.NewGuid(), "Old ad", now - 100);

        await r.Service.OnceAsync(Ct);

        Assert.Equal(["Live ad"], r.Index.Classifieds("", 0xFFFFFFFF, -1, 0).Select(c => c.Name).ToArray());
    }

    [Fact]
    public async Task Robust_down_keeps_what_we_have()
    {
        var r = await StartAsync();
        var down = r.Db.Settings with { MariaDbPort = MoneyMariaDb.FreePort() };
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        await ClassifiedsReaderTests.AddAsync(r.Db, Guid.NewGuid(), "Live ad", now + 100);
        await r.Store.SaveRegionAsync("k", Region(A, "Alpha"), "c", Ct);
        await r.Service.RestoreAsync(Ct);
        r.Regions.Rows.Add(Row(A));
        await r.Service.OnceAsync(Ct);

        // Robust's regions can't be read and its classifieds can't either (a reader pointed at a dead port).
        r.Regions.Available = false;
        var blind = new SearchMaintenance(r.Store, r.Index, r.Regions, new ClassifiedsReader(() => down, _clock), _clock,
            NullLogger<SearchMaintenance>.Instance);
        _clock.Advance(TimeSpan.FromDays(40));
        await blind.OnceAsync(Ct);

        Assert.Equal(["Alpha"], Names(r.Index));
        Assert.Single(await r.Store.LoadAllAsync(Ct));
        Assert.Equal(["Live ad"], r.Index.Classifieds("", 0xFFFFFFFF, -1, 0).Select(c => c.Name).ToArray());
    }

    [Fact]
    public async Task A_send_that_lands_during_the_restore_is_kept()
    {
        var r = await StartAsync();
        await r.Store.SaveRegionAsync("k", Region(A, "Old"), "c1", Ct);
        var gated = new GatedStore(r.Store);
        var service = new SearchMaintenance(gated, r.Index, r.Regions, new ClassifiedsReader(() => r.Db.Settings, _clock), _clock,
            NullLogger<SearchMaintenance>.Instance);

        var restore = service.RestoreAsync(Ct);
        await gated.Read.Task; // the restore holds A's old copy
        // A's send arrives now: stored and indexed, as the feed endpoint does.
        await r.Store.SaveRegionAsync("k", Region(A, "New"), "c2", Ct);
        r.Index.ReplaceRegion(A, Region(A, "New"));
        gated.Release.SetResult();
        await restore;

        r.Regions.Rows.Add(Row(A));
        await service.OnceAsync(Ct);
        Assert.Equal(["New"], Names(r.Index));
    }

    private EventRow EventAt(Guid region, long start, int minutes) =>
        new(0, A, "Dance night", "", "Club", 23, start, minutes, region, Guid.NewGuid(), "Ballroom", 10f, 20f, 30f, 0, false, null, null);

    [Fact]
    public async Task Tick_reloads_events()
    {
        var r = await StartAsync();
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        await r.Store.SaveRegionAsync("k", Region(A, "Alpha"), "c", Ct);
        await r.Service.RestoreAsync(Ct);
        r.Regions.Rows.Add(new GridRegion(A, "Alpha", 1000, 1001));
        var id = await r.Events.AddAsync(EventAt(A, now + 3600, 60), Ct);

        Assert.Empty(r.Index.Events("u||", All, now, 0));
        await r.Service.OnceAsync(Ct);

        var hit = Assert.Single(r.Index.Events("u||", All, now, 0));
        Assert.Equal(id, hit.Id);
        Assert.Equal(1000 * 256 + 10f, hit.GlobalX);
        Assert.Equal("Nightlife/Entertainment", r.Index.Event(id, now)!.CategoryName);
    }

    [Fact]
    public async Task Old_events_are_purged()
    {
        var r = await StartAsync();
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var old = await r.Events.AddAsync(EventAt(A, now - 31 * 86400, 60), Ct);
        var recent = await r.Events.AddAsync(EventAt(A, now - 10 * 86400, 60), Ct);

        await r.Service.OnceAsync(Ct);

        Assert.Null(await r.Events.GetAsync(old, Ct));
        Assert.NotNull(await r.Events.GetAsync(recent, Ct));
    }

    [Fact]
    public async Task Failed_event_reload_keeps_the_events_and_the_tick_goes_on()
    {
        var r = await StartAsync();
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        await r.Store.SaveRegionAsync("k", Region(A, "Alpha"), "c", Ct);
        await r.Service.RestoreAsync(Ct);
        r.Regions.Rows.Add(Row(A));
        await r.Events.AddAsync(EventAt(A, now + 3600, 60), Ct);
        await r.Service.OnceAsync(Ct);

        var down = new EventStore(() => r.Db.Settings with { MariaDbPort = MoneyMariaDb.FreePort() }, _clock);
        var blind = new SearchMaintenance(r.Store, r.Index, r.Regions, new ClassifiedsReader(() => r.Db.Settings, _clock), _clock,
            NullLogger<SearchMaintenance>.Instance, null, new EventReloads(down, r.Index, _clock), down);
        await blind.OnceAsync(Ct);

        Assert.Single(r.Index.Events("u||", All, now, 0));
    }
}
