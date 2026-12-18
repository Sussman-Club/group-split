using System.Text;
using System.Text.Json;
using GroupSplit.API.Services.Banking;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.RecurringExpenses;

/// <summary>A monthly or yearly series an expense or a bank row is the latest of.</summary>
/// <param name="Count">How many times it has come, the latest included.</param>
/// <param name="AmountVaries">The last three were not all the same amount.</param>
/// <param name="NameDrifts">It was found by category and amount, under more than one name.</param>
/// <param name="Earlier">The expenses before the latest, oldest first.</param>
/// <param name="Frequency">Monthly or yearly.</param>
public sealed record RecognizedSeries(Guid GroupId, int Count, bool AmountVaries, bool NameDrifts,
    IReadOnlyList<Guid> Earlier, RepeatFrequency Frequency);

/// <summary>
/// Recognizes monthly and yearly series in what somebody has been paying, so the next
/// charge of one can be filed from the bank on its own (see <see cref="IRecurringCharges"/>).
/// </summary>
/// <remarks>
/// <para>
/// A series is at least <see cref="FewestInARow"/> expenses in one group with the same
/// merchant (or, without one, the same name once case, spacing and punctuation are set
/// aside), each between <see cref="ShortestGap"/> and <see cref="LongestGap"/> days after the
/// one before, the latest within <see cref="LatestWithinDays"/> days. The last
/// <see cref="FewestInARow"/> must be within a quarter of each other; earlier ones may differ
/// more, because a subscription's price rises over the years. A series that typically costs
/// less than <see cref="SmallestAmount"/> is not worth filing on its own.
/// </para>
/// <para>
/// A yearly series needs only <see cref="FewestYearly"/>, each between
/// <see cref="ShortestYearlyGap"/> and <see cref="LongestYearlyGap"/> days after the one
/// before with nothing else from the merchant in between, and within a quarter of each
/// other. Waiting for a third would take two years.
/// </para>
/// <para>
/// Who paid does not matter: in a shared home the phone bill moves from one card to another.
/// Only when the latest is somebody else's than the one before, and that somebody pays the
/// same merchant in another group of theirs, is it taken for their own subscription instead.
/// </para>
/// <para>
/// A merchant the group was charged by twice within <see cref="ShoppingGap"/> days of each
/// other in the last <see cref="ShoppingWithinDays"/> is a shop, not a bill: a supermarket
/// visited about once a month is not a series.
/// </para>
/// <para>
/// Some bills change name: rent from a management company that renamed itself, insurance
/// that comes under the insurer's name one month and the agent's the next. When the
/// merchant-or-name grouping finds no series, a bank charge is grouped again by category
/// instead -- with expenses filed from a bank row only, in the same group with the same
/// payer and category, and within <see cref="DriftSpread"/> of each other in amount -- and
/// the same rules applied. Bank rows only and that narrow an amount are what keep it from
/// pairing a supermarket with an insurer.
/// </para>
/// <para>
/// Expenses a repeating expense created are never evidence. A series a running or paused
/// repeating expense of the group already covers -- same merchant or name, whoever pays it --
/// is not found again. A stopped one only sets aside the expenses dated on or before the day
/// it was stopped: a new rent after a move is found once it has come three times.
/// </para>
/// </remarks>
public interface IRecurringSeries
{
    /// <summary>
    /// The series a waiting bank row would be the latest of when filed, with its owner as the
    /// payer, in whichever of their groups has one, or null when none does.
    /// </summary>
    Task<RecognizedSeries?> ForRow(BankTransaction row, Guid ownerId, CancellationToken ct = default);

    /// <summary>
    /// The series an expense is the latest of, whatever repeating expenses the group has:
    /// what a repeating expense made from it should expect of its charges.
    /// </summary>
    Task<RecognizedSeries?> ForExpense(Expense expense, CancellationToken ct = default);
}

internal sealed class RecurringSeries(AppDbContext context, TimeProvider clock) : IRecurringSeries
{
    internal const int FewestInARow = 3;
    internal const int ShortestGap = 25;
    internal const int LongestGap = 38;
    internal const int LatestWithinDays = 40;
    internal const decimal AmountSpread = 0.25m;
    internal const decimal SmallestAmount = 1.00m;
    internal const decimal DriftSpread = 0.01m;
    internal const int ShoppingGap = 20;
    internal const int ShoppingWithinDays = 180;
    internal const int FewestYearly = 2;
    internal const int ShortestYearlyGap = 350;
    internal const int LongestYearlyGap = 380;

    /// <summary>
    /// How often a series comes: how many it takes, and the fewest and most days between two.
    /// </summary>
    private sealed record Rhythm(RepeatFrequency Frequency, int Fewest, int Shortest, int Longest)
    {
        public static readonly Rhythm Monthly = new(RepeatFrequency.Monthly, FewestInARow, ShortestGap, LongestGap);
        public static readonly Rhythm Yearly = new(RepeatFrequency.Yearly, FewestYearly, ShortestYearlyGap, LongestYearlyGap);

        /// <summary>The ones a merchant's charges are tried against, most telling first.</summary>
        public static readonly Rhythm[] All = [Monthly, Yearly];
    }

    /// <summary>Two years back from the latest: enough to say how many times it has come.</summary>
    private const int LookBackDays = 730;

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    private sealed record Candidate(Guid Id, Guid GroupId, Guid PayerId, Guid? MerchantId, Guid? CategoryId,
        string Name, decimal Amount, string Currency, DateOnly On, TransactionSource Source);

    /// <param name="StoppedOn">Null while it runs or is paused.</param>
    private sealed record Schedule(Guid GroupId, RecurringExpenseRequest Template, DateOnly? StoppedOn);

    public async Task<RecognizedSeries?> ForRow(BankTransaction row, Guid ownerId, CancellationToken ct = default)
    {
        if (row.Amount <= 0)
        {
            return null;
        }

        // What filing it with nothing typed in would make of it.
        var latest = new Candidate(row.Id, Guid.Empty, ownerId, row.MerchantId, null,
            string.IsNullOrWhiteSpace(row.MerchantName) ? BankDescriptions.Readable(row.Description) : row.MerchantName,
            row.Amount, row.Currency, row.Date, TransactionSource.Bank);

        var history = await History(ownerId, null, latest.On, null, ct);
        if (history.Count == 0)
        {
            return null;
        }

        var schedules = await Schedules([.. history.Select(expense => expense.GroupId).Distinct()], ct);
        var today = Today;
        var key = Key(latest);

        RecognizedSeries? best = null;
        foreach (var inGroup in history.GroupBy(expense => expense.GroupId))
        {
            var paysElsewhere = history.Any(expense =>
                expense.GroupId != inGroup.Key && expense.PayerId == ownerId && Key(expense) == key);
            var found = Recognize(latest with { GroupId = inGroup.Key }, [.. inGroup],
                [.. schedules.Where(schedule => schedule.GroupId == inGroup.Key)], today, paysElsewhere);
            if (found is not null && (best is null || Better(found, best)))
            {
                best = found;
            }
        }

        return best;
    }

    public async Task<RecognizedSeries?> ForExpense(Expense expense, CancellationToken ct = default)
    {
        var latest = new Candidate(expense.Id, expense.GroupId, expense.UserId, expense.MerchantId, expense.CategoryId,
            expense.Name, expense.Amount, expense.Currency, DateOnly.FromDateTime(expense.DateTime.UtcDateTime),
            expense.Source);
        if (latest.Amount <= 0)
        {
            return null;
        }

        var history = await History(expense.UserId, expense.GroupId, latest.On, expense.Id, ct);
        return Recognize(latest, history, [], Today, paysElsewhere: false);
    }

    private static bool Better(RecognizedSeries found, RecognizedSeries best) =>
        found.NameDrifts != best.NameDrifts ? !found.NameDrifts : found.Count > best.Count;

    /// <summary>
    /// The expenses up to and including the latest's day that could be earlier ones of its
    /// series, whoever paid them: those of <paramref name="groupId"/>, or without one of every
    /// group <paramref name="memberId"/> is in.
    /// </summary>
    private async Task<List<Candidate>> History(Guid memberId, Guid? groupId, DateOnly latestOn, Guid? latestId,
        CancellationToken ct)
    {
        var since = new DateTimeOffset(latestOn.AddDays(-LookBackDays).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(latestOn.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        return (await context.Set<Expense>().AsNoTracking()
                .Where(expense => (groupId == null
                                      ? expense.Group.Users.Any(user => user.Id == memberId)
                                      : expense.GroupId == groupId)
                                  && expense.Id != latestId
                                  && expense.DateTime >= since
                                  && expense.DateTime < until
                                  && expense.Source != TransactionSource.Schedule
                                  && expense.RecurringExpenseId == null
                                  && expense.Amount > 0)
                .Select(expense => new
                {
                    expense.Id,
                    expense.GroupId,
                    expense.UserId,
                    expense.MerchantId,
                    expense.CategoryId,
                    expense.Name,
                    expense.Amount,
                    expense.Currency,
                    expense.DateTime,
                    expense.Source
                })
                .ToListAsync(ct))
            .Select(expense => new Candidate(expense.Id, expense.GroupId, expense.UserId, expense.MerchantId,
                expense.CategoryId, expense.Name, expense.Amount, expense.Currency,
                DateOnly.FromDateTime(expense.DateTime.UtcDateTime), expense.Source))
            .ToList();
    }

    /// <summary>The repeating expenses of those groups, stopped ones included.</summary>
    private async Task<List<Schedule>> Schedules(List<Guid> groupIds, CancellationToken ct) =>
        (await context.Set<RecurringExpense>().AsNoTracking()
            .Where(recurring => groupIds.Contains(recurring.GroupId))
            .Select(recurring => new { recurring.GroupId, recurring.Template, recurring.StoppedAt })
            .ToListAsync(ct))
        .Select(recurring => new Schedule(recurring.GroupId,
            JsonSerializer.Deserialize<RecurringExpenseRequest>(recurring.Template, RecurringExpenseService.Json)!,
            recurring.StoppedAt is { } stopped ? DateOnly.FromDateTime(stopped.UtcDateTime) : null))
        .ToList();

    /// <param name="history">The other expenses in the latest's group, none after it.</param>
    /// <param name="paysElsewhere">The latest's payer pays its merchant in another group too.</param>
    private static RecognizedSeries? Recognize(Candidate latest, List<Candidate> history, List<Schedule> schedules,
        DateOnly today, bool paysElsewhere)
    {
        var key = Key(latest);
        if (Since(schedules, latest, drift: false) is not { } since)
        {
            return null;
        }

        var same = history.Where(expense => Key(expense) == key).ToList();
        if (Shopping(latest, same))
        {
            return null;
        }

        var earlier = Ending(latest, same.Where(expense => expense.On > since));
        foreach (var rhythm in Rhythm.All)
        {
            if (Run(earlier, today, rhythm) is { } run)
            {
                return run[^2].PayerId != latest.PayerId && paysElsewhere
                    ? null
                    : Found(latest, run, nameDrifts: false, rhythm);
            }
        }

        if (latest.Source != TransactionSource.Bank)
        {
            return null;
        }

        // The same bill under names that keep changing, grouped by category and an amount
        // within a hundredth instead, and only the payer's own: a different name and a
        // different card are too little to go on. Not expenses another name's own series
        // explains.
        var explained = history
            .GroupBy(Key)
            .Where(same => same.Key != key && Run(Dated(same), today, Rhythm.Monthly) is not null)
            .SelectMany(same => same)
            .Select(expense => expense.Id)
            .ToHashSet();
        var pool = history
            .Where(expense => expense.Source == TransactionSource.Bank && expense.CategoryId is not null &&
                              expense.PayerId == latest.PayerId && !explained.Contains(expense.Id))
            .ToList();

        // A row is not in a category until it is filed, so each one its payer's bank charges
        // in this group have is tried.
        var categories = latest.CategoryId is { } category
            ? [category]
            : pool.Select(expense => expense.CategoryId!.Value).Distinct().ToList();

        RecognizedSeries? best = null;
        foreach (var categoryId in categories)
        {
            var asLatest = latest with { CategoryId = categoryId };
            if (Since(schedules, asLatest, drift: true) is not { } after)
            {
                continue;
            }

            var cluster = Clusters([.. pool.Where(expense => expense.CategoryId == categoryId && expense.On > after), asLatest])
                .First(cluster => cluster.Contains(asLatest));
            if (Run(Ending(asLatest, cluster.Where(expense => expense != asLatest)), today, Rhythm.Monthly) is { } drifting &&
                (best is null || drifting.Count > best.Count))
            {
                best = Found(asLatest, drifting, nameDrifts: true, Rhythm.Monthly);
            }
        }

        return best;
    }

    private static RecognizedSeries Found(Candidate latest, List<Candidate> run, bool nameDrifts, Rhythm rhythm) =>
        new(latest.GroupId, run.Count, run.TakeLast(FewestInARow).Select(expense => expense.Amount).Distinct().Count() > 1,
            nameDrifts, [.. run.Where(expense => expense != latest).Select(expense => expense.Id)], rhythm.Frequency);

    /// <summary>
    /// The day on or before which the series' expenses do not count, because a repeating
    /// expense covering it was stopped then; or null when one covering it still runs.
    /// </summary>
    private static DateOnly? Since(List<Schedule> schedules, Candidate latest, bool drift)
    {
        var covering = schedules.Where(schedule => Covers(schedule.Template, latest, drift)).ToList();
        if (covering.Any(schedule => schedule.StoppedOn is null))
        {
            return null;
        }

        return covering.Select(schedule => schedule.StoppedOn!.Value).DefaultIfEmpty(DateOnly.MinValue).Max();
    }

    /// <summary>
    /// Whether the merchant charged twice within <see cref="ShoppingGap"/> days in the
    /// <see cref="ShoppingWithinDays"/> before the latest, the latest included.
    /// </summary>
    private static bool Shopping(Candidate latest, List<Candidate> same)
    {
        var from = latest.On.AddDays(-ShoppingWithinDays);
        var days = same.Where(expense => expense.On >= from).Select(expense => expense.On).Append(latest.On).Order().ToList();
        return days.Zip(days.Skip(1)).Any(pair => pair.Second.DayNumber - pair.First.DayNumber < ShoppingGap);
    }

    private static string Key(Candidate expense) => expense.MerchantId?.ToString() ?? "name:" + Normalized(expense.Name);

    private static List<Candidate> Dated(IEnumerable<Candidate> expenses) =>
        [.. expenses.OrderBy(expense => expense.On).ThenBy(expense => expense.Id)];

    /// <summary>The earlier ones in order, then the latest, which a run is counted back from.</summary>
    private static List<Candidate> Ending(Candidate latest, IEnumerable<Candidate> earlier) =>
        [.. Dated(earlier), latest];

    /// <summary>
    /// Expenses split where the amount jumps by more than <see cref="DriftSpread"/> of the
    /// smallest so far, so each group is within a hundredth of itself.
    /// </summary>
    private static IEnumerable<List<Candidate>> Clusters(IEnumerable<Candidate> expenses)
    {
        var cluster = new List<Candidate>();
        foreach (var expense in expenses.OrderBy(expense => expense.Amount))
        {
            if (cluster.Count > 0 && expense.Amount > cluster[0].Amount * (1 + DriftSpread))
            {
                yield return cluster;
                cluster = [];
            }

            cluster.Add(expense);
        }

        if (cluster.Count > 0)
        {
            yield return cluster;
        }
    }

    /// <summary>
    /// The run in that rhythm that ends with the latest expense, or null when it is not one.
    /// </summary>
    /// <remarks>
    /// Counted back from the latest one expense at a time, so anything else of it in between
    /// ends the run.
    /// </remarks>
    private static List<Candidate>? Run(List<Candidate> ordered, DateOnly today, Rhythm rhythm)
    {
        var latest = ordered[^1];
        if (latest.On < today.AddDays(-LatestWithinDays))
        {
            return null;
        }

        var run = new List<Candidate> { latest };
        for (var i = ordered.Count - 2; i >= 0; i--)
        {
            var gap = run[0].On.DayNumber - ordered[i].On.DayNumber;
            if (gap < rhythm.Shortest || gap > rhythm.Longest ||
                !string.Equals(ordered[i].Currency, latest.Currency, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            run.Insert(0, ordered[i]);
        }

        if (run.Count < rhythm.Fewest)
        {
            return null;
        }

        // The middle one is what it typically costs; of two, the lower.
        var last = run.TakeLast(rhythm.Fewest).Select(expense => expense.Amount).Order().ToList();
        var typical = last[(last.Count - 1) / 2];
        if (last[^1] > last[0] * (1 + AmountSpread) || typical < SmallestAmount)
        {
            return null;
        }

        return run;
    }

    /// <remarks>
    /// A series whose name drifts is covered by one with its category and an amount within
    /// <see cref="DriftSpread"/> too, since its next charge may come under yet another name.
    /// </remarks>
    private static bool Covers(RecurringExpenseRequest template, Candidate latest, bool drift) =>
        template.MerchantId is not null && template.MerchantId == latest.MerchantId ||
        Normalized(template.Name) == Normalized(latest.Name) ||
        drift && template.CategoryId == latest.CategoryId &&
        Math.Abs(template.Amount - latest.Amount) <= latest.Amount * DriftSpread;

    /// <summary>A name with case, spacing and punctuation set aside: "Rent " and "rent." are one.</summary>
    internal static string Normalized(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                text.Append(c);
            }
            else if (text.Length > 0 && text[^1] != ' ')
            {
                text.Append(' ');
            }
        }

        return text.ToString().TrimEnd();
    }
}
