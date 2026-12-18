using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Money;

namespace GridGate.Launcher.Endpoints;

/// <summary>
/// The dashboard's controls. A start or restart takes minutes, so each runs in the background (cancelled when
/// the launcher stops) and the request returns at once; the live status shows the progress and failures are logged.
/// A start or restart first brings the Region Server link in line with the plan (<see cref="MoneyServiceHost.FollowAsync"/>),
/// so a plan changed since GridGate started takes effect with the world, as the plan page says.
/// </summary>
public sealed class GridActions(IGridController grid, BackgroundWork background, ILogger<GridActions> log, MoneyServiceHost? link = null)
{
    /// <summary>What the dashboard tells the person once an action is under way.</summary>
    public static readonly IReadOnlyDictionary<string, string> Notices = new Dictionary<string, string>
    {
        ["start"] = "Starting your world. This can take a few minutes.",
        ["start-everything"] = "Starting everything, parked regions too. This can take a few minutes.",
        ["stop"] = "Stopping your world.",
        ["restart"] = "Restarting your world. This can take a few minutes.",
        ["restart-database"] = "Restarting the database. The grid service and your regions restart with it.",
        ["restart-robust"] = "Restarting the grid service.",
    };

    /// <summary>
    /// What the dashboard says once <paramref name="action"/> is under way. On a plan without a grid service of its own
    /// (a Region Server) a database restart restarts only the regions.
    /// </summary>
    public static string NoticeFor(string action, LauncherSettings s) =>
        action == "restart-database" && !PlanCatalog.RunsRobust(s)
            ? "Restarting the database. Your regions restart with it."
            : Notices[action];

    /// <summary>Starts <paramref name="action"/> in the background; false for an unknown action.</summary>
    public bool TryRun(string action)
    {
        Func<CancellationToken, Task>? run = action switch
        {
            "start" => async ct =>
            {
                await FollowPlanAsync(ct);
                await grid.StartWorldAsync(false, ct);
            },
            "start-everything" => async ct =>
            {
                await FollowPlanAsync(ct);
                await grid.StartWorldAsync(true, ct);
            },
            "stop" => grid.StopAllAsync,
            "restart" => async ct =>
            {
                await grid.StopAllAsync(ct);
                await FollowPlanAsync(ct);
                await grid.StartAsync(ct);
            },
            "restart-database" => ct => grid.RestartComponentAsync("database", ct),
            "restart-robust" => ct => grid.RestartComponentAsync("robust", ct),
            _ => null,
        };
        if (run is null) return false;

        log.LogInformation("Dashboard: {Action} requested.", action);
        background.Run("dashboard " + action, async stopping =>
        {
            try
            {
                await run(stopping);
                log.LogInformation("Dashboard: {Action} finished.", action);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                log.LogInformation("Dashboard: the launcher stopped during {Action}.", action);
            }
            catch (PortConflictException e)
            {
                log.LogCritical("{Message}", e.Message);
            }
            catch (Exception e)
            {
                log.LogError(e, "Dashboard: {Action} failed: {Message}", action, e.Message);
            }
        });
        return true;
    }

    // The link failing to follow the plan must not stop the world from starting; the host logs its own failures.
    private async Task FollowPlanAsync(CancellationToken ct)
    {
        if (link is null) return;
        try
        {
            await link.FollowAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError("The grid link couldn't follow the plan: {Error}: {Message}", e.GetType().Name, e.Message);
        }
    }
}
