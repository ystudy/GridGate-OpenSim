using GridGate.Launcher.Core.Database;
using GridGate.Launcher.Core.Settings;
using MySqlConnector;

namespace GridGate.Launcher.Core.Search;

/// <summary>A resident's own maturity setting, as the /search page applies it.</summary>
public interface IMaturityPrefs
{
    /// <summary>The highest rating the avatar chose to see: 0 General, 1 Moderate, 2 Adult. Throws when the database can't be asked.</summary>
    Task<int> MaxRatingAsync(Guid avatar, CancellationToken ct);
}

/// <summary><see cref="IMaturityPrefs"/> on <c>robust.AgentPrefs.AccessPrefs</c>; no row means Moderate, OpenSim's default.</summary>
public sealed class MaturityPrefs(Func<LauncherSettings> settings) : IMaturityPrefs
{
    private const uint TimeoutSeconds = 10;

    public async Task<int> MaxRatingAsync(Guid avatar, CancellationToken ct)
    {
        await using var conn = await GridDb.OpenRobustAsync(settings(), TimeoutSeconds, ct);
        await using var cmd = new MySqlCommand("SELECT `AccessPrefs` FROM `robust`.`AgentPrefs` WHERE `PrincipalID` = @id", conn);
        cmd.Parameters.AddWithValue("@id", avatar.ToString());
        var value = await cmd.ExecuteScalarAsync(ct);
        return RatingOf(value as string);
    }

    /// <summary>"PG" is General (0), "A" Adult (2); "M", anything else and no row are Moderate (1).</summary>
    public static int RatingOf(string? accessPrefs) => accessPrefs?.Trim().ToUpperInvariant() switch { "PG" => 0, "A" => 2, _ => 1 };
}
