using System.Text.Json.Serialization;

namespace GroupSplit.Shared;

/// <summary>Which receipts a page of the receipt inbox lists.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReceiptInboxListStatus>))]
public enum ReceiptInboxListStatus
{
    /// <summary>Not on an expense and not ignored.</summary>
    Waiting,

    /// <summary>On an expense the caller can see, with an itemized receipt or a file.</summary>
    Added,

    /// <summary>Set aside by the caller, not on an expense.</summary>
    Ignored
}

/// <summary>The wire type for a page of receipts; see <see cref="PagedResponseOfTransactionResponse"/> for the name.</summary>
public sealed record PagedResponseOfReceiptInboxResponse(
    IReadOnlyList<ReceiptInboxResponse> Items,
    int Page,
    int PageSize,
    int TotalCount)
    : PagedResponse<ReceiptInboxResponse>(Items, Page, PageSize, TotalCount);
