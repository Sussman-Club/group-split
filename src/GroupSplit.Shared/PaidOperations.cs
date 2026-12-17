namespace GroupSplit.Shared;

/// <summary>The operations that cost money per call, as staff see and stop them (#461).</summary>
public static class PaidOperationNames
{
    /// <summary>Reading a receipt with the transcription model.</summary>
    public const string ReceiptTranscription = "receipt-transcription";

    /// <summary>
    /// One question to the decision model: a filing suggestion, a duplicate check, a bank
    /// match or a support report's classification.
    /// </summary>
    public const string Decision = "decision";

    public static readonly IReadOnlyList<string> All = [ReceiptTranscription, Decision];
}

/// <summary>One paid operation today: whether it runs, and how much of its daily cap is used.</summary>
public sealed record PaidOperationResponse(string Operation, bool Stopped, int UsedToday, int DailyLimit);

public sealed record SetPaidOperationRequest(bool Stopped);
