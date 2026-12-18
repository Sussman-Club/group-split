namespace GroupSplit.Data.Entities;

/// <summary>
/// How many times one paid operation ran on one UTC day, across every user (#461). The
/// service-wide cap is checked and raised in one statement against this row, so requests
/// running at once cannot all pass it.
/// </summary>
public sealed class PaidUsage
{
    public DateOnly Day { get; init; }

    public required string Operation { get; init; }

    public int Count { get; set; }
}
