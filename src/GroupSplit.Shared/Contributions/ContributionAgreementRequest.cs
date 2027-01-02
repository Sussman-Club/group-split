using System.ComponentModel.DataAnnotations;
using GroupSplit.Shared.CustomValidationAttributes;

namespace GroupSplit.Shared;

/// <summary>
/// A member's fixed monthly contribution toward some of a group's spending (#524).
/// </summary>
/// <remarks>
/// Each month the expenses in <see cref="CategoryIds"/>, in <see cref="Currency"/>, paid by
/// and shared only among <see cref="ParticipantIds"/>, are covered by the contributor first,
/// up to <see cref="Amount"/>. What is left is shared the way those expenses say. A month
/// with less spending than the amount asks the contributor for what was spent.
/// </remarks>
public record ContributionAgreementRequest
{
    public Guid GroupId { get; set; }

    /// <summary>Who puts the money in. Counted among the participants whether listed or not.</summary>
    public Guid ContributorId { get; set; }

    /// <summary>How much a month.</summary>
    [GreaterThan(0, ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.AmountPositive))]
    [MaxDecimalPlaces(2, ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.AmountPrecision))]
    public decimal Amount { get; set; }

    /// <summary>The currency of the amount and of the expenses it covers, or null for the default.</summary>
    [RegularExpression("^[A-Za-z]{3}$", ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.CurrencyCode))]
    public string? Currency { get; set; }

    /// <summary>The first month it covers, as the first of that month.</summary>
    public DateOnly StartMonth { get; set; }

    /// <summary>The last month it covers, as the first of that month, or null to keep going.</summary>
    public DateOnly? EndMonth { get; set; }

    /// <summary>The categories whose expenses count toward it. At least one, all of the group's.</summary>
    public IReadOnlyList<Guid> CategoryIds { get; set; } = [];

    /// <summary>Who shares the spending it covers. At least one besides the contributor.</summary>
    public IReadOnlyList<Guid> ParticipantIds { get; set; } = [];
}
