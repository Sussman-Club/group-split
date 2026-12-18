namespace GroupSplit.Shared;

public static class ReceiptFileTypes
{
    public const string Accept = ".jpg,.jpeg,.jpe,.jpge,.png,.webp,.pdf,image/jpeg,image/png,image/webp,application/pdf";

    /// <summary>
    /// How much of a file's start <see cref="Matches"/> needs. A PDF's header may sit
    /// anywhere in its first kilobyte, which readers accept.
    /// </summary>
    public const int SignatureLength = 1024;

    /// <summary>
    /// Whether the file's first bytes are those of <paramref name="contentType"/>, so a file
    /// named as a receipt is one before it is stored or sent to be read.
    /// </summary>
    public static bool Matches(string contentType, ReadOnlySpan<byte> head) => contentType switch
    {
        "image/jpeg" => head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "image/png" => head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        "image/webp" => head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8),
        "application/pdf" => head.IndexOf("%PDF-"u8) >= 0,
        _ => false
    };

    public static string? Resolve(string fileName, string? contentType)
    {
        var expected = Path.GetExtension(Path.GetFileName(fileName)).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".jpe" or ".jpge" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            _ => null
        };
        if (expected is null)
        {
            return null;
        }

        var supplied = contentType?.Split(';', 2)[0].Trim();
        // Some document pickers provide no MIME type, or only a generic binary type.
        // Infer from the supported extension in that case; explicit conflicts stay invalid.
        return string.IsNullOrWhiteSpace(supplied)
               || supplied.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
               || supplied.Equals(expected, StringComparison.OrdinalIgnoreCase)
               || expected == "image/jpeg" && supplied.Equals("image/jpg", StringComparison.OrdinalIgnoreCase)
            ? expected : null;
    }
}
