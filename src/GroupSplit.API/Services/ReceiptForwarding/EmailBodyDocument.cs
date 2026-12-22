using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>
/// An email body as a plain text PDF, so it is stored, shown and read like any other receipt
/// file. The model reads the text; the layout of the original email is not kept.
/// </summary>
internal static partial class EmailBodyDocument
{
    /// <summary>More than any receipt runs to; the rest of a longer email is left out.</summary>
    internal const int MaxLines = 600;

    private const int LineWidth = 90;
    private const int LinesPerPage = 54;
    private const int MaxBodyLength = 1_000_000;

    public static string FileName(ReceivedEmail email)
    {
        // The same characters on every platform, so the name opens wherever it is downloaded.
        var subject = new string((email.Subject ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && !"\\/:*?\"<>|".Contains(c)).ToArray()).Trim();
        return (subject.Length > 0 ? subject[..Math.Min(subject.Length, 80)].TrimEnd() : "Forwarded email") + ".pdf";
    }

    /// <summary>
    /// The lines to print: who sent it, then the body. None when the body has no text. When it
    /// arrived is left out, so the same email forwarded twice makes the same file and is
    /// recognised as a duplicate.
    /// </summary>
    public static IReadOnlyList<string> Lines(ReceivedEmail email)
    {
        // The html first: the text part of an order email often only says to open it in a browser.
        var body = Clean(FromHtml(email.Html ?? ""));
        if (body.Count == 0)
        {
            body = Clean(email.Text ?? "");
        }

        if (body.Count == 0)
        {
            return [];
        }

        var header = new List<string>();
        if (!string.IsNullOrWhiteSpace(email.From))
        {
            header.Add($"From: {email.From.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(email.Subject))
        {
            header.Add($"Subject: {email.Subject.Trim()}");
        }

        var lines = new List<string>(header);
        if (header.Count > 0)
        {
            lines.Add("");
        }

        lines.AddRange(body);
        var wrapped = lines.SelectMany(Wrap).Take(MaxLines + 1).ToList();
        if (wrapped.Count > MaxLines)
        {
            wrapped = [.. wrapped.Take(MaxLines - 1), "[The rest of this email was left out.]"];
        }

        return wrapped;
    }

    private static string FromHtml(string html)
    {
        if (html.Length > MaxBodyLength)
        {
            html = html[..MaxBodyLength];
        }

        try
        {
            html = Hidden().Replace(html, "");
            html = LineBreaks().Replace(html, "\n");
            html = Cells().Replace(html, "\t");
            html = Tags().Replace(html, "");
        }
        catch (RegexMatchTimeoutException)
        {
            // Markup made to be slow to read. It would be just as slow on every retry.
            return "";
        }

        return WebUtility.HtmlDecode(html);
    }

    /// <summary>Trimmed lines, table cells spaced apart, and no more than one blank line in a row.</summary>
    private static List<string> Clean(string text)
    {
        if (text.Length > MaxBodyLength)
        {
            text = text[..MaxBodyLength];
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
        // Emoji first: normalizing half of a surrogate pair, or U+FFFE, throws.
        var printable = string.Concat(line.EnumerateRunes().Select(rune => rune.IsBmp && rune.Value != 0xFFFE ? rune.ToString() : "?"));
        var encoded = new StringBuilder(printable.Length);
        foreach (var c in printable.Normalize(NormalizationForm.FormC))
        {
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

    [GeneratedRegex(@"<!--.*?-->|<(script|style|head|title)\b[^>]*>.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"<br\b[^>]*>|</(p|div|tr|li|h[1-6]|table|blockquote|section|header|footer)\s*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex LineBreaks();

    [GeneratedRegex(@"</t[dh]\s*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Cells();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.None, 2000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"[\u00AD\u034F\u200B-\u200D\u2060\uFEFF]")]
    private static partial Regex Invisible();

    [GeneratedRegex(@"[\s\u00A0\u2000-\u200A\u202F\u205F\u3000]+")]
    private static partial Regex Spaces();
}
