using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>One file a received email carried, as Resend lists it.</summary>
public sealed record InboundAttachment(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("filename")] string? FileName,
    [property: JsonPropertyName("content_type")] string? ContentType,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("download_url")] Uri? DownloadUrl);

/// <summary>Reads what Resend received. The webhook itself carries no content.</summary>
public interface IResendInbound
{
    Task<InboundAttachment?> Attachment(Guid emailId, Guid attachmentId, CancellationToken ct);

    /// <summary>The file at <paramref name="attachment"/>'s download address.</summary>
    Task<byte[]> Download(InboundAttachment attachment, CancellationToken ct);
}

internal sealed class ResendInbound(HttpClient http, IOptions<ReceiptForwardingOptions> options) : IResendInbound
{
    public static readonly Uri BaseAddress = new("https://api.resend.com/");

    private sealed record Page(
        [property: JsonPropertyName("data")] IReadOnlyList<InboundAttachment> Data,
        [property: JsonPropertyName("has_more")] bool HasMore);

    public async Task<InboundAttachment?> Attachment(Guid emailId, Guid attachmentId, CancellationToken ct)
    {
        // A forwarded receipt carries a handful of files; past one page it is not a receipt.
        using var request = new HttpRequestMessage(HttpMethod.Get, $"emails/receiving/{emailId}/attachments?limit=100");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ApiKey);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<Page>(ct);
        return page?.Data.FirstOrDefault(attachment => Guid.TryParse(attachment.Id, out var id) && id == attachmentId);
    }

    public async Task<byte[]> Download(InboundAttachment attachment, CancellationToken ct)
    {
        // A signed storage address: Resend's key is not sent there.
        using var response = await http.GetAsync(attachment.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > ReceiptAttachmentService.MaximumLength)
            {
                throw new InvalidDataException("The attachment is larger than a receipt file may be.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
