using System.Net;
using System.Security.Cryptography.X509Certificates;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Money;

/// <summary>
/// The region-facing money service (money design §7.2): its own Kestrel host inside the launcher, on its own HTTPS port,
/// with nothing but the money endpoints. It listens on 127.0.0.1 only, except on a Grid Asset Server, where it listens on
/// every address for its Region Servers and drops connections from outside this computer's network (money plan 3). It
/// starts when <c>runs</c> says so at start-up (<see cref="MoneyPlace.LinkHere"/>), and follows a plan change at the next
/// world start (<see cref="FollowAsync"/>): also on a Grid Asset Server whose
/// money is Off or Gloebit, where it is the Region Server link for pairing and search (search plan 2), and the money
/// endpoints answer as money Off. The money endpoints use the mode it started with, or a lower one chosen since: turning
/// money on needs a restart, turning it off takes effect at once. <c>extra</c> maps more endpoints on the same host, after money's.
/// It has no logging providers of its own, so Kestrel writes no request lines; the endpoints log through the launcher's.
/// </summary>
public sealed class MoneyServiceHost(
    MoneyLedger ledger,
    PresenceCheck presence,
    Func<LauncherSettings> settings,
    Func<MoneyMode> effective,
    Func<bool> runs,
    Func<X509Certificate2> certificate,
    MoneyAuthFailures failures,
    ILoggerFactory loggers,
    MoneyStatus? status = null,
    MoneyPairing? pairing = null,
    Func<Func<LauncherSettings, LauncherSettings>, LauncherSettings>? update = null,
    RegionPins? pins = null,
    RegionVerification? verification = null,
    MoneyLocations? locations = null,
    MoneyAlerts? alerts = null,
    Action<IEndpointRouteBuilder>? extra = null) : IHostedService
{
    /// <summary>A request body larger than this is refused before it is read.</summary>
    public const long MaxBodyBytes = 16 * 1024;

    private readonly ILogger _log = loggers.CreateLogger<MoneyServiceHost>();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private WebApplication? _app;
    // Where the running host listens (port, every address or not); null while it isn't running.
    private (int Port, bool Lan)? _place;
    // The money mode when GridGate started: no later start of this host (FollowAsync) serves a higher one.
    private MoneyMode _launchMode;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            _launchMode = effective();
            if (runs()) await StartHostAsync(_launchMode, cancellationToken);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Brings the host in line with the plan as it is now, at a world start or restart: a plan changed to Grid Asset Server
    /// opens the link to the network, a change away closes it, and a host that couldn't start is tried again. A host already
    /// where the plan wants it is left alone. Money never runs above the mode GridGate started with, so turning money on
    /// still needs GridGate itself restarted.
    /// </summary>
    public async Task FollowAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            (int, bool)? wanted = runs() ? (settings().MoneyPort, settings().Plan == OwnerPlan.GridAsset) : null;
            if (wanted == _place) return;
            if (_place is not null)
            {
                await StopHostAsync(cancellationToken);
                if (wanted is null) _log.LogInformation("The grid link has stopped: this plan doesn't use it.");
            }
            if (wanted is not null) await StartHostAsync(MoneyStatus.Lower(_launchMode, effective()), cancellationToken);
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task StartHostAsync(MoneyMode started, CancellationToken cancellationToken)
    {
        var port = settings().MoneyPort;
        var lan = settings().Plan == OwnerPlan.GridAsset;
        var where = lan ? $"every address (this network only), port {port}" : $"127.0.0.1:{port}";
        // The money endpoints never run in a higher mode than this until the next start; with money's own mode Off (or
        // Gloebit) the host is only the Region Server link.
        var name = started == MoneyMode.Off ? "grid link" : "money service";
        WebApplication? app = null;
        try
        {
            var cert = certificate();
            app = Build(port, cert, lan, started);
            await app.StartAsync(cancellationToken);
            _app = app;
            _place = (port, lan);
            status?.Started(started);
            _log.LogInformation("The {Name} is listening on {Where}.", name, where);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Money being down must not take the launcher or the grid with it (money design §5): payments are refused
            // until the next start.
            _log.LogError("The {Name} couldn't start on {Where}: {Error}: {Message}", name, where, e.GetType().Name, e.Message);
            // The dashboard shows the type only: a message can carry paths or addresses.
            if (status is not null) status.ServiceError = e.GetType().Name;
            if (app is not null) await app.DisposeAsync();
        }
    }

    private WebApplication Build(int port, X509Certificate2 cert, bool lan, MoneyMode started)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = MaxBodyBytes;
            if (lan)
                o.ListenAnyIP(port, l =>
                {
                    // Before TLS: an address outside this network never gets a handshake.
                    l.Use(MoneyNetworkFilter.Middleware(failures, _log));
                    l.UseHttps(cert);
                });
            else
                o.Listen(IPAddress.Loopback, port, l => l.UseHttps(cert));
        });
        builder.Services.AddRoutingCore();
        var app = builder.Build();
        app.UseRouting();
        MoneyApi.Map(app, new MoneyApi.Context(ledger, presence, settings, failures, _log, pairing, update, pins, MoneyCertificate.Fingerprint(cert), () => MoneyStatus.Lower(started, effective()), verification, locations, alerts));
        extra?.Invoke(app);
        return app;
    }

    public Task StopAsync(CancellationToken cancellationToken) => StopHostAsync(cancellationToken);

    private async Task StopHostAsync(CancellationToken cancellationToken)
    {
        // Taken once: the host may stop it from two places at once (seen when a test host is disposed).
        _place = null;
        if (Interlocked.Exchange(ref _app, null) is not { } app) return;
        if (status is not null) status.ServiceRunning = false;
        await app.StopAsync(cancellationToken);
        await app.DisposeAsync();
    }
}
