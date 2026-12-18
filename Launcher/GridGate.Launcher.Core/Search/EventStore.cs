using GridGate.Launcher.Core.Database;
using GridGate.Launcher.Core.Settings;
using MySqlConnector;

namespace GridGate.Launcher.Core.Search;

/// <summary>
/// One event a resident posted: what, when, and where. <see cref="Kind"/> is the kind's name and <see cref="Category"/> its
/// viewer category number. Times are Unix seconds, UTC.
/// </summary>
public sealed record EventRow(uint Id, Guid PosterId, string Title, string Description, string Kind, int Category, long StartUtc,
    int Minutes, Guid RegionId, Guid ParcelId, string ParcelName, float X, float Y, float Z, long PostedAt, bool Cancelled,
    string? TakenDownBy, string? TakenDownReason)
{
    public long EndUtc => StartUtc + Minutes * 60L;

    /// <summary>True while the event is neither cancelled by its poster nor taken down by staff.</summary>
    public bool Listed => !Cancelled && TakenDownBy is null;
}

/// <summary>
/// A parcel a resident may hold an event on: their own, or land of a group they are in. X, Y, Z are where a visitor lands
/// (<see cref="EventLanding.Point"/>).
/// </summary>
public sealed record EventPlace(Guid RegionId, string RegionName, Guid ParcelId, string ParcelName, float X, float Y, float Z,
    Guid OwnerId, Guid GroupId, bool GroupOwned);

/// <summary>What the events pages and the search index need from the <c>search</c> database; tests swap it.</summary>
public interface IEventStore
{
    /// <summary>Stores a new event (its <c>Id</c> is ignored, the posting time is now) and returns the new id.</summary>
    Task<uint> AddAsync(EventRow e, CancellationToken ct);

    /// <summary>Changes what an event is about and where, only for its poster and only while staff have not taken it down; false if nothing changed.</summary>
    Task<bool> UpdateAsync(EventRow e, CancellationToken ct);

    /// <summary>Cancels the poster's own event; false if it is not theirs, or staff took it down.</summary>
    Task<bool> CancelAsync(uint id, Guid poster, CancellationToken ct);

    /// <summary>Staff take an event down; false if there is no such event or staff already took it down (the first name and reason stay).</summary>
    Task<bool> TakeDownAsync(uint id, string by, string reason, CancellationToken ct);

    Task<EventRow?> GetAsync(uint id, CancellationToken ct);

    Task<IReadOnlyList<EventRow>> ByPosterAsync(Guid poster, CancellationToken ct);

    /// <summary>How many of the poster's listed events have not ended yet.</summary>
    Task<int> UpcomingCountAsync(Guid poster, long nowUnix, CancellationToken ct);

    /// <summary>Listed events that have not ended yet, soonest first.</summary>
    Task<IReadOnlyList<EventRow>> CurrentAsync(long nowUnix, CancellationToken ct);

    /// <summary>Every stored event, whatever its state, for the index at start-up.</summary>
    Task<IReadOnlyList<EventRow>> AllNotPurgedAsync(CancellationToken ct);

    /// <summary>Deletes the events that ended before the cutoff; returns how many.</summary>
    Task<int> PurgeEndedBeforeAsync(long cutoffUnix, CancellationToken ct);

    /// <summary>The parcels the owner owns, plus group-owned parcels of the given groups, by region and then parcel name.</summary>
    Task<IReadOnlyList<EventPlace>> PlacesAsync(Guid owner, IReadOnlyCollection<Guid> groups, CancellationToken ct);
}

/// <summary>The events table of the <c>search</c> database.</summary>
public sealed class EventStore(Func<LauncherSettings> settings, TimeProvider time) : IEventStore
{
    private const uint TimeoutSeconds = 10;
    private const string Columns = "event_id, poster_id, title, description, kind, category, start_utc, minutes, region_id, parcel_id, " +
        "parcel_name, landing_x, landing_y, landing_z, posted_at, cancelled, taken_down_by, taken_down_reason";
    private const string EndsAfter = "start_utc + minutes * 60 > @now";

    private Task<MySqlConnection> OpenAsync(CancellationToken ct) => GridDb.OpenSearchAsync(settings(), TimeoutSeconds, ct);

    public async Task<uint> AddAsync(EventRow e, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("""
            INSERT INTO search_events (poster_id, title, description, kind, category, start_utc, minutes, region_id, parcel_id, parcel_name,
              landing_x, landing_y, landing_z, posted_at)
            VALUES (@poster, @title, @desc, @kind, @cat, @start, @min, @region, @parcel, @pname, @x, @y, @z, @now);
            SELECT LAST_INSERT_ID()
            """, conn);
        Details(cmd, e);
        cmd.Parameters.AddWithValue("@poster", e.PosterId.ToString());
        cmd.Parameters.AddWithValue("@now", time.GetUtcNow().ToUnixTimeSeconds());
        return Convert.ToUInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task<bool> UpdateAsync(EventRow e, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("""
            UPDATE search_events SET title = @title, description = @desc, kind = @kind, category = @cat, start_utc = @start, minutes = @min,
              region_id = @region, parcel_id = @parcel, parcel_name = @pname, landing_x = @x, landing_y = @y, landing_z = @z
            WHERE event_id = @id AND poster_id = @poster AND taken_down_by IS NULL
            """, conn);
        Details(cmd, e);
        cmd.Parameters.AddWithValue("@id", e.Id);
        cmd.Parameters.AddWithValue("@poster", e.PosterId.ToString());
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> CancelAsync(uint id, Guid poster, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand(
            "UPDATE search_events SET cancelled = 1 WHERE event_id = @id AND poster_id = @poster AND taken_down_by IS NULL", conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@poster", poster.ToString());
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> TakeDownAsync(uint id, string by, string reason, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand(
            "UPDATE search_events SET taken_down_by = @by, taken_down_reason = @reason WHERE event_id = @id AND taken_down_by IS NULL", conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@by", by);
        cmd.Parameters.AddWithValue("@reason", reason);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<EventRow?> GetAsync(uint id, CancellationToken ct) =>
        (await Query("WHERE event_id = @id", ct, ("@id", id))).FirstOrDefault();

    public Task<IReadOnlyList<EventRow>> ByPosterAsync(Guid poster, CancellationToken ct) =>
        Query("WHERE poster_id = @poster ORDER BY start_utc, event_id", ct, ("@poster", poster.ToString()));

    public async Task<int> UpcomingCountAsync(Guid poster, long nowUnix, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand($"SELECT COUNT(*) FROM search_events WHERE poster_id = @poster AND cancelled = 0 AND taken_down_by IS NULL AND {EndsAfter}", conn);
        cmd.Parameters.AddWithValue("@poster", poster.ToString());
        cmd.Parameters.AddWithValue("@now", nowUnix);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public Task<IReadOnlyList<EventRow>> CurrentAsync(long nowUnix, CancellationToken ct) =>
        Query($"WHERE cancelled = 0 AND taken_down_by IS NULL AND {EndsAfter} ORDER BY start_utc, event_id", ct, ("@now", nowUnix));

    public Task<IReadOnlyList<EventRow>> AllNotPurgedAsync(CancellationToken ct) => Query("ORDER BY event_id", ct);

    public async Task<int> PurgeEndedBeforeAsync(long cutoffUnix, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("DELETE FROM search_events WHERE start_utc + minutes * 60 < @cutoff", conn);
        cmd.Parameters.AddWithValue("@cutoff", cutoffUnix);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<EventPlace>> PlacesAsync(Guid owner, IReadOnlyCollection<Guid> groups, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand { Connection = conn };
        // Two lookups joined, one per index (parcels_by_owner, parcels_by_group), so a grid with many parcels is not read through.
        const string select = "SELECT p.region_id, r.name, p.parcel_id, p.name, p.landing_x, p.landing_y, p.landing_z, p.owner_id, p.group_id, p.is_group_owned, p.info_id " +
            "FROM search_parcels p JOIN search_regions r ON r.region_id = p.region_id ";
        var groupLand = groups.Count == 0 ? "" :
            " UNION " + select + "WHERE p.is_group_owned = 1 AND p.group_id IN (" + string.Join(",", groups.Select((_, i) => "@g" + i)) + ")";
        cmd.CommandText = select + "WHERE p.owner_id = @owner" + groupLand + " ORDER BY 2, 4, 3";
        cmd.Parameters.AddWithValue("@owner", owner.ToString());
        var n = 0;
        foreach (var g in groups) cmd.Parameters.AddWithValue("@g" + n++, g.ToString());
        var places = new List<EventPlace>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var info = r.IsDBNull(10) ? Guid.Empty : r.GetGuid(10);
            var (x, y, z) = EventLanding.Point(Float(r, 4), Float(r, 5), Float(r, 6), info);
            places.Add(new EventPlace(r.GetGuid(0), Str(r, 1), r.GetGuid(2), Str(r, 3), x, y, z, r.GetGuid(7), r.GetGuid(8), !r.IsDBNull(9) && r.GetBoolean(9)));
        }
        return places;
    }

    private async Task<IReadOnlyList<EventRow>> Query(string tail, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand($"SELECT {Columns} FROM search_events {tail}", conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        var rows = new List<EventRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new EventRow(r.GetUInt32(0), r.GetGuid(1), Str(r, 2), Str(r, 3), Str(r, 4), r.GetInt32(5), r.GetInt64(6), r.GetInt32(7),
                r.GetGuid(8), r.GetGuid(9), Str(r, 10), Float(r, 11), Float(r, 12), Float(r, 13), r.GetInt64(14), r.GetBoolean(15),
                r.IsDBNull(16) ? null : r.GetString(16), r.IsDBNull(17) ? null : r.GetString(17)));
        return rows;
    }

    private static void Details(MySqlCommand cmd, EventRow e)
    {
        cmd.Parameters.AddWithValue("@title", e.Title);
        cmd.Parameters.AddWithValue("@desc", e.Description);
        cmd.Parameters.AddWithValue("@kind", e.Kind);
        cmd.Parameters.AddWithValue("@cat", e.Category);
        cmd.Parameters.AddWithValue("@start", e.StartUtc);
        cmd.Parameters.AddWithValue("@min", e.Minutes);
        cmd.Parameters.AddWithValue("@region", e.RegionId.ToString());
        cmd.Parameters.AddWithValue("@parcel", e.ParcelId.ToString());
        cmd.Parameters.AddWithValue("@pname", e.ParcelName);
        cmd.Parameters.AddWithValue("@x", e.X);
        cmd.Parameters.AddWithValue("@y", e.Y);
        cmd.Parameters.AddWithValue("@z", e.Z);
    }

    private static string Str(MySqlDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);

    private static float Float(MySqlDataReader r, int i) => r.IsDBNull(i) ? 0f : r.GetFloat(i);
}
