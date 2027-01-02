using System.Text.Json.Serialization;

namespace GroupSplit.Shared;

/// <summary>What importing one receipt file into the inbox came to.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReceiptImportOutcome>))]
public enum ReceiptImportOutcome
{
    /// <summary>A new inbox receipt, read and ready to review.</summary>
    Added,

    /// <summary>
    /// A new inbox receipt holding only its file: reading it failed, and
    /// <see cref="ReceiptImportResponse.ReadFailure"/> says why.
    /// </summary>
    AddedUnread,

    /// <summary>The same file or purchase is already waiting in the inbox. Nothing was added.</summary>
    AlreadyInInbox,

    /// <summary>The same file or purchase is already on an expense. Nothing was added.</summary>
    AlreadyInExpense
}

/// <param name="ReceiptId">The new receipt, or the inbox receipt it duplicates.</param>
/// <param name="ExpenseId">The expense a duplicate is already on.</param>
public sealed record ReceiptImportResponse(ReceiptImportOutcome Outcome, Guid? ReceiptId, Guid? ExpenseId)
{
    /// <summary>The error code of a reading that failed, for a client that words it itself.</summary>
    public string? ReadFailureCode { get; init; }

    /// <summary>Why the reading failed, in words a person can act on.</summary>
    public string? ReadFailure { get; init; }

    /// <inheritdoc cref="ReceiptDraftResponse.PurchaseDateFromPhoto"/>
    public bool PurchaseDateFromPhoto { get; init; }
}
