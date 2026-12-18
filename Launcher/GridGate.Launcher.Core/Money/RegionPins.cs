using GridGate.Launcher.Core.Settings;
using MySqlConnector;

namespace GridGate.Launcher.Core.Money;

/// <summary>A region Robust lists at one paired server but that is pinned to another: covered by neither.</summary>
public sealed record RegionMove(Guid RegionId, Guid PinnedTo, Guid ListedAt);

/// <summary>
/// Which paired Region Server a region id belongs to. The first time a region id is
/// listed in Robust at a paired server's address and ports it is pinned to that server in the money database, as waiting: it covers
/// nothing until the owner confirms it. After that only that server's key covers it, however Robust's list changes. A region listed at another server stays uncovered
/// until the owner approves the move; a request that finds it raises a <see cref="AlertKind.RegionMoved"/> alert when
/// <paramref name="alerts"/> is given. Regions already listed when a server pairs wait the same way. Removing a server deletes no pin. A database failure is <see cref="MoneyUnavailableException"/>.
/// </summary>
public sealed class RegionPins(Func<CancellationToken, Task<MySqlConnection>> openMoney, RegionHosts hosts, TimeProvider time, MoneyAlerts? alerts = null)
{
    /// <summary>
    /// The regions Robust lists at <paramref name="server"/>'s address and port range, minus <paramref name="ownRegions"/>,
    /// that are pinned to it and confirmed. Listed regions nobody has pinned yet are pinned to it first, waiting for the owner. Only the request path passes
    /// <paramref name="raiseMoves"/>: a status read (the website's region list) raises no alerts. A read that passes <paramref name="pinNew"/> false
    /// pins nothing (so a page load can't pin a server's regions while it is pairing); the unpinned ones are not covered, as the request path would leave them.
    /// Search passes <paramref name="includeWaiting"/>: its regions pinned to this server count while they wait too (search design §6.3); money never does.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> CoveredAsync(PairedServer server, int fromPort, int toPort, IReadOnlySet<Guid> ownRegions, CancellationToken ct,
        bool raiseMoves = false, bool pinNew = true, bool includeWaiting = false)
    {
        var listed = (await hosts.RegionsAtAsync(server.Host, fromPort, toPort, ct)).Where(r => !ownRegions.Contains(r)).ToList();
        if (listed.Count == 0) return new HashSet<Guid>();
        Dictionary<Guid, Pin> pins;
        try
        {
            await using var conn = await openMoney(ct);
            pins = await PinsOfAsync(conn, listed, ct);
            var unpinned = listed.Where(r => !pins.ContainsKey(r)).ToList();
            if (unpinned.Count > 0 && pinNew)
            {
                foreach (var id in unpinned)
                {
                    // IGNORE: two requests may pin the same new region; whichever server's row landed first stands.
                    await Exec(conn, null, "INSERT IGNORE INTO region_pins (region_id, server_id, machine_id, pinned, waiting) VALUES (@r, @s, @m, @t, 1)", ct,
                        ("@r", id.ToString()), ("@s", server.Id.ToString("N")), ("@m", (object?)server.MachineId ?? DBNull.Value),
                        ("@t", time.GetUtcNow().UtcDateTime));
                }
                pins = await PinsOfAsync(conn, listed, ct);
            }
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
        // A region listed here but pinned to another server has moved; the owner hears of it, once a day at most.
        // Raising it never fails this answer, nor does the caller hanging up (no token).
        if (raiseMoves && alerts is not null)
            foreach (var moved in listed.Where(r => pins.TryGetValue(r, out var to) && to.ServerId != server.Id))
                await alerts.RegionMovedAsync(moved, "server:" + server.Id.ToString("N"), CancellationToken.None);
        return listed.Where(r => pins.TryGetValue(r, out var to) && to.ServerId == server.Id && (includeWaiting || !to.Waiting)).ToHashSet();
    }

    /// <summary>
    /// <paramref name="grant"/> with the regions it covers now. A paired Region Server's key covers the regions Robust lists at
    /// its address that are pinned to it, never the grid's own (<paramref name="s"/>'s regions); a program's key is returned as is.
    /// </summary>
    public async Task<RegionKeyGrant> CoveringAsync(LauncherSettings s, RegionKeyGrant grant, CancellationToken ct, bool raiseMoves = false, bool includeWaiting = false)
    {
        if (grant.ServerHost is null) return grant;
        var own = s.Regions.Select(r => r.Uuid).ToHashSet();
        var server = s.Money.PairedServers?.FirstOrDefault(p => "server:" + p.Id.ToString("N") == grant.KeyId);
        return grant with
        {
            Regions = server is null ? new HashSet<Guid>() : await CoveredAsync(server, grant.FromPort, grant.ToPort, own, ct, raiseMoves, includeWaiting: includeWaiting),
        };
    }

    /// <summary>Regions Robust lists at one paired server that are pinned to a different one (which may no longer be paired).</summary>
    public async Task<IReadOnlyList<RegionMove>> MovesAsync(IReadOnlyList<PairedServer> servers, CancellationToken ct)
    {
        var all = servers.ToList();
        var moves = new List<RegionMove>();
        foreach (var server in all)
        {
            var listed = (await hosts.RegionsAtAsync(server.Host, server.FirstPort, RegionKeyRing.NextFirstPort(all, server), ct)).ToList();
            if (listed.Count == 0) continue;
            try
            {
                await using var conn = await openMoney(ct);
                foreach (var (region, to) in await PinsOfAsync(conn, listed, ct))
                    if (to.ServerId != server.Id)
                        moves.Add(new RegionMove(region, to.ServerId, server.Id));
            }
            catch (MySqlException e)
            {
                throw new MoneyUnavailableException(e);
            }
        }
        return moves;
    }

    /// <summary>
    /// Pins <paramref name="regionId"/> to <paramref name="toServerId"/>. Everyone placed in the region was placed under the
    /// server it was pinned to before, which the new server never vouched for: their money pauses until their next login.
    /// The caller audits it.
    /// </summary>
    public async Task ApproveMoveAsync(Guid regionId, Guid toServerId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        try
        {
            await using var conn = await openMoney(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await Exec(conn, tx, "UPDATE region_pins SET server_id = @s, machine_id = NULL, pinned = @t, waiting = 0 WHERE region_id = @r", ct,
                ("@s", toServerId.ToString("N")), ("@t", now), ("@r", regionId.ToString()));
            await Exec(conn, tx, "UPDATE session_locations SET state = 'Unverified', matched = 0, updated = @t WHERE region_id = @r AND state IN ('Verified', 'Handed')", ct,
                ("@t", now), ("@r", regionId.ToString()));
            await tx.CommitAsync(ct);
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
    }

    /// <summary>
    /// Pairing a server: pins every region Robust lists at its address and ports (<paramref name="fromPort"/> up to
    /// <paramref name="toPort"/>) that nobody has pinned yet to it, as waiting; regions another server left waiting that are in its ports move to it. A waiting pin belongs to the server but covers
    /// nothing until <see cref="ConfirmWaitingAsync"/>. Returns how many were pinned.
    /// </summary>
    public async Task<int> PinWaitingAsync(PairedServer server, int fromPort, int toPort, CancellationToken ct)
    {
        var listed = (await hosts.RegionsAtAsync(server.Host, fromPort, toPort, ct)).ToList();
        var pinned = 0;
        try
        {
            await using var conn = await openMoney(ct);
            foreach (var id in listed)
                pinned += await Exec(conn, null, "INSERT IGNORE INTO region_pins (region_id, server_id, machine_id, pinned, waiting) VALUES (@r, @s, @m, @t, 1)", ct,
                    ("@r", id.ToString()), ("@s", server.Id.ToString("N")), ("@m", (object?)server.MachineId ?? DBNull.Value),
                    ("@t", time.GetUtcNow().UtcDateTime));
            // A region another server's pairing left waiting covers nothing yet; if it is in this server's ports it goes to this one, and keeps the time it was first seen.
            foreach (var id in listed)
                pinned += await Exec(conn, null, "UPDATE region_pins SET server_id = @s, machine_id = @m WHERE region_id = @r AND waiting = 1 AND server_id <> @s", ct,
                    ("@r", id.ToString()), ("@s", server.Id.ToString("N")), ("@m", (object?)server.MachineId ?? DBNull.Value));
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
        return pinned;
    }

    /// <summary>
    /// The owner confirms the server's waiting regions that Robust lists now at its address and ports (<paramref name="fromPort"/> up to
    /// <paramref name="toPort"/>), minus <paramref name="ownRegions"/>: they cover from now on. A waiting region that isn't listed there
    /// stays waiting, so only regions the owner could see are confirmed. Nothing else changes; nobody was placed there under another key. Returns how many.
    /// </summary>
    public async Task<int> ConfirmWaitingAsync(PairedServer server, int fromPort, int toPort, IReadOnlySet<Guid> ownRegions, CancellationToken ct)
    {
        var shown = await WaitingListedAsync(server, fromPort, toPort, ownRegions, ct);
        if (shown.Count == 0) return 0;
        try
        {
            await using var conn = await openMoney(ct);
            return await Exec(conn, null, "UPDATE region_pins SET waiting = 0 WHERE server_id = @s AND waiting = 1 AND region_id IN (" +
                string.Join(",", shown.Select((_, i) => "@r" + i)) + ")", ct,
                shown.Select((r, i) => ("@r" + i, (object)r.ToString())).Append(("@s", (object)server.Id.ToString("N"))).ToArray());
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
    }

    /// <summary>The server's waiting regions that Robust lists now at its address and ports: the ones the Money page counts and <see cref="ConfirmWaitingAsync"/> confirms.</summary>
    public async Task<IReadOnlyList<Guid>> WaitingListedAsync(PairedServer server, int fromPort, int toPort, IReadOnlySet<Guid> ownRegions, CancellationToken ct)
    {
        var listed = (await hosts.RegionsAtAsync(server.Host, fromPort, toPort, ct)).Where(r => !ownRegions.Contains(r)).ToList();
        if (listed.Count == 0) return [];
        try
        {
            await using var conn = await openMoney(ct);
            return (await PinsOfAsync(conn, listed, ct)).Where(p => p.Value.ServerId == server.Id && p.Value.Waiting).Select(p => p.Key).ToList();
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
    }

    /// <summary>The regions pinned to the server that still wait for the owner to confirm them.</summary>
    public async Task<IReadOnlyList<Guid>> WaitingAsync(Guid serverId, CancellationToken ct)
    {
        var waiting = new List<Guid>();
        try
        {
            await using var conn = await openMoney(ct);
            await using var cmd = new MySqlCommand("SELECT region_id FROM region_pins WHERE server_id = @s AND waiting = 1", conn);
            cmd.Parameters.AddWithValue("@s", serverId.ToString("N"));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (Guid.TryParse(r.GetValue(0).ToString(), out var region)) waiting.Add(region);
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
        return waiting;
    }

    /// <summary>The regions pinned to the server that wait for the owner, with when each was first seen at it (UTC).</summary>
    public async Task<IReadOnlyDictionary<Guid, DateTime>> WaitingSinceAsync(Guid serverId, CancellationToken ct)
    {
        var waiting = new Dictionary<Guid, DateTime>();
        try
        {
            await using var conn = await openMoney(ct);
            await using var cmd = new MySqlCommand("SELECT region_id, pinned FROM region_pins WHERE server_id = @s AND waiting = 1", conn);
            cmd.Parameters.AddWithValue("@s", serverId.ToString("N"));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (Guid.TryParse(r.GetValue(0).ToString(), out var region)) waiting[region] = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
        return waiting;
    }

    /// <summary>
    /// Pairing again: when <paramref name="old"/> and <paramref name="replacement"/> are the same machine (both ids known
    /// and equal) its pins, its key's limit override, the people it placed, the handoffs it sent and the holds it made follow it. A different machine gets none: the old pins stay with
    /// the old server id, so those regions show as moves until the owner approves them.
    /// </summary>
    public async Task CarryOverAsync(PairedServer old, PairedServer replacement, CancellationToken ct)
    {
        if (old.MachineId is null || !string.Equals(old.MachineId, replacement.MachineId, StringComparison.Ordinal)) return;
        try
        {
            await using var conn = await openMoney(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await Exec(conn, tx, "UPDATE region_pins SET server_id = @new, machine_id = @m WHERE server_id = @old", ct,
                ("@new", replacement.Id.ToString("N")), ("@m", replacement.MachineId!), ("@old", old.Id.ToString("N")));
            var (oldKey, newKey) = ("server:" + old.Id.ToString("N"), "server:" + replacement.Id.ToString("N"));
            await Exec(conn, tx, "UPDATE limit_overrides SET target = @new WHERE kind = 'key' AND target = @old", ct, ("@new", newKey), ("@old", oldKey));
            await Exec(conn, tx, "UPDATE session_locations SET key_id = @new WHERE key_id = @old", ct, ("@new", newKey), ("@old", oldKey));
            await Exec(conn, tx, "UPDATE handoffs SET from_key = @new WHERE from_key = @old", ct, ("@new", newKey), ("@old", oldKey));
            // A hold the old key made can still be settled by the new one: its row keeps the old key id, so the carry is written down.
            await Exec(conn, tx, "UPDATE key_carry SET new_key = @new WHERE new_key = @old", ct, ("@new", newKey), ("@old", oldKey));
            await Exec(conn, tx, "INSERT INTO key_carry (old_key, new_key, at) VALUES (@old, @new, @t) ON DUPLICATE KEY UPDATE new_key = @new, at = @t", ct,
                ("@new", newKey), ("@old", oldKey), ("@t", time.GetUtcNow().UtcDateTime));
            await tx.CommitAsync(ct);
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
    }

    /// <summary>Whether <paramref name="oldKey"/> was carried over to <paramref name="newKey"/> by a same-computer pairing (through any number of them).</summary>
    public async Task<bool> CarriedOverAsync(string oldKey, string newKey, CancellationToken ct)
    {
        try
        {
            await using var conn = await openMoney(ct);
            await using var cmd = new MySqlCommand("SELECT COUNT(*) FROM key_carry WHERE old_key = @old AND new_key = @new", conn);
            cmd.Parameters.AddWithValue("@old", oldKey);
            cmd.Parameters.AddWithValue("@new", newKey);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) > 0;
        }
        catch (MySqlException e)
        {
            throw new MoneyUnavailableException(e);
        }
    }

    private static async Task<int> Exec(MySqlConnection conn, MySqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = new MySqlCommand(sql, conn, tx);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The server a region is pinned to, and whether the owner still has to confirm it.</summary>
    private sealed record Pin(Guid ServerId, bool Waiting);

    private static async Task<Dictionary<Guid, Pin>> PinsOfAsync(MySqlConnection conn, IReadOnlyList<Guid> regions, CancellationToken ct)
    {
        var pins = new Dictionary<Guid, Pin>();
        await using var cmd = new MySqlCommand { Connection = conn };
        cmd.CommandText = "SELECT region_id, server_id, waiting FROM region_pins WHERE region_id IN (" +
            string.Join(",", regions.Select((_, i) => "@r" + i)) + ")";
        for (var i = 0; i < regions.Count; i++) cmd.Parameters.AddWithValue("@r" + i, regions[i].ToString());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            if (Guid.TryParse(r.GetValue(0).ToString(), out var region) && Guid.TryParseExact(r.GetString(1), "N", out var server))
                pins[region] = new Pin(server, r.GetInt32(2) != 0);
        return pins;
    }
}
