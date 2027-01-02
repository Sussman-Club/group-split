namespace GroupSplit.Shared;

/// <summary>The filters shared by one group's spending total and its category breakdown.</summary>
public record GroupSpendingFilter(
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    Guid? PaidBy = null,
    Guid? CategoryId = null,
    bool? Uncategorized = null,
    string? Search = null,
    string? Category = null,
    Guid? MerchantId = null,
    decimal? MinAmount = null,
    decimal? MaxAmount = null,
    Guid? TagId = null)
{
    public TransactionFilter ToTransactionFilter() => new(From, To, PaidByUserId: PaidBy, Category: Category, Search: Search,
        MerchantId: MerchantId, MinAmount: MinAmount, MaxAmount: MaxAmount, TagId: TagId);
}
