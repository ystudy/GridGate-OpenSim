using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Search;

/// <summary>
/// The search index's upkeep (search design §6.5). At start it loads the regions' stored copies into the index, before any
/// region has sent. Every <see cref="Period"/> it asks Robust which regions are on the map: a region without a row is hidden
/// from answers (still stored), and one offline for <see cref="DropAfter"/> is deleted. It also refreshes the classifieds from
/// Robust's database, and the events from the search database (<see cref="EventReloads"/>), and once an hour deletes events that
/// ended more than <see cref="KeepEvents"/> ago. When Robust's database can't be read, that step is skipped and the index keeps what it has.
/// </summary>
public sealed class SearchMaintenance(ISearchStore store, SearchIndex index, IGridRegions regions, ClassifiedsReader classifieds,
    TimeProvider time, ILogger<SearchMaintenance> log, Func<LauncherSettings>? settings = null, EventReloads? events = null,
    IEventStore? eventStore = null) : BackgroundService
{
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DropAfter = TimeSpan.FromDays(30);

    /// <summary>How long an ended event stays in its poster's list before the row is deleted.</summary>
    public static readonly TimeSpan KeepEvents = TimeSpan.FromDays(30);

    private static readonly TimeSpan PurgeEvery = TimeSpan.FromHours(1);

    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RestoreWithRetryAsync(stoppingToken);
            using var timer = new PeriodicTimer(Period, time);
            do
            {
                try { await OnceAsync(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogError(e, "The search index could not be kept up to date: {Message}", e.Message);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // The search database may still be starting; keep asking, once a period, until the stored copies are in.
    private async Task RestoreWithRetryAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Period, time);
        while (true)
        {
            if (settings is not null && !PlanCatalog.RunsRobust(settings())) { if (!await timer.WaitForNextTickAsync(ct)) return; continue; }
            try { await RestoreAsync(ct); return; }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning("The search index could not be restored yet; it is tried again in a minute: {Message}", e.Message);
            }
            if (!await timer.WaitForNextTickAsync(ct)) return;
        }
    }

    /// <summary>Loads every stored region copy into the index. Nothing is shown until <see cref="OnceAsync"/> has seen Robust's map.</summary>
    public async Task RestoreAsync(CancellationToken ct)
    {
        foreach (var (feed, _) in await store.LoadAllAsync(ct))
            index.AddRegionIfAbsent(feed.RegionId, feed); // a region that has sent since keeps its newer copy
    }

    /// <summary>One tick (the loop's work; tests call it directly). Nothing runs on a plan without Robust.</summary>
    public async Task OnceAsync(CancellationToken ct)
    {
        if (settings is not null && !PlanCatalog.RunsRobust(settings())) return;

        var list = await regions.ListAsync(ct);
        if (list.Available)
        {
            // Hypergrid links are other grids' regions, not ours.
            var ours = list.Regions.Where(r => !r.IsLink).ToList();
            var online = ours.Select(r => r.Id).ToHashSet();
            index.SetOnline(ours);
            await store.MarkOnlineAsync(online, ct);
            foreach (var gone in await store.DropRegionsOfflineSinceAsync(time.GetUtcNow().Add(-DropAfter).ToUnixTimeSeconds(), ct))
                index.RemoveRegion(gone);
        }

        if (await classifieds.ReadAsync(ct) is { } all) index.ReplaceClassifieds(all);

        await EventsAsync(ct);
    }

    // A failed step is logged and the index keeps the events it has, as for the classifieds.
    private async Task EventsAsync(CancellationToken ct)
    {
        if (events is null) return;
        try
        {
            var now = time.GetUtcNow();
            if (eventStore is not null && now - _lastPurge >= PurgeEvery)
            {
                await eventStore.PurgeEndedBeforeAsync(now.Add(-KeepEvents).ToUnixTimeSeconds(), ct);
                _lastPurge = now;
            }
            await events.ReloadAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning("The events could not be refreshed; the index keeps the ones it has: {Message}", e.Message);
        }
    }
}
