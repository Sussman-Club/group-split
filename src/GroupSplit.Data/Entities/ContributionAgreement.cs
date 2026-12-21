namespace GroupSplit.Data.Entities;

/// <summary>
/// One member's fixed monthly contribution toward a group's shared spending (#524), such as
/// "500 a month toward groceries and the home".
/// </summary>
/// <remarks>
/// Each month, the eligible expenses -- in <see cref="Categories"/>, in <see cref="Currency"/>,
/// paid by and shared among <see cref="Participants"/> -- are covered by the contributor
/// first, up to <see cref="Amount"/>. What is left is shared the way those expenses already
/// say. The difference that makes to the balances is written as
/// <see cref="ContributionAdjustment"/> rows, one per other participant and month, so every
/// balance, settlement and feed reads it without knowing agreements exist.
/// <para>
/// A month whose eligible spending is below the amount asks the contributor for that
/// spending and no more: a commitment with nothing spent against it is owed to nobody.
/// </para>
/// </remarks>
public class ContributionAgreement : Entity
{
    public virtual Group Group { get; set; } = null!;

    public Guid GroupId { get; set; }

    /// <summary>Who puts the money in.</summary>
    public virtual User Contributor { get; set; } = null!;

    public Guid ContributorId { get; set; }

    /// <summary>How much a month, in <see cref="Currency"/>.</summary>
    public decimal Amount { get; set; }

    public string Currency { get; set; } = Currencies.Default;

    /// <summary>The first month it covers: always the first of a month.</summary>
    public DateOnly StartMonth { get; set; }

    /// <summary>The last month it covers, the first of that month, or null while it runs.</summary>
    public DateOnly? EndMonth { get; set; }

    /// <summary>The categories whose expenses count toward it. At least one.</summary>
    public virtual ICollection<Category> Categories { get; } = [];

    /// <summary>
    /// Who shares the spending it covers, the contributor among them. An expense with
    /// anybody else on it is not part of the agreement.
    /// </summary>
    public virtual ICollection<User> Participants { get; } = [];

    public virtual User CreatedBy { get; set; } = null!;

    public Guid CreatedById { get; set; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Whether <paramref name="month"/>, the first of a month, is one it covers.</summary>
    public bool Covers(DateOnly month) => month >= StartMonth && (EndMonth is null || month <= EndMonth);
}
