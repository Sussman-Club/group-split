using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.Seeders.Base;
using GroupSplit.Seeder.Seeders.DTOs;
using GroupSplit.Shared;

namespace GroupSplit.Seeder.Seeders;

/// <summary>
/// Seeds a linked bank per demo account: three months of rows already filed as expenses or
/// set aside, and this week's waiting in the inbox.
/// </summary>
/// <remarks>
/// Without this the inbox is empty for everyone who has not linked a real bank, which means
/// nobody can see the feature -- or review it -- without a Plaid account of their own.
/// <para>
/// Nothing here can be synced, on purpose. The provider is <see cref="Provider"/> and no
/// connector answers for it, so the nightly sweep passes over these and the stored token is
/// never read. It is a placeholder rather than a token, because a real one does not belong
/// in a file in the repository.
/// </para>
/// </remarks>
[DependsOn(typeof(UserSeeder))]
[DependsOn(typeof(MerchantSeeder))]
[DependsOn(typeof(TransactionSeeder))]
public class BankConnectionSeeder(
    AppDbContext db,
    TimeProvider clock,
    ILogger<BankConnectionSeeder> logger,
    ISeedDataSource<BankConnectionSeedDto> source)
    : AppDbContextSeeder<BankConnection, BankConnectionSeedDto>(db, source, logger)
{
    /// <summary>
    /// Not <c>plaid</c>: no connector answers for this, which is what keeps every sync away
    /// from data that has no bank behind it.
    /// </summary>
    private const string Provider = "seed";

    /// <summary>
    /// The merchants this run has already looked up, by the key the unique index is on. The
    /// seed file names the same shops across several demo accounts and several rows each.
    /// </summary>
    private readonly Dictionary<string, Merchant?> _merchants = [];

    protected override async Task<BankConnection?> MapAsync(BankConnectionSeedDto dto, CancellationToken ct = default)
    {
        var user = await DbContext.Set<User>().FindAsync([dto.UserId], ct);

        if (user is null)
        {
            return null;
        }

        var now = clock.GetUtcNow();

        var connection = new BankConnection
        {
            Id = dto.Id,
            User = user,
            Provider = Provider,
            ProviderItemId = $"seed-{dto.Id:N}",
            InstitutionName = dto.InstitutionName,
            // Never read: nothing syncs a seeded connection. A real token in a repository
            // would be a real problem, and a fake one that looked real would invite someone
            // to try.
            AccessTokenCiphertext = "seeded-connection-has-no-token",
            // Moved back below once the rows show how far back they go.
            LinkedAt = now.AddDays(-30),
            LastSyncedAt = now.AddHours(-1)
        };
        var earliest = DateOnly.FromDateTime(now.UtcDateTime);

        foreach (var accountDto in dto.Accounts)
        {
            var account = new LinkedAccount
            {
                Id = accountDto.Id,
                ProviderAccountId = $"seed-{accountDto.Id:N}",
                Name = accountDto.Name,
                Mask = accountDto.Mask,
                Type = accountDto.Type,
                Subtype = accountDto.Subtype
            };

            foreach (var rowDto in accountDto.Transactions)
            {
                Expense? expense = null;

                if (rowDto.ExpenseId is { } expenseId
                    && (expense = await DbContext.Set<Expense>().FindAsync([expenseId], ct)) is null)
                {
                    continue;
                }

                // Relative to the run, so a database seeded months ago still reads as
                // something that arrived this week -- or, for a filed row, its expense's day.
                var date = expense is null
                    ? DateOnly.FromDateTime(now.UtcDateTime.AddDays(-rowDto.DaysAgo))
                    : DateOnly.FromDateTime(expense.DateTime.UtcDateTime);
                earliest = date < earliest ? date : earliest;

                var row = new BankTransaction
                {
                    Id = rowDto.Id,
                    ProviderTransactionId = $"seed-{rowDto.Id:N}",
                    Date = date,
                    Amount = expense?.Amount ?? rowDto.Amount,
                    Description = rowDto.Description,
                    MerchantName = rowDto.MerchantName,
                    ProviderCategory = rowDto.ProviderCategory,
                    ProviderCategoryDetailed = rowDto.ProviderCategoryDetailed,
                    AuthorizedDate = rowDto.AuthorizedDaysAgo is { } spent
                        ? DateOnly.FromDateTime(now.UtcDateTime.AddDays(-spent))
                        : null,
                    PaymentChannel = rowDto.PaymentChannel,
                    City = rowDto.City,
                    Merchant = Merchant(rowDto),
                    Pending = rowDto.Pending,
                    RawJson = "{}",
                    Status = expense is not null ? BankTransactionStatus.Filed
                        : rowDto.IsIgnored ? BankTransactionStatus.Ignored
                        : BankTransactionStatus.New,
                    // The sync after the day it posted, not this run's.
                    ImportedAt = Min(new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(1),
                        now.AddHours(-1))
                };

                if (expense is not null)
                {
                    // What filing it from the inbox would have left behind.
                    expense.BankTransaction = row;
                    expense.Source = TransactionSource.Bank;
                    expense.Merchant ??= row.Merchant;
                }

                account.Transactions.Add(row);
            }

            connection.Accounts.Add(account);
        }

        // Linked before the first row it sent, and no later than a month ago.
        connection.LinkedAt = Min(new DateTimeOffset(earliest.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-2),
            now.AddDays(-30));

        return connection;
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>
    /// The seeded shop this row names, or null for one <c>merchants.json</c> does not list.
    /// Looked up and never created: <see cref="MerchantSeeder"/> owns that table, because
    /// this seeder and the expenses' one run at the same time and both point at it.
    /// </summary>
    private Merchant? Merchant(BankTransactionSeedDto row)
    {
        if (string.IsNullOrWhiteSpace(row.MerchantName))
        {
            return null;
        }

        var normalized = row.MerchantName.Trim().ToLowerInvariant();

        if (_merchants.TryGetValue(normalized, out var seen))
        {
            return seen;
        }

        var merchant = DbContext.Set<Merchant>()
            .FirstOrDefault(candidate => candidate.NormalizedName == normalized);

        if (merchant is null)
        {
            logger.LogInformation(
                "Seeded bank row names {Merchant}, which merchants.json does not list; it will show as initials.",
                row.MerchantName);
        }

        _merchants[normalized] = merchant;

        return merchant;
    }
}
