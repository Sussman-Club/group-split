using System.Text.Json.Serialization;

namespace GroupSplit.Shared;

/// <summary>
/// What the payer's bank has said about one occurrence of a repeating expense.
/// </summary>
/// <remarks>
/// Only for an occurrence whose payer has a bank linked; every other expense stays
/// <see cref="None"/>. Travels and is stored as its name.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<OccurrenceBankCheck>))]
public enum OccurrenceBankCheck
{
    /// <summary>Nothing yet, or not an occurrence the bank is asked about.</summary>
    None,

    /// <summary>
    /// A row of the payer's bank was linked to it. When the app linked it, the expense took
    /// the bank's date and amount.
    /// </summary>
    Confirmed,

    /// <summary>No row of the payer's bank was linked to it within seven days of its day.</summary>
    NotSeen,

    /// <summary>It was <see cref="NotSeen"/> and the payer kept it anyway.</summary>
    Kept
}

/// <summary>One expense a repeating expense created, as its list shows it.</summary>
public sealed record RecurringOccurrenceResponse(
    Guid ExpenseId,
    DateOnly On,
    decimal Amount,
    OccurrenceBankCheck BankCheck);
