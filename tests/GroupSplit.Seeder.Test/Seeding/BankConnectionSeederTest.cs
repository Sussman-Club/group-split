using System.Runtime.CompilerServices;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.Seeders;
using GroupSplit.Seeder.Seeders.DTOs;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GroupSplit.Seeder.Test.Seeding;

public class BankConnectionSeederTest
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The history behind this week's inbox: a row filed as an expense reads its day and
    /// amount from that expense, which has moved to the month of the run, and leaves the
    /// expense looking as if it had been filed from the inbox.
    /// </summary>
    [Fact]
    public async Task A_filed_row_takes_its_expense_and_marks_it_as_from_the_bank()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var owner = new User { FirstName = "Loraine" };
        db.Add(owner);
        var groceries = new Expense
        {
            UserId = owner.Id,
            EnteredById = owner.Id,
            Source = TransactionSource.Manual,
            Amount = 64.20m,
            DateTime = new DateTimeOffset(2026, 10, 4, 18, 30, 0, TimeSpan.Zero),
            Name = "Groceries"
        };
        db.Add(groceries);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var filed = Guid.NewGuid();
        var ignored = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        var seeder = new BankConnectionSeeder(db, new FixedClock(Now), NullLogger<BankConnectionSeeder>.Instance,
            new FakeSource([
                new BankConnectionSeedDto
                {
                    Id = Guid.NewGuid(),
                    UserId = owner.Id,
                    InstitutionName = "Houndstooth Bank",
                    Accounts =
                    [
                        new LinkedAccountSeedDto
                        {
                            Id = Guid.NewGuid(),
                            Name = "Checking",
                            Type = "depository",
                            Transactions =
                            [
                                new BankTransactionSeedDto { Id = filed, ExpenseId = groceries.Id, Description = "WHOLE FOODS MKT 10372" },
                                // An expense that was not seeded, because it would have landed after today.
                                new BankTransactionSeedDto { Id = Guid.NewGuid(), ExpenseId = Guid.NewGuid(), Description = "NOT YET" },
                                new BankTransactionSeedDto
                                {
                                    Id = ignored, DaysAgo = 24, Amount = 500m, Description = "ONLINE TRANSFER TO SAVINGS",
                                    IsIgnored = true
                                },
                                new BankTransactionSeedDto { Id = waiting, DaysAgo = 1, Amount = 9.35m, Description = "PHARMACY 88" }
                            ]
                        }
                    ]
                }
            ]));

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var rows = await db.Set<BankTransaction>().ToDictionaryAsync(row => row.Id, TestContext.Current.CancellationToken);
        Assert.Equal(3, rows.Count);

        Assert.Equal(BankTransactionStatus.Filed, rows[filed].Status);
        Assert.Equal(new DateOnly(2026, 10, 4), rows[filed].Date);
        Assert.Equal(64.20m, rows[filed].Amount);
        Assert.Equal(BankTransactionStatus.Ignored, rows[ignored].Status);
        Assert.Equal(BankTransactionStatus.New, rows[waiting].Status);
        Assert.Equal(new DateOnly(2026, 12, 16), rows[waiting].Date);

        var expense = await db.Set<Expense>().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(filed, expense.BankTransactionId);
        Assert.Equal(TransactionSource.Bank, expense.Source);

        var connection = await db.Set<BankConnection>().SingleAsync(TestContext.Current.CancellationToken);
        Assert.True(connection.LinkedAt < new DateTimeOffset(2026, 10, 4, 0, 0, 0, TimeSpan.Zero));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeSource(IReadOnlyList<BankConnectionSeedDto> items) : ISeedDataSource<BankConnectionSeedDto>
    {
        public async IAsyncEnumerable<BankConnectionSeedDto> ReadAsync(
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
