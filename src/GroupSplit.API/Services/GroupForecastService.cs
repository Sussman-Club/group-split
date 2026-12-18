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
        var elapsed = now - month.From;

        var expenses = (await transactions.InGroup(group.Id, ct)).Where(e => e.Currency == group.Currency);
        var first = await expenses.MinAsync(e => (DateTimeOffset?)e.DateTime, ct);

        // The months before this one that the group was already running for, newest first:
        // once one does not count, no earlier one can.
        var compared = new List<LocalMonth>();
        for (var back = 1; back <= MonthsCompared; back++)
        {
            if (month.Before(zone, back) is not { } earlier || first is null || first >= earlier.From)
            {
                break;
            }

            compared.Add(earlier);
        }

        var since = compared.Count > 0 ? compared[^1].From : month.From;
        var rows = await expenses
            .Where(e => e.DateTime >= since && e.DateTime < month.Until)
            .Select(e => new Row(e.DateTime, e.Amount, e.CategoryId, e.Category == null ? null : e.Category.Name))
            .ToListAsync(ct);

        var spentRows = rows.Where(row => row.DateTime >= month.From && row.DateTime <= now).ToList();
        var usualRows = compared.Select(earlier =>
        {
            // The same point of that month: as long into it as this month has run, and no
            // further than its end.
            var point = earlier.From + elapsed < earlier.Until ? earlier.From + elapsed : earlier.Until;
            var inMonth = rows.Where(row => row.DateTime >= earlier.From && row.DateTime < earlier.Until).ToList();
            return (SoFar: inMonth.Where(row => row.DateTime < point).ToList(), Whole: inMonth);
        }).ToList();

        var spent = new ForecastSpending(
            spentRows.Sum(row => row.Amount),
            spentRows.Count,
            Categories(spentRows, usualRows.Select(m => m.SoFar).ToList()));

        ForecastUsual? usual = null;
        if (usualRows.Count > 0)
        {
            var soFar = Average(usualRows.Select(m => m.SoFar.Sum(row => row.Amount)));
            var whole = Average(usualRows.Select(m => m.Whole.Sum(row => row.Amount)));
            usual = new ForecastUsual(usualRows.Count, soFar, whole, spent.Total + whole - soFar);
        }

        var due = await Due(group.Id, group.Currency, today, DateOnly.FromDateTime(new DateTime(month.Year, month.Month, 1).AddMonths(1)), ct);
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
    /// running, divided as they would be if they were recorded now.
    /// </summary>
    /// <remarks>
    /// One whose division would be refused now -- its payer left, its rule no longer applies
    /// -- is not created when its day comes either (see <see cref="RecurringExpense.Problem"/>),
    /// so it is not counted as due.
    /// </remarks>
    private async Task<List<ForecastOccurrence>> Due(Guid groupId, string currency, DateOnly today, DateOnly monthEnd,
        CancellationToken ct)
    {
        var running = await dbContext.Set<RecurringExpense>().AsNoTracking()
            .Where(recurring => recurring.GroupId == groupId && recurring.StoppedAt == null && recurring.PausedAt == null)
            .ToListAsync(ct);

        var due = new List<ForecastOccurrence>();
        foreach (var recurring in running)
        {
            var template = JsonSerializer.Deserialize<RecurringExpenseRequest>(recurring.Template, RecurringExpenseService.Json)!;
            if ((template.Currency ?? currency) != currency)
            {
                continue;
            }

            var day = Recurrence.OnOrAfter(recurring.StartsOn, recurring.Frequency,
                recurring.NextOn > today ? recurring.NextOn : today);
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

    private sealed record Row(DateTimeOffset DateTime, decimal Amount, Guid? CategoryId, string? CategoryName);
}
