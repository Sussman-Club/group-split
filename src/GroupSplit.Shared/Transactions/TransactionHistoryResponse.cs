using System.Text.Json.Serialization;

namespace GroupSplit.Shared;

/// <summary>What happened to an expense or a settlement (#457).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransactionChangeKind>))]
public enum TransactionChangeKind
{
    Created,

    /// <summary>Something that moves a balance or says what it was changed: amount, date, payer, shares, group, name or category.</summary>
    Edited,

    Deleted
}

/// <summary>
/// One change to an expense or a settlement, oldest first in its history.
/// </summary>
/// <param name="ByUserId">
/// Who made it, or null when the app did on its own: an occurrence of a repeating expense on
/// its day, a bank charge filed or taking the bank's amount.
/// </param>
/// <param name="Source">For <see cref="TransactionChangeKind.Created"/>: how it came in.</param>
/// <param name="IsTransfer">
/// A settlement: money one person recorded as paid to another. Recorded by the people in the
/// group, not confirmed by any payment provider.
/// </param>
/// <param name="Before">How it stood before; null when it was created.</param>
/// <param name="After">How it stood after; null when it was deleted.</param>
public record TransactionChangeResponse(
    Guid Id,
    TransactionChangeKind Kind,
    DateTimeOffset At,
    Guid? ByUserId,
    string? ByUserName,
    TransactionSource? Source,
    bool IsTransfer,
    TransactionStateResponse? Before,
    TransactionStateResponse? After);

/// <summary>An expense or a settlement as it stood at one point in its history.</summary>
/// <param name="PaidByUserId">Who paid: for a settlement, who paid the other back.</param>
/// <param name="Splits">
/// Each person's share: for a settlement, who was paid. Null when the change did not read
/// them, so nothing is known about them either way.
/// </param>
public record TransactionStateResponse(
    string Name,
    decimal Amount,
    string Currency,
    DateTimeOffset DateTime,
    Guid PaidByUserId,
    string PaidByUserName,
    Guid GroupId,
    string GroupName,
    Guid? CategoryId,
    string? CategoryName,
    IReadOnlyList<TransactionSplitResponse>? Splits);
