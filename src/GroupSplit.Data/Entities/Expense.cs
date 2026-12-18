using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>
/// Something the group spent. The only kind of transaction a category makes sense on, and
/// the only kind that belongs in an expense list or a total.
/// </summary>
/// <remarks>
/// Every surface that means *expenses* reads <c>Set&lt;Expense&gt;()</c> and gets EF's
/// discriminator predicate for free, which is why settlements stopped needing to be
/// filtered out of the listings and the totals: they are no longer in them.
/// </remarks>
public class Expense : Transaction
{
    /// <summary>
    /// What it was for, or null for an expense filed under nothing.
    /// </summary>
    /// <remarks>
    /// Nullable, and that is the point of the change. The rule this replaces was the
    /// category and the split at once, so an expense had to name one that carried a
    /// division or it could not be recorded at all -- which is why a group with no rules
    /// had four error codes explaining what it could not do. An expense with no category
    /// divides evenly and is perfectly ordinary.
    /// <para>
    /// It says what the expense was filed under, not how it was divided. How it was divided
    /// is <see cref="Transaction.Splits"/>, decided when it was written, so re-pointing a
    /// category at a different rule does not restate what anybody owed last March.
    /// </para>
    /// </remarks>
    public virtual Category? Category { get; set; }

    public Guid? CategoryId { get; set; }

    /// <summary>The itemized bill owned by this expense.</summary>
    public virtual Receipt? Receipt { get; set; }

    /// <summary>Source images and documents attached to this expense.</summary>
    public virtual ICollection<ReceiptAttachment> ReceiptAttachments { get; } = [];

    /// <summary>
    /// The repeating expense that created this on its day, or null for one created any
    /// other way. Set by the job that creates occurrences and by nothing else; it goes null
    /// if the repeating expense is ever deleted, and the expense stays.
    /// </summary>
    public virtual RecurringExpense? RecurringExpense { get; set; }

    public Guid? RecurringExpenseId { get; set; }

    /// <summary>
    /// On an occurrence whose payer has a bank linked, whether that bank has shown the
    /// charge. <see cref="OccurrenceBankCheck.None"/> on every other expense.
    /// </summary>
    public OccurrenceBankCheck BankCheck { get; set; }
}
