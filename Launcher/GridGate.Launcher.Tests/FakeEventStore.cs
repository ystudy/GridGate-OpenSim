using GridGate.Launcher.Core.Search;

namespace GridGate.Launcher.Tests;

/// <summary>An <see cref="IEventStore"/> in memory, for the events pages: the same rules as the table, no database.</summary>
internal sealed class FakeEventStore(Func<DateTimeOffset> now) : IEventStore
{
    private readonly Lock _gate = new();
    private readonly List<EventRow> _rows = [];
    private uint _next = 1;

    /// <summary>The parcels the store says people may use; <see cref="PlacesAsync"/> picks from them like the real query.</summary>
    public List<EventPlace> Parcels { get; } = [];

    /// <summary>When set, every call throws it (the search database is down), except <see cref="CurrentAsync"/>.</summary>
    public Exception? Down { get; set; }

    /// <summary>When set, only <see cref="CurrentAsync"/> (what a search reload reads) throws it.</summary>
    public Exception? CurrentDown { get; set; }

    private void Check()
    {
        if (Down is { } e) throw e;
    }

    public IReadOnlyList<EventRow> Rows
    {
        get { lock (_gate) return [.. _rows]; }
    }

    /// <summary>Puts a row in as it is, with its id (a new one when the id is 0).</summary>
    public EventRow Seed(EventRow e)
    {
        lock (_gate)
        {
            var row = e with { Id = e.Id == 0 ? _next++ : e.Id };
            _next = Math.Max(_next, row.Id + 1);
            _rows.Add(row);
            return row;
        }
    }

    public Task<uint> AddAsync(EventRow e, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            var id = _next++;
            _rows.Add(e with { Id = id, PostedAt = now().ToUnixTimeSeconds() });
            return Task.FromResult(id);
        }
    }

    public Task<bool> UpdateAsync(EventRow e, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            var i = _rows.FindIndex(r => r.Id == e.Id && r.PosterId == e.PosterId && r.TakenDownBy is null);
            if (i < 0) return Task.FromResult(false);
            _rows[i] = e with { PostedAt = _rows[i].PostedAt, Cancelled = _rows[i].Cancelled };
            return Task.FromResult(true);
        }
    }

    public Task<bool> CancelAsync(uint id, Guid poster, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            var i = _rows.FindIndex(r => r.Id == id && r.PosterId == poster && r.TakenDownBy is null);
            if (i < 0) return Task.FromResult(false);
            _rows[i] = _rows[i] with { Cancelled = true };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TakeDownAsync(uint id, string by, string reason, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            var i = _rows.FindIndex(r => r.Id == id && r.TakenDownBy is null);
            if (i < 0) return Task.FromResult(false);
            _rows[i] = _rows[i] with { TakenDownBy = by, TakenDownReason = reason };
            return Task.FromResult(true);
        }
    }

    public Task<EventRow?> GetAsync(uint id, CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult(_rows.FirstOrDefault(r => r.Id == id));
    }

    public Task<IReadOnlyList<EventRow>> ByPosterAsync(Guid poster, CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult<IReadOnlyList<EventRow>>(_rows.Where(r => r.PosterId == poster).ToList());
    }

    public Task<int> UpcomingCountAsync(Guid poster, long nowUnix, CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult(_rows.Count(r => r.PosterId == poster && r.Listed && r.EndUtc > nowUnix));
    }

    public Task<IReadOnlyList<EventRow>> CurrentAsync(long nowUnix, CancellationToken ct)
    {
        if (CurrentDown is { } down) throw down;
        lock (_gate) return Task.FromResult<IReadOnlyList<EventRow>>(_rows.Where(r => r.Listed && r.EndUtc > nowUnix).OrderBy(r => r.StartUtc).ToList());
    }

    public Task<IReadOnlyList<EventRow>> AllNotPurgedAsync(CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult<IReadOnlyList<EventRow>>([.. _rows]);
    }

    public Task<int> PurgeEndedBeforeAsync(long cutoffUnix, CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult(_rows.RemoveAll(r => r.EndUtc < cutoffUnix));
    }

    public Task<IReadOnlyList<EventPlace>> PlacesAsync(Guid owner, IReadOnlyCollection<Guid> groups, CancellationToken ct)
    {
        Check();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<EventPlace>>(Parcels
                .Where(p => p.OwnerId == owner || (p.GroupOwned && groups.Contains(p.GroupId)))
                .OrderBy(p => p.RegionName).ThenBy(p => p.ParcelName).ToList());
    }
}
