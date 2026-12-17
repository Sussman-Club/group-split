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

/// <summary>
/// An operator's stop on one paid operation, set by staff without a deploy (#461). No row
/// means the operation runs.
/// </summary>
public sealed class PaidOperationStop
{
    public required string Operation { get; init; }

    public DateTimeOffset StoppedAt { get; set; }

    public Guid? StoppedById { get; set; }
}
