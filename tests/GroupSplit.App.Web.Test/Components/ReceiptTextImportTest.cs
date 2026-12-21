using Bunit;
using GroupSplit.App.Shared.Pages;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// Adding a receipt by pasting its text, with no photo or PDF: the app prints it into a text
/// PDF and imports that like an upload.
/// </summary>
public class ReceiptTextImportTest : ComponentTest
{
    private const string Pasted = "Bakery\nBread 4,00 €\nTotal 4,00 €";
    private readonly Mock<IReceiptsClient> _client = new();
    private string? _fileName;
    private byte[]? _content;

    private void Imports(ReceiptImportResponse result) => _client
        .Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
        .Callback<FileParameter, CancellationToken>((file, _) =>
        {
            _fileName = file.FileName;
            using var buffer = new MemoryStream();
            file.Data.CopyTo(buffer);
            _content = buffer.ToArray();
        })
        .ReturnsAsync(result);

    private async Task<(IRenderedComponent<MudDialogProvider> Dialogs, IRenderedComponent<ReceiptInbox> Page)> PasteAsync()
    {
        _client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _client.Setup(x => x.GetReceiptForwardingAddressAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptForwardingResponse(null));
        Services.AddSingleton(_client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();

        await page.FindAll("button").First(b => b.TextContent.Contains("Add receipt")).ClickAsync(new MouseEventArgs());
        await dialogs.WaitForElement(".gs-receipt-text-action").ClickAsync(new MouseEventArgs());
        Assert.True(dialogs.Find(".gs-receipt-text-submit").HasAttribute("disabled"));
        await dialogs.Find(".gs-receipt-text-field textarea").InputAsync(new ChangeEventArgs { Value = Pasted });
        await dialogs.Find(".gs-receipt-text-submit").ClickAsync(new MouseEventArgs());
        return (dialogs, page);
    }

    [Fact]
    public async Task Pasted_text_is_sent_and_the_new_receipt_opens()
    {
        var receiptId = Guid.NewGuid();
        Imports(new ReceiptImportResponse(ReceiptImportOutcome.Added, receiptId, null));

        var (dialogs, _) = await PasteAsync();

        _client.Verify(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()), Times.Once());
        Assert.Equal("Bakery.pdf", _fileName);
        Assert.Equal(TextReceiptDocument.Pdf(TextReceiptDocument.Lines([], Pasted)), _content);
        dialogs.WaitForAssertion(() => Assert.EndsWith($"/inbox/receipts/{receiptId}", Services.GetRequiredService<NavigationManager>().Uri));
        dialogs.WaitForAssertion(() => Assert.Empty(dialogs.FindAll(".gs-receipt-text-field")));
    }

    [Fact]
    public async Task A_failed_import_keeps_the_pasted_text()
    {
        _client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException("down", 503, "", new Dictionary<string, IEnumerable<string>>(), null));

        var (dialogs, _) = await PasteAsync();

        dialogs.WaitForAssertion(() => Assert.Equal(Pasted, dialogs.Find(".gs-receipt-text-field textarea").GetAttribute("value")
            ?? dialogs.Find(".gs-receipt-text-field textarea").TextContent));
        Assert.False(dialogs.Find(".gs-receipt-text-submit").HasAttribute("disabled"));
    }
}
