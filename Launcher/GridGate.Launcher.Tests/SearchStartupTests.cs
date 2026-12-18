using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class SearchStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Port 1 has no database: the schema step fails and is logged, which is all these tests need to get past.
    private static LauncherSettings Settings(OwnerPlan plan) => new()
    {
        Plan = plan,
        Db = new DatabaseSecrets("root", "robust", "opensim"),
        MariaDbPort = 1,
        Console = new ConsoleSecrets("u", "p"),
        MachineId = "test",
    };

    private static async Task<LauncherSettings> Run(LauncherSettings start)
    {
        var current = start;
        return await SearchStartup.TryPrepareAsync(start, change => current = change(current), NullLogger.Instance, Ct);
    }

    [Theory]
    [InlineData(OwnerPlan.RegionServer)]
    [InlineData(OwnerPlan.Connected)]
    public async Task Region_server_and_connected_plans_do_nothing(OwnerPlan plan)
    {
        var after = await Run(Settings(plan));

        Assert.Equal("", after.Db.SearchPassword);
    }

    [Fact]
    public async Task First_start_makes_a_password_once()
    {
        var first = await Run(Settings(OwnerPlan.Local));
        var second = await Run(first);

        Assert.Equal(48, first.Db.SearchPassword.Length);
        Assert.Equal(first.Db.SearchPassword, second.Db.SearchPassword);
    }
}
