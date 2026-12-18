namespace GroupSplit.API.Test.Base;

/// <summary>
/// Stand-in receipt files that start the way their names say. The API checks a file's first
/// bytes against its type before keeping it, so a few arbitrary bytes are refused.
/// </summary>
internal static class ReceiptFileBytes
{
    /// <summary>The signature of <paramref name="fileName"/>'s type, then <paramref name="rest"/>.</summary>
    public static byte[] Named(string fileName, params byte[] rest) => [.. Signature(fileName), .. rest];

    private static byte[] Signature(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        ".webp" => [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8],
        ".pdf" => [.. "%PDF-1.7\n"u8],
        _ => [0xFF, 0xD8, 0xFF, 0xE0]
    };
}
