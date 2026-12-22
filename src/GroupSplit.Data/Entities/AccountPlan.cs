using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>
/// The plan an account was given. Connected stops counting once <see cref="EndsAt"/> has
/// passed, without anything having to run at that moment.
/// </summary>
public class AccountPlan
{
    public PlanKind Kind { get; set; }
    public DateTimeOffset? EndsAt { get; set; }

    /// <summary>Why staff gave it, for whoever looks at the account next.</summary>
    public string? Reason { get; set; }

    public bool IsConnected(DateTimeOffset now) =>
        Kind == PlanKind.Connected && (EndsAt is null || EndsAt > now);
}
