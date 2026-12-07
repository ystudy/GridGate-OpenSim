using System.Globalization;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Economy;

namespace GridGate.Launcher.Search;

/// <summary>
/// <c>POST /search/v1/query</c>: the region's OpenSimSearch module asks for places, land, classifieds and events as XML-RPC and gets the
/// answers from the in-memory index (search design §6.4). Open to everyone, like the module's old web service, but limited per
/// address. Odd input never faults: a bad number counts as 0 and the answer is simply empty.
/// </summary>
public static class SearchQueryApi
{
    public const string Path = "/search/v1/query";

    /// <summary>The furthest page start taken as asked: nobody pages this deep, and it keeps the arithmetic far from overflow.</summary>
    private const int MaxStart = 1_000_000;

    private static readonly TimeSpan LimitLogEvery = TimeSpan.FromMinutes(1);
    private static long _lastLimitLog;

    // "parcel_id" in places and land answers is the parcel's info id, not its own id: the viewer opens a result with
    // ParcelInfoRequest, and OpenSim answers that only for an id holding the region's handle and a point in the parcel.
    public static void Map(WebApplication app)
    {
        app.MapPost(Path, Handle).AllowAnonymous().DisableAntiforgery();
    }

    private static async Task<IResult> Handle(HttpContext http, Func<LauncherSettings> settings, SearchIndex index, SearchRateLimiter limiter,
        TimeProvider time, ILogger<SearchIndex> log)
    {
        // A Region Server or Connected Server has no Robust here, so nothing to ask.
        if (!PlanCatalog.RunsRobust(settings())) return Results.NotFound();

        var from = http.Connection.RemoteIpAddress;
        if (!limiter.Allow(from))
        {
            var now = time.GetTimestamp();
            var last = Interlocked.Read(ref _lastLimitLog);
            if ((last == 0 || time.GetElapsedTime(last, now) >= LimitLogEvery) && Interlocked.CompareExchange(ref _lastLimitLog, now, last) == last)
                log.LogWarning("Search asked too often from {Address}; some calls are refused.", from?.ToString() ?? "an unknown address");
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = XmlRpc.MaxBytes;
        XmlRpc.Call? call;
        try
        {
            call = XmlRpc.Read(await Buffer(http.Request.Body, http.RequestAborted), XmlRpc.MaxBytes);
        }
        catch (BadHttpRequestException)
        {
            return Results.BadRequest();
        }
        if (call is null) return Results.BadRequest();

        var p = call.Params;
        var rows = call.Method switch
        {
            "dir_places_query" => Rows(index.Places(Text(p, "text"), Flags(p, "flags"), Int(p, "category"), Start(p)),
                h => [("parcel_id", h.InfoId.ToString()), ("name", h.Name), ("for_sale", h.ForSale), ("auction", h.Auction), ("dwell", 0.0)]),
            "dir_land_query" => Rows(index.Land(Flags(p, "flags"), Flags(p, "type"), Int(p, "price"), Int(p, "area"), Start(p)),
                h =>
                [
                    ("parcel_id", h.InfoId.ToString()), ("name", h.Name), ("auction", h.Auction), ("for_sale", h.ForSale),
                    ("sale_price", h.SalePrice), ("area", h.Area), ("region_UUID", h.RegionId.ToString()),
                    ("landing_point", $"{Coord(h.X)}/{Coord(h.Y)}/{Coord(h.Z)}"),
                ]),
            "dir_classified_query" => Rows(index.Classifieds(Text(p, "text"), Flags(p, "flags"), Int(p, "category"), Start(p)),
                h =>
                [
                    ("classifiedid", h.Id.ToString()), ("name", h.Name), ("classifiedflags", h.Flags),
                    ("creation_date", h.CreationDate), ("expiration_date", h.ExpirationDate), ("priceforlisting", h.PriceForListing),
                ]),
            "classifieds_info_query" => ClassifiedInfo(index, Text(p, "classifiedID")),
            "dir_events_query" => Rows(index.Events(Text(p, "text"), Flags(p, "flags"), time.GetUtcNow().ToUnixTimeSeconds(), Start(p)),
                h =>
                [
                    ("owner_id", h.PosterId.ToString()), ("name", h.Name), ("event_id", checked((int)h.Id)),
                    ("date", GridTime.ViewerDate(h.StartUtc)), ("unix_time", h.StartUtc), ("event_flags", h.Flags),
                    // The map's event markers split this on commas (the places answers use slashes), whole metres.
                    ("landing_point", $"{Whole(h.GlobalX)},{Whole(h.GlobalY)},{Whole(h.GlobalZ)}"),
                ]),
            "event_info_query" => EventInfo(index, Text(p, "eventID"), time.GetUtcNow().ToUnixTimeSeconds()),
            // Popular places come later; the module copes with an empty answer.
            "dir_popular_query" => Rows<int>([], _ => []),
            _ => null,
        };

        var answer = rows is null
            ? XmlRpc.Response([("success", false), ("errorMessage", "Unknown search request"), ("data", Rows<int>([], _ => []))])
            : XmlRpc.Response([("success", true), ("errorMessage", ""), ("data", rows)]);
        return Results.Text(answer, "text/xml");
    }

    /// <summary>The body, read without blocking (the server allows no synchronous reads) and cut one byte past the limit, so an oversized body reads as one.</summary>
    private static async Task<Stream> Buffer(Stream body, CancellationToken ct)
    {
        const int cap = XmlRpc.MaxBytes + 1;
        var copy = new MemoryStream();
        var buffer = new byte[4096];
        int n;
        while (copy.Length < cap && (n = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, cap - copy.Length)), ct)) > 0)
            copy.Write(buffer, 0, n);
        copy.Position = 0;
        return copy;
    }

    private static List<IEnumerable<(string, object)>> Rows<T>(IEnumerable<T> hits, Func<T, (string, object)[]> row) =>
        [.. hits.Select(h => (IEnumerable<(string, object)>)row(h))];

    private static List<IEnumerable<(string, object)>> ClassifiedInfo(SearchIndex index, string id)
    {
        if (!Guid.TryParse(id, out var guid) || index.Classified(guid) is not { } c) return [];
        return
        [
            new (string, object)[]
            {
                ("classifieduuid", c.Id.ToString()), ("creatoruuid", c.CreatorId.ToString()), ("creationdate", c.CreationDate),
                ("expirationdate", c.ExpirationDate), ("category", c.Category), ("name", c.Name), ("description", c.Description),
                ("parceluuid", c.ParcelId.ToString()), ("parentestate", c.ParentEstate), ("snapshotuuid", c.SnapshotId.ToString()),
                ("simname", c.SimName), ("posglobal", c.PosGlobal), ("parcelname", c.ParcelName), ("classifiedflags", c.Flags),
                ("priceforlisting", c.PriceForListing),
            },
        ];
    }

    private static List<IEnumerable<(string, object)>> EventInfo(SearchIndex index, string id, long now)
    {
        if (!uint.TryParse(id.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || index.Event(number, now) is not { } e) return [];
        var r = e.Row;
        return
        [
            new (string, object)[]
            {
                ("event_id", checked((int)r.Id)), ("creator", r.PosterId.ToString()), ("name", r.Title), ("category", e.CategoryName),
                ("description", r.Description), ("date", GridTime.ViewerDate(r.StartUtc)), ("dateUTC", r.StartUtc), ("duration", r.Minutes),
                // No cover charge in the first release.
                ("covercharge", 0), ("coveramount", 0), ("simname", e.RegionName),
                ("globalposition", $"<{Coord(e.GlobalX)}, {Coord(e.GlobalY)}, {Coord(e.GlobalZ)}>"), ("eventflags", e.Flags),
            },
        ];
    }

    /// <summary>Metres cut to a whole number: the viewer reads the marker's point as unsigned integers.</summary>
    private static long Whole(float v) => (long)Math.Max(0, Math.Truncate(v));

    private static string Coord(float v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Text(IReadOnlyDictionary<string, object> p, string name) =>
        p.TryGetValue(name, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" : "";

    /// <summary>A whole number the viewer sent as text (or a number); anything else is 0, and a number too big is cut to the int range.</summary>
    private static long Number(IReadOnlyDictionary<string, object> p, string name) =>
        long.TryParse(Text(p, name).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static int Int(IReadOnlyDictionary<string, object> p, string name) => (int)Math.Clamp(Number(p, name), int.MinValue, int.MaxValue);

    /// <summary>Flag bits: 32 bits, so "-1" and "4294967295" both mean every bit; a value past 32 bits keeps its low ones.</summary>
    private static uint Flags(IReadOnlyDictionary<string, object> p, string name) => unchecked((uint)Number(p, name));

    private static int Start(IReadOnlyDictionary<string, object> p) => Math.Clamp(Int(p, "query_start"), 0, MaxStart);
}
