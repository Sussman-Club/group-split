namespace GroupSplit.Data.Entities;

/// <summary>
/// A label an expense can carry beside its category -- "Mexico trip", "Wedding", "Tax
/// deductible" -- for the questions that cut across categories (#565).
/// </summary>
/// <remarks>
/// A tag says nothing about how an expense divides. That is the point of keeping it apart
/// from <see cref="Category"/>: a dinner on the trip stays Dining Out, is split the way
/// dining out is, and is also part of what the trip cost.
/// <para>
/// The group's, as its categories are. Deleting one takes it off its expenses and leaves
/// them alone, which is why the link cascades from both sides.
/// </para>
/// </remarks>
public class Tag : Entity
{
    public const int NameLength = 64;

    public virtual Group Group { get; set; } = null!;

    public Guid GroupId { get; set; }

    public required string Name { get; set; }

    /// <summary>
    /// What carries it. Only expenses are given tags; the link is on
    /// <see cref="Transaction"/> so a ledger of both kinds can read it without a cast.
    /// </summary>
    public virtual ICollection<Transaction> Transactions { get; } = [];
}
