using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Search;

/// <summary>
/// Reads the events that have not ended from the <c>search</c> database into the search index. The maintenance loop calls it
/// every minute; the website calls it after each write, so a new, changed or cancelled event shows in search at once.
/// </summary>
public sealed class EventReloads(IEventStore store, SearchIndex index, TimeProvider time, Func<LauncherSettings>? settings = null)
{
    // One reload at a time, so a slow read that started before a write can't publish after the reload that saw the write.
    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task ReloadAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var current = await store.CurrentAsync(time.GetUtcNow().ToUnixTimeSeconds(), ct);
            index.ReplaceEvents(current, settings?.Invoke().Search.Kinds);
        }
        finally { _one.Release(); }
    }
}
