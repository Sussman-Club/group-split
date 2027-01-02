using System.Text;
using GroupSplit.API.Services.ReceiptForwarding;

namespace GroupSplit.API.Test.Receipts;

/// <summary>A forwarded email body turned into the text PDF the receipt reader is given.</summary>
public sealed class EmailBodyDocumentTest
{
    private static ReceivedEmail Email(string? html, string? text = null, string? subject = "Order 1234") =>
        new("orders@shop.example", subject, html, text);

    [Fact]
    public void Html_keeps_the_words_and_rows_and_drops_markup_styles_and_hidden_characters()
    {
        var lines = EmailBodyDocument.Lines(Email("""
            <html><head><title>Order</title><style>p { color: red }</style></head>
            <body><span style="display:none">Thanks&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;</span>
            <!-- tracking --><script>track()</script>
            <p>Your&nbsp;order&nbsp;&amp; receipt</p>
            <table><tr><td>Denim jacket</td><td>  29,95 €</td></tr><tr><td>Postage</td><td>2,99 €</td></tr></table>
            Total<br>32,94 €</body></html>
            """));

        Assert.Equal([
            "From: orders@shop.example",
            "Subject: Order 1234",
            "",
            "Thanks",
            "",
            "Your order & receipt",
            "",
            "Denim jacket   29,95 €",
            "Postage   2,99 €",
            "",
            "Total",
            "32,94 €"
        ], lines);
    }

    [Fact]
    public void The_html_is_read_first_and_the_plain_text_only_when_the_html_says_nothing()
    {
        const string text = "Open this email in a browser\r\n\r\n\r\nTotal 5,00";

        Assert.Equal(["Total 5,00 €"], EmailBodyDocument.Lines(Email("<p>Total 5,00 €</p>", text)).Skip(3));
        Assert.Equal(["Open this email in a browser", "", "Total 5,00"], EmailBodyDocument.Lines(Email("<img src=\"cid:logo\">", text)).Skip(3));
    }

    [Fact]
    public void An_emoji_or_a_broken_character_prints_as_a_question_mark()
    {
        var pdf = Encoding.Latin1.GetString(EmailBodyDocument.Pdf(["Shipped \U0001F4E6 today", "Half a pair \uD83D and \uFFFE"]));

        Assert.Contains("(Shipped ? today) Tj", pdf);
        Assert.Contains("(Half a pair ? and ?) Tj", pdf);
    }

    [Fact]
    public void A_body_with_no_text_gives_nothing_to_import()
    {
        Assert.Empty(EmailBodyDocument.Lines(Email("<img src=\"cid:logo\"><p>&nbsp;</p>")));
    }

    [Fact]
    public void Long_lines_wrap_and_a_very_long_email_is_cut_short()
    {
        var words = string.Join(' ', Enumerable.Repeat("word", 50));
        Assert.All(EmailBodyDocument.Lines(Email(null, words)), line => Assert.True(line.Length <= 90));

        var lines = EmailBodyDocument.Lines(Email(null, string.Join('\n', Enumerable.Range(1, 1000))));
        Assert.Equal(EmailBodyDocument.MaxLines, lines.Count);
        Assert.Equal("[The rest of this email was left out.]", lines[^1]);
    }

    [Fact]
    public void The_pdf_has_a_page_per_fifty_four_lines_and_escapes_its_text()
    {
        var lines = Enumerable.Range(1, 60).Select(line => $"Line (#{line}) \\ café ✓").ToList();

        var pdf = Encoding.Latin1.GetString(EmailBodyDocument.Pdf(lines));

        Assert.StartsWith("%PDF-1.4\n", pdf);
        Assert.Contains("/Count 2", pdf);
        Assert.Contains("(Line \\(#1\\) \\\\ caf\u00e9 ?) Tj", pdf);
        Assert.EndsWith("%%EOF\n", pdf);
        var xref = int.Parse(pdf[(pdf.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10)..].Split('\n')[0]);
        Assert.StartsWith("xref\n", pdf[xref..]);
    }

    [Theory]
    [InlineData("Re: Your order \"1234\" / jacket?", "Re Your order 1234  jacket.pdf")]
    [InlineData("\U0001F4E6 Your order", "Your order.pdf")]
    [InlineData("   ", "Forwarded email.pdf")]
    [InlineData(null, "Forwarded email.pdf")]
    public void The_file_is_named_after_the_subject(string? subject, string expected)
    {
        Assert.Equal(expected, EmailBodyDocument.FileName(Email(null, "x", subject)));
    }
}
