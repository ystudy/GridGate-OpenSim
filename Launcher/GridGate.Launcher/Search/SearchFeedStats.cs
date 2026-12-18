namespace GridGate.Launcher.Search;

/// <summary>
/// How many search sends the launcher has refused since it started, by reason, for the Search settings page. Only sends the
/// sender caused count; the launcher's own failures (the database or the pairing records can't be read) do not. Counts are
/// kept in memory only.
/// </summary>
public sealed class SearchFeedStats(TimeProvider? time = null)
{
    /// <summary>The reasons a send is refused: a wrong or missing key, a region the key doesn't cover, a copy that isn't valid, and one that is too big.</summary>
    public static readonly IReadOnlyList<string> Reasons = ["key", "region", "invalid", "too-large"];

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _counts = Reasons.ToDictionary(r => r, _ => 0);
    private DateTimeOffset? _last;

    public void Refused(string reason)
    {
        lock (_gate)
        {
            _counts[reason] = _counts.GetValueOrDefault(reason) + 1;
            _last = _time.GetUtcNow();
        }
    }

    /// <summary>A copy of the counts: every reason, 0 when none.</summary>
    public IReadOnlyDictionary<string, int> Counts
    {
        get { lock (_gate) return new Dictionary<string, int>(_counts); }
    }

    /// <summary>When the last send was refused; null when none was.</summary>
    public DateTimeOffset? Last
    {
        get { lock (_gate) return _last; }
    }
}
