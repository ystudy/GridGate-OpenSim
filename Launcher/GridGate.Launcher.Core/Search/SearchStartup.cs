using GridGate.Launcher.Core.Database;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Settings;
using Microsoft.Extensions.Logging;

namespace GridGate.Launcher.Core.Search;

/// <summary>Gets the search database ready when the grid's database starts. Independent of money.</summary>
public static class SearchStartup
{
    /// <summary>
    /// On a plan that runs Robust: gives searchuser a password the first time (saved through <paramref name="update"/>),
    /// creates the database and its user, and creates its tables. Other plans: nothing. A failure is logged, never thrown
    /// (search is not worth stopping the grid for). Returns the settings as they are after whatever succeeded.
    /// </summary>
    public static async Task<LauncherSettings> TryPrepareAsync(
        LauncherSettings s, Func<Func<LauncherSettings, LauncherSettings>, LauncherSettings> update, ILogger log, CancellationToken ct)
    {
        if (!PlanCatalog.RunsRobust(s)) return s;
        var latest = s;
        try
        {
            if (s.Db.SearchPassword == "")
                latest = s = update(x => x.Db.SearchPassword == "" ? x with { Db = x.Db with { SearchPassword = Secrets.NewPassword(MoneyStartup.PasswordLength) } } : x);
            await new DatabaseProvisioner(s).EnsureAsync(ct);
            await using var conn = await GridDb.OpenSearchAsRootAsync(s, 10, ct);
            await SearchSchema.EnsureAsync(conn, ct);
            return s;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError("The search database couldn't be prepared ({Error}); search is unavailable until the next start.", e.GetType().Name);
            return latest;
        }
    }
}
