using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Data.PostgreSQL;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace GroupSplit.API.Test.Group;

/// <summary>
/// A member's fixed monthly contribution (#524): the contributor covers the month's eligible
/// spending first, up to the amount, and the rest is shared as the expenses say.
/// </summary>
public class ContributionAgreementTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private static readonly DateOnly November = new(2026, 11, 1);
    private static readonly DateOnly December = new(2026, 12, 1);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

    private IContributionAgreementService Agreements => GetService<IContributionAgreementService>();
    private ITransactionService Transactions => GetService<ITransactionService>();
    private IGroupService Groups => GetService<IGroupService>();
    private Data.Entities.User Me => GetService<ICurrentUser>().User;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.AddSingleton<TimeProvider>(_clock);

    [Fact]
    public async Task The_contributor_covers_the_month_first_and_the_rest_is_shared()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);

        await Spend(group, groceries, Me.Id, 300m, November);
        await Spend(group, groceries, friend.Id, 400m, November);

        // 500 committed plus half of the 200 left over, less the 300 already paid.
        var balances = await Balances(group);
        Assert.Equal(-300m, balances[Me.Id]);
        Assert.Equal(300m, balances[friend.Id]);
    }

    [Fact]
    public async Task A_month_below_the_amount_asks_for_what_was_spent()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);

        await Spend(group, groceries, friend.Id, 200m, November);

        var balances = await Balances(group);
        Assert.Equal(-200m, balances[Me.Id]);
        Assert.Equal(200m, balances[friend.Id]);
    }

    [Fact]
    public async Task Spending_outside_its_categories_and_months_is_shared_as_usual()
    {
        var (group, friend, groceries) = await Flat();
        var travel = await CreateEvenCategory(group, "Travel");
        await Commit(group, groceries, friend, 500m, start: December);

        await Spend(group, travel, friend.Id, 100m, December);
        await Spend(group, groceries, friend.Id, 100m, November);

        var balances = await Balances(group);
        Assert.Equal(-100m, balances[Me.Id]);
        Assert.Equal(100m, balances[friend.Id]);
        Assert.Empty(await Adjustments(group));
    }

    [Fact]
    public async Task An_agreement_made_after_the_spending_covers_it()
    {
        var (group, friend, groceries) = await Flat();
        await Spend(group, groceries, friend.Id, 200m, November);

        await Commit(group, groceries, friend, 500m);

        Assert.Equal(200m, (await Balances(group))[friend.Id]);
    }

    [Fact]
    public async Task Deleting_an_expense_recomputes_its_month()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);
        var first = await Spend(group, groceries, friend.Id, 200m, November);
        await Spend(group, groceries, friend.Id, 100m, November);

        await Transactions.Delete(first.Id, Ct);
        Assert.Equal(100m, (await Balances(group))[friend.Id]);
        Assert.Equal(50m, Assert.Single(await Adjustments(group)).Amount);

        await Transactions.Delete(await LastExpense(group), Ct);
        Assert.Empty(await Adjustments(group));
        Assert.All((await Balances(group)).Values, balance => Assert.Equal(0m, balance));
    }

    [Fact]
    public async Task Moving_an_expense_to_another_month_recomputes_both()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);
        var expense = await Spend(group, groceries, friend.Id, 200m, November);

        var update = (await Transactions.GetUpdateModel(expense.Id, Ct))!;
        update.DateTime = Day(December);
        await Transactions.Update(expense.Id, update, Ct);

        var adjustment = Assert.Single(await Adjustments(group));
        Assert.Equal(December, adjustment.Month);
        Assert.Equal(100m, adjustment.Amount);
        Assert.Equal(200m, (await Balances(group))[friend.Id]);
    }

    [Fact]
    public async Task Saving_twice_changes_nothing()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);
        await Spend(group, groceries, friend.Id, 200m, November);
        var before = Assert.Single(await Adjustments(group));

        var db = GetService<AppDbContext>();
        await ContributionAdjustments.Recompute(db, [(group, November)], Ct);
        Assert.Equal(0, await db.SaveChangesAsync(Ct));

        var after = Assert.Single(await Adjustments(group));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.Amount, after.Amount);
    }

    [Fact]
    public async Task Ending_an_agreement_clears_the_months_it_no_longer_covers()
    {
        var (group, friend, groceries) = await Flat();
        var agreement = await Commit(group, groceries, friend, 500m);
        await Spend(group, groceries, friend.Id, 200m, November);
        await Spend(group, groceries, friend.Id, 100m, December);
        Assert.Equal(2, (await Adjustments(group)).Count);

        await Agreements.Update(agreement.Id, agreement.Details with { EndMonth = November }, Ct);

        Assert.Equal(November, Assert.Single(await Adjustments(group)).Month);
        // November covered in full (+200), December halved as usual (+50).
        Assert.Equal(250m, (await Balances(group))[friend.Id]);
    }

    [Fact]
    public async Task Deleting_an_agreement_puts_the_balances_back()
    {
        var (group, friend, groceries) = await Flat();
        var agreement = await Commit(group, groceries, friend, 500m);
        await Spend(group, groceries, friend.Id, 200m, November);

        await Agreements.Delete(agreement.Id, Ct);

        Assert.Empty(await Adjustments(group));
        Assert.Equal(100m, (await Balances(group))[friend.Id]);
        Assert.Empty(await Agreements.InGroup(group, Ct));
    }

    [Fact]
    public async Task An_expense_shared_with_somebody_outside_the_agreement_is_not_covered()
    {
        var (group, friend, groceries) = await Flat();
        var third = await CreateNewUser();
        await JoinGroup(group, third);
        await Commit(group, groceries, friend, 300m);

        await Transactions.Create(new CreateTransactionRequest
        {
            GroupId = group,
            CategoryId = groceries,
            Amount = 90m,
            DateTime = Day(November),
            Name = "Dinner",
            PaidByUserId = friend.Id,
            Splits =
            [
                new SplitInput { UserId = Me.Id, Amount = 30m },
                new SplitInput { UserId = friend.Id, Amount = 30m },
                new SplitInput { UserId = third.Id, Amount = 30m }
            ]
        }, Ct);

        Assert.Empty(await Adjustments(group));
    }

    [Fact]
    public async Task This_months_progress_is_listed()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);
        await Spend(group, groceries, friend.Id, 120m, December);
        await Spend(group, groceries, Me.Id, 30m, December);

        var listed = Assert.Single(await Agreements.InGroup(group, Ct));

        Assert.Equal(150m, listed.SpentThisMonth);
        Assert.Equal(150m, listed.CoveredThisMonth);
        Assert.Equal(People.Display(Me), listed.ContributorName);
    }

    [Fact]
    public async Task An_adjustment_shows_in_the_ledger_and_cannot_be_edited_or_deleted()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);
        await Spend(group, groceries, friend.Id, 200m, November);
        var adjustment = Assert.Single(await Adjustments(group));

        var row = await (await Groups.GetGroupActivity(group, Ct))
            .Where(transaction => transaction.Id == adjustment.Id)
            .SelectActivityDto(Me.Id)
            .SingleAsync(Ct);
        Assert.Equal(ActivityKind.Contribution, row.Kind);
        Assert.Equal(friend.Id, row.PaidByUserId);
        Assert.Equal(Me.Id, row.PaidToUserId);
        Assert.Null(row.Share);

        var refused = await Assert.ThrowsAsync<NotFoundException>(() => Transactions.Delete(adjustment.Id, Ct));
        Assert.Equal(ErrorCodes.TransactionNotFound, refused.Code);
    }

    [Fact]
    public async Task Two_agreements_over_the_same_category_and_months_are_refused()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);

        var refused = await Assert.ThrowsAsync<ConflictException>(() =>
            Commit(group, groceries, friend, 200m, start: December));

        Assert.Equal(ErrorCodes.ContributionAgreementOverlaps, refused.Code);
    }

    [Fact]
    public async Task A_month_that_is_not_the_first_is_refused()
    {
        var (group, friend, groceries) = await Flat();

        var refused = await Assert.ThrowsAsync<ValidationException>(() =>
            Commit(group, groceries, friend, 500m, start: new DateOnly(2026, 11, 15)));

        Assert.Equal(ErrorCodes.ContributionAgreementInvalid, refused.Code);
    }

    [Fact]
    public async Task Another_groups_agreements_are_not_found()
    {
        var (group, friend, groceries) = await Flat();
        var agreement = await Commit(group, groceries, friend, 500m);
        // A scope of its own signs in somebody new, who is in no group of ours.
        using var scope = ServiceProvider.CreateScope();
        await InitializeCurrentUser(scope.ServiceProvider);
        var theirs = scope.ServiceProvider.GetRequiredService<IContributionAgreementService>();
        Assert.Equal(ErrorCodes.GroupNotFound,
            (await Assert.ThrowsAsync<NotFoundException>(() => theirs.InGroup(group, Ct))).Code);
        Assert.Equal(ErrorCodes.ContributionAgreementNotFound,
            (await Assert.ThrowsAsync<NotFoundException>(() => theirs.Delete(agreement.Id, Ct))).Code);
    }

    [Fact]
    public async Task Leaving_ends_the_agreement_and_nothing_restates_what_it_did()
    {
        var (group, friend, groceries) = await Flat();
        var third = await CreateNewUser();
        await JoinGroup(group, third);
        var agreement = await Agreements.Create(new ContributionAgreementRequest
        {
            GroupId = group,
            ContributorId = Me.Id,
            Amount = 60m,
            StartMonth = November,
            CategoryIds = [groceries],
            ParticipantIds = [friend.Id, third.Id]
        }, Ct);
        await Spend(group, groceries, friend.Id, 90m, November);
        await Repay(group, third.Id, friend.Id, -(await Balances(group))[third.Id]);
        Assert.Equal(0m, (await Balances(group))[third.Id]);

        await Groups.RemoveGroupMember(group, third.Id, Ct);
        // Two of the three share it, so it would be eligible, and it would change what the
        // November money covered of each share.
        await Transactions.Create(new CreateTransactionRequest
        {
            GroupId = group,
            CategoryId = groceries,
            Amount = 40m,
            DateTime = Day(November),
            Name = "Groceries",
            PaidByUserId = Me.Id,
            Splits = [new SplitInput { UserId = Me.Id, Amount = 20m }, new SplitInput { UserId = friend.Id, Amount = 20m }]
        }, Ct);

        Assert.Equal(20m, Assert.Single(await Adjustments(group), row => row.UserId == third.Id).Amount);
        var ended = Assert.Single(await Agreements.InGroup(group, Ct));
        Assert.Equal(December, ended.Details.EndMonth);
        Assert.Equal(ErrorCodes.ContributionAgreementClosed,
            (await Assert.ThrowsAsync<ConflictException>(() => Agreements.Delete(agreement.Id, Ct))).Code);
        Assert.Equal(ErrorCodes.ContributionAgreementClosed,
            (await Assert.ThrowsAsync<ConflictException>(() => Agreements.Update(agreement.Id, ended.Details with { Amount = 10m }, Ct))).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_claimed_guests_place_goes_to_whoever_claims_it(bool guestContributes)
    {
        var (group, friend, groceries) = await Flat();
        var guest = Assert.Single(await GetService<IGuestService>().Add(group, new AddGuestsRequest { Names = ["Dani"] }, Ct));
        await Agreements.Create(new ContributionAgreementRequest
        {
            GroupId = group,
            ContributorId = guestContributes ? guest.UserId : Me.Id,
            Amount = 60m,
            StartMonth = November,
            CategoryIds = [groceries],
            ParticipantIds = [Me.Id, friend.Id, guest.UserId]
        }, Ct);
        await Spend(group, groceries, friend.Id, 90m, November);
        var before = await Balances(group);

        var claimer = await Claim(guest);

        var after = await Balances(group);
        Assert.Equal(before[guest.UserId], after[claimer]);
        Assert.Equal(before[friend.Id], after[friend.Id]);
        var agreement = await GetService<AppDbContext>().Set<ContributionAgreement>().AsNoTracking()
            .Include(row => row.Participants).SingleAsync(Ct);
        Assert.Equal(guestContributes ? claimer : Me.Id, agreement.ContributorId);
        Assert.Contains(agreement.Participants, person => person.Id == claimer);
        Assert.DoesNotContain(agreement.Participants, person => person.Id == guest.UserId);

        await Spend(group, groceries, friend.Id, 30m, December);
        Assert.Equal(4, (await Adjustments(group)).Count);
    }

    [Fact]
    public async Task An_agreement_between_a_guest_and_whoever_claims_them_goes()
    {
        var (group, friend, groceries) = await Flat();
        var guest = Assert.Single(await GetService<IGuestService>().Add(group, new AddGuestsRequest { Names = ["Dani"] }, Ct));
        await Agreements.Create(new ContributionAgreementRequest
        {
            GroupId = group,
            ContributorId = guest.UserId,
            Amount = 60m,
            StartMonth = November,
            CategoryIds = [groceries],
            ParticipantIds = [friend.Id]
        }, Ct);
        await Transactions.Create(new CreateTransactionRequest
        {
            GroupId = group,
            CategoryId = groceries,
            Amount = 40m,
            DateTime = Day(November),
            Name = "Groceries",
            PaidByUserId = friend.Id,
            Splits = [new SplitInput { UserId = guest.UserId, Amount = 20m }, new SplitInput { UserId = friend.Id, Amount = 20m }]
        }, Ct);
        Assert.Single(await Adjustments(group));

        await Claim(guest, friend);

        Assert.Empty(await Adjustments(group));
        Assert.Empty(await Agreements.InGroup(group, Ct));
        Assert.All((await Balances(group)).Values, balance => Assert.Equal(0m, balance));
    }

    [Fact]
    public async Task Changing_who_contributes_moves_the_rows_to_them()
    {
        var (group, friend, groceries) = await Flat();
        var third = await CreateNewUser();
        await JoinGroup(group, third);
        var agreement = await Agreements.Create(new ContributionAgreementRequest
        {
            GroupId = group,
            ContributorId = Me.Id,
            Amount = 90m,
            StartMonth = November,
            CategoryIds = [groceries],
            ParticipantIds = [friend.Id, third.Id]
        }, Ct);
        await Spend(group, groceries, friend.Id, 90m, November);

        await Agreements.Update(agreement.Id, agreement.Details with { ContributorId = third.Id }, Ct);

        var balances = await Balances(group);
        Assert.Equal(-90m, balances[third.Id]);
        Assert.Equal(90m, balances[friend.Id]);
        Assert.Equal(0m, balances[Me.Id]);
    }

    /// <summary>A row kept through a change of currency takes the new one, as a new row would.</summary>
    [Fact]
    public async Task Changing_the_currency_moves_the_rows_it_keeps_to_it()
    {
        var (group, friend, groceries) = await Flat();
        var agreement = await Commit(group, groceries, friend, 500m);
        var expense = await Spend(group, groceries, friend.Id, 200m, November);
        var before = Assert.Single(await Adjustments(group));

        // An API write only takes the group's currency, so the spending and the agreement move
        // to euros together, in one save that recomputes the month.
        var db = GetService<AppDbContext>();
        (await db.Set<Expense>().SingleAsync(row => row.Id == expense.Id, Ct)).Currency = "EUR";
        (await db.Set<ContributionAgreement>().SingleAsync(row => row.Id == agreement.Id, Ct)).Currency = "EUR";
        await db.SaveChangesAsync(Ct);

        var after = Assert.Single(await Adjustments(group));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("EUR", after.Currency);
        Assert.Equal(100m, after.Amount);
    }

    [Fact]
    public async Task A_refund_lowers_what_the_contribution_covered()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);
        await Spend(group, groceries, friend.Id, 200m, November);
        // More than their share of the month, all of it theirs.
        await Transactions.Create(new CreateTransactionRequest
        {
            GroupId = group,
            CategoryId = groceries,
            Amount = -120m,
            DateTime = Day(November),
            Name = "Refund",
            PaidByUserId = friend.Id,
            Splits = [new SplitInput { UserId = friend.Id, Amount = -120m }]
        }, Ct);

        // 80 spent, all of it covered by me.
        var balances = await Balances(group);
        Assert.Equal(-80m, balances[Me.Id]);
        Assert.Equal(80m, balances[friend.Id]);
        Assert.Equal(-20m, Assert.Single(await Adjustments(group)).Amount);
    }

    [Fact]
    public async Task A_months_rows_are_dated_at_its_end_wherever_its_expenses_are()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);

        await Spend(group, groceries, friend.Id, 200m, November);

        Assert.Equal(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero), Assert.Single(await Adjustments(group)).DateTime);
    }

    [Fact]
    public async Task A_category_an_agreement_counts_cannot_be_deleted()
    {
        var (group, friend, groceries) = await Flat();
        await Commit(group, groceries, friend, 500m);

        var refused = await Assert.ThrowsAsync<ConflictException>(() => GetService<ICategoryService>().Delete(groceries, Ct));

        Assert.Equal(ErrorCodes.CategoryInContribution, refused.Code);
    }

    [Fact]
    public void Its_queries_translate_to_PostgreSQL()
    {
        using var db = new PostgreSqlAppDbContext(new DbContextOptionsBuilder<PostgreSqlAppDbContext>()
            .UseNpgsql("Host=localhost;Database=query_translation").Options);

        Assert.Contains("GroupGuest", ContributionAdjustments.Current(db).Include(agreement => agreement.Categories)
            .Include(agreement => agreement.Participants).ToQueryString());
        Assert.NotEmpty(ContributionAdjustments.Eligible(db, new ContributionAgreement(), November).ToQueryString());
    }

    [Fact]
    public void Credits_add_up_to_the_cent()
    {
        var me = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var credits = ContributionAdjustments.Credits(me, 100m,
            new Dictionary<Guid, decimal> { [me] = 100m, [a] = 100m, [b] = 100m });

        // Each other share times 100 / 300: 33.333..., two of them, 66.67 between them.
        Assert.Equal(66.67m, credits.Values.Sum());
        Assert.False(credits.ContainsKey(me));
        Assert.All(credits.Values, credit => Assert.InRange(credit, 33.33m, 33.34m));
    }

    private async Task<(Guid Group, Data.Entities.User Friend, Guid Groceries)> Flat()
    {
        var group = await Groups.CreateGroup(new CreateGroupRequest { Name = "Flat" }, Ct);
        var friend = await CreateNewUser();
        await JoinGroup(group.Id, friend);
        return (group.Id, friend, await CreateEvenCategory(group.Id, "Groceries"));
    }

    private Task<ContributionAgreementResponse> Commit(Guid group, Guid category, Data.Entities.User friend,
        decimal amount, DateOnly? start = null) =>
        Agreements.Create(new ContributionAgreementRequest
        {
            GroupId = group,
            ContributorId = Me.Id,
            Amount = amount,
            StartMonth = start ?? November,
            CategoryIds = [category],
            ParticipantIds = [friend.Id]
        }, Ct);

    /// <summary>Has the guest's link claimed by somebody new, or by <paramref name="claimer"/>.</summary>
    private async Task<Guid> Claim(GroupGuestResponse guest, Data.Entities.User? claimer = null)
    {
        var token = (await GetService<IGuestService>().IssueLink(guest.GroupId, guest.UserId, replace: false, Ct)).Token!;
        using var scope = ServiceProvider.CreateScope();
        if (claimer is null)
        {
            await InitializeCurrentUser(scope.ServiceProvider);
        }
        else
        {
            scope.ServiceProvider.GetRequiredService<ICurrentUserInitializer>().Initialize(
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Data.Entities.User>().SingleAsync(user => user.Id == claimer.Id, Ct));
        }

        await scope.ServiceProvider.GetRequiredService<IInvitationService>().Claim(token, Ct);
        // This test's own context read the agreement before the claim.
        foreach (var entry in GetService<AppDbContext>().ChangeTracker.Entries().Where(entry => entry.Entity is ContributionAgreement or Data.Entities.Transaction or TransactionSplit).ToList())
        {
            entry.State = EntityState.Detached;
        }

        return scope.ServiceProvider.GetRequiredService<ICurrentUser>().User.Id;
    }

    private async Task Repay(Guid group, Guid from, Guid to, decimal amount)
    {
        var db = GetService<AppDbContext>();
        var people = await db.Set<Data.Entities.User>().Where(user => user.Id == from || user.Id == to).ToDictionaryAsync(user => user.Id, Ct);
        db.Add((await db.Set<Data.Entities.Group>().SingleAsync(row => row.Id == group, Ct))
            .SettlementBetween(people[from], people[to], amount, Day(December), Me, TransactionSource.Manual));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Expense> Spend(Guid group, Guid category, Guid payer, decimal amount, DateOnly month) =>
        await Transactions.Create(new CreateTransactionRequest
        {
            GroupId = group,
            CategoryId = category,
            Amount = amount,
            DateTime = Day(month),
            Name = "Groceries",
            PaidByUserId = payer
        }, Ct);

    private static DateTimeOffset Day(DateOnly month) => new(month.Year, month.Month, 10, 12, 0, 0, TimeSpan.Zero);

    private async Task<Dictionary<Guid, decimal>> Balances(Guid group)
    {
        var balances = await (await Groups.GetGroupNetBalance(group, Ct)).ToListAsync(Ct);
        Assert.Equal(0m, balances.Sum(balance => balance.Balance));
        return balances.ToDictionary(balance => balance.UserId, balance => balance.Balance);
    }

    private Task<List<ContributionAdjustment>> Adjustments(Guid group) =>
        GetService<AppDbContext>().Set<ContributionAdjustment>().AsNoTracking()
            .Where(adjustment => adjustment.GroupId == group)
            .ToListAsync(Ct);

    private Task<Guid> LastExpense(Guid group) =>
        GetService<AppDbContext>().Set<Expense>()
            .Where(expense => expense.GroupId == group)
            .Select(expense => expense.Id)
            .SingleAsync(Ct);
}
