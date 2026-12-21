using System.Text.Json.Serialization;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>Resend's <c>email.received</c> event: who it was for and what files it had, no content.</summary>
public sealed record ForwardedEmailEvent(
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("data")] ForwardedEmail? Data);

public sealed record ForwardedEmail(
    [property: JsonPropertyName("email_id")] string? EmailId,
    [property: JsonPropertyName("to")] IReadOnlyList<string>? To,
    [property: JsonPropertyName("cc")] IReadOnlyList<string>? Cc,
    [property: JsonPropertyName("received_for")] IReadOnlyList<string>? ReceivedFor,
    [property: JsonPropertyName("attachments")] IReadOnlyList<ForwardedEmailAttachment>? Attachments)
{
    /// <summary>Every address it was sent to. A client's own forwarding keeps the original <c>to</c>.</summary>
    public IEnumerable<string> Recipients => (ReceivedFor ?? []).Concat(To ?? []).Concat(Cc ?? []);
}

public sealed record ForwardedEmailAttachment(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("filename")] string? FileName,
    [property: JsonPropertyName("content_type")] string? ContentType,
    [property: JsonPropertyName("content_disposition")] string? ContentDisposition);
