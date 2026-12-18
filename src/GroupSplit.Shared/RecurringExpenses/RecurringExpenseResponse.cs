namespace GroupSplit.Shared;

/// <summary>
/// A repeating expense as its group sees it.
/// </summary>
/// <param name="Details">What each occurrence is, ready to send back changed.</param>
/// <param name="NextOn">The day of the next occurrence still to be created.</param>
/// <param name="EnteredByUserId">
/// Who the occurrences are entered by: whoever set it up, or last changed or resumed it.
/// </param>
/// <param name="Problem">
/// Why the occurrence on <paramref name="NextOn"/> could not be created, or null. It is tried
/// again every day, and when it is saved, until it can be, so fixing the cause creates it on its
/// own day.
/// </param>
/// <param name="PausedForNoCharge">
/// Paused by the app because two occurrences in a row were not seen in the payer's bank.
/// </param>
/// <param name="LastOccurrence">The latest expense it created, or null before the first.</param>
/// <param name="NotSeen">
/// The latest occurrence the payer's bank has not shown a charge for, while nobody has kept,
/// deleted or matched it. Null when there is none.
/// </param>
/// <param name="PreviousAmount">
/// What it cost before its bank charge last changed a fixed price, or null. The amount in
/// <paramref name="Details"/> is the new one.
/// </param>
/// <param name="FromBank">
/// Found in the payer's bank rather than set up by a person: each expense is filed when its
/// charge comes, and <paramref name="NextOn"/> is the day it is expected around.
/// </param>
/// <param name="MissedOn">
/// For one found in the bank: the day its latest charge was expected and did not come, or null
/// while its charges keep coming.
/// </param>
public sealed record RecurringExpenseResponse(
    Guid Id,
    Guid GroupId,
    RecurringExpenseRequest Details,
    string PaidByUserName,
    Guid EnteredByUserId,
    DateOnly NextOn,
    bool Paused,
    string? Problem,
    bool PausedForNoCharge = false,
    RecurringOccurrenceResponse? LastOccurrence = null,
    RecurringOccurrenceResponse? NotSeen = null,
    decimal? PreviousAmount = null,
    bool FromBank = false,
    DateOnly? MissedOn = null);
