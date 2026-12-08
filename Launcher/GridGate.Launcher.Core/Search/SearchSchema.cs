using GridGate.Launcher.Core.Database;
using MySqlConnector;

namespace GridGate.Launcher.Core.Search;

/// <summary>
/// The search database's tables (search design): what regions report about their parcels and for-sale objects, the events residents post, and the
/// schema version. The parcel indexes serve the events form, which lists a person's own and their groups' land. Safe to run on every start, as root; searchuser gets data rights only, never DDL.
/// </summary>
public static class SearchSchema
{
    public const int Version = 3;

    private const string Ddl = """
        CREATE TABLE IF NOT EXISTS search_regions (
          region_id CHAR(36) PRIMARY KEY, key_id VARCHAR(80) NOT NULL, name VARCHAR(255) NOT NULL, maturity TINYINT NOT NULL,
          block_search TINYINT NOT NULL, public_access TINYINT NOT NULL, checksum CHAR(64) NOT NULL,
          received_at BIGINT NOT NULL, last_online BIGINT NOT NULL)
          ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        CREATE TABLE IF NOT EXISTS search_parcels (
          parcel_id CHAR(36) NOT NULL, region_id CHAR(36) NOT NULL, name VARCHAR(255), description VARCHAR(255),
          flags INT UNSIGNED, category INT, area INT, sale_price INT, auth_buyer_id CHAR(36), owner_id CHAR(36), group_id CHAR(36),
          is_group_owned TINYINT, landing_x FLOAT, landing_y FLOAT, landing_z FLOAT, snapshot_id CHAR(36), access_limited TINYINT,
          info_id CHAR(36), PRIMARY KEY (region_id, parcel_id))
          ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        CREATE INDEX IF NOT EXISTS parcels_by_owner ON search_parcels (owner_id);
        CREATE INDEX IF NOT EXISTS parcels_by_group ON search_parcels (group_id);
        CREATE TABLE IF NOT EXISTS search_objects (
          object_id CHAR(36) NOT NULL, region_id CHAR(36) NOT NULL, parcel_id CHAR(36), name VARCHAR(255), description VARCHAR(255),
          owner_id CHAR(36), pos_x FLOAT, pos_y FLOAT, pos_z FLOAT, sale_price INT,
          PRIMARY KEY (region_id, object_id))
          ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        CREATE TABLE IF NOT EXISTS search_events (
          event_id INT UNSIGNED AUTO_INCREMENT PRIMARY KEY, poster_id CHAR(36) NOT NULL, title VARCHAR(60) NOT NULL,
          description TEXT NOT NULL, kind VARCHAR(40) NOT NULL, category INT NOT NULL, start_utc BIGINT NOT NULL, minutes INT NOT NULL,
          region_id CHAR(36) NOT NULL, parcel_id CHAR(36) NOT NULL, parcel_name VARCHAR(255) NOT NULL,
          landing_x FLOAT, landing_y FLOAT, landing_z FLOAT, posted_at BIGINT NOT NULL, bid INT NOT NULL DEFAULT 0,
          cancelled TINYINT NOT NULL DEFAULT 0, taken_down_by VARCHAR(80) NULL, taken_down_reason VARCHAR(255) NULL,
          INDEX (poster_id), INDEX (start_utc))
          ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        CREATE TABLE IF NOT EXISTS state (name VARCHAR(40) PRIMARY KEY, value VARCHAR(255)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        INSERT INTO state (name, value) VALUES ('schema_version', '3') ON DUPLICATE KEY UPDATE value = '3';
        """;

    /// <summary>What searchuser may do: read and write rows of these tables, nothing else.</summary>
    private static readonly string[] Grants =
    [
        "SELECT, INSERT, UPDATE, DELETE ON search_regions",
        "SELECT, INSERT, UPDATE, DELETE ON search_parcels",
        "SELECT, INSERT, UPDATE, DELETE ON search_objects",
        "SELECT, INSERT, UPDATE, DELETE ON search_events",
        "SELECT, INSERT, UPDATE, DELETE ON state",
    ];

    /// <summary>Creates the tables over <paramref name="root"/>, a root connection to the search database, and grants searchuser its rights.</summary>
    public static async Task EnsureAsync(MySqlConnection root, CancellationToken ct)
    {
        await using (var cmd = new MySqlCommand(Ddl, root))
            await cmd.ExecuteNonQueryAsync(ct);
        foreach (var host in DatabaseProvisioner.Hosts)
            foreach (var grant in Grants)
            {
                await using var cmd = new MySqlCommand($"GRANT {grant} TO 'searchuser'@'{host}'", root);
                await cmd.ExecuteNonQueryAsync(ct);
            }
    }
}
