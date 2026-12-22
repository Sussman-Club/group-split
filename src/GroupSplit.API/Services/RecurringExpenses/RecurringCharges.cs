using System.Text.Json;
using GroupSplit.API.Errors;
using GroupSplit.API.Services.Banking;
using GroupSplit.API.Services.Push;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.RecurringExpenses;

/// <summary>
/// The payer's bank against their repeating expenses: linking the charge that is an
/// occurrence, saying so when none came, and filing the charges of the ones the bank showed.
/// </summary>
/// <remarks>
/// <para>
/// Only for a payer with a bank linked. The bank wins: an occurrence is created on its
/// predicted day, and when a row of the payer's bank turns out to be it, the expense takes
/// the bank's day and amount. An occurrence no row has been linked to seven days after its
/// day is marked <see cref="OccurrenceBankCheck.NotSeen"/>, and two of those in a row pause
/// the repeating expense.
/// </para>
/// <para>
/// A series nobody set up is found in the bank (<see cref="IRecurringSeries"/>): when a
/// waiting row is its next charge and the ones before it went to the same group in the same
/// category, the series becomes a repeating expense of its own
/// (<see cref="RecurringExpense.FromBank"/>). Its expenses are filed from its charges as they
/// come, that one first, and none is created ahead of the bank. A charge may come from any
/// member's bank: whoever's card it was is its payer, and the next ones are expected from them.
/// One charge of a few times the usual amount pays that many months at once, and the months it
/// covers are not expected. When an expected charge does not come, the payer is told, and two
/// in a row pause it, as two occurrences not seen do.
/// </para>
/// </remarks>
public interface IRecurringCharges
{
    /// <summary>
    /// Links and files what a sync of this connection brought in, and finds the series it
    /// continues. Run after each sync.
    /// </summary>
    Task MatchForConnection(Guid connectionId, CancellationToken ct = default);

    /// <summary>
    /// The same for every payer with a recent row waiting: what a sync's own run missed, or
    /// failed at, is caught by the daily run.
    /// </summary>
    Task MatchAll(CancellationToken ct = default);

    /// <summary>
    /// Marks the occurrences whose window has closed without a charge, and the expected
    /// charges of the ones found in the bank that did not come.
    /// </summary>
    Task FlagNotSeen(CancellationToken ct = default);
}

/// <inheritdoc cref="IRecurringCharges"/>
/// <remarks>
/// A row is linked to an occurrence without asking only when nothing else could be meant:
/// the same currency, its day (authorised where the bank knows it) within
/// <see cref="WindowDays"/> of the occurrence's either way, the same merchant when both name
/// one (otherwise names that read alike, as <see cref="DuplicateMatcher"/> compares them),
/// and the same amount -- or within <see cref="VariableShare"/> of it for a repeating expense
/// whose amounts have varied. The closest day wins, then the closest amount; a tie, or a row
/// two occurrences both want, is left to the inbox's own suggestions. Linking goes through
/// <see cref="IInboxService.Link"/> as the payer, so the row leaves the inbox exactly as it
/// does when a person links it.
/// </remarks>
internal sealed class RecurringCharges(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<RecurringCharges> logger) : IRecurringCharges
{
    /// <summary>How many days either side of an occurrence's day its charge can land.</summary>
    internal const int WindowDays = 7;

    /// <summary>How far a varying bill's charge can be from the occurrence's amount.</summary>
    internal const decimal VariableShare = 0.25m;

    /// <summary>How close a charge under a new name has to be to a drifting series' amount.</summary>
    internal const decimal DriftShare = 0.01m;

    /// <summary>
    /// How far back an occurrence is still looked at: a charge that posts late, after the
    /// occurrence was marked not seen, still links and clears the mark.
    /// </summary>
    private const int LookBackDays = 45;

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    public async Task MatchForConnection(Guid connectionId, CancellationToken ct = default)
    {
        Guid? owner;
        await using (var scope = scopes.CreateAsyncScope())
        {
            owner = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<BankConnection>()
                .Where(connection => connection.Id == connectionId)
                .Select(connection => (Guid?)connection.UserId)
                .FirstOrDefaultAsync(ct);
        }

        if (owner is { } payerId)
        {
            await MatchFor(payerId, ct);
        }
    }

    public async Task MatchAll(CancellationToken ct = default)
    {
        // Nothing can be linked, filed or found without a row waiting, and none older than
        // the oldest occurrence still looked at is wanted.
        var since = Today.AddDays(-LookBackDays - WindowDays);
        List<Guid> payers;
        await using (var scope = scopes.CreateAsyncScope())
        {
            payers = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<BankTransaction>()
                .Where(row => row.Status == BankTransactionStatus.New && row.AutoFiledAt == null && row.Amount > 0 &&
                              (row.AuthorizedDate ?? row.Date) >= since)
                .Select(row => row.Account.Connection.UserId)
                .Distinct()
                .ToListAsync(ct);
        }

        foreach (var payer in payers)
        {
            await MatchFor(payer, ct);
        }
    }

    /// <summary>
    /// Every occurrence of this payer's that a waiting row is clearly the charge for, then the
    /// series their waiting rows continue, then the charges of the repeating expenses found in
    /// their bank.
    /// </summary>
    internal async Task MatchFor(Guid payerId, CancellationToken ct)
    {
        await LinkOccurrences(payerId, ct);
        await Find(payerId, ct);
        await FileFromBank(payerId, ct);
    }

    private async Task LinkOccurrences(Guid payerId, CancellationToken ct)
    {
        List<(Guid Occurrence, Guid Row)> pairs;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            pairs = await Pairs(context, payerId, ct);
        }

        foreach (var (occurrence, row) in pairs)
        {
            try
            {
                await Link(payerId, occurrence, row, ct);
            }
            catch (DomainException e)
            {
                // The payer has left the group, a departed member's share would move: the
                // row stays in the inbox, where a person can decide.
                logger.LogInformation(e, "Bank row {Row} was not linked to occurrence {Occurrence}.", row, occurrence);
            }
        }
    }

    private async Task<List<(Guid Occurrence, Guid Row)>> Pairs(AppDbContext context, Guid payerId, CancellationToken ct)
    {
        var (from, to) = Span(Today);
        var occurrences = await Open(context, from, to)
            .Where(expense => expense.UserId == payerId)
            .AsNoTracking()
            .ToListAsync(ct);

        if (occurrences.Count == 0)
        {
            return [];
        }

        var first = occurrences.Min(Day).AddDays(-WindowDays);
        var last = occurrences.Max(Day).AddDays(WindowDays);
        var rows = await Waiting(context, payerId)
            .Where(row => (row.AuthorizedDate ?? row.Date) >= first && (row.AuthorizedDate ?? row.Date) <= last)
            .ToListAsync(ct);

        if (rows.Count == 0)
        {
            return [];
        }

        var rowIds = rows.Select(row => row.Id).ToList();
        var dismissed = (await context.Set<BankMatchDismissal>()
                .Where(dismissal => rowIds.Contains(dismissal.BankTransactionId))
                .Select(dismissal => new { dismissal.BankTransactionId, dismissal.TransactionId })
                .ToListAsync(ct))
            .Select(pair => (pair.BankTransactionId, pair.TransactionId))
            .ToHashSet();

        var series = await SeriesOf(context,
            [.. occurrences.Select(expense => expense.RecurringExpenseId!.Value).Distinct()], ct);

        var picks = new List<(Guid Occurrence, Guid Row)>();
        foreach (var occurrence in occurrences)
        {
            var ranked = rows
                .Where(row => !dismissed.Contains((row.Id, occurrence.Id)) &&
                              Qualifies(row, occurrence, series[occurrence.RecurringExpenseId!.Value]))
                .Select(row => (Row: row, Days: DaysApart(row, occurrence), Off: Math.Abs(row.Amount - occurrence.Amount)))
                .OrderBy(candidate => candidate.Days)
                .ThenBy(candidate => candidate.Off)
                .ToList();

            if (ranked.Count == 0 ||
                ranked.Count > 1 && ranked[1].Days == ranked[0].Days && ranked[1].Off == ranked[0].Off)
            {
                continue;
            }

            picks.Add((occurrence.Id, ranked[0].Row.Id));
        }

        // A row two occurrences both want is the payer's to place.
        return picks.GroupBy(pick => pick.Row).Where(same => same.Count() == 1).Select(same => same.Single()).ToList();
    }

    /// <summary>What matching needs to know about each of these repeating expenses.</summary>
    private static async Task<Dictionary<Guid, Series>> SeriesOf(AppDbContext context, List<Guid> recurringIds,
        CancellationToken ct)
    {
        var schedules = await context.Set<RecurringExpense>().AsNoTracking()
            .Where(recurring => recurringIds.Contains(recurring.Id))
            .Select(recurring => new { recurring.Id, recurring.AmountVaries, recurring.NameDrifts, recurring.Template })
            .ToListAsync(ct);
        var created = await context.Set<Expense>()
            .Where(expense => expense.RecurringExpenseId != null && recurringIds.Contains(expense.RecurringExpenseId.Value))
            .Select(expense => new { Recurring = expense.RecurringExpenseId!.Value, expense.Amount, expense.MerchantId })
            .ToListAsync(ct);

        return schedules.ToDictionary(recurring => recurring.Id, recurring =>
        {
            var template = Read(recurring.Template);
            var mine = created.Where(expense => expense.Recurring == recurring.Id).ToList();
            return new Series(
                recurring.AmountVaries || mine.Select(expense => expense.Amount).Distinct().Count() > 1,
                mine.Select(expense => expense.MerchantId).Append(template.MerchantId).OfType<Guid>().ToHashSet(),
                template.Amount,
                recurring.NameDrifts);
        });
    }

    /// <summary>
    /// Sets up, as found in the bank, each series a waiting row of the payer's is the next
    /// charge of, when the ones before it were filed in one category.
    /// </summary>
    /// <remarks>
    /// Oldest row first, each in a scope of its own: once one row has set its series up, a
    /// later row of the same series is covered by it and not found again.
    /// </remarks>
    private async Task Find(Guid payerId, CancellationToken ct)
    {
        var since = Today.AddDays(-RecurringSeries.LatestWithinDays);
        List<BankTransaction> rows;
        await using (var scope = scopes.CreateAsyncScope())
        {
            rows = await Waiting(scope.ServiceProvider.GetRequiredService<AppDbContext>(), payerId)
                .Where(row => row.Date >= since)
                .OrderBy(row => row.Date)
                .ThenBy(row => row.Id)
                .ToListAsync(ct);
        }

        foreach (var row in rows)
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<AppDbContext>();
            if (await services.GetRequiredService<IRecurringSeries>().ForRow(row, payerId, ct) is not { } seen ||
                !await InOneCategory(context, [.. seen.Earlier.TakeLast(RecurringSeries.FewestInARow)], ct))
            {
                continue;
            }

            var payer = await context.Set<User>().FirstAsync(user => user.Id == payerId, ct);
            services.GetRequiredService<ICurrentUserInitializer>().Initialize(payer);
            try
            {
                var found = await services.GetRequiredService<IRecurringExpenseService>()
                    .FromBank(seen, row.AuthorizedDate ?? row.Date, ct);

                // From now on the app files these unasked, so the payer is told once.
                await services.GetRequiredService<PushNotificationQueue>()
                    .ForGroup(PushNotificationKind.RecurringFoundInBank, seen.GroupId, Guid.Empty, ct, found.Id, [payerId]);
                await context.SaveChangesAsync(ct);
                logger.LogInformation("Bank row {Row} continues a series in group {Group}; repeating expense {Recurring} set up from the bank.",
                    row.Id, seen.GroupId, found.Id);
            }
            catch (DomainException e)
            {
                // The payer has left the group, the rule the last ones used no longer applies:
                // the row stays in the inbox, where a person can decide.
                logger.LogInformation(e, "Bank row {Row} continues a series, which could not be set up.", row.Id);
            }
        }
    }

    /// <summary>
    /// Whether these expenses are all in one category, so the next one can be filed there
    /// unasked. Not whether they were divided alike: a rule's weights change when somebody's
    /// income does, and the next one is divided the way the latest was.
    /// </summary>
    internal static async Task<bool> InOneCategory(AppDbContext context, List<Guid> expenseIds, CancellationToken ct)
    {
        var categories = await context.Set<Expense>().AsNoTracking()
            .Where(expense => expenseIds.Contains(expense.Id))
            .Select(expense => expense.CategoryId)
            .ToListAsync(ct);

        return categories.Count == expenseIds.Count && categories.Distinct().Count() == 1;
    }

    /// <summary>
    /// Files the charges that waiting rows clearly are of the payer's repeating expenses
    /// found in the bank, each as the next expense of its own.
    /// </summary>
    /// <remarks>
    /// One charge each per round, so a series with two waiting -- the month before was not
    /// synced in time -- files both, the older first.
    /// </remarks>
    private async Task FileFromBank(Guid payerId, CancellationToken ct)
    {
        for (var round = 0; round < MostRounds; round++)
        {
            List<(Guid Recurring, Guid Row, DateOnly Expected, int Months)> pairs;
            await using (var scope = scopes.CreateAsyncScope())
            {
                pairs = await BankPairs(scope.ServiceProvider.GetRequiredService<AppDbContext>(), payerId, ct);
            }

            if (pairs.Count == 0)
            {
                return;
            }

            var filed = 0;
            foreach (var (recurring, row, expected, months) in pairs)
            {
                try
                {
                    await FileCharge(payerId, recurring, row, expected, months, ct);
                    filed++;
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Another run filed this charge first.
                    return;
                }
                catch (DomainException e)
                {
                    logger.LogInformation(e, "Bank row {Row} was not filed for repeating expense {Recurring}.", row, recurring);
                }
            }

            // Whatever was refused would be refused again.
            if (filed == 0)
            {
                return;
            }
        }
    }

    private const int MostRounds = 12;

    /// <summary>How far back a payer's own expenses say they pay a merchant elsewhere.</summary>
    private const int PaysElsewhereDays = 400;

    /// <summary>
    /// For each running repeating expense found in the bank of a group the payer is in, the
    /// waiting row of theirs that is clearly its next charge, with the day it was expected on.
    /// </summary>
    /// <remarks>
    /// Matched as an occurrence on its expected day would be (<see cref="Qualifies"/>). That
    /// day is the first of its schedule from its next one on that is within
    /// <see cref="WindowDays"/> of the row: a month the bank showed nothing for is passed
    /// over. The earliest expected day wins, then the closest day, then the closest amount;
    /// a tie, or a row two of them want, is left to the payer.
    /// <para>
    /// One somebody else has been paying is not taken from this payer's bank when they pay
    /// its merchant in another group: that charge is their own subscription.
    /// </para>
    /// </remarks>
    private static async Task<List<(Guid Recurring, Guid Row, DateOnly Expected, int Months)>> BankPairs(AppDbContext context,
        Guid payerId, CancellationToken ct)
    {
        var schedules = (await Running(context)
                .Where(recurring => recurring.FromBank && recurring.Group.Users.Any(user => user.Id == payerId))
                .AsNoTracking()
                .ToListAsync(ct))
            .Select(recurring => (Recurring: recurring, Template: Read(recurring.Template)))
            .ToList();

        if (schedules.Count == 0)
        {
            return [];
        }

        var since = Midnight(schedules.Min(schedule => schedule.Recurring.NextOn).AddDays(-PaysElsewhereDays));
        var elsewhere = await context.Set<Expense>().AsNoTracking()
            .Where(expense => expense.UserId == payerId && expense.DateTime >= since && expense.Amount > 0)
            .Select(expense => new { expense.GroupId, expense.MerchantId, expense.Name })
            .ToListAsync(ct);
        schedules = [.. schedules.Where(schedule => schedule.Template.PaidByUserId == payerId || !elsewhere.Any(expense =>
            expense.GroupId != schedule.Recurring.GroupId &&
            (schedule.Template.MerchantId is not null && expense.MerchantId == schedule.Template.MerchantId ||
             RecurringSeries.Normalized(expense.Name) == RecurringSeries.Normalized(schedule.Template.Name))))];

        if (schedules.Count == 0)
        {
            return [];
        }

        var first = schedules.Min(schedule => schedule.Recurring.NextOn).AddDays(-WindowDays);
        var rows = await Waiting(context, payerId)
            .Where(row => (row.AuthorizedDate ?? row.Date) >= first)
            .ToListAsync(ct);

        if (rows.Count == 0)
        {
            return [];
        }

        var series = await SeriesOf(context, [.. schedules.Select(schedule => schedule.Recurring.Id)], ct);
        var picks = new List<(Guid Recurring, Guid Row, DateOnly Expected, int Months)>();
        foreach (var (recurring, template) in schedules)
        {
            var ranked = rows
                .Select(row =>
                {
                    var expected = Recurrence.OnOrAfter(recurring.StartsOn, recurring.Frequency,
                        Later(recurring.NextOn, (row.AuthorizedDate ?? row.Date).AddDays(-WindowDays)));
                    var charge = new Expense
                    {
                        EnteredById = recurring.EnteredById,
                        Source = TransactionSource.Schedule,
                        Name = template.Name,
                        MerchantId = template.MerchantId,
                        Currency = template.Currency ?? row.Currency,
                        Amount = template.Amount,
                        DateTime = Midday(expected)
                    };
                    var months = Qualifies(row, charge, series[recurring.Id]) ? 1
                        : recurring.Frequency == RepeatFrequency.Monthly ? MonthsAtOnce(row, charge, series[recurring.Id])
                        : 0;
                    return (Row: row, Expected: expected, Charge: charge, Months: months);
                })
                .Where(candidate => candidate.Months > 0)
                .Select(candidate => (candidate.Row, candidate.Expected, Days: DaysApart(candidate.Row, candidate.Charge),
                    Off: Math.Abs(candidate.Row.Amount - template.Amount * candidate.Months), candidate.Months))
                .OrderBy(candidate => candidate.Expected)
                .ThenBy(candidate => candidate.Days)
                .ThenBy(candidate => candidate.Months)
                .ThenBy(candidate => candidate.Off)
                .ToList();

            if (ranked.Count == 0 ||
                ranked.Count > 1 && ranked[1].Expected == ranked[0].Expected && ranked[1].Days == ranked[0].Days &&
                ranked[1].Months == ranked[0].Months && ranked[1].Off == ranked[0].Off)
            {
                continue;
            }

            picks.Add((recurring.Id, ranked[0].Row.Id, ranked[0].Expected, ranked[0].Months));
        }

        return picks.GroupBy(pick => pick.Row).Where(same => same.Count() == 1).Select(same => same.Single()).ToList();
    }

    /// <summary>
    /// Creates the expense for the charge expected on <paramref name="expected"/>, as the
    /// daily job creates an occurrence, then links the row to it, which gives it the bank's
    /// day and amount.
    /// </summary>
    /// <remarks>
    /// Moving <see cref="RecurringExpense.NextOn"/> past the expected day is saved with the
    /// expense, and is a concurrency token, so a charge is filed once however many runs see it.
    /// A charge from another member's bank makes them its payer, and the payer of the ones
    /// still to come. One that pays <paramref name="months"/> at once is filed as one expense
    /// of its full amount, and the next charge is expected after the months it covers; its
    /// amount is not the new price.
    /// </remarks>
    private async Task FileCharge(Guid payerId, Guid recurringId, Guid rowId, DateOnly expected, int months,
        CancellationToken ct)
    {
        Guid occurrenceId;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<AppDbContext>();
            var recurring = await context.Set<RecurringExpense>()
                .Include(r => r.EnteredBy)
                .FirstAsync(r => r.Id == recurringId, ct);
            services.GetRequiredService<ICurrentUserInitializer>().Initialize(recurring.EnteredBy);

            var next = expected;
            for (var month = 0; month < months; month++)
            {
                next = Recurrence.After(recurring.StartsOn, recurring.Frequency, next);
            }

            recurring.NextOn = next;
            recurring.Problem = null;
            recurring.MissedOn = null;
            var template = Read(recurring.Template);
            if (template.PaidByUserId != payerId)
            {
                template.PaidByUserId = payerId;
                recurring.Template = JsonSerializer.Serialize(template, RecurringExpenseService.Json);
            }

            occurrenceId = (await services.GetRequiredService<ITransactionService>()
                .CreateOccurrence(template.On(expected), recurring.Id, ct)).Id;
        }

        await Link(payerId, occurrenceId, rowId, ct, followThePrice: months == 1);
    }

    /// <summary>What matching needs to know about one repeating expense.</summary>
    /// <param name="AmountVaries">Flagged as varying when it was set up, or its occurrences' amounts differ.</param>
    /// <param name="Merchants">Every merchant its template or its occurrences have named.</param>
    /// <param name="Amount">Its template's amount: what the next occurrence will be.</param>
    /// <param name="NameDrifts">Its charges come under more than one name.</param>
    internal sealed record Series(bool AmountVaries, IReadOnlySet<Guid> Merchants, decimal Amount, bool NameDrifts);

    /// <summary>Whether <paramref name="row"/> can be the charge for <paramref name="occurrence"/>.</summary>
    /// <remarks>
    /// The place first: a merchant the series has already been charged by, or -- when the row
    /// or the occurrence names none -- names that read alike. Then the amount: the same, or
    /// within <see cref="VariableShare"/> for a series whose amounts vary or a row from a
    /// merchant the series knows, which is how a subscription's price rise arrives. A series
    /// whose name drifts also takes a row of any name within <see cref="DriftShare"/> of its
    /// amount.
    /// </remarks>
    internal static bool Qualifies(BankTransaction row, Expense occurrence, Series series)
    {
        if (!string.Equals(row.Currency, occurrence.Currency, StringComparison.OrdinalIgnoreCase) ||
            DaysApart(row, occurrence) > WindowDays)
        {
            return false;
        }

        var samePlace = SamePlace(row, occurrence, series, out var knownMerchant);

        if (samePlace &&
            (row.Amount == occurrence.Amount ||
             (series.AmountVaries || knownMerchant) &&
             Math.Abs(row.Amount - occurrence.Amount) <= Math.Abs(occurrence.Amount) * VariableShare))
        {
            return true;
        }

        return series.NameDrifts && Math.Abs(row.Amount - series.Amount) <= Math.Abs(series.Amount) * DriftShare;
    }

    /// <summary>
    /// A merchant the series has already been charged by, or -- when the row or the
    /// occurrence names none -- names that read alike.
    /// </summary>
    private static bool SamePlace(BankTransaction row, Expense occurrence, Series series, out bool knownMerchant)
    {
        knownMerchant = row.MerchantId is { } merchant &&
                        (merchant == occurrence.MerchantId || series.Merchants.Contains(merchant));
        return knownMerchant ||
               (row.MerchantId is null || occurrence.MerchantId is null) && DuplicateMatcher.ReadsLike(row, occurrence);
    }

    /// <summary>
    /// How many months <paramref name="row"/> pays at once when it is a few times the
    /// occurrence's amount from the same place -- an insurer paid ahead -- or 0 when it is not.
    /// </summary>
    /// <remarks>
    /// Between 2 and <see cref="MostMonthsAtOnce"/>, and within a quarter of one month's
    /// amount of that many: 504.74 against 126.29 is four months.
    /// </remarks>
    internal static int MonthsAtOnce(BankTransaction row, Expense occurrence, Series series)
    {
        if (occurrence.Amount <= 0 ||
            !string.Equals(row.Currency, occurrence.Currency, StringComparison.OrdinalIgnoreCase) ||
            DaysApart(row, occurrence) > WindowDays ||
            !SamePlace(row, occurrence, series, out _))
        {
            return 0;
        }

        var ratio = row.Amount / occurrence.Amount;
        var months = (int)Math.Round(ratio, MidpointRounding.AwayFromZero);
        return months is >= 2 and <= MostMonthsAtOnce && Math.Abs(ratio - months) <= VariableShare ? months : 0;
    }

    /// <summary>A year paid at once is the most one charge is taken to cover.</summary>
    internal const int MostMonthsAtOnce = 12;

    /// <summary>
    /// Links the row as the payer, after moving the expense to the bank's day and amount and
    /// dividing the new amount the way the occurrence was divided. One save.
    /// </summary>
    private async Task Link(Guid payerId, Guid occurrenceId, Guid rowId, CancellationToken ct,
        bool followThePrice = true)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = services.GetRequiredService<AppDbContext>();
        var payer = await context.Set<User>().FirstAsync(user => user.Id == payerId, ct);
        services.GetRequiredService<ICurrentUserInitializer>().Initialize(payer);

        var expense = await context.Set<Expense>()
            .Include(occurrence => occurrence.Splits)
            .Include(occurrence => occurrence.Group)
            .Include(occurrence => occurrence.RecurringExpense)
            .FirstAsync(occurrence => occurrence.Id == occurrenceId, ct);
        var row = await context.Set<BankTransaction>().FirstAsync(candidate => candidate.Id == rowId, ct);

        if (row.Amount != expense.Amount)
        {
            await Redivide(services, expense, row.Amount, ct);
            await services.GetRequiredService<PushNotificationQueue>()
                .ForGroup(PushNotificationKind.ExpenseChanged, expense.GroupId, payerId, ct, expense.Id);
        }

        if (followThePrice)
        {
            await FollowThePrice(services, expense, row.Amount, ct);
        }

        expense.DateTime = Midday(row.AuthorizedDate ?? row.Date);
        row.AutoFiledAt = clock.GetUtcNow();

        // Saves all of the above with the link, and marks the occurrence confirmed.
        await services.GetRequiredService<IInboxService>()
            .Link(row.Id, new LinkBankTransactionRequest { TransactionId = expense.Id }, ct);

        logger.LogInformation("Linked bank row {Row} to occurrence {Occurrence} of repeating expense {Recurring}.",
            row.Id, expense.Id, expense.RecurringExpenseId);
    }

    /// <summary>
    /// The bank charged something other than what the repeating expense says it costs, so
    /// the occurrences still to come take the bank's amount. When the two expenses of the
    /// series before this one cost exactly what it said -- a fixed price, not a bill that
    /// varies -- the payer is told the price changed; a varying bill follows its charges
    /// quietly.
    /// </summary>
    /// <remarks>
    /// The series is the group's expenses under its merchant or name, whoever paid them and
    /// however they were entered, as well as its own occurrences: one set up from the bank after
    /// months of the same charge has a history before its first occurrence.
    /// </remarks>
    private static async Task FollowThePrice(IServiceProvider services, Expense expense, decimal charged,
        CancellationToken ct)
    {
        var recurring = expense.RecurringExpense!;
        var template = JsonSerializer.Deserialize<RecurringExpenseRequest>(recurring.Template, RecurringExpenseService.Json)!;
        if (template.Amount == charged)
        {
            return;
        }

        // Far enough back for two of them, whatever the frequency.
        var since = expense.DateTime.AddDays(recurring.Frequency switch
        {
            RepeatFrequency.Weekly => -25,
            RepeatFrequency.Monthly => -100,
            _ => -800
        });
        var name = RecurringSeries.Normalized(template.Name);
        var before = (await services.GetRequiredService<AppDbContext>().Set<Expense>().AsNoTracking()
                .Where(other => other.GroupId == recurring.GroupId &&
                                other.Id != expense.Id && other.Amount > 0 &&
                                other.DateTime >= since && other.DateTime < expense.DateTime)
                .Select(other => new { other.RecurringExpenseId, other.MerchantId, other.Name, other.Amount, other.DateTime })
                .ToListAsync(ct))
            .Where(other => other.RecurringExpenseId == recurring.Id ||
                            template.MerchantId is not null && other.MerchantId == template.MerchantId ||
                            RecurringSeries.Normalized(other.Name) == name)
            .OrderByDescending(other => other.DateTime)
            .Select(other => other.Amount)
            .Take(2)
            .ToList();
        var fixedPrice = before.Count == 2 && before.All(amount => amount == template.Amount);

        var was = template.Amount;
        template.Amount = charged;
        if (template.Splits is { } typed)
        {
            template.Splits = Scale([.. typed.Select(share => (share.UserId, share.Amount))], was, charged, expense.Currency);
        }

        recurring.Template = JsonSerializer.Serialize(template, RecurringExpenseService.Json);

        if (fixedPrice)
        {
            recurring.PreviousAmount = was;
            await services.GetRequiredService<PushNotificationQueue>()
                .ForGroup(PushNotificationKind.RecurringPriceChanged, recurring.GroupId, Guid.Empty, ct,
                    recurring.Id, [expense.UserId]);
        }
    }

    /// <summary>
    /// The occurrence at a new amount, divided as it was: a rule, a category or the group's
    /// even split divides it again, and shares somebody typed are scaled in proportion.
    /// </summary>
    /// <remarks>
    /// Its own path on purpose. An ordinary edit to the amount alone keeps the shares and is
    /// refused when they no longer add up (see <c>UpdateTransactionRequest.Splits</c>); here
    /// the app knows how the occurrence was divided, because it divided it.
    /// </remarks>
    private static async Task Redivide(IServiceProvider services, Expense expense, decimal amount, CancellationToken ct)
    {
        var splitter = services.GetRequiredService<IExpenseSplitter>();
        var departed = await services.GetRequiredService<IGroupParticipants>().DepartedOn(expense, ct);
        var template = JsonSerializer.Deserialize<RecurringExpenseRequest>(expense.RecurringExpense!.Template,
            RecurringExpenseService.Json)!;

        var byRule = expense.IsPersonal ||
                     template.Splits is null && await splitter.DivisionCameFromItsRule(expense, ct);
        var previous = expense.Amount;
        var shares = expense.Splits.Select(split => (split.UserId, split.Amount)).ToList();

        expense.Amount = amount;

        if (!byRule)
        {
            await splitter.WriteSplitsAsync(expense, Scale(shares, previous, amount, expense.Currency), ct);
        }
        else if (expense.SplitRuleVersionId is { } version)
        {
            await splitter.WriteSplitsByRuleAsync(expense, version, ct);
        }
        else
        {
            await splitter.WriteSplitsAsync(expense, null, ct);
        }

        DepartedPositions.RefuseIfMoved(departed, expense, expense.GroupId);
    }

    /// <summary>
    /// Shares scaled from one total to another, each rounded to what the currency has, with whatever the
    /// rounding leaves on the largest share so they still add up.
    /// </summary>
    internal static List<SplitInput> Scale(IReadOnlyList<(Guid UserId, decimal Amount)> shares, decimal from, decimal to,
        string currency)
    {
        var places = CurrencyPrecision.DecimalPlaces(currency);
        var scaled = shares
            .Select(share => Math.Round(share.Amount * to / from, places, MidpointRounding.AwayFromZero))
            .ToList();

        if (scaled.Count > 0)
        {
            var largest = shares.Select((share, i) => (share.Amount, i)).MaxBy(share => Math.Abs(share.Amount)).i;
            scaled[largest] += to - scaled.Sum();
        }

        return [.. shares.Select((share, i) => new SplitInput { UserId = share.UserId, Amount = scaled[i] })];
    }

    public async Task FlagNotSeen(CancellationToken ct = default)
    {
        var today = Today;
        var closedBefore = Midnight(today.AddDays(-WindowDays));
        var from = Midnight(today.AddDays(-LookBackDays));

        List<Guid> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            due = await Open(context, from, closedBefore)
                .Where(expense => expense.BankCheck == OccurrenceBankCheck.None)
                .OrderBy(expense => expense.DateTime)
                .Select(expense => expense.Id)
                .ToListAsync(ct);
        }

        foreach (var id in due)
        {
            await Flag(id, ct);
        }

        await FlagMissed(ct);
    }

    /// <summary>
    /// For each running one found in the bank whose expected charge's window has closed:
    /// the charge did not come.
    /// </summary>
    /// <remarks>
    /// Runs after the day's rows were filed, so a charge that came is already filed and has
    /// moved <see cref="RecurringExpense.NextOn"/> on.
    /// </remarks>
    private async Task FlagMissed(CancellationToken ct)
    {
        var closedBefore = Today.AddDays(-WindowDays);
        List<Guid> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await Running(scope.ServiceProvider.GetRequiredService<AppDbContext>())
                .Where(recurring => recurring.FromBank && recurring.NextOn < closedBefore)
                .Select(recurring => recurring.Id)
                .ToListAsync(ct);
        }

        foreach (var id in due)
        {
            try
            {
                await Miss(id, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // A charge was filed for it, or another run marked it, meanwhile.
            }
        }
    }

    /// <summary>
    /// Records that the charge expected on its next day did not come, when its payer's bank
    /// has been read since, and moves on to the one after; the second in a row pauses it.
    /// </summary>
    private async Task Miss(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var recurring = await context.Set<RecurringExpense>().FirstAsync(r => r.Id == id, ct);
        var payerId = Read(recurring.Template).PaidByUserId!.Value;
        var day = recurring.NextOn;

        if (!await Watched(context, payerId, day, ct))
        {
            return;
        }

        var again = recurring.MissedOn is { } missed &&
                    Recurrence.After(recurring.StartsOn, recurring.Frequency, missed) == day;
        recurring.MissedOn = day;
        recurring.NextOn = Recurrence.After(recurring.StartsOn, recurring.Frequency, day);
        if (again)
        {
            recurring.PausedAt = clock.GetUtcNow();
            recurring.PausedForNoCharge = true;
        }

        await scope.ServiceProvider.GetRequiredService<PushNotificationQueue>()
            .ForGroup(PushNotificationKind.RecurringChargeNotSeen, recurring.GroupId, Guid.Empty, ct,
                recurring.Id, [payerId]);
        await context.SaveChangesAsync(ct);

        logger.LogInformation("Repeating expense {Recurring} found in the bank had no charge around {Day}{Paused}.",
            recurring.Id, day, again ? "; paused" : "");
    }

    /// <summary>
    /// Whether the user's bank was linked by <paramref name="day"/> and has synced since its
    /// window closed: a broken or newly linked connection is no evidence that a charge did
    /// not happen.
    /// </summary>
    private static Task<bool> Watched(AppDbContext context, Guid userId, DateOnly day, CancellationToken ct)
    {
        var linkedBy = Midnight(day.AddDays(1));
        var syncedAfter = Midnight(day.AddDays(WindowDays + 1));
        return context.Set<BankConnection>().AnyAsync(connection =>
            connection.UserId == userId &&
            connection.Status == BankConnectionStatus.Active &&
            connection.LinkedAt < linkedBy &&
            connection.LastSyncedAt >= syncedAfter, ct);
    }

    /// <summary>
    /// Marks one occurrence not seen, when its payer's bank has been read since its window
    /// closed, and pauses its repeating expense when the one before it was not seen either.
    /// </summary>
    private async Task Flag(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var occurrence = await context.Set<Expense>()
            .Include(expense => expense.RecurringExpense)
            .FirstAsync(expense => expense.Id == id, ct);

        if (!await Watched(context, occurrence.UserId, Day(occurrence), ct))
        {
            return;
        }

        occurrence.BankCheck = OccurrenceBankCheck.NotSeen;

        var recurring = occurrence.RecurringExpense!;
        var before = await context.Set<Expense>()
            .Where(expense => expense.RecurringExpenseId == recurring.Id && expense.DateTime < occurrence.DateTime)
            .OrderByDescending(expense => expense.DateTime)
            .Select(expense => (OccurrenceBankCheck?)expense.BankCheck)
            .FirstOrDefaultAsync(ct);

        if (before == OccurrenceBankCheck.NotSeen && recurring.StoppedAt is null && recurring.PausedAt is null)
        {
            recurring.PausedAt = clock.GetUtcNow();
            recurring.PausedForNoCharge = true;
        }

        await scope.ServiceProvider.GetRequiredService<PushNotificationQueue>()
            .ForGroup(PushNotificationKind.RecurringChargeNotSeen, occurrence.GroupId, Guid.Empty, ct,
                recurring.Id, [occurrence.UserId]);
        await context.SaveChangesAsync(ct);

        logger.LogInformation("Occurrence {Occurrence} of repeating expense {Recurring} was not seen in the bank{Paused}.",
            occurrence.Id, recurring.Id, recurring.PausedForNoCharge ? "; paused" : "");
    }

    /// <summary>
    /// Occurrences dated in the span that still wait for their charge: not confirmed, and not
    /// held by a row the bank still stands behind.
    /// </summary>
    private static IQueryable<Expense> Open(AppDbContext context, DateTimeOffset from, DateTimeOffset to) =>
        context.Set<Expense>()
            .Where(expense => expense.RecurringExpenseId != null
                              && expense.BankCheck != OccurrenceBankCheck.Confirmed
                              && expense.DateTime >= from
                              && expense.DateTime < to
                              && (expense.BankTransactionId == null
                                  || expense.BankTransaction!.RemovedAt != null
                                  || expense.BankTransaction.Status == BankTransactionStatus.Superseded));

    /// <summary>The occurrences still matched: back <see cref="LookBackDays"/>, and up to a window ahead.</summary>
    private static (DateTimeOffset From, DateTimeOffset To) Span(DateOnly today) =>
        (Midnight(today.AddDays(-LookBackDays)), Midnight(today.AddDays(WindowDays + 1)));

    /// <summary>The payer's bank rows a person has not dealt with and the app has not filed before.</summary>
    private static IQueryable<BankTransaction> Waiting(AppDbContext context, Guid payerId) =>
        context.Set<BankTransaction>().AsNoTracking()
            .Where(row => row.Account.Connection.UserId == payerId
                          && row.Status == BankTransactionStatus.New
                          && row.AutoFiledAt == null
                          && row.Amount > 0);

    private static IQueryable<RecurringExpense> Running(AppDbContext context) =>
        context.Set<RecurringExpense>().Where(recurring => recurring.StoppedAt == null && recurring.PausedAt == null);

    private static RecurringExpenseRequest Read(string template) =>
        JsonSerializer.Deserialize<RecurringExpenseRequest>(template, RecurringExpenseService.Json)!;

    private static DateOnly Later(DateOnly a, DateOnly b) => a > b ? a : b;

    private static int DaysApart(BankTransaction row, Expense occurrence) =>
        Math.Abs((row.AuthorizedDate ?? row.Date).DayNumber - Day(occurrence).DayNumber);

    private static DateOnly Day(Expense expense) => DateOnly.FromDateTime(expense.DateTime.UtcDateTime);

    private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>Midday UTC, as occurrences are dated, so the day reads the same everywhere.</summary>
    private static DateTimeOffset Midday(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
}
