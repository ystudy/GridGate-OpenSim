using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Money;
using GridGate.Search.Wire;

namespace GridGate.Launcher.Search;

/// <summary>
/// <c>POST /search/v1/feed</c>: a region program sends its whole region's copy with its search key (search design §6.3).
/// The only way in to search, so the key, the region, the size and the shape are all checked before anything is stored.
/// Nothing here logs what was sent: no key, no body.
/// </summary>
public static class SearchFeedApi
{
    public const string Path = "/search/v1/feed";
    private const string Scheme = "GridGateRegion ";
    private static readonly TimeSpan FailureLogEvery = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>When a wrong key from each address was last logged.</summary>
    private static readonly ConcurrentDictionary<IPAddress, DateTimeOffset> LastFailureLog = new();

    public static void Map(WebApplication app)
    {
        app.MapPost(Path, Handle).AllowAnonymous().DisableAntiforgery();
    }

    /// <summary>
    /// The same feed on the Region Server link (search plan 2), for regions on paired Region Servers: only a paired server's key
    /// is taken, never a local program's, and it covers the regions Robust lists at that server that are pinned to it, waiting
    /// or confirmed. A wrong key counts against its address and is slowed down as money's are.
    /// </summary>
    public static void MapLink(IEndpointRouteBuilder app, Func<LauncherSettings> settings, RegionPins pins, MoneyAuthFailures failures,
        ISearchStore store, SearchIndex index, SearchFeedStats stats, ILogger log)
    {
        var stopping = app.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        app.MapPost(Path, async (HttpContext http) =>
        {
            var ct = http.RequestAborted;
            var s = settings();
            if (!RegionKeyRing.ForPairedServers(s).TryAuthenticate(KeyOf(http), out var grant) || grant is null)
            {
                var wait = failures.RecordFailure(http.Connection.RemoteIpAddress ?? IPAddress.None);
                stats.Refused("key");
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }
            return await ReceiveAsync(http, grant, c => pins.CoveringAsync(s, grant, c, raiseMoves: false, includeWaiting: true), store, index, stats, stopping, log);
        });
    }

    private static async Task<IResult> Handle(HttpContext http, Func<LauncherSettings> settings, ISearchStore store, SearchIndex index, SearchFeedStats stats,
        TimeProvider time, IHostApplicationLifetime lifetime, ILogger<SearchIndex> log)
    {
        var s = settings();
        // A Region Server or Connected Server has no Robust here, so no feed.
        if (!PlanCatalog.RunsRobust(s)) return Results.NotFound();

        if (!RegionKeyRing.ForSearch(s).TryAuthenticate(KeyOf(http), out var grant) || grant is null)
        {
            stats.Refused("key");
            var ip = http.Connection.RemoteIpAddress ?? IPAddress.None;
            var now = time.GetUtcNow();
            if (LastFailureLog.Count > 4096) LastFailureLog.Clear();
            var last = LastFailureLog.GetOrAdd(ip, DateTimeOffset.MinValue);
            if (now - last >= FailureLogEvery && LastFailureLog.TryUpdate(ip, now, last))
                log.LogWarning("A search feed with a wrong or missing key came from {Address}.", ip);
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }
        // A program's key covers its own regions already.
        return await ReceiveAsync(http, grant, _ => Task.FromResult(grant), store, index, stats, lifetime.ApplicationStopping, log);
    }

    private static string? KeyOf(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        return header.StartsWith(Scheme, StringComparison.Ordinal) ? header[Scheme.Length..] : null;
    }

    /// <summary>
    /// What both feeds do once the key is known: read the copy within the limits, check its shape, make sure the key covers its
    /// region (<paramref name="covering"/> fills in the regions it covers now), store it and index it.
    /// </summary>
    private static async Task<IResult> ReceiveAsync(HttpContext http, RegionKeyGrant grant, Func<CancellationToken, Task<RegionKeyGrant>> covering,
        ISearchStore store, SearchIndex index, SearchFeedStats stats, CancellationToken stopping, ILogger log)
    {
        var ct = http.RequestAborted;
        // Cap the body twice: the server's own limit for this endpoint, and our count of what we actually read, since
        // Content-Length may be missing or wrong.
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = FeedLimits.MaxBodyBytes;
        if (http.Request.ContentLength > FeedLimits.MaxBodyBytes) return Refuse(stats, "too-large", Results.StatusCode(StatusCodes.Status413PayloadTooLarge));
        byte[] body;
        try
        {
            body = await ReadCappedAsync(http.Request.Body, FeedLimits.MaxBodyBytes, ct);
        }
        catch (BodyTooLarge)
        {
            return Refuse(stats, "too-large", Results.StatusCode(StatusCodes.Status413PayloadTooLarge));
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Refuse(stats, "too-large", Results.StatusCode(StatusCodes.Status413PayloadTooLarge));
        }

        RegionFeed? feed;
        try
        {
            feed = JsonSerializer.Deserialize<RegionFeed>(body, Json);
        }
        catch (JsonException)
        {
            return Refuse(stats, "invalid", Results.BadRequest());
        }
        if (feed is null || feed.Parcels is null || feed.Objects is null) return Refuse(stats, "invalid", Results.BadRequest());

        try
        {
            grant = await covering(ct);
        }
        catch (MoneyUnavailableException e)
        {
            log.LogWarning("A search feed from {KeyId} couldn't be checked: the grid's region list or the pairing records can't be read ({Error}).",
                grant.KeyId, e.InnerException?.GetType().Name ?? e.GetType().Name);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        if (!grant.Regions.Contains(feed.RegionId))
        {
            log.LogWarning("Search key {KeyId} sent a copy for region {Region}, which isn't one of its regions; refused.", grant.KeyId, feed.RegionId);
            return Refuse(stats, "region", Results.StatusCode(StatusCodes.Status403Forbidden));
        }

        if (feed.Parcels.Count > FeedLimits.MaxParcels || feed.Objects.Count > FeedLimits.MaxObjects)
            return Refuse(stats, "too-large", Results.StatusCode(StatusCodes.Status413PayloadTooLarge));
        if (!Valid(feed)) return Refuse(stats, "invalid", Results.BadRequest());

        try
        {
            // The checksum is ours: whatever the region may have computed is never read. A big region's save may outlast the
            // sender's wait; it still finishes and is indexed, and only the launcher stopping cuts it short.
            await store.SaveRegionAsync(grant.KeyId, feed, FeedChecksum.Of(feed), stopping);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "A search feed from {KeyId} could not be stored.", grant.KeyId);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        index.ReplaceRegion(feed.RegionId, feed);
        return Results.NoContent();
    }

    /// <summary>Counts a refused send, then answers with <paramref name="result"/>.</summary>
    private static IResult Refuse(SearchFeedStats stats, string reason, IResult result)
    {
        stats.Refused(reason);
        return result;
    }

    /// <summary>
    /// No missing text or parcel info id, no text over the limits, and no ID twice (a duplicate would make the checksum depend
    /// on order).
    /// </summary>
    private static bool Valid(RegionFeed f)
    {
        if (f.Name is null || f.Name.Length > FeedLimits.MaxName) return false;
        var parcels = new HashSet<Guid>();
        foreach (var p in f.Parcels)
        {
            if (p is null || p.Name is null || p.Description is null || p.InfoId == Guid.Empty) return false;
            if (p.Name.Length > FeedLimits.MaxName || p.Description.Length > FeedLimits.MaxDescription) return false;
            if (!parcels.Add(p.ParcelId)) return false;
        }
        var objects = new HashSet<Guid>();
        foreach (var o in f.Objects)
        {
            if (o is null || o.Name is null || o.Description is null) return false;
            if (o.Name.Length > FeedLimits.MaxName || o.Description.Length > FeedLimits.MaxDescription) return false;
            if (!objects.Add(o.ObjectId)) return false;
        }
        return true;
    }

    private sealed class BodyTooLarge : Exception;

    private static async Task<byte[]> ReadCappedAsync(Stream body, int max, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > max) throw new BodyTooLarge();
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }
}
