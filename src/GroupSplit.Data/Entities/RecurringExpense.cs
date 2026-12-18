using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>
/// An expense that is created again on a schedule: the rent, a subscription.
/// </summary>
/// <remarks>
/// Each occurrence becomes an ordinary <see cref="Expense"/>, with
/// <see cref="TransactionSource.Schedule"/> as its source, and is edited as one: changing
/// this changes the occurrences still to come and none already created.
/// <para>
/// What an occurrence is lives in <see cref="Template"/> as the request it is created with,
/// not as links to the payer, category and rule. They are checked when each occurrence is
/// created, by the same code that checks an expense typed in, and a payer who has left or a
/// rule that no longer applies is reported in <see cref="Problem"/> instead of being
/// prevented here.
/// </para>
/// </remarks>
public class RecurringExpense : Entity
{
    public virtual Group Group { get; set; } = null!;
    public Guid GroupId { get; set; }

    /// <summary>
    /// Who the occurrences are entered by and checked as: whoever set it up, or last changed or
    /// resumed it.
    /// </summary>
    public virtual User EnteredBy { get; set; } = null!;
    public Guid EnteredById { get; set; }

    /// <summary>The <c>RecurringExpenseRequest</c> it was set up with, as JSON.</summary>
    public required string Template { get; set; }

    public required RepeatFrequency Frequency { get; set; }

    /// <summary>The first occurrence's day, which the later ones are counted from.</summary>
    public required DateOnly StartsOn { get; set; }

    /// <summary>
    /// The next occurrence still to be created. Moved on in the same save that creates the
    /// occurrence, and a concurrency token, so a day is created once however often the job
    /// runs.
    /// </summary>
    public required DateOnly NextOn { get; set; }

    public DateTimeOffset? PausedAt { get; set; }

    /// <summary>Set when it is stopped. Kept rather than deleted, like a group's past members.</summary>
    public DateTimeOffset? StoppedAt { get; set; }

    /// <summary>Why the occurrence on <see cref="NextOn"/> could not be created, until it can.</summary>
    public string? Problem { get; set; }

    /// <summary>
    /// The amounts it was set up from were not all the same -- a utility bill -- so a bank
    /// charge up to a quarter away from an occurrence's amount can still be that occurrence.
    /// </summary>
    public bool AmountVaries { get; set; }

    /// <summary>
    /// Paused by the app, not a person: two occurrences in a row were not seen in the payer's
    /// bank. Cleared by resuming it.
    /// </summary>
    public bool PausedForNoCharge { get; set; }

    /// <summary>
    /// Set up from a series whose charges came under more than one name (rent from a
    /// management company that renamed itself), so a bank charge within a hundredth of the
    /// amount can be an occurrence whatever name it comes under.
    /// </summary>
    public bool NameDrifts { get; set; }

    /// <summary>
    /// What it cost before its bank charge last changed a fixed price, or null when that has
    /// not happened. Cleared when somebody changes it.
    /// </summary>
    public decimal? PreviousAmount { get; set; }

    /// <summary>
    /// Found in its payer's bank, not set up by a person: its expenses are filed from the
    /// bank when a charge comes, and none is created ahead of it. <see cref="NextOn"/> is the
    /// day the next charge is expected around.
    /// </summary>
    public bool FromBank { get; set; }

    /// <summary>
    /// For one found in the bank: the day its latest charge was expected and did not come,
    /// once its payer's bank had been read since. Null while its charges keep coming; a charge
    /// filed, or resuming it, clears it. Two expected days in a row missed pause it.
    /// </summary>
    public DateOnly? MissedOn { get; set; }

    public required DateTimeOffset CreatedAt { get; set; }
}
