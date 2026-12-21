using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Pages;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>The receipt inbox's forwarding address: shown when email is received, copied, replaced.</summary>
public class ReceiptForwardingTest : ComponentTest
{
    private readonly Mock<IReceiptsClient> _client = new();

    private void Serves(string? address)
    {
        _client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _client.Setup(x => x.GetReceiptForwardingAddressAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptForwardingResponse(address));
        Services.AddSingleton(_client.Object);
    }

    [Fact]
    public void A_deployment_without_email_shows_no_forwarding_button()
    {
        Serves(null);
        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => _client.Verify(x => x.GetReceiptForwardingAddressAsync(It.IsAny<CancellationToken>()), Times.Once()));
        Assert.Empty(page.FindAll(".gs-receipt-forward-action"));
    }

    [Fact]
    public async Task The_address_is_shown_and_can_be_replaced_after_a_warning()
    {
        Serves("abcdefghijklmnop@receipts.example.com");
        _client.Setup(x => x.RotateReceiptForwardingAddressAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptForwardingResponse("qrstuvwxyz234567@receipts.example.com"));
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Single(page.FindAll(".gs-receipt-forward-action")));
        await page.Find(".gs-receipt-forward-action").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Equal("abcdefghijklmnop@receipts.example.com",
            dialogs.Find(".gs-receipt-forwarding-address input").GetAttribute("value")));

        await dialogs.FindAll("button").Single(b => b.TextContent.Contains("Get a new address")).ClickAsync(new MouseEventArgs());
        Assert.Contains("will be ignored", dialogs.Find(".gs-receipt-forwarding-rotate").TextContent);
        _client.Verify(x => x.RotateReceiptForwardingAddressAsync(It.IsAny<CancellationToken>()), Times.Never());

        await dialogs.Find(".gs-receipt-forwarding-rotate button").ClickAsync(new MouseEventArgs());

        dialogs.WaitForAssertion(() => Assert.Equal("qrstuvwxyz234567@receipts.example.com",
            dialogs.Find(".gs-receipt-forwarding-address input").GetAttribute("value")));
        Assert.Empty(dialogs.FindAll(".gs-receipt-forwarding-rotate"));
    }
}
