using System.ComponentModel.DataAnnotations;
using GroupSplit.Shared.CustomValidationAttributes;

namespace GroupSplit.Shared;

public record UpdateTransactionRequest
{
    [Required]
    public Guid PaidByUserId { get; set; }

    /// <summary>
    /// The group the expense belongs to after the edit, or null for the caller's own ledger.
    /// Same meaning as on create, and the way an expense moves: a personal one is shared by
    /// giving it a group, a shared one is taken back by giving it none.
    /// </summary>
    /// <remarks>
    /// This is what the bank-sync review inbox will do with every imported row it files --
    /// an import lands as the account holder's own and "share this with the flat" is a
    /// move -- so it exists as an ordinary edit rather than as an endpoint of its own. A
    /// move re-derives the division among the destination's members (the old shares name
    /// people who may not be in it), refuses a category from anywhere else, and refuses a
    /// group whose currency is not the expense's own (<c>CURRENCY_MISMATCH</c>): the
    /// expense keeps the currency it was recorded in, and conversion is out of scope. Only your own expense can be made personal: taking
    /// somebody else's out of a group would delete a debt owed to them.
    /// <para>
    /// The model a PATCH is applied to carries the current group, so a patch that says
    /// nothing about it leaves the expense where it is.
    /// </para>
    /// </remarks>
    public Guid? GroupId { get; set; }

    /// <summary>
    /// What it is filed under, or null for none. Optional, unlike the rule version it
    /// replaces: an expense under no category divides evenly.
    /// </summary>
    public Guid? CategoryId { get; set; }

    /// <summary>
    /// Where it was spent, or null for none. See
    /// <see cref="CreateTransactionRequest.MerchantId"/>.
    /// </summary>
    /// <remarks>
    /// Editable, including on an expense that came from a bank: the sync sets it once and
    /// never follows the link again, so a provider that named the wrong shop is a thing a
    /// person can correct without the next sync undoing them.
    /// </remarks>
    public Guid? MerchantId { get; set; }

    /// <summary>
    /// The group's tags it carries (#565). They change nothing about how it divides.
    /// Null leaves them as they are; empty takes them all off.
    /// </summary>
    public IReadOnlyList<Guid>? TagIds { get; set; }

    /// <summary>
    /// The rule the expense divides by, whatever its category says, or null to let the
    /// category decide. See <see cref="CreateTransactionRequest.SplitRuleId"/>.
    /// </summary>
    /// <remarks>
    /// The model a patch is applied to carries the rule the expense already named, so a
    /// patch saying nothing about it leaves the expense dividing by what it divided by.
    /// Moving it is an edit to the division, so the shares are worked out again from it --
    /// the same as moving the amount, the payer or the category.
    /// </remarks>
    public Guid? SplitRuleId { get; set; }

    /// <summary>
    /// Exactly how to divide it, or null to divide it the way the category says.
    /// </summary>
    /// <remarks>
    /// This is the one field a JSON Patch has to be read for rather than merely applied.
    /// The model handed to a patch carries the splits the expense already has, so an
    /// operation may address one of them.
    /// <para>
    /// What a patch that says nothing about them means is <em>never restate a division
    /// somebody made</em>. The endpoint clears this only when the patch moves the expense
    /// between groups, where the shares name people who may not be in the destination;
    /// every other edit carries them forward, and shares a person typed are then stored back
    /// exactly as they were -- so changing the amount alone on one of those is refused,
    /// because shares that summed to the old total do not sum to the new one.
    /// </para>
    /// <para>
    /// That is the opposite of what this comment used to claim, and the reversal was
    /// deliberate: silence meant "divide it again" until 2026-09-09, and the day before
    /// that a merchant-linking pass over 733 expenses re-divided every one of them from
    /// their category's rule and moved 1,394.72 onto one member. Keeping what somebody
    /// decided is the fix for that, and a metadata edit still cannot move money.
    /// </para>
    /// <para>
    /// A division <em>nobody</em> decided is treated as what it is: the output of a rule --
    /// or of an even split under no rule, which the app worked out just as surely -- over the
    /// expense's amount, payer, category and group. When an edit moves one of those four, the
    /// division is worked out again from the new values, by the version the expense was
    /// written under. It takes both halves: shares that reproduce the expense's own division,
    /// <em>and</em> an input having moved. Neither an absent operation on its own nor an
    /// input moving on its own is enough, which is what keeps the 2026-09-08 shape
    /// unreachable. See <c>TransactionSplitPatchTest</c> for the behaviour as it stands.
    /// </para>
    /// </remarks>
    public IReadOnlyList<SplitInput>? Splits { get; set; }

    [Required(ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.NameRequired))]
    [StringLength(TransactionNames.MaxLength, ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.NameLength))]
    public string Name { get; set; } = null!;

    [StringLength(256, ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.DescriptionShort))]
    public string? Description { get; set; }

    /// <summary>
    /// What it came to. Never zero, as on create; a settlement must also be more than zero,
    /// which is checked once the service knows it is editing one.
    /// </summary>
    [Required(ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.AmountRequired))]
    [NotZero(ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.AmountNotZero))]
    [MaxDecimalPlaces(2, ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.AmountPrecision))]
    public decimal Amount { get; set; }

    [Required(ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.DateRequired))]
    [NotDefault(ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.DateRequired))]
    public DateTimeOffset DateTime { get; set; }

    /// <summary>
    /// On a settlement, the last day of activity it was meant to settle, or null for none.
    /// An expense has no period, and naming one on it is refused.
    /// </summary>
    /// <remarks>
    /// The model a patch is applied to carries the stored day, so a patch that says nothing
    /// about it keeps it, and <c>replace /coversThrough null</c> clears it.
    /// </remarks>
    public DateOnly? CoversThrough { get; set; }
};
