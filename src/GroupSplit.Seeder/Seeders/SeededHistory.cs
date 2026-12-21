namespace GroupSplit.Seeder.Seeders;

/// <summary>
/// Moves the seed files' fixed dates so the history ends in the month the seeder runs in.
/// </summary>
/// <remarks>
/// The files carry absolute dates, written as though the history ended in
/// <see cref="LatestMonth"/>. A database seeded later would otherwise show nothing this month
/// and a year-old ledger behind it, so every date moves forward by the same whole number of
/// months. Whole months keep the day of the month: rent paid on the 1st is still paid on the
/// 1st.
/// </remarks>
internal static class SeededHistory
{
    /// <summary>
    /// The month the latest dated entry in <c>transactions.json</c> and <c>settlements.json</c>
    /// falls in. Move it when those files are regenerated.
    /// </summary>
    private static readonly DateOnly LatestMonth = new(2026, 12, 1);

    /// <summary>
    /// The seeded moment moved into the current history, or null when it lands after
    /// <paramref name="now"/>: the part of this month that has not happened yet.
    /// </summary>
    public static DateTimeOffset? Move(DateTimeOffset seeded, DateTimeOffset now)
    {
        var months = (now.Year - LatestMonth.Year) * 12 + now.Month - LatestMonth.Month;
        var moved = seeded.AddMonths(months);

        return moved <= now ? moved : null;
    }
}
