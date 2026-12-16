namespace GroupSplit.Shared;

/// <summary>
/// Receipt lines whose name matches a search, from the itemized receipts on expenses the
/// caller can open and from the caller's own receipt inbox, newest first. The totals cover
/// every match, not only the page, so "how often" and "how much altogether" need no paging.
/// </summary>
public sealed record ReceiptLineSearchResponse(
    IReadOnlyList<ReceiptLineMatch> Items, int Page, int PageSize, int TotalCount,
    IReadOnlyList<ReceiptLineTotal> Totals);

/// <param name="ExpenseId">The expense the receipt belongs to; null for one still in the inbox.</param>
/// <param name="Date">The expense's date, or the inbox receipt's purchase date.</param>
public sealed record ReceiptLineMatch(
    Guid ReceiptId, Guid? ExpenseId, string? ExpenseName, Guid? GroupId, string? GroupName,
    DateTimeOffset? Date, string? MerchantName, string Name, decimal Quantity, decimal UnitPrice,
    decimal TotalPrice, string Currency);

/// <summary>The matches in one currency: how many lines, how many units and what they came to.</summary>
public sealed record ReceiptLineTotal(string Currency, int Count, decimal Quantity, decimal Total);
