using System.ComponentModel.DataAnnotations;

namespace GroupSplit.Shared;

/// <summary>
/// An expense typed by hand, as far as it has been typed: what the filing classifier is
/// asked about to suggest where it goes, the way a receipt is.
/// </summary>
public sealed record SuggestExpenseFilingRequest
{
    /// <summary>What was it, as the person wrote it.</summary>
    [Required, StringLength(TransactionNames.MaxLength)]
    public string Name { get; init; } = null!;

    /// <summary>The note, when there is one.</summary>
    [StringLength(256)]
    public string? Description { get; init; }

    public decimal Amount { get; init; }

    [Required, StringLength(3, MinimumLength = 3)]
    public string Currency { get; init; } = "USD";

    /// <summary>The group already chosen; the suggestion is then only a category or rule of it.</summary>
    public Guid? GroupId { get; init; }
}
