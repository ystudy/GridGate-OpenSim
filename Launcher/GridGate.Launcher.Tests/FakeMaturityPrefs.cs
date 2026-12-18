using GridGate.Launcher.Core.Search;

namespace GridGate.Launcher.Tests;

/// <summary>Residents' maturity preferences for tests: 1 (Moderate) unless set, or an exception when <see cref="Down"/>.</summary>
public sealed class FakeMaturityPrefs : IMaturityPrefs
{
    private readonly Dictionary<Guid, int> _max = [];

    public bool Down { get; set; }

    public void Set(Guid avatar, int maxRating) => _max[avatar] = maxRating;

    public Task<int> MaxRatingAsync(Guid avatar, CancellationToken ct) =>
        Down ? throw new InvalidOperationException("The database is down.") : Task.FromResult(_max.GetValueOrDefault(avatar, 1));
}
