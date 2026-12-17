using GroupSplit.API.Endpoints;
using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services;
using GroupSplit.API.Services.Banking;
using GroupSplit.API.Services.PersonalData;
using GroupSplit.AppHost.Test.Base;
using Aspire.Hosting.Testing;
using GroupSplit.Data;
using GroupSplit.Data.PostgreSQL;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.AppHost.Test.Data;

/// <summary>
/// Every read the app makes, run against the real database.
/// </summary>
/// <remarks>
/// The unit suite runs these same services on EF's in-memory provider, which evaluates on
/// the client whatever it cannot translate rather than refusing. So a query Npgsql rejects
/// passes there and 500s in production -- which is exactly what
/// <c>GET /invitations</c> did: it ordered by a member of a projected record, and the
/// in-memory provider sorted the objects it had already built while Npgsql could not
/// translate the constructor call at all.
/// <para>
/// These assert nothing about the rows. Executing the query is the assertion: a query that
/// does not translate throws before it returns anything, and every one of these would have
/// been red.
/// </para>
/// </remarks>
public class QueryTranslationTest(AppHostFixture appHost) : IAsyncLifetime
{
    private readonly AppHostFixture _appHost = appHost;

    private ServiceProvider? _services;
    private IServiceScope? _scope;

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private T Service<T>() where T : notnull => _scope!.ServiceProvider.GetRequiredService<T>();

    /// <summary>
    /// The production service list over a context pointed at the real database, with one
    /// of the seeded users signed in. Registered through <see cref="DomainServiceExtensions"/>
    /// rather than by hand, so this cannot cover a different set of services than runs.
    /// </summary>
    public async ValueTask InitializeAsync()
    {
        await _appHost.SeedAsync();

        var connectionString = await _appHost.Application.GetConnectionStringAsync("db", Ct);

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddDbContext<AppDbContext, PostgreSqlAppDbContext>(
            options => options.UseNpgsql(connectionString));
        services.AddDomainServices();
        services.AddDistributedMemoryCache();
        services.AddHybridCache();

        // These tests execute inbox queries, not attachment operations. InboxService still
        // needs the attachment service in its production graph, so provide the same inert
        // storage dependency as the API endpoint test host.
        services.AddSingleton<Amazon.S3.IAmazonS3>(Moq.Mock.Of<Amazon.S3.IAmazonS3>());
        services.Configure<ReceiptStorageOptions>(options => options.BucketName = "receipts-test");

        _services = services.BuildServiceProvider();
        _scope = _services.CreateScope();

        var context = Service<AppDbContext>();

        // Somebody who is actually in a shared group, so the queries have rows to walk rather
        // than short-circuiting on a scope of their personal group alone.
        var user = await context.Set<User>()
            .Where(candidate => candidate.Email != null &&
                                candidate.Groups.Any(group => group.Id != candidate.Id))
            .OrderBy(candidate => candidate.Email)
            .FirstAsync(Ct);

        Service<ICurrentUserInitializer>().Initialize(user);
    }

    public async ValueTask DisposeAsync()
    {
        _scope?.Dispose();

        if (_services is not null)
        {
            await _services.DisposeAsync();
        }
    }

    /// <summary>The seeded "Home" group, the shared group with the most seeded expenses.</summary>
    private static readonly Guid SeededHome = Guid.Parse("12345678-9ABC-DEF0-1234-56789ABCDEF0");

    /// <remarks>
    /// A seeded group, by id. Any shared group of theirs used to do, unordered, and that
    /// could be one another test had just made for itself: the guest added here once landed
    /// in DoubleSubmitTest's group, which then split its dinner three ways (#612).
    /// </remarks>
    private async Task<Guid> AGroupOfTheirs()
    {
        var groups = await Service<IGroupService>().GetAllGroups(Ct);

        return await groups.Where(group => group.Id == SeededHome).Select(group => group.Id).SingleAsync(Ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task A_groups_pending_invitations_translate()
    {
        await Service<IInvitationService>().ForGroup(await AGroupOfTheirs(), Ct);
    }

    /// <summary>
    /// The guest routes, over the real database: adding one without a link, issuing one,
    /// the listing, and removing them -- whose balance check, rule pruning and end-of-row
    /// write all go through the filtered guest table.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_guest_routes_translate()
    {
        var group = await AGroupOfTheirs();
        var guests = Service<IGuestService>();

        var added = Assert.Single(await guests.Add(group, new AddGuestsRequest { Names = ["Translation guest"] }, Ct));

        Assert.True((await guests.IssueLink(group, added.UserId, replace: false, Ct)).HasLink);
        Assert.Contains(await guests.ForGroup(group, Ct), guest => guest.UserId == added.UserId);

        await Service<IGroupService>().RemoveGroupMember(group, added.UserId, Ct);

        Assert.DoesNotContain(await guests.ForGroup(group, Ct), guest => guest.UserId == added.UserId);
    }

    /// <summary>
    /// Past members, which now leave out a claimed guest's stand-in by asking the history --
    /// a subquery over the events beside the ledger's four.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task A_groups_past_members_translate()
    {
        await (await Service<IGroupService>().GetGroupPastMembers(await AGroupOfTheirs(), Ct)).ToListAsync(Ct);
    }

    /// <summary>The cross-group plan, which now carries who among the people is a guest.</summary>
    [Fact(Timeout = 120_000)]
    public async Task The_cross_group_plan_translates()
    {
        await Service<ISettlementService>().GetPlan(Ct);
    }

    /// <summary>
    /// Both join-link projections, and the write between them: the group's own view of its
    /// link, and the view somebody following one gets. Each is a constructor call reaching
    /// through two navigations, which is the shape that does not translate.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_join_link_projections_translate()
    {
        var links = Service<IJoinLinkService>();
        var group = await AGroupOfTheirs();

        await links.ForGroup(group, Ct);

        var made = await links.Create(group, Ct);

        await links.ForGroup(group, Ct);
        await links.Describe(made.Token, Ct);

        await links.Revoke(group, Ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task The_cross_group_position_translates()
    {
        await Service<IGroupService>().GetPosition(Ct);
    }

    /// <summary>
    /// A group's ledger: the merged listing, its filters, and the two correlated subqueries
    /// behind the running balance.
    /// </summary>
    /// <remarks>
    /// The balance column is the reason this test matters more than it used to. It is a
    /// pair of aggregate subqueries per row, each correlated on a two-part comparison over
    /// the date and the id -- exactly the shape the in-memory provider evaluates on the
    /// client without complaining and Npgsql either translates or refuses outright.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task A_groups_ledger_translates()
    {
        var group = await AGroupOfTheirs();
        var activity = await Service<IGroupService>().GetGroupActivity(group, Ct);
        var me = Service<ICurrentUser>().User.Id;

        // Through the endpoint's own filtering, ordering and projection, which is where the
        // shape that has to translate actually lives.
        foreach (var kind in new ActivityKind?[] { null, ActivityKind.Expense, ActivityKind.Transfer })
        {
            var page = await activity
                .ApplyFilter(new ActivityFilter(
                    From: DateTimeOffset.UtcNow.AddYears(-1),
                    To: DateTimeOffset.UtcNow,
                    Kind: kind,
                    Search: "a"))
                .ApplySort(new SortRequest(), GroupApi.ActivitySort)
                .SelectLedgerDto(me)
                .ToPageAsync(new PageRequest(), Ct);

            await activity.WithRunningBalances(me, page.Items, Ct);
        }
    }

    /// <summary>
    /// The home page's feed: everything in every group the caller is in, plus their own,
    /// with the group name and their share on each row.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_cross_group_activity_feed_translates()
    {
        var activity = await Service<IGroupService>().GetUserActivity(Ct);
        var me = Service<ICurrentUser>().User.Id;

        await activity
            .OrderByDescending(transaction => transaction.DateTime)
            .ThenByDescending(transaction => transaction.Id)
            .SelectUserActivityDto(me)
            .ToPageAsync(new PageRequest(), Ct);
    }

    /// <summary>
    /// Every member balance in every group the caller is in, which is what the cross-group
    /// settlement plan is computed from.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task Every_group_balance_translates_in_one_read()
    {
        await (await Service<IGroupService>().GetAllGroupNetBalances(Ct)).ToListAsync(Ct);
    }

    /// <summary>
    /// The settlement plan and the history behind it, both of which reach through a
    /// transfer's splits to name the other end.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_cross_group_settlement_plan_translates()
    {
        await Service<ISettlementService>().GetPlan(Ct);

        await (await Service<ISettlementService>().GetHistory(Ct))
            .OrderByDescending(settlement => settlement.DateTime)
            .ToPageAsync(new PageRequest(), Ct);
    }

    /// <summary>
    /// Through a day, both sums leave out expenses after it and keep every settlement --
    /// a type test on the discriminator inside each correlated subquery, which the
    /// in-memory provider evaluates without ever asking whether SQL can.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_balances_and_the_plan_through_a_day_translate()
    {
        var cutoff = new Cutoff(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-30), -240);

        await (await Service<IGroupService>().GetGroupNetBalance(await AGroupOfTheirs(), cutoff, Ct)).ToListAsync(Ct);
        await (await Service<IGroupService>().GetAllGroupNetBalances(cutoff, Ct)).ToListAsync(Ct);
        await Service<ISettlementService>().GetPlan(cutoff, Ct);
    }

    /// <summary>
    /// What a settlement covers: the previous day its payer settled through, and
    /// the payer's balance through this one.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task A_settlements_coverage_translates()
    {
        var anyTransfer = await Service<AppDbContext>().Set<Transfer>()
            .Select(transfer => transfer.Id)
            .FirstOrDefaultAsync(Ct);

        await Service<ISettlementService>().GetCoverage(anyTransfer, -240, Ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task A_groups_own_expense_listing_translates()
    {
        var expenses = await Service<ITransactionService>().InGroup(await AGroupOfTheirs(), Ct);

        await expenses
            .ApplyFilter(new TransactionFilter())
            .ApplySort(new SortRequest(), TransactionApi.Sort)
            .ToPageAsync(new PageRequest(), Ct);
    }

    /// <summary>
    /// The totals, a currency at a time (#320): a <c>GROUP BY</c> over the expenses, one over
    /// the projected share rows -- a member of a projected record, which is the shape that
    /// broke <c>GET /invitations</c> -- and the monthly series grouped by month and currency
    /// across a join.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_totals_by_currency_translate()
    {
        var transactions = Service<ITransactionService>();
        var me = Service<ICurrentUser>().User.Id;

        await (await transactions.List(Ct)).ToSummaryAsync(new TransactionFilter(), Ct);
        await (await transactions.InGroup(await AGroupOfTheirs(), Ct)).ToSummaryAsync(new TransactionFilter(), Ct);

        foreach (var owedOnly in new[] { false, true })
        {
            await (await transactions.Shares(Ct)).ToShareSummaryAsync(
                await transactions.List(Ct), new TransactionFilter(), me, owedOnly, Ct);
        }

        // The household month uses a half-open UTC interval and aggregates paid by currency.
        var from = new DateTimeOffset(2026, 3, 1, 5, 0, 0, TimeSpan.Zero);
        var until = new DateTimeOffset(2026, 4, 1, 4, 0, 0, TimeSpan.Zero);
        var localMonth = (await transactions.InGroup(await AGroupOfTheirs(), Ct))
            .Where(e => e.DateTime >= from && e.DateTime < until);
        await localMonth.ToCategorySpendingAsync(new GroupSpendingFilter(), me, Ct);
        await localMonth.Where(e => e.UserId == me).GroupBy(e => e.Currency)
            .Select(g => new { Currency = g.Key, Total = g.Sum(e => e.Amount) }).ToListAsync(Ct);
        var months = await transactions.MonthlyExposure(new TransactionFilter(), Ct);

        Assert.All(months, month => Assert.Equal(months[0].Currency, month.Currency));
    }

    /// <summary>
    /// The inbox listing, through the endpoint's own sort and projection. It is the only
    /// read in the app that orders by a <c>DateOnly</c>, projects an enum through a nested
    /// conditional, and reaches two navigations deep for the account and its institution --
    /// each of which the in-memory provider would happily evaluate on the client.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_inbox_listing_translates()
    {
        var rows = await Service<IInboxService>().List(new InboxFilter(), Ct);

        await rows
            .ApplySort(new SortRequest(), InboxApi.Sort)
            .SelectDto()
            .ToPageAsync(new PageRequest(), Ct);
    }

    /// <summary>
    /// Every key the inbox offers, in both directions. A key that does not translate is a
    /// 500 the moment somebody clicks that column, and nothing else would catch it.
    /// </summary>
    /// <remarks>
    /// The date key is the one to watch: it orders by the authorized date falling back to
    /// the posting one, so what has to translate is a <c>COALESCE</c> of two date columns in
    /// an <c>ORDER BY</c> -- which the in-memory provider would sort on the client.
    /// </remarks>
    [Theory(Timeout = 120_000)]
    [InlineData("date")]
    [InlineData("amount")]
    [InlineData("merchant")]
    public async Task Every_inbox_sort_key_translates(string key)
    {
        var rows = await Service<IInboxService>().List(new InboxFilter(), Ct);

        foreach (var descending in new[] { true, false })
        {
            await rows
                .ApplySort(new SortRequest(key, descending), InboxApi.Sort)
                .SelectDto()
                .ToPageAsync(new PageRequest(), Ct);
        }
    }

    /// <summary>
    /// The merchant reads, scoped to the caller: a place is theirs through an expense they
    /// can read or a row their bank imported, and the count beside it is of their own
    /// transactions there -- two correlated subqueries over the group-membership one.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_callers_merchants_translate()
    {
        var merchants = Service<IMerchantService>();

        var everything = await (await merchants.List(null, Ct)).ToListAsync(Ct);
        await (await merchants.List("li", Ct)).ToListAsync(Ct);

        // The seeded user has spent at seeded shops, so the single read has a row to find.
        Assert.NotEmpty(everything);
        Assert.Equal(everything[0].Id, (await merchants.Get(everything[0].Id, Ct)).Id);
    }

    /// <summary>
    /// The receipts already on an expense: the caller's groups read as a list of ids, then
    /// an OR between that list and the payer, beside two subqueries for the receipt and its
    /// files.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_added_receipts_page_translates()
    {
        await Service<ReceiptInboxService>().Page(ReceiptInboxListStatus.Added, "a", null, null,
            new PageRequest(), Ct);
    }

    /// <summary>
    /// The personal data export, every part of it. Each list is a separate read over the
    /// caller's visible groups and expenses, and none of them runs until it is enumerated.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_personal_data_export_translates()
    {
        var export = await Service<IPersonalDataReader>().Read(Ct);

        await export.Groups.ToListAsync(Ct);
        await export.Memberships.ToListAsync(Ct);
        await export.Transactions.ToListAsync(Ct);
        await export.People.ToListAsync(Ct);
        await export.Categories.ToListAsync(Ct);
        await export.Receipts.ToListAsync(Ct);
        await export.BankConnections.ToListAsync(Ct);
        await export.BankAccounts.ToListAsync(Ct);
        await export.BankTransactions.ToListAsync(Ct);
        await export.SettlementRequests.ToListAsync(Ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task The_inbox_summary_translates()
    {
        await Service<IInboxService>().Summary(withDuplicates: true, Ct);
    }

    /// <summary>
    /// The candidates behind a duplicate suggestion: the caller's own expenses over a window
    /// of days, and the pairs they have already said no to.
    /// </summary>
    /// <remarks>
    /// The row is never saved. What is being asked is whether the two reads the matcher
    /// makes translate, and they are the same reads whether the row is in the database or
    /// held in a hand.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task The_expenses_a_bank_row_could_already_be_translate()
    {
        var row = new BankTransaction
        {
            ProviderTransactionId = "translation-check",
            Date = DateOnly.FromDateTime(DateTime.UtcNow),
            Amount = 20m,
            Description = "LIDL 1234",
            RawJson = "{}",
            ImportedAt = DateTimeOffset.UtcNow
        };

        await Service<IDuplicateMatcher>().ExpensesLike([row], Ct);
    }

    /// <summary>
    /// The other direction, which reads the imported rows still waiting. It compares the
    /// authorised date falling back to the posting one, so the predicate is a coalesce
    /// against a <c>date</c> column rather than a plain column comparison.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_waiting_rows_an_expense_could_already_be_translate()
    {
        var expense = await Service<AppDbContext>().Set<Expense>()
            .Where(candidate => candidate.UserId == Service<ICurrentUser>().User.Id)
            .OrderBy(candidate => candidate.Id)
            .FirstAsync(Ct);

        await Service<IDuplicateMatcher>().RowsLike(expense, Ct);
    }

    /// <summary>
    /// The linked banks, which the account page and the inbox both read. Nothing is linked
    /// in the seed data, so this is purely about the query holding together.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_linked_banks_translate()
    {
        await Service<IBankConnectionService>().Mine(Ct);
    }

    /// <summary>
    /// Who a group may record money against: its members, and the addresses it has invited
    /// and is waiting on.
    /// </summary>
    /// <remarks>
    /// One query over the users with an OR across two relationships -- a skip navigation to
    /// the groups, and an exists over the guests -- which is the shape the in-memory
    /// provider is happiest to evaluate on the client and Npgsql has to turn into a real
    /// predicate. Every expense written in a group goes through it, so it failing to
    /// translate would be every split, not one screen.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task A_groups_participants_translate()
    {
        var group = await AGroupOfTheirs();
        var participants = Service<IGroupParticipants>();

        var people = await participants.Of(group).ToListAsync(Ct);

        await participants.IdsOf(group, Ct);
        await participants.Find(group, people[0].Id, Ct);
        await participants.IsGuest(group, people[0].Id, Ct);
    }

    /// <summary>
    /// The members listing, which is the participants above plus the flag that says which
    /// of them have joined -- a second reach through the same skip navigation, inside a
    /// constructor call.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_members_listing_translates()
    {
        var group = await AGroupOfTheirs();

        var people = await Service<IGroupParticipants>()
            .Describe(await Service<IGroupService>().GetGroupMembers(group, Ct), group)
            .ToListAsync(Ct);

        Assert.NotEmpty(people);
    }

    /// <summary>
    /// The invitee's own list, which is a join between two sets under a constructor call.
    /// </summary>
    /// <remarks>
    /// <c>GET /invitations</c> is the query this whole test class was written for: it once
    /// ordered by a member of a projected record, passed on the in-memory provider because
    /// that one sorts the objects it has already built, and failed on Npgsql, which cannot
    /// translate the constructor at all. It answers a different question now -- the
    /// invitations whose links this account has opened -- and it is the same shape, so it
    /// gets the same guard.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task The_invitations_I_have_opened_translate()
    {
        var group = await AGroupOfTheirs();
        var invitations = Service<IInvitationService>();

        var pending = await invitations.Invite(group,
            new InviteToGroupRequest { Names = ["Translation check"] }, Ct);

        // Opening one is what puts it in the list, and the write is a read's side effect --
        // so this covers both halves.
        await invitations.Describe(pending[0].Token, Ct);

        await invitations.Mine(Ct);
    }

    /// <summary>
    /// Stopping a guest's link by the old route, over the real database: the claim page's
    /// read, then the write -- and the shares still add up, because nothing moves.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task Withdrawing_an_invitation_translates_and_keeps_the_shares_adding_up()
    {
        var group = await AGroupOfTheirs();
        var invitations = Service<IInvitationService>();

        var pending = await invitations.ForGroup(group, Ct);

        if (pending.Count == 0)
        {
            pending = await invitations.Invite(group,
                new InviteToGroupRequest { Names = ["Translation check"] }, Ct);
        }

        // The claim page's read, over the real database: a constructor call reaching through
        // two navigations and counting a third, which is the shape that does not translate.
        var described = await invitations.Describe(pending[0].Token, Ct);

        Assert.Equal(group, described.GroupId);

        var closed = await invitations.Withdraw(group, pending[0].Id, Ct);

        Assert.Equal(InvitationOutcome.Withdrawn, closed.Outcome);

        var context = Service<AppDbContext>();

        var transactions = await context.Set<Transaction>()
            .Where(transaction => transaction.GroupId == group)
            .Select(transaction => new
            {
                transaction.Amount,
                Shares = transaction.Splits.Sum(split => split.Amount)
            })
            .ToListAsync(Ct);

        Assert.All(transactions, row => Assert.Equal(row.Amount, row.Shares));
    }

    [Fact(Timeout = 120_000)]
    public async Task The_group_balances_translate()
    {
        var balances = await Service<IGroupService>().GetGroupNetBalance(await AGroupOfTheirs(), Ct);

        await balances.ToListAsync(Ct);
    }

    /// <summary>
    /// The seeder writes expenses that belong to nobody but their payer -- petrol, a
    /// dentist, a birthday present for somebody in the group -- in the payer's personal
    /// group. They are the only rows that exercise the personal ledger end to end.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_seed_data_includes_personal_expenses()
    {
        var context = Service<AppDbContext>();

        var personal = await context.Set<Expense>()
            .Where(expense => expense.GroupId == expense.UserId)
            .Include(expense => expense.Splits)
            .ToListAsync(Ct);

        Assert.NotEmpty(personal);

        // The payer's own group: no category seeded, and nobody to divide with -- one share,
        // the payer's own, for the whole amount.
        Assert.All(personal, expense =>
        {
            Assert.Null(expense.CategoryId);

            var share = Assert.Single(expense.Splits);

            Assert.Equal(expense.UserId, share.UserId);
            Assert.Equal(expense.Amount, share.Amount);
        });
    }

    [Fact(Timeout = 120_000)]
    public async Task The_expense_listing_translates()
    {
        var expenses = await Service<ITransactionService>().List(Ct);

        await expenses.ToListAsync(Ct);
    }

    /// <summary>
    /// The personal half of the listing: expenses in the payer's personal group. A separate
    /// case because the filter compares the group with the payer, and the search clause
    /// reaches the group's name.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_personal_filter_and_the_search_translate()
    {
        var expenses = await Service<ITransactionService>().List(Ct);

        foreach (var personal in new bool?[] { null, true, false })
        {
            await expenses
                .ApplyFilter(new TransactionFilter(Personal: personal, Search: "co"))
                .ToListAsync(Ct);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task Every_expense_sort_key_translates()
    {
        var expenses = await Service<ITransactionService>().List(Ct);

        foreach (var key in new[] { "dateTime", "amount", "name", "category", "group", "paidBy" })
        {
            await expenses
                .ApplySort(new SortRequest(key), TransactionApi.Sort)
                .ToListAsync(Ct);
        }
    }

    /// <summary>
    /// Split rules and the chain of versions behind them: the listing, one rule with its
    /// whole history, and the rewrite a departure performs.
    /// </summary>
    /// <remarks>
    /// The reason this one is here is the downcast. Participants hang off
    /// <c>WeightedSplitRuleVersion</c> and not off the base, so every read of them is
    /// <c>(version as WeightedSplitRuleVersion)!.Participants</c> inside a predicate or an
    /// Include -- a TPH cast the in-memory provider simply runs in memory and Npgsql has to
    /// turn into a discriminator test. Two of those are in the path an expense takes every
    /// time one is created.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task Split_rules_and_their_versions_translate()
    {
        var group = await AGroupOfTheirs();
        var rules = Service<ISplitRuleService>();

        var listed = await (await rules.List(group, Ct)).ToListAsync(Ct);

        // Asserted, unusually for this file, because the two reads below are inside the
        // loop: a seed with no rules in it would pass this test without running them.
        Assert.NotEmpty(listed);

        foreach (var rule in listed)
        {
            await rules.GetDetails(rule.Id, Ct);
            await rules.GetHistory(rule.Id, Ct);
        }

        // The predicate with the downcast in it, which is what takes a departing member out
        // of the rules that name them. Nobody is leaving here -- a user id nothing names
        // matches nothing -- and the query still has to translate to find that out.
        await Service<ISplitRuleRevisions>()
            .WithoutParticipant(group, Guid.NewGuid(), toUserId: null, RuleHandling.Prune, Ct);

        // The listing itself, which is the projection the app reads: a rule's name, whether
        // the group was given it, and -- read off the open version, one table down -- the
        // member it puts the whole amount on.
        await (await rules.List(group, Ct)).SelectDto().ToListAsync(Ct);
    }

    /// <summary>
    /// The rule a group keeps for each of its members, found the way everything finds one:
    /// by the division it stands for.
    /// </summary>
    /// <remarks>
    /// The reads this covers are the ones the in-memory suite is blindest to. Versions are
    /// a table per kind, so "a rule whose open version names this person" is a predicate
    /// across two tables with a downcast in it, and the division every expense is written by
    /// left-joins all five kinds to find out which one it turned out to be. EF's in-memory
    /// provider has no tables at all and answers both from objects it already holds.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task The_rules_a_group_holds_per_member_translate()
    {
        var group = await AGroupOfTheirs();

        var loaded = await Service<AppDbContext>().Set<Group>()
            .Include(candidate => candidate.Users)
            .FirstAsync(candidate => candidate.Id == group, Ct);

        var member = loaded.Users.First();

        // Find-or-create, which the seeder has already run: this is the find, and it is the
        // predicate that reaches through a version into the table of one kind.
        var rule = await Service<IMemberSplitRules>().EnsureFor(loaded, member, Ct);

        Assert.True(rule.BuiltIn);

        // Every version in the group, materialised as whatever kind each turns out to be.
        // The five left joins are the whole of how that question is answered now.
        var versions = await Service<AppDbContext>().Set<SplitRuleVersion>()
            .Include(version => (version as WeightedSplitRuleVersion)!.Participants)
            .Where(version => version.SplitRule.Group.Id == group)
            .ToListAsync(Ct);

        Assert.Contains(versions, version => version is SoleSplitRuleVersion);

        // And the read that asks about one kind alone: the versions a hand-over moves to
        // whoever takes a departing member's place.
        await Service<AppDbContext>().Set<SoleSplitRuleVersion>()
            .Where(version => version.SplitRule.Group.Id == group && version.UserId == member.Id)
            .ToListAsync(Ct);
    }

    /// <summary>
    /// Recording an expense as one member's, on the real database: the rule is named, the
    /// division it stands for is what the expense keeps, and correcting the amount divides
    /// it again by the same one.
    /// </summary>
    /// <remarks>
    /// End to end through the services the API uses, because the parts that could only fail
    /// here are spread across them -- resolving a named rule to its open version, dividing by
    /// a version that lives in a table of its own, and asking afterwards whether the division
    /// an expense holds is one that names a person.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task An_expense_recorded_as_one_members_own_translates()
    {
        var group = await AGroupOfTheirs();

        var loaded = await Service<AppDbContext>().Set<Group>()
            .Include(candidate => candidate.Users)
            .FirstAsync(candidate => candidate.Id == group, Ct);

        var member = loaded.Users.First();

        var theirs = await Service<IMemberSplitRules>().EnsureFor(loaded, member, Ct);

        var transactions = Service<ITransactionService>();

        var expense = await transactions.Create(new CreateTransactionRequest
        {
            Name = "The gym",
            Amount = 60.00m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = group,
            PaidByUserId = member.Id,
            SplitRuleId = theirs.Id
        }, Ct);

        var share = Assert.Single(expense.Splits);

        Assert.Equal(member.Id, share.UserId);
        Assert.Equal(60.00m, share.Amount);

        // Corrected, and divided again by the division it holds rather than handed back to
        // the group's even split.
        var edit = await transactions.GetUpdateModel(expense.Id, Ct);

        Assert.NotNull(edit);

        edit.Amount = 75.00m;

        await transactions.Update(expense.Id, edit, Ct);

        var divided = await Service<AppDbContext>().Set<TransactionSplit>()
            .Where(split => split.TransactionId == expense.Id)
            .ToListAsync(Ct);

        Assert.Equal(75.00m, Assert.Single(divided).Amount);

        // Left as it was found: this suite runs against the seeded database, and an expense
        // nobody recorded has no business staying in a group's ledger.
        await transactions.Delete(expense.Id, Ct);
    }

    /// <summary>
    /// Squaring up, on the real database. The unit suite runs on EF's in-memory provider,
    /// which evaluates on the client whatever it cannot translate rather than refusing.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task Settling_up_translates()
    {
        var group = await AGroupOfTheirs();

        // Whether there is anything to settle depends on the seed, and either answer is a
        // query that ran: the conflict is raised after the balances have been read.
        try
        {
            await Service<ISettlementService>().SettleUp(group, new SettleUpRequest(), Ct);
        }
        catch (ConflictException)
        {
        }
    }

    /// <summary>
    /// The receipt lists paged, searched and dated on the server, the badge's count and the
    /// inbox's matches for many rows at once (#593), on the real database.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task The_receipt_pages_count_and_row_matches_translate()
    {
        var receipts = Service<ReceiptInboxService>();
        IReadOnlyList<ReceiptInboxResponse> waiting = [];
        foreach (var status in Enum.GetValues<ReceiptInboxListStatus>())
        {
            await receipts.Page(status, "a", new DateOnly(2020, 1, 1), new DateOnly(2030, 12, 31), new PageRequest(), Ct);
            var page = await receipts.Page(status, null, null, null, new PageRequest(1, 10), Ct);
            if (status == ReceiptInboxListStatus.Waiting)
            {
                waiting = page.Items;
            }
        }

        await receipts.CountWaiting(Ct);
        await receipts.Matches(new ReceiptInboxMatchesRequest { ReceiptIds = [.. waiting.Select(row => row.Id).DefaultIfEmpty(Guid.NewGuid())] }, Ct);
    }
}
