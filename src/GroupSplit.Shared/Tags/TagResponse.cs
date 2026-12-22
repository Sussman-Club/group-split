using System.ComponentModel.DataAnnotations;

namespace GroupSplit.Shared;

/// <summary>A tag as an expense carries it: enough to show it and to filter by it.</summary>
public record TagResponse(Guid Id, string Name);

/// <summary>
/// One of a group's tags, as the place that manages them lists it (#565).
/// </summary>
/// <param name="ExpenseCount">How many expenses carry it, so deleting it says what it takes off.</param>
public record GroupTagResponse(Guid Id, Guid GroupId, string Name, int ExpenseCount);

public record CreateTagRequest
{
    public Guid GroupId { get; init; }

    [Required(ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.NameRequiredShort))]
    [StringLength(64, ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.NameLength64))]
    public string Name { get; init; } = null!;
}

public record UpdateTagRequest
{
    [Required(ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.NameRequiredShort))]
    [StringLength(64, ErrorMessageResourceType = typeof(GroupSplit.Shared.Localization.ValidationMessages), ErrorMessageResourceName = nameof(GroupSplit.Shared.Localization.ValidationMessages.NameLength64))]
    public string Name { get; set; } = null!;
}
