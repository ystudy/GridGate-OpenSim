using GridGate.Launcher.Core.Money;

namespace GridGate.Launcher.Money;

/// <summary>
/// What the dashboard says about money (money plan 2, task 1): whether the service failed to start, and the last
/// self-check. <see cref="ServiceError"/> is only ever an exception's type name, never its message.
/// </summary>
public sealed class MoneyStatus
{
    private readonly Lock _gate = new();
    private string? _serviceError;
    private bool _serviceRunning;
    private MoneyMode _startedMode;
    private (DateTimeOffset At, SelfCheckResult Result)? _lastCheck;

    public string? ServiceError
    {
        get { lock (_gate) return _serviceError; }
        set { lock (_gate) _serviceError = value; }
    }

    /// <summary>
    /// Whether the money service started in this run: on a Grid Asset Server also as the Region Server link with money Off
    /// (<see cref="StartedMode"/> says which). Money turned on after GridGate started isn't running until a restart
    /// (plan 5 starts and stops it with the mode); the dashboard says so instead of reporting a database fault.
    /// </summary>
    public bool ServiceRunning
    {
        get { lock (_gate) return _serviceRunning; }
        set { lock (_gate) _serviceRunning = value; }
    }

    /// <summary>
    /// Money is on in <paramref name="current"/> but waits for a restart: nothing failed, and the service either didn't start
    /// in this run (its database may not exist yet) or started in a lower mode (the Region Server link with money Off).
    /// Pages say <see cref="MoneyPageRules.StartsOnRestart"/> and don't ask the database.
    /// </summary>
    public bool WaitingForRestart(MoneyMode current)
    {
        lock (_gate) return _serviceError is null && (!_serviceRunning || Lower(_startedMode, current) != current);
    }

    /// <summary>The money mode the service started with; payments never run in a higher one until the next start.</summary>
    public MoneyMode StartedMode
    {
        get { lock (_gate) return _startedMode; }
    }

    /// <summary>The service started, in <paramref name="mode"/>: what it serves until the next start, at most.</summary>
    public void Started(MoneyMode mode)
    {
        lock (_gate) (_serviceError, _serviceRunning, _startedMode) = (null, true, mode);
    }

    /// <summary>
    /// The lower of two modes, Off before Play before Real: what a service started in <paramref name="started"/> serves
    /// when the mode is now <paramref name="current"/>. Gloebit isn't GridGate's coins and counts as Off.
    /// </summary>
    public static MoneyMode Lower(MoneyMode started, MoneyMode current) => Rank(current) <= Rank(started) ? current : started;

    private static int Rank(MoneyMode m) => m switch { MoneyMode.Play => 1, MoneyMode.Real => 2, _ => 0 };

    public (DateTimeOffset At, SelfCheckResult Result)? LastCheck
    {
        get { lock (_gate) return _lastCheck; }
        set { lock (_gate) _lastCheck = value; }
    }
}
