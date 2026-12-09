using GridGate.Launcher.Money;

namespace GridGate.Launcher.IntegrationTests;

/// <summary>Starts a test's money service on a free port.</summary>
internal static class MoneyServiceStart
{
    /// <summary>
    /// Starts <paramref name="host"/> on <paramref name="port"/>. A port that was free when picked can be taken by another
    /// test before the service binds it, and the host only logs a failed start (the next request is then refused): when
    /// the port was taken (Kestrel's IOException), <paramref name="usePort"/> moves the settings to a fresh port and the
    /// start is tried again, up to five times. Any other failure is left for the test to see, since some tests start the
    /// service on purpose with something broken. Returns the port the last try used.
    /// </summary>
    public static async Task<int> StartAsync(MoneyServiceHost host, MoneyStatus status, int port, Action<int> usePort, CancellationToken ct)
    {
        usePort(port);
        await host.StartAsync(ct);
        for (var tries = 1; !status.ServiceRunning && status.ServiceError == nameof(IOException) && tries < 5; tries++)
        {
            port = MoneyMariaDb.FreePort();
            usePort(port);
            await host.StartAsync(ct);
        }
        return port;
    }
}
