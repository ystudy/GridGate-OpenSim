using System.Globalization;
using GridGate.Launcher.Core.Database;
using GridGate.Launcher.Core.Settings;
using MySqlConnector;

namespace GridGate.Launcher.Core.Search;

/// <summary>
/// Reads the grid's live classifieds from Robust's <c>classifieds</c> table (where the viewer's profile service keeps them).
/// An ad whose expiration date has passed is left out. <c>posglobal</c> is kept as stored, text like "&lt;x, y, z&gt;".
/// </summary>
public sealed class ClassifiedsReader(Func<LauncherSettings> settings, TimeProvider time)
{
    private const uint TimeoutSeconds = 10;

    private const string Query = "SELECT classifieduuid, creatoruuid, creationdate, expirationdate, category, name, description, parceluuid, " +
        "parentestate, snapshotuuid, simname, posglobal, parcelname, classifiedflags, priceforlisting FROM classifieds WHERE expirationdate > @now";

    /// <summary>The live classifieds, or null when Robust's database can't be read (the index keeps what it has).</summary>
    public async Task<IReadOnlyList<ClassifiedEntry>?> ReadAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await GridDb.OpenRobustAsync(settings(), TimeoutSeconds, ct);
            await using var cmd = new MySqlCommand(Query, conn);
            cmd.Parameters.AddWithValue("@now", time.GetUtcNow().ToUnixTimeSeconds());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<ClassifiedEntry>();
            while (await r.ReadAsync(ct))
            {
                list.Add(new ClassifiedEntry(InventoryStore.IdOf(r.GetValue(0)), InventoryStore.IdOf(r.GetValue(1)),
                    Int(r, 2), Int(r, 3), Int(r, 4), Str(r, 5), Str(r, 6), InventoryStore.IdOf(r.GetValue(7)), Int(r, 8),
                    InventoryStore.IdOf(r.GetValue(9)), Str(r, 10), Str(r, 11), Str(r, 12), Int(r, 13), Int(r, 14)));
            }
            return list;
        }
        catch (Exception e) when (e is MySqlException or InvalidOperationException or TimeoutException or System.Net.Sockets.SocketException)
        {
            return null; // Robust's database is down or still starting
        }
    }

    private static string Str(MySqlDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);

    // category is a text column in Robust; anything that isn't a number counts as 0 (any).
    private static int Int(MySqlDataReader r, int i) =>
        r.IsDBNull(i) ? 0 : int.TryParse(Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
