namespace GroupSplit.API.Services;

/// <summary>
/// A calendar month in somebody's time zone, as the two UTC instants it runs between.
/// </summary>
/// <remarks>
/// Each boundary takes the zone's offset on its own day, so a month that crosses a change to
/// or from daylight saving is still exactly that month. A boundary the zone skips or repeats
/// has no single instant, and is refused rather than guessed.
/// </remarks>
internal readonly record struct LocalMonth(int Year, int Month, DateTimeOffset From, DateTimeOffset Until)
{
    /// <summary>The month, or null when one of its boundaries is skipped or repeated in the zone.</summary>
    public static LocalMonth? In(TimeZoneInfo zone, int year, int month)
    {
        var localStart = new DateTime(year, month, 1);
        var localEnd = localStart.AddMonths(1);
        if (zone.IsInvalidTime(localStart) || zone.IsAmbiguousTime(localStart) ||
            zone.IsInvalidTime(localEnd) || zone.IsAmbiguousTime(localEnd))
        {
            return null;
        }

        return new LocalMonth(year, month,
            new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localStart, zone)),
            new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone)));
    }

    /// <summary>The month <paramref name="months"/> before this one, or null as <see cref="In"/> is.</summary>
    public LocalMonth? Before(TimeZoneInfo zone, int months)
    {
        var first = new DateTime(Year, Month, 1).AddMonths(-months);
        return In(zone, first.Year, first.Month);
    }

    /// <summary>The zone with that ID, or null when this host does not know it.</summary>
    public static TimeZoneInfo? Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return null;
        }
    }
}
