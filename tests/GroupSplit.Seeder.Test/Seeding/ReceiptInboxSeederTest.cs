using System.Runtime.CompilerServices;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.Seeders;
using GroupSplit.Seeder.Seeders.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GroupSplit.Seeder.Test.Seeding;

public class ReceiptInboxSeederTest
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Seeds_each_receipt_once_for_its_owner_dated_back_from_the_run()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var owner = new User { FirstName = "Anabel" };
        db.Add(owner);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var seeder = new ReceiptInboxSeeder(db, new FixedClock(Now), NullLogger<ReceiptInboxSeeder>.Instance,
            new FakeSource([
                new InboxReceiptSeedDto
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner.Id,
                    MerchantName = "Lidl",
                    DaysAgo = 1,
                    Tax = 0.50m,
                    Items =
                    [
                        new ReceiptItemSeedDto { Name = "Bread", Price = 1.89m },
                        new ReceiptItemSeedDto { Name = "Coffee beans", Price = 13.98m, Quantity = 2 }
                    ]
                },
                new InboxReceiptSeedDto
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner.Id,
                    MerchantName = "Cafe Central",
                    DaysAgo = 6,
                    Tax = 1.15m,
                    Tip = 3.28m,
                    IsIgnored = true,
                    Items = [new ReceiptItemSeedDto { Name = "Lunch menu", Price = 16.40m }]
                },
                // An owner who was never seeded has nobody to keep it for.
                new InboxReceiptSeedDto
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = Guid.NewGuid(),
                    MerchantName = "Nobody's",
                    DaysAgo = 1,
                    Items = [new ReceiptItemSeedDto { Name = "Thing", Price = 1m }]
                }
            ]));

        await seeder.SeedAsync(TestContext.Current.CancellationToken);
        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var receipts = await db.Set<Receipt>().Include(r => r.Items)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, receipts.Count);
        Assert.All(receipts, receipt => Assert.Equal(owner.Id, receipt.OwnerUserId));
        Assert.All(receipts, receipt => Assert.Null(receipt.ExpenseId));

        var shop = receipts.Single(receipt => receipt.MerchantName == "Lidl");
        Assert.False(shop.IsIgnored);
        Assert.Equal(new DateOnly(2026, 12, 16), shop.PurchaseDate);
        Assert.Equal(15.87m, shop.Subtotal);
        Assert.Equal(16.37m, shop.Total);
        var beans = shop.Items.Single(item => item.Name == "Coffee beans");
        Assert.Equal(1, beans.Position);
        Assert.Equal(6.99m, beans.UnitPrice);

        // A meal's receipt totals what the card was charged: tax and the tip on top.
        var lunch = receipts.Single(receipt => receipt.MerchantName == "Cafe Central");
        Assert.True(lunch.IsIgnored);
        Assert.Equal(3.28m, Assert.Single(lunch.Charges).Amount);
        Assert.Equal(20.83m, lunch.Total);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeSource(IReadOnlyList<InboxReceiptSeedDto> items) : ISeedDataSource<InboxReceiptSeedDto>
    {
        public async IAsyncEnumerable<InboxReceiptSeedDto> ReadAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var item in items)
            {
                yield return item;
            }

            await Task.CompletedTask;
        }
    }
}
