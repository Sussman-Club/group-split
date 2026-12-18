namespace GroupSplit.Shared;

/// <summary>
/// A bank row that looks like the latest of a series its owner pays on a schedule, offered
/// so filing it can set the series up as a repeating expense.
/// </summary>
/// <param name="GroupId">The group the series is in: the hint holds when filing it there.</param>
/// <param name="Frequency">How often it comes. Monthly, the only kind recognized.</param>
/// <param name="Count">How many times it has come, this row included.</param>
public sealed record RecurringSeriesHint(Guid GroupId, RepeatFrequency Frequency, int Count);
