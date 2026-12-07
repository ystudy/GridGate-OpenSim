using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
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

    private static async Task<IResult> Handle(HttpContext http, Func<LauncherSettings> settings, ISearchStore store, SearchIndex index,
        TimeProvider time, IHostApplicationLifetime lifetime, ILogger<SearchIndex> log)
    {
        var ct = http.RequestAborted;
        var s = settings();
        // A Region Server or Connected Server has no Robust here, so no feed.
        if (!PlanCatalog.RunsRobust(s)) return Results.NotFound();

        var header = http.Request.Headers.Authorization.ToString();
        var key = header.StartsWith(Scheme, StringComparison.Ordinal) ? header[Scheme.Length..] : null;
        if (!RegionKeyRing.ForSearch(s).TryAuthenticate(key, out var grant) || grant is null)
        {
            var ip = http.Connection.RemoteIpAddress ?? IPAddress.None;
            var now = time.GetUtcNow();
            if (LastFailureLog.Count > 4096) LastFailureLog.Clear();
            var last = LastFailureLog.GetOrAdd(ip, DateTimeOffset.MinValue);
            if (now - last >= FailureLogEvery && LastFailureLog.TryUpdate(ip, now, last))
                log.LogWarning("A search feed with a wrong or missing key came from {Address}.", ip);
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        // Cap the body twice: the server's own limit for this endpoint, and our count of what we actually read, since
        // Content-Length may be missing or wrong.
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = FeedLimits.MaxBodyBytes;
        if (http.Request.ContentLength > FeedLimits.MaxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        byte[] body;
        try
        {
            body = await ReadCappedAsync(http.Request.Body, FeedLimits.MaxBodyBytes, ct);
        }
        catch (BodyTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        RegionFeed? feed;
        try
        {
            feed = JsonSerializer.Deserialize<RegionFeed>(body, Json);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        if (feed is null || feed.Parcels is null || feed.Objects is null) return Results.BadRequest();

        if (!grant.Regions.Contains(feed.RegionId))
        {
            log.LogWarning("Search key {KeyId} sent a copy for region {Region}, which isn't one of its regions; refused.", grant.KeyId, feed.RegionId);
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (feed.Parcels.Count > FeedLimits.MaxParcels || feed.Objects.Count > FeedLimits.MaxObjects)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (!Valid(feed)) return Results.BadRequest();

        try
        {
            // The checksum is ours: whatever the region may have computed is never read. A big region's save may outlast the
            // sender's wait; it still finishes and is indexed, and only the launcher stopping cuts it short.
            await store.SaveRegionAsync(grant.KeyId, feed, FeedChecksum.Of(feed), lifetime.ApplicationStopping);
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
