namespace GroupSplit.Shared;

/// <summary>What a breakdown of a group's spending is arranged by.</summary>
public enum SpendingBreakdown
{
    /// <summary>Calendar month in UTC, keyed <c>yyyy-MM</c>.</summary>
    Month,

    /// <summary>Who paid, keyed by their user id.</summary>
    Payer,

    /// <summary>The merchant, keyed by its id; expenses with none share an empty key.</summary>
    Merchant
}

/// <summary>
/// A group's spending arranged by month, payer or merchant: the same figures as the
/// by-category summary, cut another way. One row per key and currency, because twenty
/// dollars and twenty euros are not forty of anything.
/// </summary>
public sealed record SpendingBreakdownResponse(SpendingBreakdown By, IReadOnlyList<SpendingBreakdownRow> Rows);

/// <param name="Key">The month, user id or merchant id the row is for.</param>
/// <param name="Label">The month again, or the payer's or merchant's name.</param>
/// <param name="Share">The caller's share of the row's expenses.</param>
public sealed record SpendingBreakdownRow(string Key, string Label, string Currency, int Count, decimal Total, decimal Share);
