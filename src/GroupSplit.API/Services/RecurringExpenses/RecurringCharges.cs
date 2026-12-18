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
/// The payer's bank against the occurrences of their repeating expenses: linking the charge
/// that is an occurrence, and saying so when none came.
/// </summary>
/// <remarks>
/// Only for a payer with a bank linked. The bank wins: an occurrence is created on its
/// predicted day, and when a row of the payer's bank turns out to be it, the expense takes
/// the bank's day and amount. An occurrence no row has been linked to seven days after its
/// day is marked <see cref="OccurrenceBankCheck.NotSeen"/>, and two of those in a row pause
/// the repeating expense.
/// </remarks>
public interface IRecurringCharges
{
    /// <summary>Links what a sync of this connection brought in. Run after each sync.</summary>
    Task MatchForConnection(Guid connectionId, CancellationToken ct = default);

    /// <summary>Links what can be linked for every payer with an occurrence still open.</summary>
    Task MatchAll(CancellationToken ct = default);

    /// <summary>Marks the occurrences whose window has closed without a charge.</summary>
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
        var (from, to) = Span(Today);
        List<Guid> payers;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            payers = await Open(context, from, to)
                .Where(expense => context.Set<BankConnection>().Any(connection => connection.UserId == expense.UserId))
                .Select(expense => expense.UserId)
                .Distinct()
                .ToListAsync(ct);
        }

        foreach (var payer in payers)
        {
            await MatchFor(payer, ct);
        }
    }

    /// <summary>Every occurrence of this payer's that a waiting row is clearly the charge for.</summary>
    internal async Task MatchFor(Guid payerId, CancellationToken ct)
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
        var rows = await context.Set<BankTransaction>().AsNoTracking()
            .Where(row => row.Account.Connection.UserId == payerId
                          && row.Status == BankTransactionStatus.New
                          && row.Amount > 0
                          && (row.AuthorizedDate ?? row.Date) >= first
                          && (row.AuthorizedDate ?? row.Date) <= last)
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

        var recurringIds = occurrences.Select(expense => expense.RecurringExpenseId!.Value).Distinct().ToList();
        var schedules = await context.Set<RecurringExpense>().AsNoTracking()
            .Where(recurring => recurringIds.Contains(recurring.Id))
            .Select(recurring => new { recurring.Id, recurring.AmountVaries, recurring.NameDrifts, recurring.Template })
            .ToListAsync(ct);
        var created = await context.Set<Expense>()
            .Where(expense => expense.RecurringExpenseId != null && recurringIds.Contains(expense.RecurringExpenseId.Value))
            .Select(expense => new { Recurring = expense.RecurringExpenseId!.Value, expense.Amount, expense.MerchantId })
            .ToListAsync(ct);
        var series = schedules.ToDictionary(recurring => recurring.Id, recurring =>
        {
            var template = JsonSerializer.Deserialize<RecurringExpenseRequest>(recurring.Template, RecurringExpenseService.Json)!;
            var mine = created.Where(expense => expense.Recurring == recurring.Id).ToList();
            return new Series(
                recurring.AmountVaries || mine.Select(expense => expense.Amount).Distinct().Count() > 1,
                mine.Select(expense => expense.MerchantId).Append(template.MerchantId).OfType<Guid>().ToHashSet(),
                template.Amount,
                recurring.NameDrifts);
        });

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

        var knownMerchant = row.MerchantId is { } merchant &&
                            (merchant == occurrence.MerchantId || series.Merchants.Contains(merchant));
        var samePlace = knownMerchant ||
                        (row.MerchantId is null || occurrence.MerchantId is null) &&
                        DuplicateMatcher.ReadsLike(row, occurrence);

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
    /// Links the row as the payer, after moving the expense to the bank's day and amount and
    /// dividing the new amount the way the occurrence was divided. One save.
    /// </summary>
    private async Task Link(Guid payerId, Guid occurrenceId, Guid rowId, CancellationToken ct)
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
                .ForGroup(PushNotificationKind.ExpenseChanged, expense.GroupId, payerId, ct);
        }

        await FollowThePrice(services, expense, row.Amount, ct);
        expense.DateTime = Midday(row.AuthorizedDate ?? row.Date);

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
    /// The series is the payer's expenses in the group under its merchant or name, however
    /// they were entered, as well as its own occurrences: one set up from the bank after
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
                .Where(other => other.GroupId == recurring.GroupId && other.UserId == expense.UserId &&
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
            template.Splits = Scale([.. typed.Select(share => (share.UserId, share.Amount))], was, charged);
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
            await splitter.WriteSplitsAsync(expense, Scale(shares, previous, amount), ct);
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
    /// Shares scaled from one total to another, each rounded to the cent, with whatever the
    /// rounding leaves on the largest share so they still add up.
    /// </summary>
    internal static List<SplitInput> Scale(IReadOnlyList<(Guid UserId, decimal Amount)> shares, decimal from, decimal to)
    {
        var scaled = shares
            .Select(share => Math.Round(share.Amount * to / from, 2, MidpointRounding.AwayFromZero))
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
    }

    /// <summary>
    /// Marks one occurrence not seen, when its payer's bank has been read since its window
    /// closed, and pauses its repeating expense when the one before it was not seen either.
    /// </summary>
    /// <remarks>
    /// Only a bank that was linked by the occurrence's day and has synced since: a broken or
    /// newly linked connection is no evidence that a charge did not happen.
    /// </remarks>
    private async Task Flag(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var occurrence = await context.Set<Expense>()
            .Include(expense => expense.RecurringExpense)
            .FirstAsync(expense => expense.Id == id, ct);

        var day = Day(occurrence);
        var linkedBy = Midnight(day.AddDays(1));
        var syncedAfter = Midnight(day.AddDays(WindowDays + 1));
        var watched = await context.Set<BankConnection>().AnyAsync(connection =>
            connection.UserId == occurrence.UserId &&
            connection.Status == BankConnectionStatus.Active &&
            connection.LinkedAt < linkedBy &&
            connection.LastSyncedAt >= syncedAfter, ct);

        if (!watched)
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

    private static int DaysApart(BankTransaction row, Expense occurrence) =>
        Math.Abs((row.AuthorizedDate ?? row.Date).DayNumber - Day(occurrence).DayNumber);

    private static DateOnly Day(Expense expense) => DateOnly.FromDateTime(expense.DateTime.UtcDateTime);

    private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>Midday UTC, as occurrences are dated, so the day reads the same everywhere.</summary>
    private static DateTimeOffset Midday(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
}
