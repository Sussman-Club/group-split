namespace GroupSplit.Shared;

/// <summary>
/// A group's current month so far and what is still to come in it (#566). Read-only: nothing
/// is stored, and nothing is recorded from it.
/// </summary>
/// <param name="Year">The month, in <paramref name="TimeZone"/>.</param>
/// <param name="From">The month's first instant, in UTC.</param>
/// <param name="Until">The next month's first instant, in UTC.</param>
/// <param name="Today">Today in <paramref name="TimeZone"/>.</param>
/// <param name="Currency">
/// The group's currency. Every amount here is in it; expenses recorded in another currency
/// are left out rather than added to it.
/// </param>
/// <param name="Spent">What the group has spent so far this month, by category.</param>
/// <param name="Usual">
/// The same point of the month on average over the months compared, and how those months
/// ended. Null when the group has no full month before this one to compare with, rather than
/// a guess from a few days.
/// </param>
/// <param name="Due">
/// Occurrences of the group's repeating expenses still to come this month, the soonest first.
/// </param>
/// <param name="Balances">Each person's balance today, and once the due occurrences are recorded.</param>
public record GroupForecastResponse(
    int Year,
    int Month,
    string TimeZone,
    DateTimeOffset From,
    DateTimeOffset Until,
    DateOnly Today,
    string Currency,
    ForecastSpending Spent,
    ForecastUsual? Usual,
    IReadOnlyList<ForecastOccurrence> Due,
    IReadOnlyList<ForecastBalance> Balances);

/// <summary>Spending in a stretch of a month, in total and by category.</summary>
public record ForecastSpending(decimal Total, int Count, IReadOnlyList<ForecastCategory> Categories);

/// <param name="CategoryId">Null for expenses filed under no category.</param>
/// <param name="Usual">What the category averaged by the same point of the months compared, or null without any.</param>
public record ForecastCategory(Guid? CategoryId, string? Name, decimal Spent, decimal? Usual);

/// <summary>
/// The months compared, and what the current one comes to if the rest of it goes as theirs did.
/// </summary>
/// <param name="MonthsCompared">How many full months before this one were averaged, one to three.</param>
/// <param name="SoFar">What those months averaged by the same point of the month.</param>
/// <param name="WholeMonth">What those months averaged in full.</param>
/// <param name="Projected">
/// An estimate: spent so far, plus what the months compared averaged after this point, or
/// what is still due when that is more.
/// </param>
public record ForecastUsual(int MonthsCompared, decimal SoFar, decimal WholeMonth, decimal Projected);

/// <summary>One occurrence of a repeating expense still to come this month.</summary>
/// <param name="FromBank">
/// The repeating expense is filed from the payer's bank when the charge comes, so the day is
/// when it is expected around rather than when it will be recorded.
/// </param>
/// <param name="AmountVaries">The amount moves from one occurrence to the next, so this one is the last known.</param>
/// <param name="Splits">How it would be divided if it were recorded today.</param>
public record ForecastOccurrence(
    Guid RecurringExpenseId,
    string Name,
    DateOnly On,
    decimal Amount,
    Guid PaidByUserId,
    string PaidByUserName,
    bool FromBank,
    bool AmountVaries,
    IReadOnlyList<TransactionSplitResponse> Splits);

/// <param name="Balance">Today: positive when the group owes them.</param>
/// <param name="Expected">After the due occurrences: what they pay added, their shares taken off.</param>
public record ForecastBalance(Guid UserId, string UserName, bool IsGuest, decimal Balance, decimal Expected);
