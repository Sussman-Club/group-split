using System.Text;
using System.Text.Json;
using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Jobs;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.RecurringExpenses;

/// <summary>
/// Set up a repeating expense for every monthly series somebody has been typing in by hand.
/// Runs once a day.
/// </summary>
public sealed record DetectRecurringExpenses : IJob;

/// <remarks>
/// <para>
/// A series is at least <see cref="FewestInARow"/> expenses in one group with the same payer
/// and the same merchant (or, without one, the same name once case, spacing and punctuation
/// are set aside), each between <see cref="ShortestGap"/> and <see cref="LongestGap"/> days
/// after the one before, the latest within <see cref="LatestWithinDays"/> days. The last
/// <see cref="FewestInARow"/> must be within a quarter of each other; earlier ones may differ
/// more, because a subscription's price rises over the years. A series that typically costs
/// less than <see cref="SmallestAmount"/> is not worth setting up.
/// </para>
/// <para>
/// Some bills change name: rent from a management company that renamed itself, insurance
/// that comes under the insurer's name one month and the agent's the next. Expenses the
/// merchant-or-name grouping finds no series in are grouped again by category instead --
/// only ones filed from a bank row, in the same group with the same payer and category, and
/// within <see cref="DriftSpread"/> of each other in amount -- and the same rules applied.
/// Bank rows only and that narrow an amount are what keep it from pairing a supermarket with
/// an insurer.
/// </para>
/// <para>
/// Expenses a repeating expense created are never evidence, and a series that any
/// repeating expense of the group already covers -- same payer, same merchant or name,
/// running or stopped -- is left alone. That last part is what makes stopping one the app
/// set up an undo that lasts: the stopped one is kept, so the series stays covered.
/// </para>
/// <para>
/// It is set up through <see cref="IRecurringExpenseService.Detect"/>, as the payer, from the
/// latest expense of the series, which is how somebody repeating that expense would set it
/// up.
/// </para>
/// </remarks>
internal sealed class DetectRecurringExpensesHandler(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<DetectRecurringExpensesHandler> logger) : IJobHandler<DetectRecurringExpenses>
{
    internal static readonly JobSchedule.CronSchedule Schedule = JobSchedule.Cron("37 4 * * *", TimeZoneInfo.Utc);

    internal const int FewestInARow = 3;
    internal const int ShortestGap = 25;
    internal const int LongestGap = 38;
    internal const int LatestWithinDays = 40;
    internal const decimal AmountSpread = 0.25m;
    internal const decimal SmallestAmount = 1.00m;
    internal const decimal DriftSpread = 0.01m;

    /// <summary>Far enough back for the last <see cref="FewestInARow"/> of a series.</summary>
    private const int LookBackDays = LatestWithinDays + LongestGap * (FewestInARow - 1) + 1;

    public async ValueTask HandleAsync(DetectRecurringExpenses job, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

        List<Series> found;
        await using (var scope = scopes.CreateAsyncScope())
        {
            found = await Find(scope.ServiceProvider.GetRequiredService<AppDbContext>(), today, cancellationToken);
        }

        foreach (var series in found)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var payer = await services.GetRequiredService<AppDbContext>().Set<User>()
                    .FirstAsync(user => user.Id == series.PayerId, cancellationToken);
                services.GetRequiredService<ICurrentUserInitializer>().Initialize(payer);

                var created = await services.GetRequiredService<IRecurringExpenseService>()
                    .Detect(series.LatestId, series.AmountVaries, series.NameDrifts, cancellationToken);
                logger.LogInformation("Set up repeating expense {Id} from expense {Expense}'s monthly series.",
                    created.Id, series.LatestId);
            }
            catch (DomainException e)
            {
                // The payer has left the group, or the split no longer applies: nothing to set up.
                logger.LogInformation(e, "Expense {Expense}'s monthly series was not set up.", series.LatestId);
            }
        }
    }

    /// <param name="LatestId">The series' latest expense, which the repeating expense copies.</param>
    internal sealed record Series(Guid PayerId, Guid LatestId, bool AmountVaries, bool NameDrifts);

    private sealed record Candidate(Guid Id, Guid GroupId, Guid PayerId, Guid? MerchantId, Guid? CategoryId,
        string Name, decimal Amount, string Currency, DateOnly On, TransactionSource Source);

    internal static async Task<List<Series>> Find(AppDbContext context, DateOnly today, CancellationToken ct)
    {
        var since = new DateTimeOffset(today.AddDays(-LookBackDays).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var expenses = (await context.Set<Expense>().AsNoTracking()
                .Where(expense => expense.DateTime >= since
                                  && expense.Source != TransactionSource.Schedule
                                  && expense.RecurringExpenseId == null
                                  && expense.Amount > 0
                                  && expense.User.Kind == UserKind.Account)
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

        var runs = new List<(List<Candidate> Run, bool Drift)>();
        var unexplained = new List<Candidate>();
        foreach (var same in expenses.GroupBy(expense => (expense.GroupId, expense.PayerId,
                     Key: expense.MerchantId?.ToString() ?? "name:" + Normalized(expense.Name))))
        {
            if (Run(Dated(same), today) is { } run)
            {
                runs.Add((run, false));
            }
            else
            {
                unexplained.AddRange(same);
            }
        }

        // The same bill under names that keep changing: what the grouping above found no
        // series in, grouped by category and an amount within a hundredth instead.
        foreach (var same in unexplained
                     .Where(expense => expense.Source == TransactionSource.Bank && expense.CategoryId is not null)
                     .GroupBy(expense => (expense.GroupId, expense.PayerId, expense.CategoryId)))
        {
            foreach (var cluster in Clusters(same))
            {
                if (Run(Dated(cluster), today) is { } run)
                {
                    runs.Add((run, true));
                }
            }
        }

        if (runs.Count == 0)
        {
            return [];
        }

        var groupIds = runs.Select(run => run.Run[^1].GroupId).Distinct().ToList();
        var existing = (await context.Set<RecurringExpense>().AsNoTracking()
                .Where(recurring => groupIds.Contains(recurring.GroupId))
                .Select(recurring => new { recurring.GroupId, recurring.Template })
                .ToListAsync(ct))
            .Select(recurring => (recurring.GroupId,
                Template: JsonSerializer.Deserialize<RecurringExpenseRequest>(recurring.Template, RecurringExpenseService.Json)!))
            .ToList();

        return runs
            .Where(found => !existing.Any(recurring => Covers(recurring.GroupId, recurring.Template, found.Run[^1], found.Drift)))
            .Select(found => new Series(found.Run[^1].PayerId, found.Run[^1].Id,
                found.Run.TakeLast(FewestInARow).Select(expense => expense.Amount).Distinct().Count() > 1, found.Drift))
            .ToList();
    }

    private static List<Candidate> Dated(IEnumerable<Candidate> expenses) =>
        [.. expenses.OrderBy(expense => expense.On).ThenBy(expense => expense.Id)];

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
    /// The monthly run that ends with the latest expense of one payer's merchant or name, or
    /// null when it is not one worth setting up.
    /// </summary>
    private static List<Candidate>? Run(List<Candidate> ordered, DateOnly today)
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
            if (gap is < ShortestGap or > LongestGap ||
                !string.Equals(ordered[i].Currency, latest.Currency, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            run.Insert(0, ordered[i]);
        }

        if (run.Count < FewestInARow)
        {
            return null;
        }

        var last = run.TakeLast(FewestInARow).Select(expense => expense.Amount).Order().ToList();
        if (last[^1] > last[0] * (1 + AmountSpread) || last[FewestInARow / 2] < SmallestAmount)
        {
            return null;
        }

        return run;
    }

    /// <remarks>
    /// A series whose name drifts is covered by one with its category and an amount within
    /// <see cref="DriftSpread"/> too, since its next charge may come under yet another name.
    /// </remarks>
    private static bool Covers(Guid groupId, RecurringExpenseRequest template, Candidate latest, bool drift) =>
        groupId == latest.GroupId &&
        template.PaidByUserId == latest.PayerId &&
        (template.MerchantId is not null && template.MerchantId == latest.MerchantId ||
         Normalized(template.Name) == Normalized(latest.Name) ||
         drift && template.CategoryId == latest.CategoryId &&
         Math.Abs(template.Amount - latest.Amount) <= latest.Amount * DriftSpread);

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
