using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Core.Search;

/// <summary>Makes sure every region program has a search key, whatever money's mode.</summary>
public static class SearchKeys
{
    /// <summary>
    /// Adds a new key for every program without one and drops keys of programs that no longer exist. Does nothing on a
    /// server that doesn't run Robust. Returns <paramref name="s"/> itself when nothing changes; never changes it in place.
    /// </summary>
    public static LauncherSettings EnsureProgramKeys(LauncherSettings s)
    {
        if (!PlanCatalog.RunsRobust(s)) return s;
        var programs = s.Programs.Select(p => p.Instance).ToHashSet();
        var current = s.Search.Keys;
        if (programs.All(current.ContainsKey) && current.Keys.All(programs.Contains))
            return s;
        var keys = programs.ToDictionary(p => p, p => current.TryGetValue(p, out var k) && k.Length > 0 ? k : Secrets.NewPassword(MoneyKeys.KeyLength));
        return s with { Search = s.Search with { ProgramKeys = keys } };
    }
}
