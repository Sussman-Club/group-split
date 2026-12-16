using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using GroupSplit.Shared;

/// <summary>
/// A file the user attached in the conversation, as ChatGPT hands one to a tool whose
/// <c>_meta["openai/fileParams"]</c> names the parameter: a temporary download link and an id.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AttachedFile
{
    [JsonPropertyName("download_url"), Description("HTTPS link the file can be downloaded from.")]
    public required string DownloadUrl { get; init; }

    [JsonPropertyName("file_id")]
    public required string FileId { get; init; }

    [JsonPropertyName("mime_type")]
    public string? MimeType { get; init; }

    [JsonPropertyName("file_name")]
    public string? FileName { get; init; }
}

/// <summary>
/// Reads a receipt file a tool was given, either as base64 text or as an attached file the
/// MCP server downloads. The download goes through <see cref="ClientName"/>, which refuses
/// anything but a public address so a link cannot be used to reach the private network.
/// </summary>
public static class ReceiptFiles
{
    public const string ClientName = "attached-files";
    private const int MaxBytes = 10 * 1024 * 1024;

    public sealed record Content(byte[] Bytes, string FileName, string ContentType);

    public static async Task<Content> Read(IHttpClientFactory clients, string? fileName, string? contentBase64, AttachedFile? file, CancellationToken ct)
    {
        if (file is not null)
        {
            var name = Path.GetFileName(file.FileName ?? fileName ?? "receipt");
            var bytes = await Download(clients, file.DownloadUrl, ct);
            var type = ReceiptFileTypes.Resolve(name, file.MimeType)
                ?? throw new ArgumentException("The receipt must be a JPEG, PNG, WebP or PDF file.", nameof(file));
            return new Content(bytes, name, type);
        }

        if (string.IsNullOrEmpty(contentBase64) || string.IsNullOrEmpty(fileName))
        {
            throw new ArgumentException("Supply the attached file, or fileName and contentBase64.", nameof(file));
        }

        var contentType = ReceiptFileTypes.Resolve(fileName, null)
            ?? throw new ArgumentException("The receipt must be a JPEG, PNG, WebP or PDF file.", nameof(fileName));
        if (contentBase64.Length > ((MaxBytes + 2) / 3) * 4)
        {
            throw new ArgumentException("Receipt exceeds the 10 MiB size limit.", nameof(contentBase64));
        }
        var decoded = Convert.FromBase64String(contentBase64);
        if (decoded.Length is 0 or > MaxBytes)
        {
            throw new ArgumentException("Receipt must contain between 1 byte and 10 MiB.", nameof(contentBase64));
        }
        return new Content(decoded, Path.GetFileName(fileName), contentType);
    }

    private static async Task<byte[]> Download(IHttpClientFactory clients, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("The attached file's link must be an HTTPS URL.", nameof(url));
        }

        using var client = clients.CreateClient(ClientName);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new ArgumentException($"The attached file could not be downloaded (HTTP {(int)response.StatusCode}).", nameof(url));
        }
        if (response.Content.Headers.ContentLength > MaxBytes)
        {
            throw new ArgumentException("Receipt exceeds the 10 MiB size limit.", nameof(url));
        }

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + read > MaxBytes)
            {
                throw new ArgumentException("Receipt exceeds the 10 MiB size limit.", nameof(url));
            }
            output.Write(buffer, 0, read);
        }
        return output.Length == 0 ? throw new ArgumentException("The attached file is empty.", nameof(url)) : output.ToArray();
    }

    /// <summary>
    /// The handler behind <see cref="ClientName"/>. Redirects are not followed, and every
    /// connection is checked after DNS resolution, so neither a redirect nor a name that
    /// resolves to an internal address reaches anything but the public internet.
    /// </summary>
    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var target = addresses.FirstOrDefault(IsPublic)
                ?? throw new HttpRequestException("The attached file's link does not point at a public address.");
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return false;
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 10 || b[0] == 0 || b[0] >= 224 ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                (b[0] == 169 && b[1] == 254) ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 192 && b[1] == 0 && b[2] == 0) ||
                (b[0] == 198 && (b[1] == 18 || b[1] == 19)));
        }
        return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast);
    }
}
