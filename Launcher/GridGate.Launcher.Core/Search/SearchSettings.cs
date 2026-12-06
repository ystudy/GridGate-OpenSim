namespace GridGate.Launcher.Core.Search;

/// <summary>
/// The grid's search settings. <paramref name="ProgramKeys"/> maps a region program's instance to the key it sends its
/// search data with; null reads as none. Independent of money: the keys exist whenever the grid runs Robust.
/// </summary>
public sealed record SearchSettings(Dictionary<string, string>? ProgramKeys = null)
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
}
