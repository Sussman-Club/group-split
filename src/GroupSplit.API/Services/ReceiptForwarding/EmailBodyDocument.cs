using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using GroupSplit.Shared;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>
/// A forwarded email body as the text a <see cref="TextReceiptDocument"/> prints: who sent it
/// and when, then the text part, or the words of the HTML part when there is none. The model
/// reads the text; the layout of the original email is not kept.
/// </summary>
internal static partial class EmailBodyDocument
{
    public static string FileName(ReceivedEmail email) => TextReceiptDocument.FileName(email.Subject, "Forwarded email");

    /// <summary>The lines to print. None when the body has no text.</summary>
    public static IReadOnlyList<string> Lines(ReceivedEmail email)
    {
        var header = new List<string>();
        if (!string.IsNullOrWhiteSpace(email.From))
        {
            header.Add($"From: {email.From.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(email.Subject))
        {
            header.Add($"Subject: {email.Subject.Trim()}");
        }

        if (email.CreatedAt is { } received)
        {
            header.Add($"Received: {received.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}");
        }

        var body = !string.IsNullOrWhiteSpace(email.Text) ? email.Text : FromHtml(email.Html ?? "");
        return TextReceiptDocument.Lines(header, body);
    }

    /// <summary>The words of <paramref name="html"/>, a line per block and a tab between table cells.</summary>
    private static string FromHtml(string html)
    {
        if (html.Length > TextReceiptDocument.MaxTextLength)
        {
            html = html[..TextReceiptDocument.MaxTextLength];
        }

        html = Hidden().Replace(html, "");
        html = LineBreaks().Replace(html, "\n");
        html = Cells().Replace(html, "\t");
        html = Tags().Replace(html, "");
        return WebUtility.HtmlDecode(html);
    }

    [GeneratedRegex(@"<!--.*?-->|<(script|style|head|title)\b[^>]*>.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"<br\b[^>]*>|</(p|div|tr|li|h[1-6]|table|blockquote|section|header|footer)\s*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex LineBreaks();

    [GeneratedRegex(@"</t[dh]\s*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Cells();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.None, 2000)]
    private static partial Regex Tags();
}
