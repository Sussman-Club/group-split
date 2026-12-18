namespace GroupSplit.Seeder.Seeders.DTOs;

/// <summary>
/// A receipt somebody has kept but not yet filed as an expense: one row of their inbox.
/// </summary>
public class InboxReceiptSeedDto
{
    public required Guid Id { get; init; }

    public required Guid OwnerUserId { get; init; }

    public required string MerchantName { get; init; }

    /// <summary>
    /// Days before the run it was bought. Relative, like the bank rows, so a receipt that
    /// matches one of this week's expenses still matches it whenever somebody seeds.
    /// </summary>
    public required int DaysAgo { get; init; }

    public decimal Tax { get; init; }

    /// <summary>What was left on top of the bill, on the receipt of a meal or a delivery.</summary>
    public decimal Tip { get; init; }

    /// <summary>Set aside by its owner, so it shows under the ignored receipts instead.</summary>
    public bool IsIgnored { get; init; }

    public required IReadOnlyList<ReceiptItemSeedDto> Items { get; init; }

    /// <summary>
    /// A photo of it, by file name under <c>SeedData/receipt-photos</c>, or null.
    /// </summary>
    public string? Photo { get; init; }
}
