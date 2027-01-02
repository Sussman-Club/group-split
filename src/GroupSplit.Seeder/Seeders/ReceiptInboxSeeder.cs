using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.Seeders.Base;
using GroupSplit.Seeder.Seeders.DTOs;

namespace GroupSplit.Seeder.Seeders;

/// <summary>
/// Receipts each demo account has kept but not filed, so every inbox has something in it.
/// </summary>
/// <remarks>
/// Several of them match an expense or a bank row seeded for this week, which is what makes
/// the inbox's attach action and its suggestions visible. Anabel's Pharmacy 88 receipt is
/// there twice, as two photos of the same paper, for the duplicate warning.
/// </remarks>
[DependsOn(typeof(UserSeeder))]
public sealed class ReceiptInboxSeeder(
    AppDbContext db,
    TimeProvider clock,
    ILogger<ReceiptInboxSeeder> logger,
    ISeedDataSource<InboxReceiptSeedDto> source)
    : AppDbContextSeeder<Receipt, InboxReceiptSeedDto>(db, source, logger)
{
    protected override async Task<Receipt?> MapAsync(InboxReceiptSeedDto dto, CancellationToken ct = default)
    {
        if (await DbContext.Set<User>().FindAsync([dto.OwnerUserId], ct) is null)
        {
            return null;
        }

        var subtotal = dto.Items.Sum(item => item.Price);
        var receipt = new Receipt
        {
            Id = dto.Id,
            OwnerUserId = dto.OwnerUserId,
            Currency = Currencies.Default,
            MerchantName = dto.MerchantName,
            PurchaseDate = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime.AddDays(-dto.DaysAgo)),
            Subtotal = subtotal,
            Tax = dto.Tax,
            Charges = dto.Tip == 0m
                ? []
                : [new ReceiptCharge { Kind = ReceiptChargeKind.Tip, Basis = ReceiptChargeBasis.Items, Amount = dto.Tip }],
            Total = subtotal + dto.Tax + dto.Tip,
            IsIgnored = dto.IsIgnored
        };

        foreach (var item in dto.Items)
        {
            receipt.Items.Add(new ReceiptItem
            {
                Name = item.Name,
                NormalizedName = item.Name.Trim().ToLowerInvariant(),
                Position = receipt.Items.Count,
                UnitPrice = decimal.Round(item.Price / item.Quantity, 2),
                Quantity = item.Quantity,
                TotalPrice = item.Price
            });
        }

        return receipt;
    }
}
