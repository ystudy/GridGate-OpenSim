namespace GridGate.Launcher.Core.Search;

/// <summary>An event kind a resident can pick, and the viewer category it is listed under.</summary>
public sealed record EventKind(string Name, int Category, string CategoryName);

/// <summary>How long an event may last, in minutes.</summary>
public static class EventLength
{
    public const int MinMinutes = 15, MaxMinutes = 10080;
}

/// <summary>The outcome of <see cref="EventText.Check"/>: trimmed text when fine, else a resident string key.</summary>
public sealed record EventTextResult(bool Ok, string Title, string Description, string? ErrorKey);

/// <summary>The rules for an event's title and description.</summary>
public static class EventText
{
    public const int TitleMin = 3, TitleMax = 60, DescriptionMax = 1000;

    /// <summary>
    /// Trims both, then checks them. The title needs 3 to 60 characters on one line; the description may be empty, up to
    /// 1000, and keeps its line breaks. No other control characters. Markup is allowed here: pages escape on output.
    /// </summary>
    public static EventTextResult Check(string? title, string? description)
    {
        var t = (title ?? "").Trim();
        var d = (description ?? "").Trim();
        string? error =
            t.Length < TitleMin ? "Events.TitleShort" :
            t.Length > TitleMax ? "Events.TitleLong" :
            d.Length > DescriptionMax ? "Events.DescriptionLong" :
            t.Any(char.IsControl) || d.Any(c => char.IsControl(c) && c != '\n' && c != '\r') ? "Events.BadCharacters" :
            null;
        return new EventTextResult(error is null, t, d, error);
    }
}
