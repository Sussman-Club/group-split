using GroupSplit.Shared;

namespace GroupSplit.App.Shared.Components;

/// <summary>
/// The receipt editor an expense dialog is showing as its panel: a saved bill being
/// corrected, or a fresh reading of one being checked.
/// </summary>
/// <param name="Title">The heading the dialog shows over it.</param>
/// <param name="FromSplit">
/// Opened from the bill in the split rather than from the receipts panel, so the way back
/// goes to the expense.
/// </param>
public sealed record ReceiptEdit(
    string Title,
    ReceiptResponse? Receipt = null,
    ReceiptTranscriptionResponse? Transcription = null,
    bool FromSplit = false);
