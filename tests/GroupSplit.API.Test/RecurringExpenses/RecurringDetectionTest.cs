using GroupSplit.API.Services;
using GroupSplit.API.Services.Banking;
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
/// Monthly series somebody has been paying, found when the next charge arrives from the bank.
/// When the ones before it were filed alike, that charge is filed on its own and the series
/// becomes a repeating expense that takes its expenses from the bank.
/// </summary>
public class RecurringDetectionTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private readonly FakeTimeProvider _clock = new(At(2026, 8, 1));

    private Guid _connection;
    private Data.Entities.User _friend = null!;

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.AddSingleton<TimeProvider>(_clock);

    // ---- recognizing a series ------------------------------------------------------------

    [Fact]
    public async Task A_row_after_two_monthly_charges_is_the_third_of_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);

        var seen = await SeenFor("Internet", 40, 11, 5);

        Assert.Equal(group, seen?.GroupId);
        Assert.Equal(3, seen?.Count);
    }

    [Fact]
    public async Task A_row_after_one_charge_is_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 10, 5);

        Assert.Null(await SeenFor("Internet", 40, 11, 5));
    }

    [Fact]
    public async Task Irregular_gaps_are_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 25);
        await Expense(group, "Internet", 40, 10, 15);

        Assert.Null(await SeenFor("Internet", 40, 11, 5));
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

        Assert.Equal(recognized, await SeenFor("Insurance", 31, last.Month, last.Day) is not null);
    }

    [Fact]
    public async Task A_price_rise_before_the_last_three_does_not_stop_it()
    {
        var group = await AGroup();
        await Expense(group, "Spotify", 17.18m, 7, 28);
        await Expense(group, "Spotify", 17.18m, 8, 28);
        await Expense(group, "Spotify", 24.68m, 9, 28);
        await Expense(group, "Spotify", 24.68m, 10, 28);

        Assert.Equal(5, (await SeenFor("Spotify", 24.68m, 11, 28))?.Count);
    }

    [Fact]
    public async Task Amounts_more_than_a_quarter_apart_in_the_last_three_are_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Spotify", 17.18m, 9, 28);
        await Expense(group, "Spotify", 17.18m, 10, 28);

        Assert.Null(await SeenFor("Spotify", 24.68m, 11, 28));
    }

    [Fact]
    public async Task A_series_under_a_dollar_is_not_a_series()
    {
        var group = await AGroup();
        await Expense(group, "Storage", 0.10m, 9, 5);
        await Expense(group, "Storage", 0.10m, 10, 5);

        Assert.Null(await SeenFor("Storage", 0.10m, 11, 5));
    }

    [Fact]
    public async Task A_shop_that_charged_twice_within_20_days_is_not_a_bill()
    {
        var group = await AGroup();
        await Expense(group, "Costco", 112.66m, 9, 20);
        await Expense(group, "Costco", 289.82m, 10, 2);
        await Expense(group, "Costco", 254.03m, 11, 7);

        Assert.Null(await SeenFor("Costco", 270, 12, 6));
    }

    [Fact]
    public async Task A_charge_a_year_after_the_last_is_a_yearly_series()
    {
        var group = await AGroup();
        await Expense(group, "Domain renewal", 99, 11, 20, year: 2025);

        var seen = await SeenFor("Domain renewal", 99, 11, 18);

        Assert.Equal(RepeatFrequency.Yearly, seen?.Frequency);
        Assert.Equal(2, seen?.Count);
    }

    [Theory]
    [InlineData(350, true)]
    [InlineData(380, true)]
    [InlineData(349, false)]
    [InlineData(381, false)]
    public async Task Gaps_from_350_to_380_days_count_as_a_year(int gap, bool recognized)
    {
        var group = await AGroup();
        var last = new DateOnly(2026, 11, 20);
        var before = last.AddDays(-gap);
        await Expense(group, "Insurance", 600, before.Month, before.Day, year: before.Year);

        Assert.Equal(recognized, await SeenFor("Insurance", 600, last.Month, last.Day) is not null);
    }

    [Fact]
    public async Task A_merchant_charged_in_between_is_not_yearly()
    {
        var group = await AGroup();
        await Expense(group, "Apple", 99, 11, 20, year: 2025);
        await Expense(group, "Apple", 99, 5, 3);

        Assert.Null(await SeenFor("Apple", 99, 11, 18));
    }

    [Fact]
    public async Task A_series_whose_payer_changed_is_still_one()
    {
        var group = await AGroup();
        await Expense(group, "Phone", 111.52m, 9, 6, paidBy: _friend.Id);
        await Expense(group, "Phone", 111.52m, 10, 6, paidBy: _friend.Id);

        Assert.Equal(3, (await SeenFor("Phone", 111.52m, 11, 6))?.Count);
    }

    [Fact]
    public async Task A_charge_the_payer_also_pays_in_another_group_is_their_own_and_not_the_series()
    {
        var group = await AGroup();
        var other = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Trip" }, Ct);
        await Expense(other.Id, "Netflix", 15.49m, 8, 20);
        await Expense(group, "Netflix", 15.49m, 9, 25, paidBy: _friend.Id);
        await Expense(group, "Netflix", 15.49m, 10, 25, paidBy: _friend.Id);

        Assert.Null(await SeenFor("Netflix", 15.49m, 11, 22));
    }

    [Fact]
    public async Task Expenses_a_repeating_expense_created_are_not_evidence()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5, TransactionSource.Schedule);
        await Expense(group, "Internet", 40, 10, 5, TransactionSource.Schedule);

        Assert.Null(await SeenFor("Internet", 40, 11, 5));
    }

    [Fact]
    public async Task A_running_repeating_expense_for_the_series_means_it_is_not_found_again()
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

        Assert.Null(await SeenFor("Internet", 40, 11, 5));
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
        Assert.Null(await SeenFor("Rent", 1100, 10, 5, "oct"));

        await Expense(group, "Rent", 1100, 10, 5);
        Assert.Equal(3, (await SeenFor("Rent", 1100, 11, 5, "nov"))?.Count);
    }

    // ---- filing it from the bank -----------------------------------------------------------

    [Fact]
    public async Task The_third_charge_is_filed_on_its_own_and_the_series_is_listed_as_found_in_the_bank()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        var row = await Row("Internet", 40, 11, 5);

        await Sync();

        var filed = await Filed(row);
        Assert.Equal(group, filed.GroupId);
        Assert.Equal(40, filed.Amount);
        Assert.Equal(new DateOnly(2026, 11, 5), DateOnly.FromDateTime(filed.DateTime.UtcDateTime));
        Assert.Equal(TransactionSource.Schedule, filed.Source);
        Assert.Equal(OccurrenceBankCheck.Confirmed, filed.BankCheck);

        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.True(listed.FromBank);
        Assert.Equal(new DateOnly(2026, 12, 5), listed.NextOn);
        Assert.Equal(filed.RecurringExpenseId, listed.Id);
    }

    [Fact]
    public async Task A_yearly_charge_is_filed_on_its_own_and_expected_a_year_later()
    {
        var group = await AGroup();
        await Expense(group, "Domain renewal", 99, 11, 20, year: 2025);
        var row = await Row("Domain renewal", 99, 11, 18);

        await Sync();

        Assert.Equal(99, (await Filed(row)).Amount);
        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.True(listed.FromBank);
        Assert.Equal(RepeatFrequency.Yearly, listed.Details.Frequency);
        Assert.Equal(new DateOnly(2027, 11, 18), listed.NextOn);
    }

    [Fact]
    public async Task The_daily_job_finds_what_a_sync_did_not()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        var row = await Row("Internet", 40, 11, 5);

        await Daily(2026, 11, 5);

        await Filed(row);
        Assert.True(Assert.Single(await Recurring.InGroup(group, Ct)).FromBank);
    }

    [Fact]
    public async Task The_payer_is_told_once_that_it_is_now_filed_from_their_bank()
    {
        var group = await AGroup();
        await Device(Me.Id);
        await Device(_friend.Id);
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();
        await Row("Internet", 40, 12, 5, "dec");
        await Sync();

        var push = Assert.Single(await Pushes(PushNotificationKind.RecurringFoundInBank));
        Assert.Equal(Me.Id, push.UserId);
        Assert.Equal(Assert.Single(await Recurring.InGroup(group, Ct)).Id, push.SubjectId);
    }

    [Fact]
    public async Task Its_next_charge_is_filed_when_it_comes_and_nothing_is_created_ahead_of_it()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();

        await Daily(2026, 12, 7);
        Assert.Single(await FromSchedule(group));

        var december = await Row("Internet", 40, 12, 8, "dec");
        await Sync();

        Assert.Equal(new DateOnly(2026, 12, 8), DateOnly.FromDateTime((await Filed(december)).DateTime.UtcDateTime));
        Assert.Equal(2, (await FromSchedule(group)).Count);
        Assert.Equal(new DateOnly(2027, 1, 5), Assert.Single(await Recurring.InGroup(group, Ct)).NextOn);
    }

    [Fact]
    public async Task A_month_the_bank_showed_nothing_for_is_passed_over()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();

        _clock.SetUtcNow(At(2027, 1, 6));
        var january = await Row("Internet", 40, new DateOnly(2027, 1, 5), "jan");
        await Sync();

        await Filed(january);
        Assert.Equal(new DateOnly(2027, 2, 5), Assert.Single(await Recurring.InGroup(group, Ct)).NextOn);
    }

    [Fact]
    public async Task A_gas_bill_that_varies_within_a_quarter_is_filed_too()
    {
        var group = await AGroup();
        await Expense(group, "Peoples Gas", 80, 9, 12);
        await Expense(group, "Peoples Gas", 95.40m, 10, 12);
        var november = await Row("Peoples Gas", 88.15m, 11, 12, "nov");
        await Sync();

        Assert.Equal(88.15m, (await Filed(november)).Amount);

        var december = await Row("Peoples Gas", 104.90m, 12, 11, "dec");
        await Sync();

        Assert.Equal(104.90m, (await Filed(december)).Amount);
        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal(104.90m, listed.Details.Amount);
        Assert.Null(listed.PreviousAmount);
    }

    [Fact]
    public async Task Charges_divided_differently_in_one_category_are_filed_as_the_latest_was()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5, splits:
        [
            new SplitInput { UserId = Me.Id, Amount = 30 },
            new SplitInput { UserId = _friend.Id, Amount = 10 }
        ]);
        var row = await Row("Internet", 40, 11, 5);

        await Sync();

        var filed = await DbContext.Set<Expense>().AsNoTracking().Include(e => e.Splits)
            .SingleAsync(e => e.BankTransactionId == row.Id, Ct);
        Assert.Equal(10, filed.Splits.Single(split => split.UserId == _friend.Id).Amount);
    }

    [Fact]
    public async Task Charges_in_different_categories_are_left_for_a_person()
    {
        var group = await AGroup();
        var home = await CreateEvenCategory(group, "Home");
        await Expense(group, "Internet", 40, 9, 5, category: home);
        await Expense(group, "Internet", 40, 10, 5);
        var row = await Row("Internet", 40, 11, 5);

        await Sync();

        Assert.Equal(BankTransactionStatus.New, (await Reload(row)).Status);
    }

    [Fact]
    public async Task A_charge_sent_back_to_the_inbox_is_not_filed_again()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        var row = await Row("Internet", 40, 11, 5);
        await Sync();

        await GetService<ITransactionService>().Delete((await Filed(row)).Id, Ct);
        await Sync();

        var back = await Reload(row);
        Assert.Equal(BankTransactionStatus.New, back.Status);
        Assert.NotNull(back.AutoFiledAt);
    }

    [Fact]
    public async Task A_paused_one_leaves_its_charges_in_the_inbox()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();
        await Recurring.Pause(Assert.Single(await Recurring.InGroup(group, Ct)).Id, Ct);

        var december = await Row("Internet", 40, 12, 5, "dec");
        await Sync();

        Assert.Equal(BankTransactionStatus.New, (await Reload(december)).Status);
    }

    [Fact]
    public async Task A_charge_from_another_members_bank_is_filed_with_them_as_the_payer()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();

        var friendsBank = await Bank(_friend.Id);
        var december = await Row("Internet", 40, 12, 6, "dec", _friend.Id);
        await Charges.MatchForConnection(friendsBank, Ct);
        DbContext.ChangeTracker.Clear();

        Assert.Equal(_friend.Id, (await Filed(december)).UserId);
        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal(_friend.Id, listed.Details.PaidByUserId);
        Assert.Equal(new DateOnly(2027, 1, 5), listed.NextOn);
    }

    [Fact]
    public async Task Another_members_charge_is_left_alone_when_they_pay_the_merchant_in_another_group()
    {
        var group = await AGroup();
        var other = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Trip" }, Ct);
        await JoinGroup(other.Id, _friend);
        await Expense(other.Id, "Internet", 25, 11, 20, paidBy: _friend.Id);
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();

        var friendsBank = await Bank(_friend.Id);
        var december = await Row("Internet", 40, 12, 6, "dec", _friend.Id);
        await Charges.MatchForConnection(friendsBank, Ct);

        Assert.Equal(BankTransactionStatus.New, (await Reload(december)).Status);
    }

    // ---- a charge that does not come ---------------------------------------------------------

    [Fact]
    public async Task A_charge_that_did_not_come_tells_the_payer_and_the_second_in_a_row_pauses_it()
    {
        var group = await AGroup();
        await Device(Me.Id);
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();

        await Synced(At(2026, 12, 13));
        await Daily(2026, 12, 13);

        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal(new DateOnly(2026, 12, 5), listed.MissedOn);
        Assert.Equal(new DateOnly(2027, 1, 5), listed.NextOn);
        Assert.False(listed.Paused);
        Assert.Equal(Me.Id, Assert.Single(await Pushes(PushNotificationKind.RecurringChargeNotSeen)).UserId);

        await Synced(new DateTimeOffset(2027, 1, 13, 13, 0, 0, TimeSpan.Zero));
        await Daily(2027, 1, 13);

        listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.True(listed.PausedForNoCharge);
        Assert.Equal(new DateOnly(2027, 1, 5), listed.MissedOn);
    }

    [Fact]
    public async Task A_charge_that_comes_after_a_missed_one_clears_it()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();
        await Synced(At(2026, 12, 13));
        await Daily(2026, 12, 13);

        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 5, 13, 0, 0, TimeSpan.Zero));
        var january = await Row("Internet", 40, new DateOnly(2027, 1, 5), "jan");
        await Sync();

        await Filed(january);
        Assert.Null(Assert.Single(await Recurring.InGroup(group, Ct)).MissedOn);
    }

    [Fact]
    public async Task A_bank_that_has_not_synced_since_is_no_evidence_a_charge_did_not_come()
    {
        var group = await AGroup();
        await Expense(group, "Internet", 40, 9, 5);
        await Expense(group, "Internet", 40, 10, 5);
        await Row("Internet", 40, 11, 5, "nov");
        await Sync();
        await Synced(At(2026, 12, 6));

        await Daily(2026, 12, 13);

        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Null(listed.MissedOn);
        Assert.Equal(new DateOnly(2026, 12, 5), listed.NextOn);
    }

    [Fact]
    public async Task A_charge_of_several_months_at_once_is_filed_whole_and_those_months_are_not_expected()
    {
        var group = await AGroup();
        await Expense(group, "Geico", 126.29m, 9, 23);
        await Expense(group, "Geico", 131.35m, 10, 23);
        await Row("Geico", 128.40m, 11, 23, "nov");
        await Sync();

        var prepaid = await Row("Geico", 504.74m, 12, 23, "dec");
        await Sync();

        Assert.Equal(504.74m, (await Filed(prepaid)).Amount);
        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal(new DateOnly(2027, 4, 23), listed.NextOn);
        Assert.Equal(128.40m, listed.Details.Amount);

        await Synced(new DateTimeOffset(2027, 2, 2, 13, 0, 0, TimeSpan.Zero));
        await Daily(2027, 2, 2);
        Assert.Null(Assert.Single(await Recurring.InGroup(group, Ct)).MissedOn);
    }

    [Theory]
    [InlineData(504.74, 4)]
    [InlineData(252.58, 2)]
    [InlineData(126.29, 0)]
    [InlineData(190, 0)]
    [InlineData(2000, 0)]
    public void How_many_months_a_charge_pays_at_once(decimal amount, int months)
    {
        var row = new BankTransaction
        {
            Date = new DateOnly(2026, 12, 23),
            Amount = amount,
            Currency = "USD",
            Description = "GEICO",
            MerchantName = "Geico",
            RawJson = "{}",
            ProviderTransactionId = "x",
            ImportedAt = At(2026, 12, 23)
        };
        var occurrence = new Expense
        {
            Name = "Geico",
            Amount = 126.29m,
            Currency = "USD",
            DateTime = At(2026, 12, 23),
            EnteredById = Guid.Empty,
            Source = TransactionSource.Schedule
        };

        Assert.Equal(months, RecurringCharges.MonthsAtOnce(row, occurrence,
            new RecurringCharges.Series(true, new HashSet<Guid>(), 126.29m, false)));
    }

    // ---- names that drift ------------------------------------------------------------------

    [Fact]
    public async Task Rent_under_two_merchant_names_is_found_by_its_category_and_amount_and_filed()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Bank, housing);
        await Expense(group, "Venterra Realty Management", 1500, 10, 1, TransactionSource.Bank, housing);
        var row = await Row("Venterra Realty", 1505, 11, 1);

        await Sync();

        var filed = await Filed(row);
        Assert.Equal(housing, filed.CategoryId);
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

        Assert.Null(await SeenFor("Venterra Realty", 1500, 11, 1));
    }

    [Fact]
    public async Task Names_that_drift_are_only_followed_on_bank_charges()
    {
        var group = await AGroup();
        var housing = await CreateEvenCategory(group, "Housing");
        await Expense(group, "Venterra Realty Management", 1500, 9, 1, TransactionSource.Manual, housing);
        await Expense(group, "Venterra Realty Management", 1500, 10, 1, TransactionSource.Manual, housing);

        Assert.Null(await SeenFor("Venterra Realty", 1505, 11, 1));
    }

    // ---- setup -----------------------------------------------------------------------

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int year, int month, int day) => new(year, month, day, 13, 0, 0, TimeSpan.Zero);

    private IRecurringExpenseService Recurring => GetService<IRecurringExpenseService>();

    private IRecurringCharges Charges => GetService<IRecurringCharges>();

    private Data.Entities.User Me => GetService<ICurrentUser>().User;

    private async Task<Guid> AGroup()
    {
        var group = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Flat" }, Ct);
        _friend = await CreateNewUser();
        await JoinGroup(group.Id, _friend);
        _connection = await Bank(Me.Id);

        return group.Id;
    }

    /// <summary>A bank linked by <paramref name="owner"/>, with one account.</summary>
    private async Task<Guid> Bank(Guid owner)
    {
        var connection = new BankConnection
        {
            UserId = owner,
            Provider = "fake",
            ProviderItemId = $"item-{Guid.NewGuid():N}",
            InstitutionName = "Fake Bank",
            AccessTokenCiphertext = "token",
            LinkedAt = At(2026, 1, 1)
        };
        connection.Accounts.Add(new LinkedAccount { ProviderAccountId = "acc-1", Name = "Everyday", Type = "depository" });
        DbContext.Add(connection);
        await DbContext.SaveChangesAsync(Ct);
        return connection.Id;
    }

    private async Task<Expense> Expense(Guid group, string name, decimal amount, int month, int day,
        TransactionSource source = TransactionSource.Manual, Guid? category = null, List<SplitInput>? splits = null,
        Guid? paidBy = null, int year = 2026) =>
        await GetService<ITransactionService>().Create(new CreateTransactionRequest
        {
            GroupId = group,
            PaidByUserId = paidBy,
            Name = name,
            Amount = amount,
            CategoryId = category,
            Splits = splits,
            DateTime = At(year, month, day)
        }, source, Ct);

    /// <summary>
    /// A waiting row of the caller's bank, or <paramref name="owner"/>'s, on a day the clock is
    /// moved to.
    /// </summary>
    private Task<BankTransaction> Row(string merchant, decimal amount, int month, int day, string id = "t1",
        Guid? owner = null)
    {
        _clock.SetUtcNow(At(2026, month, day));
        return Row(merchant, amount, new DateOnly(2026, month, day), id, owner);
    }

    /// <summary>A waiting row, dated <paramref name="on"/>; the clock stays.</summary>
    private async Task<BankTransaction> Row(string merchant, decimal amount, DateOnly on, string id, Guid? owner = null)
    {
        await using var scope = ServiceProvider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ownerId = owner ?? Me.Id;
        var account = await context.Set<LinkedAccount>().FirstAsync(a => a.Connection.UserId == ownerId, Ct);
        var row = new BankTransaction
        {
            LinkedAccountId = account.Id,
            ProviderTransactionId = id,
            Date = on,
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

    private async Task<RecognizedSeries?> SeenFor(string merchant, decimal amount, int month, int day, string id = "t1") =>
        await GetService<IRecurringSeries>().ForRow(await Row(merchant, amount, month, day, id), Me.Id, Ct);

    /// <summary>What runs after a sync of the caller's bank.</summary>
    private async Task Sync()
    {
        await Charges.MatchForConnection(_connection, Ct);
        DbContext.ChangeTracker.Clear();
    }

    /// <summary>The daily job, on that day.</summary>
    private async Task Daily(int year, int month, int day)
    {
        _clock.SetUtcNow(At(year, month, day));
        using var scope = ServiceProvider.CreateScope();
        await ActivatorUtilities.CreateInstance<CreateDueRecurringExpensesHandler>(scope.ServiceProvider)
            .HandleAsync(new CreateDueRecurringExpenses(), Ct);
        DbContext.ChangeTracker.Clear();
    }

    /// <summary>The caller's bank was last read at <paramref name="at"/>.</summary>
    private async Task Synced(DateTimeOffset at)
    {
        var connection = await DbContext.Set<BankConnection>().SingleAsync(c => c.Id == _connection, Ct);
        connection.LastSyncedAt = at;
        await DbContext.SaveChangesAsync(Ct);
        DbContext.ChangeTracker.Clear();
    }

    private async Task<BankTransaction> Reload(BankTransaction row) =>
        await DbContext.Set<BankTransaction>().AsNoTracking().SingleAsync(candidate => candidate.Id == row.Id, Ct);

    /// <summary>The expense the row was filed as, which must exist.</summary>
    private async Task<Expense> Filed(BankTransaction row)
    {
        var filed = await DbContext.Set<Expense>().AsNoTracking().SingleOrDefaultAsync(e => e.BankTransactionId == row.Id, Ct);
        Assert.NotNull(filed);
        Assert.NotNull((await Reload(row)).AutoFiledAt);
        return filed;
    }

    private async Task Device(Guid owner)
    {
        DbContext.Add(new PushDevice
        {
            UserId = owner,
            Token = $"token-{owner:N}",
            ExpensesEnabled = true,
            UpdatedAt = _clock.GetUtcNow().AddYears(5)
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

    private async Task<List<Expense>> FromSchedule(Guid group) =>
        await DbContext.Set<Expense>().AsNoTracking()
            .Where(e => e.GroupId == group && e.RecurringExpenseId != null)
            .ToListAsync(Ct);
}
