using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>
/// One change to an expense or a settlement: created, edited in a way that moves a balance or
/// says what it was, or deleted (#457).
/// </summary>
/// <remarks>
/// Written by the API's save interceptor as part of the save that makes the change, never by
/// hand, so every path that writes a transaction -- the dialogs, MCP, the bank, a repeating
/// expense's day -- is recorded, and a save that fails records nothing. Append-only.
/// <para>
/// <see cref="TransactionId"/> is not a foreign key: the history of a deleted expense is
/// still its group's to read. It goes with the group. People are kept as ids and named when
/// read, so an anonymised account reads as it does everywhere else.
/// </para>
/// </remarks>
public class TransactionChange : Entity
{
    public Guid TransactionId { get; set; }

    /// <summary>The group it was in after the change, or before it for a deletion.</summary>
    public Guid GroupId { get; set; }

    public TransactionChangeKind Kind { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>Who made it, or null when the app did on its own or that account is gone.</summary>
    public Guid? ByUserId { get; set; }

    public bool IsTransfer { get; set; }

    /// <summary>The state before, as JSON; null for a creation.</summary>
    public string? Before { get; set; }

    /// <summary>The state after, as JSON; null for a deletion.</summary>
    public string? After { get; set; }
}
