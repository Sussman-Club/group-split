using GroupSplit.API.Errors;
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
/// The payer's bank against a repeating expense's occurrences: the charge that is an
/// occurrence is linked without asking and the expense takes its day and amount, and an
/// occurrence no charge came for is reported, then paused after two in a row.
/// </summary>
public class RecurringChargeTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private readonly FakeTimeProvider _clock = new(At(2026, 9, 6));

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.AddSingleton<TimeProvider>(_clock);

    // ---- linking the charge ---------------------------------------------------------------

    [Fact]
    public async Task A_charge_three_days_late_with_the_same_amount_is_linked_and_moves_the_day()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);

        var row = await Row(Me.Id, 15.99m, new DateOnly(2026, 9, 13), "Netflix");
        await RunOn(2026, 9, 13);

        var occurrence = Assert.Single(await Occurrences(group));
        Assert.Equal(row.Id, occurrence.BankTransactionId);
        Assert.Equal(new DateOnly(2026, 9, 13), Day(occurrence));
        Assert.Equal(15.99m, occurrence.Amount);
        Assert.Equal(OccurrenceBankCheck.Confirmed, occurrence.BankCheck);
        Assert.Equal(BankTransactionStatus.Filed, (await Reload(row)).Status);

        var listed = (await Recurring.InGroup(group, Ct)).Single();
        Assert.Equal(OccurrenceBankCheck.Confirmed, listed.LastOccurrence!.BankCheck);
    }

    /// <summary>Spotify charged on the 25th when the 28th was predicted.</summary>
    [Fact]
    public async Task A_charge_that_arrives_before_its_day_is_linked_when_the_occurrence_is_created()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);

        var row = await Row(Me.Id, 15.99m, new DateOnly(2026, 9, 7), "Netflix");
        await RunOn(2026, 9, 10);

        var occurrence = Assert.Single(await Occurrences(group));
        Assert.Equal(row.Id, occurrence.BankTransactionId);
        Assert.Equal(new DateOnly(2026, 9, 7), Day(occurrence));
    }

    [Fact]
    public async Task A_variable_bill_fifteen_percent_higher_is_linked_and_divided_again_evenly()
    {
        var (group, friend) = await GroupWithFriend();
        var bill = await Recurring.Create(Electric(group), Ct);
        await Varies(bill.Id);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);

        await Row(Me.Id, 115m, new DateOnly(2026, 9, 11), "Electric");
        await RunOn(2026, 9, 11);

        var occurrence = Assert.Single(await Occurrences(group));
        Assert.Equal(115m, occurrence.Amount);
        Assert.Equal(57.50m, occurrence.Splits.Single(split => split.UserId == Me.Id).Amount);
        Assert.Equal(57.50m, occurrence.Splits.Single(split => split.UserId == friend.Id).Amount);
    }

    [Fact]
    public async Task A_variable_bill_with_typed_shares_scales_them_to_the_charge()
    {
        var (group, friend) = await GroupWithFriend();
        var bill = await Recurring.Create(Electric(group) with
        {
            Splits = [new SplitInput { UserId = Me.Id, Amount = 30 }, new SplitInput { UserId = friend.Id, Amount = 70 }]
        }, Ct);
        await Varies(bill.Id);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);

        await Row(Me.Id, 115m, new DateOnly(2026, 9, 11), "Electric");
        await RunOn(2026, 9, 11);

        var occurrence = Assert.Single(await Occurrences(group));
        Assert.Equal(115m, occurrence.Amount);
        Assert.Equal(34.50m, occurrence.Splits.Single(split => split.UserId == Me.Id).Amount);
        Assert.Equal(80.50m, occurrence.Splits.Single(split => split.UserId == friend.Id).Amount);
    }

    [Fact]
    public void Scaled_shares_keep_adding_up_with_the_rounding_on_the_largest()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var scaled = RecurringCharges.Scale([(a, 33.33m), (b, 33.33m), (c, 33.34m)], 100m, 110m, "USD");

        Assert.Equal(110m, scaled.Sum(share => share.Amount));
        Assert.Equal([36.66m, 36.66m, 36.68m], scaled.Select(share => share.Amount));
    }

    [Fact]
    public async Task A_fixed_bill_at_another_amount_is_not_linked()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Electric(group), Ct);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);

        await Row(Me.Id, 115m, new DateOnly(2026, 9, 11), "Electric");
        await RunOn(2026, 9, 11);

        Assert.Null(Assert.Single(await Occurrences(group)).BankTransactionId);
    }

    [Fact]
    public async Task A_charge_nine_days_off_is_not_linked()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);

        await Row(Me.Id, 15.99m, new DateOnly(2026, 9, 19), "Netflix");
        await RunOn(2026, 9, 19);

        Assert.Null(Assert.Single(await Occurrences(group)).BankTransactionId);
    }

    [Fact]
    public async Task Another_persons_bank_is_not_linked()
    {
        var (group, friend) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);
        await Bank(friend.Id);
        await RunOn(2026, 9, 10);

        var row = await Row(friend.Id, 15.99m, new DateOnly(2026, 9, 10), "Netflix");
        await RunOn(2026, 9, 11);

        Assert.Null(Assert.Single(await Occurrences(group)).BankTransactionId);
        Assert.Equal(BankTransactionStatus.New, (await Reload(row)).Status);
    }

    [Fact]
    public async Task Two_charges_equally_close_are_left_for_the_payer()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);

        await Row(Me.Id, 15.99m, new DateOnly(2026, 9, 8), "Netflix", "a");
        await Row(Me.Id, 15.99m, new DateOnly(2026, 9, 12), "Netflix", "b");
        await RunOn(2026, 9, 12);

        Assert.Null(Assert.Single(await Occurrences(group)).BankTransactionId);
    }

    [Fact]
    public async Task An_ordinary_expenses_amount_alone_still_cannot_be_changed()
    {
        var (group, friend) = await GroupWithFriend();
        var expense = await GetService<ITransactionService>().Create(new CreateTransactionRequest
        {
            GroupId = group,
            Name = "Dinner",
            Amount = 100,
            DateTime = At(2026, 9, 6),
            Splits = [new SplitInput { UserId = Me.Id, Amount = 30 }, new SplitInput { UserId = friend.Id, Amount = 70 }]
        }, Ct);

        await Assert.ThrowsAnyAsync<DomainException>(async () => await GetService<ITransactionService>().Update(expense.Id,
            new UpdateTransactionRequest
            {
                GroupId = group,
                Name = "Dinner",
                Amount = 115,
                DateTime = At(2026, 9, 6),
                PaidByUserId = Me.Id,
                Splits = [new SplitInput { UserId = Me.Id, Amount = 30 }, new SplitInput { UserId = friend.Id, Amount = 70 }]
            }, Ct));
    }

    // ---- prices that change ---------------------------------------------------------------

    [Fact]
    public async Task A_fixed_price_that_changes_at_the_bank_changes_the_next_ones_and_tells_the_payer_once()
    {
        var (group, _) = await GroupWithFriend();
        var peacock = await AMerchant("Peacock");
        var plan = await Recurring.Create(Netflix(group) with { Name = "Peacock", Amount = 12.34m, MerchantId = peacock }, Ct);
        await Bank(Me.Id);
        await Device(Me.Id);

        await RunOn(2026, 9, 10);
        await Row(Me.Id, 12.34m, new DateOnly(2026, 9, 10), "Peacock", "s1", peacock);
        await RunOn(2026, 9, 11);
        await RunOn(2026, 10, 10);
        await Row(Me.Id, 12.34m, new DateOnly(2026, 10, 10), "Peacock", "o1", peacock);
        await RunOn(2026, 10, 11);
        await RunOn(2026, 11, 10);
        await Row(Me.Id, 14.58m, new DateOnly(2026, 11, 10), "Peacock", "n1", peacock);
        await RunOn(2026, 11, 11);

        var listed = (await Recurring.InGroup(group, Ct)).Single(r => r.Id == plan.Id);
        Assert.Equal(14.58m, listed.Details.Amount);
        Assert.Equal(12.34m, listed.PreviousAmount);
        Assert.Single(await Pushes(PushNotificationKind.RecurringPriceChanged));

        await RunOn(2026, 12, 10);
        Assert.Equal(14.58m, (await Occurrences(group)).OrderBy(e => e.DateTime).Last().Amount);
    }

    [Fact]
    public async Task A_price_change_in_the_first_month_is_told_from_the_charges_before_it()
    {
        var (group, _) = await GroupWithFriend();
        var peacock = await AMerchant("Peacock");
        await Bank(Me.Id);
        await Device(Me.Id);
        var inbox = GetService<IInboxService>();

        _clock.SetUtcNow(At(2026, 9, 11));
        var first = await Row(Me.Id, 12.34m, new DateOnly(2026, 9, 10), "Peacock", "a1", peacock);
        await inbox.File(first.Id, new FileBankTransactionRequest { GroupId = group }, Ct);
        _clock.SetUtcNow(At(2026, 10, 11));
        var second = await Row(Me.Id, 12.34m, new DateOnly(2026, 10, 10), "Peacock", "s1", peacock);
        var filed = await inbox.File(second.Id, new FileBankTransactionRequest { GroupId = group }, Ct);
        await Recurring.Repeat(filed.Id, new RepeatExpenseRequest(RepeatFrequency.Monthly, null), Ct);

        await RunOn(2026, 11, 10);
        await Row(Me.Id, 14.58m, new DateOnly(2026, 11, 10), "Peacock", "o1", peacock);
        await RunOn(2026, 11, 11);

        var listed = Assert.Single(await Recurring.InGroup(group, Ct));
        Assert.Equal(14.58m, listed.Details.Amount);
        Assert.Equal(12.34m, listed.PreviousAmount);
        Assert.Single(await Pushes(PushNotificationKind.RecurringPriceChanged));
    }

    [Fact]
    public async Task A_bill_that_varies_follows_its_charges_without_telling_anybody()
    {
        var (group, _) = await GroupWithFriend();
        var bill = await Recurring.Create(Electric(group), Ct);
        await Varies(bill.Id);
        await Bank(Me.Id);
        await Device(Me.Id);
        await RunOn(2026, 9, 10);
        await Row(Me.Id, 92m, new DateOnly(2026, 9, 10), "Electric", "s1");
        await RunOn(2026, 10, 10);
        await Row(Me.Id, 104m, new DateOnly(2026, 10, 10), "Electric", "o1");
        await RunOn(2026, 11, 10);
        await Row(Me.Id, 115m, new DateOnly(2026, 11, 10), "Electric", "n1");
        await RunOn(2026, 11, 11);

        var listed = (await Recurring.InGroup(group, Ct)).Single();
        Assert.Equal(115m, listed.Details.Amount);
        Assert.Null(listed.PreviousAmount);
        Assert.Empty(await Pushes(PushNotificationKind.RecurringPriceChanged));
    }

    [Fact]
    public async Task A_series_whose_name_drifts_takes_a_charge_under_a_new_name_at_the_same_amount()
    {
        var (group, _) = await GroupWithFriend();
        var rent = await Recurring.Create(Netflix(group) with { Name = "Venterra Realty Management", Amount = 1500 }, Ct);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);
        var row = await Row(Me.Id, 1505m, new DateOnly(2026, 9, 11), "VR Holdings");

        await RunOn(2026, 9, 11);
        Assert.Null(Assert.Single(await Occurrences(group)).BankTransactionId);

        var stored = await DbContext.Set<RecurringExpense>().SingleAsync(r => r.Id == rent.Id, Ct);
        stored.NameDrifts = true;
        await DbContext.SaveChangesAsync(Ct);
        await RunOn(2026, 9, 12);

        Assert.Equal(row.Id, Assert.Single(await Occurrences(group)).BankTransactionId);
    }

    // ---- not seen in the bank ---------------------------------------------------------------

    [Fact]
    public async Task An_occurrence_with_no_charge_seven_days_after_its_day_is_reported_to_the_payer()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);
        await Device(Me.Id);
        await RunOn(2026, 9, 10);

        await RunOn(2026, 9, 17, synced: true);
        Assert.Equal(OccurrenceBankCheck.None, Assert.Single(await Occurrences(group)).BankCheck);

        await RunOn(2026, 9, 18, synced: true);
        var occurrence = Assert.Single(await Occurrences(group));
        Assert.Equal(OccurrenceBankCheck.NotSeen, occurrence.BankCheck);
        Assert.Equal(occurrence.Id, (await Recurring.InGroup(group, Ct)).Single().NotSeen!.ExpenseId);
        Assert.Equal(Me.Id, Assert.Single(await Pushes(PushNotificationKind.RecurringChargeNotSeen)).UserId);
    }

    [Fact]
    public async Task A_charge_that_posts_after_the_report_is_still_linked_and_clears_it()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);
        await RunOn(2026, 9, 18, synced: true);

        var row = await Row(Me.Id, 15.99m, new DateOnly(2026, 9, 16), "Netflix");
        await RunOn(2026, 9, 19, synced: true);

        var occurrence = Assert.Single(await Occurrences(group));
        Assert.Equal(row.Id, occurrence.BankTransactionId);
        Assert.Equal(OccurrenceBankCheck.Confirmed, occurrence.BankCheck);
        Assert.Null((await Recurring.InGroup(group, Ct)).Single().NotSeen);
    }

    [Fact]
    public async Task Two_in_a_row_not_seen_pause_it_and_say_why()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);
        await RunOn(2026, 10, 10);

        await RunOn(2026, 10, 18, synced: true);

        Assert.All(await Occurrences(group), occurrence => Assert.Equal(OccurrenceBankCheck.NotSeen, occurrence.BankCheck));
        var listed = (await Recurring.InGroup(group, Ct)).Single();
        Assert.True(listed.Paused);
        Assert.True(listed.PausedForNoCharge);
        Assert.Equal(new DateOnly(2026, 10, 10), listed.NotSeen!.On);

        var resumed = await Recurring.Resume(listed.Id, Ct);
        Assert.False(resumed.PausedForNoCharge);
    }

    [Fact]
    public async Task Keeping_one_not_seen_stops_reporting_it()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await Bank(Me.Id);
        await RunOn(2026, 9, 10);
        await RunOn(2026, 9, 18, synced: true);
        var occurrence = Assert.Single(await Occurrences(group));

        var kept = await Recurring.Keep(occurrence.Id, Ct);

        Assert.Null(kept.NotSeen);
        Assert.Equal(OccurrenceBankCheck.Kept, Assert.Single(await Occurrences(group)).BankCheck);
    }

    [Fact]
    public async Task A_payer_without_a_bank_is_never_reported()
    {
        var (group, _) = await GroupWithFriend();
        await Recurring.Create(Netflix(group), Ct);
        await RunOn(2026, 9, 10);
        await RunOn(2026, 10, 10);
        await RunOn(2026, 11, 20);

        Assert.All(await Occurrences(group), occurrence => Assert.Equal(OccurrenceBankCheck.None, occurrence.BankCheck));
        Assert.False((await Recurring.InGroup(group, Ct)).Single().Paused);
    }

    // ---- setup -----------------------------------------------------------------------

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int year, int month, int day) => new(year, month, day, 13, 0, 0, TimeSpan.Zero);

    private static DateOnly Day(Expense expense) => DateOnly.FromDateTime(expense.DateTime.UtcDateTime);

    private IRecurringExpenseService Recurring => GetService<IRecurringExpenseService>();

    private Data.Entities.User Me => GetService<ICurrentUser>().User;

    private static RecurringExpenseRequest Netflix(Guid group) => new()
    {
        GroupId = group,
        Name = "Netflix",
        Amount = 15.99m,
        Frequency = RepeatFrequency.Monthly,
        StartsOn = new DateOnly(2026, 9, 10)
    };

    private static RecurringExpenseRequest Electric(Guid group) => Netflix(group) with { Name = "Electric", Amount = 100 };

    private async Task Varies(Guid id)
    {
        var stored = await DbContext.Set<RecurringExpense>().SingleAsync(r => r.Id == id, Ct);
        stored.AmountVaries = true;
        await DbContext.SaveChangesAsync(Ct);
    }

    private async Task RunOn(int year, int month, int day, bool synced = false)
    {
        _clock.SetUtcNow(At(year, month, day));
        if (synced)
        {
            await using var sync = ServiceProvider.CreateAsyncScope();
            var context = sync.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var connection in await context.Set<BankConnection>().ToListAsync(Ct))
            {
                connection.LastSyncedAt = _clock.GetUtcNow();
            }

            await context.SaveChangesAsync(Ct);
        }

        using var scope = ServiceProvider.CreateScope();
        await ActivatorUtilities.CreateInstance<CreateDueRecurringExpensesHandler>(scope.ServiceProvider)
            .HandleAsync(new CreateDueRecurringExpenses(), Ct);

        // The job saves in scopes of its own; the test's long-lived context reads afresh.
        foreach (var entry in DbContext.ChangeTracker.Entries()
                     .Where(entry => entry.Entity is RecurringExpense or Data.Entities.Transaction or BankTransaction or BankConnection)
                     .ToList())
        {
            await entry.ReloadAsync(Ct);
        }
    }

    private async Task<List<Expense>> Occurrences(Guid group)
    {
        using var scope = ServiceProvider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Expense>().AsNoTracking()
            .Include(expense => expense.Splits)
            .Where(expense => expense.GroupId == group && expense.Source == TransactionSource.Schedule)
            .ToListAsync(Ct);
    }

    private async Task Bank(Guid owner)
    {
        var connection = new BankConnection
        {
            UserId = owner,
            Provider = "fake",
            ProviderItemId = $"item-{Guid.NewGuid():N}",
            InstitutionName = "Fake Bank",
            AccessTokenCiphertext = "token",
            LinkedAt = At(2026, 9, 1)
        };
        connection.Accounts.Add(new LinkedAccount { ProviderAccountId = "acc-1", Name = "Everyday", Type = "depository" });
        DbContext.Add(connection);
        await DbContext.SaveChangesAsync(Ct);
    }

    private async Task<BankTransaction> Row(Guid owner, decimal amount, DateOnly on, string merchant, string id = "t1",
        Guid? merchantId = null)
    {
        await using var scope = ServiceProvider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = await context.Set<LinkedAccount>().FirstAsync(a => a.Connection.UserId == owner, Ct);
        var row = new BankTransaction
        {
            LinkedAccountId = account.Id,
            ProviderTransactionId = id,
            Date = on,
            Amount = amount,
            Description = merchant.ToUpperInvariant(),
            MerchantName = merchant,
            MerchantId = merchantId,
            RawJson = "{}",
            ImportedAt = _clock.GetUtcNow()
        };
        context.Add(row);
        await context.SaveChangesAsync(Ct);
        return row;
    }

    private async Task<Guid> AMerchant(string name)
    {
        var merchant = new Merchant { Name = name, NormalizedName = name.ToLowerInvariant(), FirstSeenAt = DateTimeOffset.UtcNow };
        DbContext.Add(merchant);
        await DbContext.SaveChangesAsync(Ct);
        return merchant.Id;
    }

    private async Task<BankTransaction> Reload(BankTransaction row)
    {
        await using var scope = ServiceProvider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<BankTransaction>().AsNoTracking()
            .SingleAsync(candidate => candidate.Id == row.Id, Ct);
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

    private async Task<(Guid Group, Data.Entities.User Friend)> GroupWithFriend()
    {
        var group = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Flat" }, Ct);
        var friend = await CreateNewUser();
        await JoinGroup(group.Id, friend);
        return (group.Id, friend);
    }
}
