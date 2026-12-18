using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Money;
using Microsoft.Extensions.Logging;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

/// <summary>
/// The Region Server link follows a plan change at the next world start (search plan 2): a plan changed to Grid Asset
/// Server opens it to the network without restarting GridGate, and money still never runs above the mode GridGate started with.
/// </summary>
public sealed class MoneyLinkFollowsPlanTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gg-link-follow-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly MoneyStatus _status = new();
    private readonly int _port = FreePort();
    private LauncherSettings _settings;
    private MoneyMode _mode = MoneyMode.Off;
    private readonly MoneyServiceHost _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MoneyLinkFollowsPlanTests()
    {
        Directory.CreateDirectory(_dir);
        _settings = new LauncherSettings
        {
            Db = new DatabaseSecrets("r", "a", "b"),
            Console = new ConsoleSecrets("u", "p"),
            MachineId = "m",
            Plan = OwnerPlan.Local,
            MoneyPort = _port,
            Money = new MoneySettings(Mode: MoneyMode.Off),
        };
        var time = TimeProvider.System;
        var presence = new PresenceCheck(MoneyConnections.Robust(() => _settings));
        var ledger = new MoneyLedger(MoneyConnections.Money(() => _settings), () => _settings.Money, () => _mode, presence.IsLocalUserAsync,
            presence.IsKnownVisitorAsync, time);
        var cert = MoneyCertificate.LoadOrCreate(Path.Combine(_dir, MoneyCertificate.FileName), time);
        var loggers = LoggerFactory.Create(b => b.AddProvider(new MoneyServiceTests.QueueLoggerProvider(_logs)).SetMinimumLevel(LogLevel.Trace));
        _host = new MoneyServiceHost(ledger, presence, () => _settings, () => _mode,
            () => MoneyPlace.LinkHere(_settings, MoneyGate.Open), () => cert,
            new MoneyAuthFailures(time, loggers.CreateLogger<MoneyAuthFailures>()), loggers, _status);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None);
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_plan_changed_to_grid_asset_opens_the_link_at_the_next_world_start()
    {
        await _host.StartAsync(Ct);
        Assert.False(await Listening(IPAddress.Loopback));

        _settings = _settings with { Plan = OwnerPlan.GridAsset };
        await _host.FollowAsync(Ct);

        Assert.True(await Listening(IPAddress.Loopback));
        if (NetworkAddress() is { } ip) Assert.True(await Listening(ip));
        Assert.True(_status.ServiceRunning);
    }

    [Fact]
    public async Task Money_turned_on_since_gridgate_started_still_waits_for_its_restart()
    {
        await _host.StartAsync(Ct);

        _mode = MoneyMode.Play;
        _settings = _settings with { Plan = OwnerPlan.GridAsset, Money = _settings.Money with { Mode = MoneyMode.Play } };
        await _host.FollowAsync(Ct);

        Assert.Equal(MoneyMode.Off, _status.StartedMode);
        Assert.True(_status.WaitingForRestart(MoneyMode.Play));
    }

    [Fact]
    public async Task An_unchanged_plan_leaves_the_running_link_alone()
    {
        _settings = _settings with { Plan = OwnerPlan.GridAsset };
        await _host.StartAsync(Ct);

        await _host.FollowAsync(Ct);

        Assert.Single(_logs, l => l.Contains("is listening on"));
    }

    [Fact]
    public async Task A_plan_changed_away_from_grid_asset_closes_the_link()
    {
        _settings = _settings with { Plan = OwnerPlan.GridAsset };
        await _host.StartAsync(Ct);
        Assert.True(await Listening(IPAddress.Loopback));

        _settings = _settings with { Plan = OwnerPlan.Local };
        await _host.FollowAsync(Ct);

        Assert.False(await Listening(IPAddress.Loopback));
        Assert.False(_status.ServiceRunning);
    }

    [Fact]
    public async Task A_link_that_could_not_start_is_tried_again()
    {
        // Play coins on a Local grid: the money service runs, on 127.0.0.1 only.
        _mode = MoneyMode.Play;
        _settings = _settings with { Money = _settings.Money with { Mode = MoneyMode.Play } };
        using var busy = new TcpListener(IPAddress.Loopback, _port);
        busy.Start();
        await _host.StartAsync(Ct);
        Assert.NotNull(_status.ServiceError);
        busy.Stop();

        await _host.FollowAsync(Ct);

        Assert.True(_status.ServiceRunning);
    }

    private async Task<bool> Listening(IPAddress ip)
    {
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(ip, _port, Ct);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>This computer's first network IPv4 address that the link's own-network filter lets in, or null.</summary>
    private static IPAddress? NetworkAddress() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && MoneyNetworkFilter.Allowed(a));

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
