using System.Globalization;

namespace GridGate.Launcher.Core.Search;

/// <summary>
/// The grid's clock: events are listed and typed in US Pacific time (what the viewer's event list shows), whatever
/// time zone the server runs in. All instants outside this class are UTC.
/// </summary>
public static class GridTime
{
    /// <summary>The system's US Pacific zone; on a server without time zone files (a minimal Linux), the same rules written out.</summary>
    public static readonly TimeZoneInfo Zone = FindZone();

    private static TimeZoneInfo FindZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return PacificRules(); }
    }

    /// <summary>
    /// US Pacific time as the rules are now: UTC-8, and UTC-7 from 02:00 on the second Sunday of March to 02:00 on the first
    /// Sunday of November.
    /// </summary>
    internal static TimeZoneInfo PacificRules()
    {
        var two = new DateTime(1, 1, 1, 2, 0, 0);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(two, 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(two, 11, 1, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("America/Los_Angeles", TimeSpan.FromHours(-8), "Pacific Time", "Pacific Standard Time",
            "Pacific Daylight Time", [rule]);
    }

    /// <summary>The same instant as grid wall-clock time.</summary>
    public static DateTimeOffset ToGrid(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, Zone);

    /// <summary>
    /// The instant for a grid date and time, or null when that time does not exist (skipped when the clocks go forward).
    /// A time that happens twice (clocks go back) takes the earlier, daylight, one.
    /// </summary>
    public static DateTimeOffset? FromGrid(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (Zone.IsInvalidTime(local)) return null;
        var offset = Zone.IsAmbiguousTime(local) ? Zone.GetAmbiguousTimeOffsets(local).Max() : Zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>
    /// The grid day <paramref name="offsetDays"/> from today (as of <paramref name="nowUtc"/>) as UTC Unix seconds,
    /// start inclusive and end exclusive. 23 or 25 hours long on the days the clocks change.
    /// </summary>
    public static (long StartUnix, long EndUnix) Day(DateTimeOffset nowUtc, int offsetDays)
    {
        var day = DateOnly.FromDateTime(ToGrid(nowUtc).DateTime).AddDays(offsetDays);
        return (FromGrid(day, TimeOnly.MinValue)!.Value.ToUnixTimeSeconds(),
                FromGrid(day.AddDays(1), TimeOnly.MinValue)!.Value.ToUnixTimeSeconds());
    }

    /// <summary>The event list's <c>date</c> text, like "12/07 05:00 PM", in grid time.</summary>
    public static string ViewerDate(long unix) =>
        ToGrid(DateTimeOffset.FromUnixTimeSeconds(unix)).ToString("MM/dd hh:mm tt", CultureInfo.InvariantCulture);
}
