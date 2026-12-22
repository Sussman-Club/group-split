using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>
/// What a <see cref="ContributionAgreement"/> changed in one month for one participant: the
/// part of their share of the eligible spending the contributor's money covered.
/// </summary>
/// <remarks>
/// Written as a transaction "paid" by that participant with its one split on the
/// contributor, so their balance rises and the contributor's falls by the same amount, the
/// way a transfer's would -- but it is not money that moved, and it is not spending, so it
/// is neither a <see cref="Transfer"/> nor an <see cref="Expense"/>.
/// <para>
/// Nobody records or edits one. <see cref="ContributionAdjustments"/> rewrites a month's rows
/// whenever an expense in that month, or the agreement, changes, so they are always what the
/// month's expenses say and running it twice changes nothing.
/// </para>
/// </remarks>
public class ContributionAdjustment : Transaction
{
    public virtual ContributionAgreement Agreement { get; set; } = null!;

    public Guid AgreementId { get; set; }

    /// <summary>The month it is for: the first of that month.</summary>
    public DateOnly Month { get; set; }

    internal ContributionAdjustment()
    {
    }

    internal static ContributionAdjustment For(ContributionAgreement agreement, DateOnly month, Guid participantId,
        decimal amount)
    {
        var adjustment = new ContributionAdjustment
        {
            AgreementId = agreement.Id,
            GroupId = agreement.GroupId,
            Month = month,
            UserId = participantId,
            EnteredById = agreement.CreatedById,
            Source = TransactionSource.Agreement,
            Amount = amount,
            Currency = agreement.Currency,
            DateTime = ContributionAdjustments.DateOf(month),
            Name = "Monthly contribution"
        };
        adjustment.Splits.Add(new TransactionSplit
        {
            Transaction = adjustment,
            TransactionId = adjustment.Id,
            UserId = agreement.ContributorId,
            Amount = amount
        });
        return adjustment;
    }
}
