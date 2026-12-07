using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Search;
using GridGate.Search.Wire;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class EventReloadsTests
{
    private static readonly Guid R1 = Guid.Parse("20000000-0000-0000-0000-000000000001");

    private static EventRow Event(uint id, long start) =>
        new(id, Guid.NewGuid(), "Dance " + id, "", "Club", 23, start, 60, R1, Guid.NewGuid(), "Ballroom", 1f, 2f, 3f, 0, false, null, null);

    /// <summary>Each read takes the rows that are current when it starts, then waits for the test before returning them.</summary>
    private sealed class GatedStore(Func<IReadOnlyList<EventRow>> rows) : IEventStore
    {
        public List<TaskCompletionSource> Reads { get; } = [];
        public List<TaskCompletionSource> Releases { get; } = [];

        public async Task<IReadOnlyList<EventRow>> CurrentAsync(long nowUnix, CancellationToken ct)
        {
            var seen = rows();
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Reads) { Reads.Add(read); Releases.Add(release); }
            read.SetResult();
            await release.Task;
            return seen;
        }

        public Task<uint> AddAsync(EventRow e, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateAsync(EventRow e, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> CancelAsync(uint id, Guid poster, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> TakeDownAsync(uint id, string by, string reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<EventRow?> GetAsync(uint id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventRow>> ByPosterAsync(Guid poster, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> UpcomingCountAsync(Guid poster, long nowUnix, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventRow>> AllNotPurgedAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<int> PurgeEndedBeforeAsync(long cutoffUnix, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventPlace>> PlacesAsync(Guid owner, IReadOnlyCollection<Guid> groups, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_reload_that_read_before_a_write_cannot_publish_after_the_reload_that_saw_it()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        IReadOnlyList<EventRow> stored = [];
        var store = new GatedStore(() => stored);
        var index = new SearchIndex();
        index.ReplaceRegion(R1, new RegionFeed(R1, "Alpha", 0, false, true, [], []));
        index.SetOnline(new HashSet<Guid> { R1 });
        var reloads = new EventReloads(store, index, clock);

        var tick = reloads.ReloadAsync(TestContext.Current.CancellationToken);
        await store.Reads[0].Task; // the tick has read the old rows (none)
        stored = [Event(1, now + 3600)]; // a website write lands
        var website = reloads.ReloadAsync(TestContext.Current.CancellationToken);

        // Give the website's reload time to reach the store. Unserialized, it reads at once and finishes first, and then the
        // tick's older rows land last; serialized, it waits its turn.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        if (store.Reads.Count > 1) { store.Releases[1].SetResult(); await website; }
        store.Releases[0].SetResult();
        await tick;
        if (!website.IsCompleted)
        {
            while (store.Reads.Count < 2) await Task.Delay(10, TestContext.Current.CancellationToken);
            store.Releases[1].SetResult();
            await website;
        }

        Assert.Equal([1u], index.Events("u||", DirFlags.IncludePG, now, 0).Select(h => h.Id).ToArray());
    }
}
