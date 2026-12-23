using System.Buffers.Binary;
using System.Text;
using GroupSplit.API.Services.ReceiptTranscription;

namespace GroupSplit.API.Test.Receipts;

public sealed class PhotoDateTest
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reads_the_day_a_camera_wrote(bool littleEndian) =>
        Assert.Equal(new DateOnly(2026, 12, 22), PhotoDate.Of(Photo("2026:12:22 16:09:37", littleEndian: littleEndian)));

    [Fact]
    public void Prefers_the_day_it_was_taken_over_the_day_it_was_edited() =>
        Assert.Equal(new DateOnly(2026, 12, 20), PhotoDate.Of(Photo("2026:12:22 16:09:37", "2026:12:20 10:00:00")));

    [Theory]
    [InlineData("0000:00:00 00:00:00")]
    [InlineData("                   ")]
    public void A_camera_without_a_clock_says_nothing(string written) => Assert.Null(PhotoDate.Of(Photo(written)));

    [Fact]
    public void Anything_else_is_no_photo()
    {
        Assert.Null(PhotoDate.Of([]));
        Assert.Null(PhotoDate.Of("%PDF-1.7"u8));
        Assert.Null(PhotoDate.Of([0xFF, 0xD8, 0xFF, 0xD9]));
    }

    /// <summary>The bytes are an upload: cut short or altered anywhere, they are no date and not a crash.</summary>
    [Fact]
    public void A_damaged_file_never_throws()
    {
        var photo = Photo("2026:12:22 16:09:37", "2026:12:20 10:00:00");
        for (var length = 0; length < photo.Length; length++)
        {
            PhotoDate.Of(photo.AsSpan(0, length));
        }

        for (var at = 2; at < photo.Length; at++)
        {
            foreach (var value in new byte[] { 0x00, 0x7F, 0x80, 0xFF })
            {
                var damaged = photo.ToArray();
                damaged[at] = value;
                PhotoDate.Of(damaged);
            }
        }
    }

    /// <summary>A JPEG with nothing in it but the EXIF block of a photo.</summary>
    internal static byte[] Photo(string written, string? taken = null, bool littleEndian = true)
    {
        // The header, one directory of up to two entries, the other of one, then the texts.
        var tiff = new byte[100];
        Encoding.ASCII.GetBytes(littleEndian ? "II" : "MM").CopyTo(tiff, 0);
        Write16(2, 42);
        Write32(4, 8);
        Write16(8, (ushort)(taken is null ? 1 : 2));
        Entry(10, 0x0132, 2, 20, 60);
        if (taken is not null)
        {
            Entry(22, 0x8769, 4, 1, 40);
            Write16(40, 1);
            Entry(42, 0x9003, 2, 20, 80);
            Encoding.ASCII.GetBytes(taken).CopyTo(tiff, 80);
        }

        Encoding.ASCII.GetBytes(written).CopyTo(tiff, 60);
        byte[] exif = [.. "Exif\0\0"u8, .. tiff];
        var length = exif.Length + 2;
        return [0xFF, 0xD8, 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. exif, 0xFF, 0xD9];

        void Entry(int at, ushort tag, ushort type, uint count, uint value)
        {
            Write16(at, tag);
            Write16(at + 2, type);
            Write32(at + 4, count);
            Write32(at + 8, value);
        }

        void Write16(int at, ushort value)
        {
            if (littleEndian)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(at), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at), value);
            }
        }

        void Write32(int at, uint value)
        {
            if (littleEndian)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(at), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at), value);
            }
        }
    }
}
