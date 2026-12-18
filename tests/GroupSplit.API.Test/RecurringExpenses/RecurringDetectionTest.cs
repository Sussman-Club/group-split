using GroupSplit.API.Services;
using GroupSplit.API.Services.Banking;
using GroupSplit.API.Services.RecurringExpenses;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace GroupSplit.API.Test.RecurringExpenses;

/// <summary>
/// Monthly series somebody has been paying, recognized when the next charge arrives from
/// the bank so filing it can offer to repeat it. Nothing is set up without being asked.
/// </summary>
public class RecurringDetectionTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private readonly FakeTimeProvider _clock = new(At(2026, 8, 1));

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.AddSingleton<TimeProvider>(_clock);

    [Fact]
    public async Task A_row_after_two_monthly_charges_is_offered_as_a_monthly_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);

        var hint = await HintFor("Internet", 40, 11, 5);

        Assert.Equal(new RecurringSeriesHint(group, RepeatFrequency.Monthly, 3), hint);
        Assert.Empty(await DbContext.Set<RecurringExpense>().AsNoTracking().ToListAsync(Ct));
    }

    [Fact]
    public async Task A_row_after_one_charge_is_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 10, 5);

        Assert.Null(await HintFor("Internet", 40, 11, 5));
    }

    [Fact]
    public async Task Irregular_gaps_are_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 25);
        await Expense(group, "Internet", 40, 10, 15);

        Assert.Null(await HintFor("Internet", 40, 11, 5));
    }

    [Theory]
    [InlineData(25, true)]
    [InlineData(38, true)]
    [InlineData(24, false)]
    [InlineData(39, false)]
    public async Task Gaps_from_25_to_38_days_count_as_a_month(int gap, bool recognized)
    {
        var group = await AGroup();
        var last = new DateOnly(2026, 11, 20);
        foreach (var day in new[] { last.AddDays(-2 * gap), last.AddDays(-gap) })
        {
            await Expense(group, "Insurance", 31, day.Month, day.Day);
        }

        Assert.Equal(recognized, await HintFor("Insurance", 31, last.Month, last.Day) is not null);
    }

    [Fact]
    public async Task A_price_rise_before_the_last_three_does_not_stop_it()
    {
        var group = await AGroup();
        await Expense(group, "Spotify", 17.18m, 7, 28);
        await Expense(group, "Spotify", 17.18m, 8, 28);
        await Expense(group, "Spotify", 24.68m, 9, 28);
        await Expense(group, "Spotify", 24.68m, 10, 28);

        Assert.Equal(5, (await HintFor("Spotify", 24.68m, 11, 28))?.Count);
    }

    [Fact]
    public async Task Amounts_more_than_a_quarter_apart_in_the_last_three_are_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Spotify", 17.18m, 9, 28);
        await Expense(group, "Spotify", 17.18m, 10, 28);

        Assert.Null(await HintFor("Spotify", 24.68m, 11, 28));
    }

    [Fact]
    public async Task A_series_under_a_dollar_is_not_worth_offering()
    {
        var group = await AGroup();
        await Expense(group, "Storage", 0.10m, 9, 5);
        await Expense(group, "Storage", 0.10m, 10, 5);

        Assert.Null(await HintFor("Storage", 0.10m, 11, 5));
    }

    [Fact]
    public async Task Expenses_a_repeating_expense_created_are_not_evidence()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5, TransactionSource.Schedule);
        await Expense(group, "Internet", 40, 10, 5, TransactionSource.Schedule);

        Assert.Null(await HintFor("Internet", 40, 11, 5));
    }

    [Fact]
    public async Task A_running_repeating_expense_for_the_series_means_no_hint()
    {
        var group = await AGroup();
        await Recurring.Create(new RecurringExpenseRequest
        {
            GroupId = group,
            Name = "internet",
            Amount = 40,
            StartsOn = new DateOnly(2026, 12, 5)
        }, Ct);
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);

        Assert.Null(await HintFor("Internet", 40, 11, 5));
    }

    [Fact]
    public async Task After_a_stop_only_the_expenses_entered_since_count()
    {
        var group = await AGroup();
        await Expense(group, "Rent", 900, 6, 5);
        await Expense(group, "Rent", 900, 7, 5);
        await Expense(group, "Rent", 900, 8, 5);
        _clock.SetUtcNow(At(2026, 8, 10));
        var old = await Recurring.Create(new RecurringExpenseRequest
        {
            GroupId = group,
            Name = "Rent",
            Amount = 900,
            StartsOn = new DateOnly(2026, 9, 5)
        }, Ct);
        await Recurring.Stop(old.Id, Ct);

        await Expense(group, "Rent", 1100, 9, 5);
        Assert.Null(await HintFor("Rent", 1100, 10, 5, "oct"));

        await Expense(group, "Rent", 1100, 10, 5);
        Assert.Equal(3, (await HintFor("Rent", 1100, 11, 5, "nov"))?.Count);
    }

    [Fact]
    public async Task Filing_the_row_with_repeat_sets_it_up_from_the_next_month()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        var row = await Row("Internet", 40, 11, 5);

        var expense = await Inbox.File(row.Id, new FileBankTransactionRequest
        {
            GroupId = group,
            Repeat = new RepeatExpenseRequest(RepeatFrequency.Monthly, null)
        }, Ct);

        var set = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal(new DateOnly(2026, 12, 5), set.NextOn);
        Assert.Equal("Internet", set.Details.Name);
        Assert.Equal(row.Id, (await DbContext.Set<Expense>().AsNoTracking().SingleAsync(e => e.Id == expense.Id, Ct))
            .BankTransactionId);
        Assert.Null(await Inbox.Repeats(row.Id, Ct));
    }

    // ---- names that drift ------------------------------------------------------------------

    [Fact]
    public async Task Rent_under_two_merchant_names_is_found_by_its_category_and_amount()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Bank, housing);
        await Expense(group, "Venterra Realty Management", 1500, 10, 1, TransactionSource.Bank, housing);
        var row = await Row("Venterra Realty", 1505, 11, 1);

        Assert.Equal(new RecurringSeriesHint(group, RepeatFrequency.Monthly, 3), await Inbox.Repeats(row.Id, Ct));

        await Inbox.File(row.Id, new FileBankTransactionRequest
        {
            GroupId = group,
            CategoryId = housing,
            Repeat = new RepeatExpenseRequest(RepeatFrequency.Monthly, null)
        }, Ct);

        Assert.True((await DbContext.Set<RecurringExpense>().AsNoTracking().SingleAsync(Ct)).NameDrifts);
    }

    [Fact]
    public async Task Charges_in_different_categories_are_not_one_series()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        var insurance = await CreateEvenCategory(group, "Insurance");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Bank, housing);
        await Expense(group, "Agi", 1505, 10, 1, TransactionSource.Bank, insurance);

        Assert.Null(await HintFor("Venterra Realty", 1500, 11, 1));
    }

    [Fact]
    public async Task Names_that_drift_are_only_followed_on_bank_charges()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Manual, housing);
        await Expense(group, "Venterra Realty Management", 1500, 10, 1, TransactionSource.Manual, housing);

        Assert.Null(await HintFor("Venterra Realty", 1505, 11, 1));
    }

    // ---- setup -----------------------------------------------------------------------

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int year, int month, int day) => new(year, month, day, 13, 0, 0, TimeSpan.Zero);

    private IRecurringExpenseService Recurring => GetService<IRecurringExpenseService>();

    private IInboxService Inbox => GetService<IInboxService>();

    private Data.Entities.User Me => GetService<ICurrentUser>().User;

    private async Task<Guid> AGroup()
    {
        var group = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Flat" }, Ct);
        await JoinGroup(group.Id, await CreateNewUser());

        var connection = new BankConnection
        {
            UserId = Me.Id,
            Provider = "fake",
            ProviderItemId = $"item-{Guid.NewGuid():N}",
            InstitutionName = "Fake Bank",
            AccessTokenCiphertext = "token",
            LinkedAt = At(2026, 1, 1)
        };
        connection.Accounts.Add(new LinkedAccount { ProviderAccountId = "acc-1", Name = "Everyday", Type = "depository" });
        DbContext.Add(connection);
        await DbContext.SaveChangesAsync(Ct);

        return group.Id;
    }

    private async Task<Expense> Expense(Guid group, string name, decimal amount, int month, int day,
        TransactionSource source = TransactionSource.Manual, Guid? category = null) =>
        await GetService<ITransactionService>().Create(new CreateTransactionRequest
        {
            GroupId = group,
            Name = name,
            Amount = amount,
            CategoryId = category,
            DateTime = At(2026, month, day)
        }, source, Ct);

    /// <summary>A waiting row of the caller's bank, on a day the clock is moved to.</summary>
    private async Task<BankTransaction> Row(string merchant, decimal amount, int month, int day, string id = "t1")
    {
        _clock.SetUtcNow(At(2026, month, day));
        await using var scope = ServiceProvider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = await context.Set<LinkedAccount>().FirstAsync(a => a.Connection.UserId == Me.Id, Ct);
        var row = new BankTransaction
        {
            LinkedAccountId = account.Id,
            ProviderTransactionId = id,
            Date = new DateOnly(2026, month, day),
            Amount = amount,
            Description = merchant.ToUpperInvariant(),
            MerchantName = merchant,
            RawJson = "{}",
            ImportedAt = _clock.GetUtcNow()
        };
        context.Add(row);
        await context.SaveChangesAsync(Ct);
        return row;
    }

    private async Task<RecurringSeriesHint?> HintFor(string merchant, decimal amount, int month, int day, string id = "t1") =>
        await Inbox.Repeats((await Row(merchant, amount, month, day, id)).Id, Ct);
}
