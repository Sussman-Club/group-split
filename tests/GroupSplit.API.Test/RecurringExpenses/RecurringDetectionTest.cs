using GroupSplit.API.Services;
using GroupSplit.API.Services.Push;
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
/// Monthly series somebody has been typing in by hand, set up as repeating expenses by the
/// daily job without anybody asking, and undone for good by stopping them.
/// </summary>
public class RecurringDetectionTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private readonly FakeTimeProvider _clock = new(At(2026, 8, 1));

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.AddSingleton<TimeProvider>(_clock);

    [Fact]
    public async Task Three_monthly_charges_set_up_one_repeating_expense_for_the_payer()
    {
        var group = await AGroup();
        await Device(Me.Id);
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Expense(group, "Internet", 40, 11, 5);

        await DetectOn(2026, 12, 1);

        var detected = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.True(detected.Detected);
        Assert.Equal("Internet", detected.Details.Name);
        Assert.Equal(40m, detected.Details.Amount);
        Assert.Equal(Me.Id, detected.Details.PaidByUserId);
        Assert.Equal(RepeatFrequency.Monthly, detected.Details.Frequency);
        Assert.Equal(new DateOnly(2026, 12, 5), detected.NextOn);
        Assert.Equal(new DateOnly(2026, 11, 5), detected.Details.StartsOn);
        Assert.Single(await Pushes(PushNotificationKind.RecurringExpenseDetected));

        await DetectOn(2026, 12, 2);
        Assert.Single(await Recurring.InGroup(group, Ct));
    }

    [Fact]
    public async Task Two_charges_are_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 10, 5);
        await Expense(group, "Internet", 40, 11, 5);

        await DetectOn(2026, 12, 1);

        Assert.Empty(await Recurring.InGroup(group, Ct));
    }

    [Fact]
    public async Task Irregular_gaps_are_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 25);
        await Expense(group, "Internet", 40, 10, 15);
        await Expense(group, "Internet", 40, 11, 5);

        await DetectOn(2026, 12, 1);

        Assert.Empty(await Recurring.InGroup(group, Ct));
    }

    [Theory]
    [InlineData(25, true)]
    [InlineData(38, true)]
    [InlineData(24, false)]
    [InlineData(39, false)]
    public async Task Gaps_from_25_to_38_days_count_as_a_month(int gap, bool detected)
    {
        var group = await AGroup();
        var last = new DateOnly(2026, 11, 20);
        foreach (var day in new[] { last.AddDays(-2 * gap), last.AddDays(-gap), last })
        {
            await Expense(group, "Insurance", 31, day.Month, day.Day);
        }

        await DetectOn(2026, 12, 1);

        Assert.Equal(detected ? 1 : 0, (await Recurring.InGroup(group, Ct)).Count);
    }

    [Fact]
    public async Task A_price_rise_before_the_last_three_does_not_stop_it()
    {
        var group = await AGroup();
        await Expense(group, "Spotify", 17.18m, 7, 28);
        await Expense(group, "Spotify", 17.18m, 8, 28);
        await Expense(group, "Spotify", 24.68m, 9, 28);
        await Expense(group, "Spotify", 24.68m, 10, 28);
        await Expense(group, "Spotify", 24.68m, 11, 28);

        await DetectOn(2026, 12, 1);

        var detected = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal(24.68m, detected.Details.Amount);
    }

    [Fact]
    public async Task Amounts_more_than_a_quarter_apart_in_the_last_three_are_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Spotify", 17.18m, 9, 28);
        await Expense(group, "Spotify", 17.18m, 10, 28);
        await Expense(group, "Spotify", 24.68m, 11, 28);

        await DetectOn(2026, 12, 1);

        Assert.Empty(await Recurring.InGroup(group, Ct));
    }

    [Fact]
    public async Task A_series_under_a_dollar_is_not_worth_setting_up()
    {
        var group = await AGroup();
        await Expense(group, "Storage", 0.10m, 9, 5);
        await Expense(group, "Storage", 0.10m, 10, 5);
        await Expense(group, "Storage", 0.10m, 11, 5);

        await DetectOn(2026, 12, 1);

        Assert.Empty(await Recurring.InGroup(group, Ct));
    }

    [Fact]
    public async Task Expenses_a_repeating_expense_created_are_not_evidence()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5, TransactionSource.Schedule);
        await Expense(group, "Internet", 40, 10, 5, TransactionSource.Schedule);
        await Expense(group, "Internet", 40, 11, 5, TransactionSource.Schedule);

        await DetectOn(2026, 12, 1);

        Assert.Empty(await Recurring.InGroup(group, Ct));
    }

    [Fact]
    public async Task A_repeating_expense_already_covering_it_prevents_it()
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
        await Expense(group, "Internet", 40, 11, 5);

        await DetectOn(2026, 12, 1);

        Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.False((await Recurring.InGroup(group, Ct)).Single().Detected);
    }

    [Fact]
    public async Task Undoing_it_stops_it_and_it_is_not_detected_again()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Expense(group, "Internet", 40, 11, 5);
        await DetectOn(2026, 12, 1);
        var detected = Assert.Single(await Recurring.InGroup(group, Ct));

        await Recurring.Stop(detected.Id, Ct);
        await Expense(group, "Internet", 40, 12, 5);
        await DetectOn(2026, 12, 6);

        Assert.Empty(await Recurring.InGroup(group, Ct));
        Assert.Single(await DbContext.Set<RecurringExpense>().AsNoTracking().ToListAsync(Ct));
    }

    // ---- names that drift ------------------------------------------------------------------

    [Fact]
    public async Task Rent_under_two_merchant_names_is_found_by_its_category_and_amount()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Bank, housing);
        await Expense(group, "Venterra Realty Management", 1500, 10, 1, TransactionSource.Bank, housing);
        await Expense(group, "Venterra Realty", 1505, 11, 1, TransactionSource.Bank, housing);

        await DetectOn(2026, 12, 1);

        var detected = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal("Venterra Realty", detected.Details.Name);
        Assert.True((await DbContext.Set<RecurringExpense>().AsNoTracking().SingleAsync(Ct)).NameDrifts);
    }

    [Fact]
    public async Task Charges_in_different_categories_are_not_one_series()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        var insurance = await CreateEvenCategory(group, "Insurance");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Bank, housing);
        await Expense(group, "Venterra Realty Management", 1500, 10, 1, TransactionSource.Bank, housing);
        await Expense(group, "Agi", 1505, 11, 1, TransactionSource.Bank, insurance);

        await DetectOn(2026, 12, 1);

        Assert.Empty(await Recurring.InGroup(group, Ct));
    }

    [Fact]
    public async Task Names_that_drift_are_only_followed_on_bank_charges()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Manual, housing);
        await Expense(group, "Venterra Realty Management", 1500, 10, 1, TransactionSource.Manual, housing);
        await Expense(group, "Venterra Realty", 1505, 11, 1, TransactionSource.Manual, housing);

        await DetectOn(2026, 12, 1);

        Assert.Empty(await Recurring.InGroup(group, Ct));
    }

    // ---- setup -----------------------------------------------------------------------

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int year, int month, int day) => new(year, month, day, 13, 0, 0, TimeSpan.Zero);

    private IRecurringExpenseService Recurring => GetService<IRecurringExpenseService>();

    private Data.Entities.User Me => GetService<ICurrentUser>().User;

    private async Task<Guid> AGroup()
    {
        var group = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Flat" }, Ct);
        await JoinGroup(group.Id, await CreateNewUser());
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

    private async Task DetectOn(int year, int month, int day)
    {
        _clock.SetUtcNow(At(year, month, day));
        using var scope = ServiceProvider.CreateScope();
        await ActivatorUtilities.CreateInstance<DetectRecurringExpensesHandler>(scope.ServiceProvider)
            .HandleAsync(new DetectRecurringExpenses(), Ct);
    }

    private async Task Device(Guid owner)
    {
        DbContext.Add(new PushDevice
        {
            UserId = owner,
            Token = "token",
            ExpensesEnabled = true,
            UpdatedAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)
        });
        await DbContext.SaveChangesAsync(Ct);
    }

    private async Task<List<SendPushNotification>> Pushes(PushNotificationKind kind)
    {
        await using var scope = ServiceProvider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<BackgroundJob>().AsNoTracking()
                .Where(job => job.Type == SendPushNotification.Name)
                .ToListAsync(Ct))
            .Select(job => System.Text.Json.JsonSerializer.Deserialize<SendPushNotification>(job.Payload)!)
            .Where(job => job.Kind == kind)
            .ToList();
    }
}
