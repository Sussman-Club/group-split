namespace GroupSplit.Shared;

/// <summary>
/// The address that puts a forwarded email's receipts in the caller's receipt inbox. Null
/// when this deployment does not receive email.
/// </summary>
public sealed record ReceiptForwardingResponse(string? Address);
