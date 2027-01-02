using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.Shared;

namespace GroupSplit.App.Web.Test.Components;

public class ReceiptSectionTest : ComponentTest
{
    private readonly Guid _expense = Guid.NewGuid();

    private static ReceiptResponse Bill(Guid expenseId) =>
        new(Guid.NewGuid(), expenseId, 37.15m, 0, 0, 37.15m, 0, true, true,
        [new ReceiptItemResponse(Guid.NewGuid(), "Chicken burrito", 37.15m, 1, 37.15m, 0,
            Guid.NewGuid(), "Everyone", new EvenSplitRuleDto())]);

    private ReceiptAttachmentResponse Attachment(string fileName = "dinner.jpg") =>
        new(Guid.NewGuid(), _expense, null, null, fileName, "image/jpeg", 2048, DateTimeOffset.UtcNow);

    [Fact]
    public void An_empty_section_stays_compact_and_asks_its_dialog_for_the_panel()
    {
        var opened = 0;
        var page = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.OpenRequested, () => opened++));

        Assert.Contains("Receipts", page.Markup);
        Assert.Contains("No receipt added yet", page.Markup);
        Assert.Contains("Add receipt", page.Markup);
        Assert.DoesNotContain("Add an original receipt", page.Markup);

        page.FindAll("button").Single(button => button.TextContent.Contains("Add receipt")).Click();

        Assert.Equal(1, opened);
        Assert.DoesNotContain("Add an original receipt", page.Markup);
    }

    [Fact]
    public void The_panel_of_an_expense_with_no_receipt_opens_on_the_uploader()
    {
        var page = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.Expanded, true));

        Assert.Contains("Add an original receipt", page.Markup);
        Assert.Contains("Reading it is optional", page.Markup);
        Assert.DoesNotContain("No receipt added yet", page.Markup);
    }

    [Fact]
    public void It_keeps_the_original_and_itemized_receipt_as_separate_rows()
    {
        var attachment = Attachment();
        var opened = 0;
        var summary = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.Receipt, Bill(_expense))
            .Add(c => c.Attachments, [attachment])
            .Add(c => c.OpenRequested, () => opened++));

        Assert.DoesNotContain("Original receipt", summary.Markup);
        summary.FindAll("button").Single(button => button.TextContent.Contains("Open receipts")).Click();
        Assert.Equal(1, opened);

        var panel = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.Receipt, Bill(_expense))
            .Add(c => c.Attachments, [attachment])
            .Add(c => c.Expanded, true));

        Assert.Contains("Original receipt", panel.Markup);
        Assert.Contains("dinner.jpg", panel.Markup);
        Assert.DoesNotContain("Add another original file", panel.Markup);
        Assert.DoesNotContain("Add receipt", panel.Markup);
        Assert.Empty(panel.FindComponents<ReceiptFilePicker>());
        Assert.Contains("Itemized receipt", panel.Markup);
        Assert.Contains("Chicken burrito", panel.Markup);
        Assert.DoesNotContain("Hide itemized receipt", panel.Markup);
    }

    [Fact]
    public void View_original_uses_the_inline_file_url()
    {
        var attachment = Attachment();
        var panel = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.Attachments, [attachment])
            .Add(c => c.Expanded, true));

        panel.FindAll("button").Single(button => button.TextContent.Contains("Original preview")).Click();

        panel.WaitForAssertion(() => Assert.NotEmpty(panel.FindAll("img")));
        Assert.Contains("receipt-attachments", panel.Find("img").GetAttribute("src"));
        Assert.Contains("inline=true", panel.Find("img").GetAttribute("src"));
    }

    [Fact]
    public void View_original_renders_the_pdf_preview_with_download_available()
    {
        var attachment = Attachment("dinner.pdf") with
        {
            ContentType = "application/pdf"
        };
        var panel = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.Attachments, [attachment])
            .Add(c => c.Expanded, true));

        panel.FindAll("button").Single(button => button.TextContent.Contains("Original preview")).Click();

        panel.WaitForAssertion(() => Assert.Contains("PDF preview", panel.Markup));
        Assert.Empty(panel.FindAll("iframe"));
        Assert.Contains("Download PDF", panel.Markup);
        Assert.Single(panel.FindComponents<PdfReceiptPreview>());
        Assert.Single(panel.FindAll("canvas"));
    }

    [Fact]
    public void Read_and_remove_actions_are_forwarded_to_the_parent()
    {
        var attachment = Attachment("dinner.pdf") with
        {
            ContentType = "application/pdf"
        };
        ReceiptAttachmentResponse? read = null;
        ReceiptAttachmentResponse? removed = null;
        var panel = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.Attachments, [attachment])
            .Add(c => c.Expanded, true)
            .Add(c => c.TranscribeRequested, value => read = value)
            .Add(c => c.DeleteRequested, value => removed = value));

        panel.FindAll("button").Single(button => button.TextContent.Contains("Read receipt")).Click();
        panel.FindAll("button").Single(button => button.TextContent.Contains("Remove")).Click();

        Assert.Equal(attachment, read);
        Assert.Equal(attachment, removed);
        Assert.Contains("dinner.pdf", panel.Markup);
    }

    [Fact]
    public void An_editable_itemized_receipt_forwards_the_edit_action()
    {
        var bill = Bill(_expense) with
        {
            CanEdit = true
        };
        ReceiptResponse? edited = null;
        var panel = Render<ReceiptSection>(p => p
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.Receipt, bill)
            .Add(c => c.Expanded, true)
            .Add(c => c.EditRequested, value => edited = value));

        panel.FindAll("button").Single(button => button.TextContent.Contains("Edit itemized receipt")).Click();

        Assert.Same(bill, edited);
    }
}
