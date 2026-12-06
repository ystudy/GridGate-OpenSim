using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Search;

/// <summary>
/// The search index's upkeep (search design §6.5). At start it loads the regions' stored copies into the index, before any
/// region has sent. Every <see cref="Period"/> it asks Robust which regions are on the map: a region without a row is hidden
/// from answers (still stored), and one offline for <see cref="DropAfter"/> is deleted. It also refreshes the classifieds from
/// Robust's database. When Robust's database can't be read, that step is skipped and the index keeps what it has.
/// </summary>
public sealed class SearchMaintenance(ISearchStore store, SearchIndex index, IGridRegions regions, ClassifiedsReader classifieds,
    TimeProvider time, ILogger<SearchMaintenance> log, Func<LauncherSettings>? settings = null) : BackgroundService
{
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DropAfter = TimeSpan.FromDays(30);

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
            var online = list.Regions.Where(r => !r.IsLink).Select(r => r.Id).ToHashSet();
            index.SetOnline(online);
            await store.MarkOnlineAsync(online, ct);
            foreach (var gone in await store.DropRegionsOfflineSinceAsync(time.GetUtcNow().Add(-DropAfter).ToUnixTimeSeconds(), ct))
                index.RemoveRegion(gone);
        }

        if (await classifieds.ReadAsync(ct) is { } all) index.ReplaceClassifieds(all);
    }
}
