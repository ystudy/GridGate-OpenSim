using System.Net;

namespace GridGate.Launcher.Core.Search;

/// <summary>
/// How often one address may ask the search service: 50 calls a second, with a burst of 100. Loopback is never limited, because
/// every region on this machine calls from 127.0.0.1. Memory is capped: past <see cref="MaxAddresses"/> addresses the oldest is
/// forgotten (and then starts again with a full burst).
/// </summary>
public sealed class SearchRateLimiter(TimeProvider time)
{
    public const int MaxAddresses = 4096;
    private const double PerSecond = 50;
    private const double Burst = 100;

    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, (double Tokens, long Stamp)> _buckets = [];
    private readonly Queue<IPAddress> _order = new();

    /// <summary>How many addresses are remembered.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _buckets.Count;
        }
    }

    /// <summary>Whether a call from <paramref name="from"/> may go ahead; a null address counts as a remote one.</summary>
    public bool Allow(IPAddress? from)
    {
        if (from is not null && IPAddress.IsLoopback(from)) return true;
        // One key per machine: the same IPv4 address in its IPv6 form is the same caller.
        var key = from is null ? IPAddress.None : from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from;
        var now = time.GetTimestamp();
        lock (_gate)
        {
            if (!_buckets.TryGetValue(key, out var bucket))
            {
                if (_buckets.Count >= MaxAddresses) _buckets.Remove(_order.Dequeue());
                _order.Enqueue(key);
                bucket = (Burst, now);
            }
            var tokens = Math.Min(Burst, bucket.Tokens + time.GetElapsedTime(bucket.Stamp, now).TotalSeconds * PerSecond);
            var allowed = tokens >= 1;
            _buckets[key] = (allowed ? tokens - 1 : tokens, now);
            return allowed;
        }
    }
}
