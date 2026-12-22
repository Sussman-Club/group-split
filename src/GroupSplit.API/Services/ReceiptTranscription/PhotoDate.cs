using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace GroupSplit.API.Services.ReceiptTranscription;

/// <summary>The day a JPEG says it was taken, from the EXIF block a camera writes.</summary>
internal static class PhotoDate
{
    private const ushort DateTimeTag = 0x0132;
    private const ushort ExifDirectoryTag = 0x8769;
    private const ushort DateTimeOriginalTag = 0x9003;

    /// <summary>
    /// Null for anything but a photo with a readable date. The file is somebody's upload, so
    /// every offset in it is checked before it is followed.
    /// </summary>
    public static DateOnly? Of(ReadOnlySpan<byte> file)
    {
        var exif = Exif(file);
        if (exif.Length < 8)
        {
            return null;
        }

        var littleEndian = exif[0] == (byte)'I';
        var root = UInt32(exif, 4, littleEndian);
        var original = Entry(exif, root, ExifDirectoryTag, littleEndian) is { } directory
            ? Date(exif, Entry(exif, directory, DateTimeOriginalTag, littleEndian))
            : null;

        return original ?? Date(exif, Entry(exif, root, DateTimeTag, littleEndian));
    }

    /// <summary>The TIFF block inside the JPEG's EXIF segment, or nothing.</summary>
    private static ReadOnlySpan<byte> Exif(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8]))
        {
            return [];
        }

        // Segments are a marker and a length, until the picture itself starts.
        for (var at = 2; at + 4 <= file.Length && file[at] == 0xFF && file[at + 1] != 0xDA;)
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
            if (length < 2 || at + 2 + length > file.Length)
            {
                return [];
            }

            var body = file.Slice(at + 4, length - 2);
            if (file[at + 1] == 0xE1 && body.StartsWith("Exif\0\0"u8))
            {
                return body[6..];
            }

            at += 2 + length;
        }

        return [];
    }

    /// <summary>The value or offset a directory holds under a tag.</summary>
    private static uint? Entry(ReadOnlySpan<byte> exif, uint directory, ushort tag, bool littleEndian)
    {
        if (directory > exif.Length - 2)
        {
            return null;
        }

        var count = UInt16(exif, (int)directory, littleEndian);
        for (var index = 0; index < count; index++)
        {
            var at = (int)directory + 2 + index * 12;
            if (at + 12 > exif.Length)
            {
                return null;
            }

            if (UInt16(exif, at, littleEndian) == tag)
            {
                return UInt32(exif, at + 8, littleEndian);
            }
        }

        return null;
    }

    private static DateOnly? Date(ReadOnlySpan<byte> exif, uint? offset)
    {
        const string format = "yyyy:MM:dd";
        return offset is { } at && at <= exif.Length - format.Length
               && DateOnly.TryParseExact(Encoding.ASCII.GetString(exif.Slice((int)at, format.Length)), format,
                   CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    private static ushort UInt16(ReadOnlySpan<byte> bytes, int at, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..])
        : BinaryPrimitives.ReadUInt16BigEndian(bytes[at..]);

    private static uint UInt32(ReadOnlySpan<byte> bytes, int at, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..])
        : BinaryPrimitives.ReadUInt32BigEndian(bytes[at..]);
}
