using System.ComponentModel.DataAnnotations;

namespace GroupSplit.Shared;

public sealed record ReceiptInboxSuggestionsRequest
{
    public const int MaxRows = 50;
    [Required, Length(1, MaxRows)] public IReadOnlyList<Guid> ReceiptIds { get; init; } = [];
}

public sealed record ReceiptInboxSuggestion(Guid ReceiptId, FilingDestinationSuggestion Destination);

/// <summary>Up to <see cref="MaxRows"/> inbox receipts whose possible expenses to find in one request.</summary>
public sealed record ReceiptInboxMatchesRequest
{
    public const int MaxRows = 50;
    [Required, Length(1, MaxRows)] public IReadOnlyList<Guid> ReceiptIds { get; init; } = [];
}

/// <summary>The expenses that could be one inbox receipt, best first.</summary>
public sealed record ReceiptInboxMatches(Guid ReceiptId, IReadOnlyList<ReceiptExpenseCandidate> Candidates);
