using System.Text.Json;
using GroupSplit.API.Errors;
using GroupSplit.API.Services.RecurringExpenses;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services;

/// <summary>
/// A group's current month: spending so far against a usual month, the repeating expenses
/// still due in it, and the balances once they are recorded (#566).
/// </summary>
/// <remarks>
/// An estimate from the group's own history, and nothing is stored. "Usual" is the average
/// of up to three full months before this one, each read up to the same point of the month
/// as now, and a month only counts when the group already had expenses before it began: a
/// group a fortnight old gets no projection rather than one that doubles its first days.
/// </remarks>
public interface IGroupForecastService
{
    Task<GroupForecastResponse> Forecast(Guid groupId, TimeZoneInfo zone, CancellationToken ct = default);
}

internal sealed class GroupForecastService(
    AppDbContext dbContext,
    IGroupService groups,
    ITransactionService transactions,
    TimeProvider clock) : IGroupForecastService
{
    private const int MonthsCompared = 3;

    public async Task<GroupForecastResponse> Forecast(Guid groupId, TimeZoneInfo zone, CancellationToken ct = default)
    {
        var group = await (await groups.GetGroupById(groupId, ct))
                        .Select(g => new { g.Id, g.Currency })
                        .FirstOrDefaultAsync(ct)
                    ?? throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");

        var now = clock.GetUtcNow();
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var month = LocalMonth.In(zone, localNow.Year, localNow.Month)
                    ?? throw new ValidationException(ErrorCodes.ValidationFailed,
                        "This month's boundary is ambiguous or invalid in this time zone.");
        var daysInMonth = DateTime.DaysInMonth(today.Year, today.Month);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var monthEnd = monthStart.AddMonths(1);

        var expenses = (await transactions.InGroup(group.Id, ct)).Where(e => e.Currency == group.Currency);
        var first = await expenses.MinAsync(e => (DateTimeOffset?)e.DateTime, ct);

        // The months before this one that the group was already running for, newest first:
        // once one does not count, no earlier one can.
        var compared = new List<DateOnly>();
        for (var back = 1; back <= MonthsCompared; back++)
        {
            var earlier = monthStart.AddMonths(-back);
            if (first is not { } started || Day(started, zone) >= earlier)
            {
                break;
            }

            compared.Add(earlier);
        }

        // A day of margin at each end: which day a row belongs to is settled below, by Day.
        var since = new DateTimeOffset(compared.Append(monthStart).Min().ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
        var until = new DateTimeOffset(monthEnd.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(1);
        var rows = (await expenses
                .Where(e => e.DateTime >= since && e.DateTime < until)
                .Select(e => new { e.DateTime, e.Amount, e.CategoryId, CategoryName = e.Category == null ? null : e.Category.Name })
                .ToListAsync(ct))
            .Select(e => new Row(Day(e.DateTime, zone), e.Amount, e.CategoryId, e.CategoryName))
            .ToList();

        var spentRows = rows.Where(row => row.Day >= monthStart && row.Day <= today).ToList();
        var usualRows = compared.Select(earlier =>
        {
            // Up to the same day of that month, and all of it on the last day of this one:
            // what February's 28th has left to come is nothing, not January's last three days.
            var inMonth = rows.Where(row => row.Day >= earlier && row.Day < earlier.AddMonths(1)).ToList();
            return (SoFar: inMonth.Where(row => today.Day == daysInMonth || row.Day.Day <= today.Day).ToList(), Whole: inMonth);
        }).ToList();

        var spent = new ForecastSpending(
            spentRows.Sum(row => row.Amount),
            spentRows.Count,
            Categories(spentRows, usualRows.Select(m => m.SoFar).ToList()));

        var due = await Due(group.Id, group.Currency, today, monthEnd, ct);

        ForecastUsual? usual = null;
        if (usualRows.Count > 0)
        {
            var soFar = Average(usualRows.Select(m => m.SoFar.Sum(row => row.Amount)));
            var whole = Average(usualRows.Select(m => m.Whole.Sum(row => row.Amount)));
            // Never below what is already known to be coming, which no earlier month may have had.
            usual = new ForecastUsual(usualRows.Count, soFar, whole,
                spent.Total + Math.Max(whole - soFar, due.Sum(occurrence => occurrence.Amount)));
        }

        var balances = await Balances(group.Id, due, ct);

        return new GroupForecastResponse(month.Year, month.Month, zone.Id, month.From, month.Until, today,
            group.Currency, spent, usual, due, balances);
    }

    private static List<ForecastCategory> Categories(List<Row> spent, List<List<Row>> usualMonths)
    {
        var keys = spent.Concat(usualMonths.SelectMany(rows => rows))
            .GroupBy(row => row.CategoryId)
            .Select(rows => (Id: rows.Key, rows.First().CategoryName));

        return keys
            .Select(key => new ForecastCategory(key.Id, key.CategoryName,
                spent.Where(row => row.CategoryId == key.Id).Sum(row => row.Amount),
                usualMonths.Count == 0
                    ? null
                    : Average(usualMonths.Select(rows => rows.Where(row => row.CategoryId == key.Id).Sum(row => row.Amount)))))
            .OrderByDescending(category => category.Spent)
            .ThenByDescending(category => category.Usual)
            .ThenBy(category => category.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The occurrences from today to the end of the month of every repeating expense that is
    /// running, divided as they would be if they were recorded now. One found in the bank is
    /// still due after its day, until its charge arrives or is given up on.
    /// </summary>
    /// <remarks>
    /// One whose division would be refused now -- its payer left, its rule no longer applies
    /// -- or whose creator is no longer in the group is not created when its day comes either (see <see cref="RecurringExpense.Problem"/>),
    /// so it is not counted as due.
    /// </remarks>
    private async Task<List<ForecastOccurrence>> Due(Guid groupId, string currency, DateOnly today, DateOnly monthEnd,
        CancellationToken ct)
    {
        var running = await dbContext.Set<RecurringExpense>().AsNoTracking()
            .Where(recurring => recurring.GroupId == groupId && recurring.StoppedAt == null && recurring.PausedAt == null &&
                                recurring.Group.Users.Any(user => user.Id == recurring.EnteredById))
            .ToListAsync(ct);

        var due = new List<ForecastOccurrence>();
        foreach (var recurring in running)
        {
            var template = JsonSerializer.Deserialize<RecurringExpenseRequest>(recurring.Template, RecurringExpenseService.Json)!;
            if ((template.Currency ?? currency) != currency)
            {
                continue;
            }

            // One found in the bank is still due a few days after its day, as long as its charge
            // can still arrive. A date that has not moved on for longer -- the payer's bank stopped
            // syncing -- would count every month since as due now.
            var late = recurring.FromBank ? today.AddDays(-RecurringCharges.WindowDays) : today;
            var from = recurring.NextOn > late ? recurring.NextOn : late;
            var day = Recurrence.OnOrAfter(recurring.StartsOn, recurring.Frequency, from);
            if (day >= monthEnd)
            {
                continue;
            }

            var payer = template.PaidByUserId ?? recurring.EnteredById;
            SplitPreviewResponse division;
            try
            {
                division = await transactions.Preview(template.On(day) with { GroupId = groupId, PaidByUserId = payer }, ct);
            }
            catch (DomainException)
            {
                continue;
            }

            for (; day < monthEnd; day = Recurrence.After(recurring.StartsOn, recurring.Frequency, day))
            {
                due.Add(new ForecastOccurrence(recurring.Id, template.Name, day, template.Amount, payer, "",
                    recurring.FromBank, recurring.AmountVaries, division.Splits));
            }
        }

        return due.OrderBy(occurrence => occurrence.On).ThenBy(occurrence => occurrence.Name).ToList();
    }

    private async Task<List<ForecastBalance>> Balances(Guid groupId, List<ForecastOccurrence> due, CancellationToken ct)
    {
        var today = await (await groups.GetGroupNetBalance(groupId, ct)).ToListAsync(ct);
        var names = today.ToDictionary(row => row.UserId, row => row.UserName);

        // The payer's name, from the same rows: the preview has already refused a payer who
        // is not one of them.
        for (var i = 0; i < due.Count; i++)
        {
            due[i] = due[i] with { PaidByUserName = names.GetValueOrDefault(due[i].PaidByUserId, "") };
        }

        return today
            .Select(row => new ForecastBalance(row.UserId, row.UserName, row.IsGuest, row.Balance,
                row.Balance
                + due.Where(occurrence => occurrence.PaidByUserId == row.UserId).Sum(occurrence => occurrence.Amount)
                - due.SelectMany(occurrence => occurrence.Splits).Where(split => split.UserId == row.UserId).Sum(split => split.Amount)))
            .OrderByDescending(row => row.Expected)
            .ThenBy(row => row.UserName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static decimal Average(IEnumerable<decimal> totals)
    {
        var list = totals.ToList();
        return list.Count == 0 ? 0m : Math.Round(list.Sum() / list.Count, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The day a row belongs to, as the app shows it: a bank's date is stored as midnight UTC
    /// and stays that date in every zone, and any other instant falls on the reader's own day.
    /// </summary>
    private static DateOnly Day(DateTimeOffset at, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(at.UtcDateTime.TimeOfDay == TimeSpan.Zero
            ? at.UtcDateTime
            : TimeZoneInfo.ConvertTime(at, zone).DateTime);

    private sealed record Row(DateOnly Day, decimal Amount, Guid? CategoryId, string? CategoryName);
}
