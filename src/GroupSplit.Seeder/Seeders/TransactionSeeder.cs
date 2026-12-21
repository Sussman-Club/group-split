using GroupSplit.Data;
using GroupSplit.API.Services;
using GroupSplit.API.Services.SplitRuleHandlers;
using GroupSplit.Data.Entities;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.Seeders.Base;
using GroupSplit.Seeder.Seeders.DTOs;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.Seeder.Seeders;

[DependsOn(typeof(CategorySeeder))]
[DependsOn(typeof(UserSeeder))]
[DependsOn(typeof(MerchantSeeder))]
// And after the invitations, because a group divides its spending between its participants
// -- its members and the people it has invited and is waiting on. Seeded the other way
// round, every balance here would be computed as though nobody had been invited.
[DependsOn(typeof(GroupGuestSeeder))]
public class TransactionSeeder(
    AppDbContext db,
    ILogger<TransactionSeeder> logger,
    IExpenseSplitter splitter,
    ISplitRuleFactory ruleFactory,
    TimeProvider clock,
    ISeedDataSource<TransactionSeedDto> source)
    : AppDbContextSeeder<Expense, TransactionSeedDto>(db, source, logger)
{
    /// <summary>
    /// The day an expense is recorded against: a history date moved up to this month, or a
    /// relative one for the few that have to sit beside a seeded bank row. Null for a history
    /// date that, once moved, has not happened yet.
    /// </summary>
    /// <remarks>
    /// Given a time of day rather than midnight either way, because a person records an
    /// expense at a moment and the ledger sorts on it.
    /// </remarks>
    protected DateTimeOffset? When(TransactionSeedDto dto) =>
        dto.DaysAgo is { } days
            ? new DateTimeOffset(
                clock.GetUtcNow().UtcDateTime.Date.AddDays(-days).Add(new TimeSpan(20, 30, 0)), TimeSpan.Zero)
            : dto.DateTime is { } seeded
                ? SeededHistory.Move(seeded, clock.GetUtcNow())
                : throw new InvalidOperationException(
                    $"Seeded expense {dto.Id} gives neither a date nor a number of days ago.");

    protected override async Task<Expense?> MapAsync(TransactionSeedDto dto, CancellationToken ct = default)
    {
        var payer = await DbContext.Set<User>().FindAsync([dto.PayerId], ct);

        if (payer is null || When(dto) is not { } when)
        {
            return null;
        }

        // No category means a personal expense, in the payer's personal group: a category
        // is what says which shared group an expense is in. It divides to a single share,
        // the payer's own.
        var category = dto.CategoryId is { } categoryId
            ? await DbContext.Set<Category>()
                .Include(c => c.Group)
                .FirstOrDefaultAsync(c => c.Id == categoryId, ct)
            : null;

        if (dto.CategoryId is not null && category is null)
        {
            return null;
        }

        var expense = new Expense
        {
            Id = dto.Id,
            Amount = dto.Amount,
            Currency = dto.Currency?.Trim().ToUpperInvariant() ?? category?.Group.Currency ?? Currencies.Default,
            Name = dto.Name,
            Description = dto.Description,
            DateTime = when,
            User = payer,
            // Seeded history reads as its payer typed it in, as migrated rows do.
            EnteredById = payer.Id,
            Source = TransactionSource.Manual,
            Group = category?.Group
                    ?? await DbContext.Set<Group>().FindAsync([payer.Id], ct)
                    ?? throw new InvalidOperationException(
                        $"Seeded expense {dto.Id} is personal, and its payer {payer.Id} has no personal group."),
            Category = category,
            // Where it was spent, for the seeded expenses that name a shop. A real one gets
            // this from the bank row it was filed from; nothing files a seeded expense, so
            // without this every list in the demo shows initials and nothing else.
            Merchant = await MerchantAsync(dto.Merchant, ct)
        };

        if (dto.Receipt is { } bill)
        {
            expense.Receipt = await SeededBill.ForExpense(bill, expense, DbContext, ruleFactory, ct);
        }

        // Through the same division the app uses, so a developer's seeded balances are
        // ones the app could actually have produced.
        await splitter.WriteSplitsAsync(expense, ct);

        return expense;
    }

    /// <summary>
    /// The seeded shop of that name, or null for an expense that names none. Looked up and
    /// never created -- <see cref="MerchantSeeder"/> owns that table.
    /// </summary>
    /// <remarks>
    /// Cached per run because the seed file names the same handful of shops across hundreds
    /// of expenses, and a query each would be hundreds of round trips for fourteen answers.
    /// </remarks>
    private async Task<Merchant?> MerchantAsync(string? name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var normalized = name.Trim().ToLowerInvariant();

        if (_merchants.TryGetValue(normalized, out var seen))
        {
            return seen;
        }

        var merchant = await DbContext.Set<Merchant>()
            .FirstOrDefaultAsync(candidate => candidate.NormalizedName == normalized, ct);

        if (merchant is null)
        {
            logger.LogInformation(
                "Seeded expense names {Merchant}, which merchants.json does not list; it will show as initials.",
                name);
        }

        _merchants[normalized] = merchant;

        return merchant;
    }

    private readonly Dictionary<string, Merchant?> _merchants = [];
}
