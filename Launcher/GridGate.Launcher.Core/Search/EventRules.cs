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

/// <summary>Where a visitor lands when they teleport to an event.</summary>
public static class EventLanding
{
    /// <summary>OpenSim's land cells are 4 m square.</summary>
    private const int Cell = 4;

    /// <summary>
    /// The parcel's landing point; or, when the owner never set one (x and y both 0, which OpenSim sends then), the middle of the
    /// land cell the parcel's info id names. OpenSim builds that id (Util.BuildFakeParcelID) from the region handle in bytes 0-7
    /// and the corner of one of the parcel's cells, in metres, in bytes 8-9 (x) and 12-13 (y), low byte first; the id's hex
    /// text has the bytes in that order. Z stays as it is: OpenSim lifts an avatar that arrives below the ground onto it.
    /// </summary>
    public static (float X, float Y, float Z) Point(float x, float y, float z, Guid infoId)
    {
        if (x != 0 || y != 0 || infoId == Guid.Empty) return (x, y, z);
        var b = Convert.FromHexString(infoId.ToString("N"));
        int cx = b[8] | b[9] << 8, cy = b[12] | b[13] << 8;
        return (cx / Cell * Cell + Cell / 2, cy / Cell * Cell + Cell / 2, z);
    }
}

/// <summary>The viewer's event categories (the Second Life viewer's list). Event kinds map onto these.</summary>
public static class ViewerEventCategories
{
    public static IReadOnlyList<(int Id, string Name)> All { get; } = new (int, string)[]
    {
        (18, "Discussion"), (19, "Sports"), (20, "Live Music"), (22, "Commercial"), (23, "Nightlife/Entertainment"),
        (24, "Games/Contests"), (25, "Pageants"), (26, "Education"), (27, "Arts and Culture"),
        (28, "Charity/Support Groups"), (29, "Miscellaneous"),
    };

    /// <summary>The category's name, or null when the viewer has no such category.</summary>
    public static string? NameOf(int id) => All.Where(c => c.Id == id).Select(c => c.Name).FirstOrDefault();
}

/// <summary>The outcome of <see cref="EventKindRules.Check"/>: the cleaned kinds when fine, else an English message for the staff page.</summary>
public sealed record EventKindsResult(bool Ok, IReadOnlyList<EventKind> Kinds, string? Error);

/// <summary>The rules for the list of event kinds and for how many upcoming events a resident may have.</summary>
public static class EventKindRules
{
    public const int MaxKinds = 30, NameMax = 40, LimitMin = 1, LimitMax = 100;

    /// <summary>Trims the names and checks the list and the limit. Each kind's category name comes from <see cref="ViewerEventCategories"/>.</summary>
    public static EventKindsResult Check(IReadOnlyList<(string Name, int Category)> kinds, int limit)
    {
        static EventKindsResult Fail(string error) => new(false, [], error);
        if (limit < LimitMin || limit > LimitMax) return Fail($"The limit must be from {LimitMin} to {LimitMax} events.");
        if (kinds.Count < 1 || kinds.Count > MaxKinds) return Fail($"There must be from 1 to {MaxKinds} kinds.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<EventKind>();
        foreach (var (rawName, category) in kinds)
        {
            var name = (rawName ?? "").Trim();
            if (name.Length < 1 || name.Length > NameMax) return Fail($"A kind's name must be from 1 to {NameMax} characters.");
            if (name.Any(char.IsControl)) return Fail($"The kind \"{name}\" has a character that is not allowed.");
            if (ViewerEventCategories.NameOf(category) is not { } categoryName) return Fail($"The kind \"{name}\" has a viewer category that does not exist.");
            if (!seen.Add(name)) return Fail($"The kind \"{name}\" is in the list twice.");
            result.Add(new EventKind(name, category, categoryName));
        }
        return new EventKindsResult(true, result, null);
    }
}
