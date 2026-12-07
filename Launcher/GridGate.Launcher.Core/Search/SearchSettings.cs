namespace GridGate.Launcher.Core.Search;

/// <summary>
/// The grid's search settings. <paramref name="ProgramKeys"/> maps a region program's instance to the key it sends its
/// search data with; null reads as none. <paramref name="EventKinds"/> is the list of kinds an event can have (null or empty reads as the
/// defaults); <paramref name="EventLimit"/> is how many events one resident may have coming up. Independent of money: the keys exist whenever the grid runs Robust.
/// </summary>
public sealed record SearchSettings(Dictionary<string, string>? ProgramKeys = null, List<EventKind>? EventKinds = null, int EventLimit = 10)
{
    // The program keys are secrets, so they are never printed.
    private bool PrintMembers(System.Text.StringBuilder sb)
    {
        sb.Append($"ProgramKeys = {Keys.Count} hidden");
        return true;
    }

    public override string ToString()
    {
        var sb = new System.Text.StringBuilder("SearchSettings { ");
        PrintMembers(sb);
        return sb.Append(" }").ToString();
    }

    private static readonly IReadOnlyDictionary<string, string> NoKeys = new Dictionary<string, string>();

    /// <summary><see cref="ProgramKeys"/>, never null.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, string> Keys => ProgramKeys ?? NoKeys;

    /// <summary>The kinds a resident can pick for an event, in the order the viewer's categories use.</summary>
    public static readonly IReadOnlyList<EventKind> DefaultKinds = new EventKind[]
    {
        new("Community", 18, "Discussion"), new("Club", 23, "Nightlife/Entertainment"), new("Fair", 27, "Arts and Culture"),
        new("Sale", 22, "Commercial"), new("RPG", 24, "Games/Contests"), new("Meeting", 18, "Discussion"),
        new("Open House", 22, "Commercial"), new("Class", 26, "Education"), new("Other", 29, "Miscellaneous"),
    };

    /// <summary><see cref="EventKinds"/>, never null; the defaults when none are set.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<EventKind> Kinds => EventKinds is { Count: > 0 } ? EventKinds : DefaultKinds;
}
