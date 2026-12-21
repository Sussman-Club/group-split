using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GroupSplit.Shared;

/// <summary>
/// Receipt text as a plain text PDF, so it is stored, shown and read like any other receipt
/// file. The API prints a forwarded email's body with it, and the app prints text pasted
/// into the inbox before uploading it as a PDF.
/// </summary>
public static partial class TextReceiptDocument
{
    /// <summary>The most text the app accepts in one paste.</summary>
    public const int MaxPastedLength = 50_000;

    /// <summary>More than any receipt runs to; the rest of a longer text is left out.</summary>
    public const int MaxLines = 600;

    /// <summary>The most text read; a cut in the middle of a word is harmless.</summary>
    public const int MaxTextLength = 1_000_000;

    private const int LineWidth = 90;
    private const int LinesPerPage = 54;

    /// <summary>A file name from <paramref name="title"/>, or <paramref name="fallback"/> when it has none.</summary>
    public static string FileName(string? title, string fallback)
    {
        // The same characters on every platform, so the name opens wherever it is downloaded.
        var name = new string((title ?? "").Where(c => !char.IsControl(c) && !"\\/:*?\"<>|".Contains(c)).ToArray()).Trim();
        return (name.Length > 0 ? name[..Math.Min(name.Length, 80)].TrimEnd() : fallback) + ".pdf";
    }

    /// <summary>
    /// The lines to print: <paramref name="header"/>, a blank line, then <paramref name="text"/>,
    /// wrapped and capped at <see cref="MaxLines"/>. None when the text has no words.
    /// </summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<string> header, string text)
    {
        var body = Clean(text);
        if (body.Count == 0)
        {
            return [];
        }

        var lines = new List<string>(header);
        if (header.Count > 0)
        {
            lines.Add("");
        }

        lines.AddRange(body);
        var wrapped = lines.SelectMany(Wrap).ToList();
        if (wrapped.Count > MaxLines)
        {
            wrapped = [.. wrapped.Take(MaxLines - 1), "[The rest of this text was left out.]"];
        }

        return wrapped;
    }

    /// <summary>Trimmed lines, table cells spaced apart, and no more than one blank line in a row.</summary>
    private static List<string> Clean(string text)
    {
        if (text.Length > MaxTextLength)
        {
            text = text[..MaxTextLength];
        }

        var lines = new List<string>();
        foreach (var raw in Invisible().Replace(text, "").ReplaceLineEndings("\n").Split('\n'))
        {
            var cells = raw.Split('\t').Select(cell => Spaces().Replace(cell, " ").Trim()).Where(cell => cell.Length > 0);
            var line = string.Join("   ", cells);
            if (line.Length > 0 || (lines.Count > 0 && lines[^1].Length > 0))
            {
                lines.Add(line);
            }
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private static IEnumerable<string> Wrap(string line)
    {
        while (line.Length > LineWidth)
        {
            var cut = line.LastIndexOf(' ', LineWidth);
            if (cut <= 0)
            {
                cut = LineWidth;
            }

            yield return line[..cut].TrimEnd();
            line = line[cut..].TrimStart();
        }

        yield return line;
    }

    /// <summary>A PDF of <paramref name="lines"/> in Helvetica, one page per <see cref="LinesPerPage"/> lines.</summary>
    public static byte[] Pdf(IReadOnlyList<string> lines)
    {
        var pages = lines.Chunk(LinesPerPage).ToList();
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"
        };
        var kids = new List<string>();
        foreach (var page in pages)
        {
            var content = new StringBuilder("BT /F1 10 Tf 13 TL 40 752 Td\n");
            foreach (var line in page)
            {
                content.Append('(').Append(Encode(line)).Append(") Tj T*\n");
            }

            content.Append("ET");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {objects.Count} 0 R >>");
            kids.Add($"{objects.Count} 0 R");
        }

        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids)}] /Count {pages.Count} >>";

        // Every character below is one byte in Latin-1, so string offsets are byte offsets.
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    /// <summary>
    /// A line in WinAnsi, the encoding of the standard fonts, with PDF string escapes. A
    /// character it lacks becomes its unaccented form, or a question mark.
    /// </summary>
    private static string Encode(string line)
    {
        var encoded = new StringBuilder(line.Length);
        foreach (var c in line.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            var mapped = c switch
            {
                '€' => '\x80',
                '…' => '\x85',
                '‘' => '\x91',
                '’' => '\x92',
                '“' => '\x93',
                '”' => '\x94',
                '•' => '\x95',
                '–' => '\x96',
                '—' => '\x97',
                '™' => '\x99',
                '−' => '-',
                _ => c
            };
            if (mapped is '\\' or '(' or ')')
            {
                encoded.Append('\\').Append(mapped);
            }
            else if (mapped is >= ' ' and <= '~' or >= '\xA0' and <= '\xFF' || mapped != c)
            {
                encoded.Append(mapped);
            }
            else
            {
                var plain = c.ToString().Normalize(NormalizationForm.FormKD).Where(part => part is >= ' ' and <= '~').ToArray();
                encoded.Append(plain.Length > 0 ? new string(plain) : "?");
            }
        }

        return encoded.ToString();
    }

    [GeneratedRegex(@"[\u00AD\u034F\u200B-\u200D\u2060\uFEFF]")]
    private static partial Regex Invisible();

    [GeneratedRegex(@"[\s\u00A0\u2000-\u200A\u202F\u205F\u3000]+")]
    private static partial Regex Spaces();
}
