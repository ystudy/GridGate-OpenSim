using GridGate.Launcher.Core.Database;
using GridGate.Launcher.Core.Settings;
using GridGate.Search.Wire;
using MySqlConnector;

namespace GridGate.Launcher.Core.Search;

/// <summary>What the feed endpoint and the index's start-up need from the <c>search</c> database; tests swap it.</summary>
public interface ISearchStore
{
    Task SaveRegionAsync(string keyId, RegionFeed feed, string checksum, CancellationToken ct);

    Task<IReadOnlyList<(RegionFeed Feed, long LastOnline)>> LoadAllAsync(CancellationToken ct);

    Task MarkOnlineAsync(IReadOnlyCollection<Guid> online, CancellationToken ct);

    /// <summary>Deletes the regions last online before the cutoff; returns their ids so the index can let them go too.</summary>
    Task<IReadOnlyList<Guid>> DropRegionsOfflineSinceAsync(long cutoffUnix, CancellationToken ct);

    /// <summary>When each stored region's copy last arrived (unix seconds), for the staff Search page.</summary>
    Task<IReadOnlyList<(Guid RegionId, string Name, long ReceivedAt)>> SendsAsync(CancellationToken ct);
}

/// <summary>
/// The regions' copies in the <c>search</c> database. A region's copy is replaced as a whole, in one transaction, so a
/// reader never sees half of one and a parcel that is gone stops being stored.
/// </summary>
public sealed class SearchStore(Func<LauncherSettings> settings, TimeProvider time) : ISearchStore
{
    private const uint TimeoutSeconds = 10;
    private const int BatchRows = 500;

    private Task<MySqlConnection> OpenAsync(CancellationToken ct) => GridDb.OpenSearchAsync(settings(), TimeoutSeconds, ct);

    public async Task SaveRegionAsync(string keyId, RegionFeed feed, string checksum, CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var region = feed.RegionId.ToString();
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await Run(conn, tx, "DELETE FROM search_parcels WHERE region_id = @r", ct, ("@r", region));
        await Run(conn, tx, "DELETE FROM search_objects WHERE region_id = @r", ct, ("@r", region));

        for (var i = 0; i < feed.Parcels.Count; i += BatchRows)
        {
            var batch = feed.Parcels.Skip(i).Take(BatchRows).ToList();
            await using var cmd = new MySqlCommand { Connection = conn, Transaction = tx };
            var sql = new System.Text.StringBuilder("INSERT INTO search_parcels (parcel_id, region_id, name, description, flags, category, area, " +
                "sale_price, auth_buyer_id, owner_id, group_id, is_group_owned, landing_x, landing_y, landing_z, snapshot_id, access_limited, info_id) VALUES ");
            for (var j = 0; j < batch.Count; j++)
            {
                var p = batch[j];
                sql.Append(j == 0 ? "" : ",").Append($"(@a{j},@b{j},@c{j},@d{j},@e{j},@f{j},@g{j},@h{j},@i{j},@k{j},@l{j},@m{j},@n{j},@o{j},@p{j},@q{j},@s{j},@t{j})");
                Add(cmd, j, p.ParcelId.ToString(), region, p.Name, p.Description, p.Flags, p.Category, p.Area, p.SalePrice,
                    p.AuthBuyerId.ToString(), p.OwnerId.ToString(), p.GroupId.ToString(), p.IsGroupOwned, p.LandingX, p.LandingY, p.LandingZ,
                    p.SnapshotId.ToString(), p.AccessLimited, p.InfoId.ToString());
            }
            cmd.CommandText = sql.ToString();
            await cmd.ExecuteNonQueryAsync(ct);
        }

        for (var i = 0; i < feed.Objects.Count; i += BatchRows)
        {
            var batch = feed.Objects.Skip(i).Take(BatchRows).ToList();
            await using var cmd = new MySqlCommand { Connection = conn, Transaction = tx };
            var sql = new System.Text.StringBuilder("INSERT INTO search_objects (object_id, region_id, parcel_id, name, description, owner_id, " +
                "pos_x, pos_y, pos_z, sale_price) VALUES ");
            for (var j = 0; j < batch.Count; j++)
            {
                var o = batch[j];
                sql.Append(j == 0 ? "" : ",").Append($"(@a{j},@b{j},@c{j},@d{j},@e{j},@f{j},@g{j},@h{j},@i{j},@k{j})");
                Add(cmd, j, o.ObjectId.ToString(), region, o.ParcelId.ToString(), o.Name, o.Description, o.OwnerId.ToString(), o.X, o.Y, o.Z, o.SalePrice);
            }
            cmd.CommandText = sql.ToString();
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // A region that sends is online: last_online moves with every send.
        await Run(conn, tx, """
            INSERT INTO search_regions (region_id, key_id, name, maturity, block_search, public_access, checksum, received_at, last_online)
            VALUES (@r, @k, @n, @m, @b, @p, @c, @t, @t)
            ON DUPLICATE KEY UPDATE key_id = VALUES(key_id), name = VALUES(name), maturity = VALUES(maturity),
              block_search = VALUES(block_search), public_access = VALUES(public_access), checksum = VALUES(checksum),
              received_at = VALUES(received_at), last_online = VALUES(last_online)
            """, ct, ("@r", region), ("@k", keyId), ("@n", feed.Name), ("@m", feed.Maturity), ("@b", feed.BlockSearch),
            ("@p", feed.PublicAccess), ("@c", checksum), ("@t", now));
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<(RegionFeed Feed, long LastOnline)>> LoadAllAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var parcels = new Dictionary<Guid, List<ParcelFeed>>();
        await using (var cmd = new MySqlCommand("SELECT region_id, parcel_id, name, description, flags, category, area, sale_price, auth_buyer_id, " +
            "owner_id, group_id, is_group_owned, landing_x, landing_y, landing_z, snapshot_id, access_limited, info_id FROM search_parcels", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var region = r.GetGuid(0);
                if (!parcels.TryGetValue(region, out var list)) parcels[region] = list = [];
                list.Add(new ParcelFeed(r.GetGuid(1), Str(r, 2), Str(r, 3), r.GetUInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7),
                    r.GetGuid(8), r.GetGuid(9), r.GetGuid(10), r.GetBoolean(11),
                    r.GetFloat(12), r.GetFloat(13), r.GetFloat(14), r.GetGuid(15), r.GetBoolean(16), r.GetGuid(17)));
            }
        var objects = new Dictionary<Guid, List<ObjectFeed>>();
        await using (var cmd = new MySqlCommand("SELECT region_id, object_id, parcel_id, name, description, owner_id, pos_x, pos_y, pos_z, sale_price " +
            "FROM search_objects", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var region = r.GetGuid(0);
                if (!objects.TryGetValue(region, out var list)) objects[region] = list = [];
                list.Add(new ObjectFeed(r.GetGuid(1), r.GetGuid(2), Str(r, 3), Str(r, 4), r.GetGuid(5),
                    r.GetFloat(6), r.GetFloat(7), r.GetFloat(8), r.GetInt32(9)));
            }
        var all = new List<(RegionFeed, long)>();
        await using (var cmd = new MySqlCommand("SELECT region_id, name, maturity, block_search, public_access, last_online FROM search_regions", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var id = r.GetGuid(0);
                all.Add((new RegionFeed(id, Str(r, 1), r.GetInt32(2), r.GetBoolean(3), r.GetBoolean(4),
                    parcels.GetValueOrDefault(id) ?? [], objects.GetValueOrDefault(id) ?? []), r.GetInt64(5)));
            }
        return all;
    }

    public async Task<IReadOnlyList<(Guid RegionId, string Name, long ReceivedAt)>> SendsAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var sends = new List<(Guid, string, long)>();
        await using var cmd = new MySqlCommand("SELECT region_id, name, received_at FROM search_regions", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) sends.Add((r.GetGuid(0), Str(r, 1), r.GetInt64(2)));
        return sends;
    }

    public async Task MarkOnlineAsync(IReadOnlyCollection<Guid> online, CancellationToken ct)
    {
        if (online.Count == 0) return;
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        await using var conn = await OpenAsync(ct);
        foreach (var batch in online.Chunk(BatchRows))
        {
            await using var cmd = new MySqlCommand { Connection = conn };
            cmd.CommandText = "UPDATE search_regions SET last_online = @t WHERE region_id IN (" +
                string.Join(",", batch.Select((_, i) => "@r" + i)) + ")";
            cmd.Parameters.AddWithValue("@t", now);
            for (var i = 0; i < batch.Length; i++) cmd.Parameters.AddWithValue("@r" + i, batch[i].ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<IReadOnlyList<Guid>> DropRegionsOfflineSinceAsync(long cutoffUnix, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var dropped = new List<Guid>();
        await using (var cmd = new MySqlCommand("SELECT region_id FROM search_regions WHERE last_online < @c", conn, tx))
        {
            cmd.Parameters.AddWithValue("@c", cutoffUnix);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) dropped.Add(r.GetGuid(0));
        }
        const string gone = "(SELECT region_id FROM search_regions WHERE last_online < @c)";
        await Run(conn, tx, $"DELETE FROM search_parcels WHERE region_id IN {gone}", ct, ("@c", cutoffUnix));
        await Run(conn, tx, $"DELETE FROM search_objects WHERE region_id IN {gone}", ct, ("@c", cutoffUnix));
        await Run(conn, tx, "DELETE FROM search_regions WHERE last_online < @c", ct, ("@c", cutoffUnix));
        await tx.CommitAsync(ct);
        return dropped;
    }

    private static string Str(MySqlDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);

    private static async Task Run(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = new MySqlCommand(sql, conn, tx);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static readonly string[] Letters = ["a", "b", "c", "d", "e", "f", "g", "h", "i", "k", "l", "m", "n", "o", "p", "q", "s", "t"];

    /// <summary>Adds one row's values as parameters @a{row}, @b{row}, ... in column order.</summary>
    private static void Add(MySqlCommand cmd, int row, params object[] values)
    {
        for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("@" + Letters[i] + row, values[i]);
    }
}
