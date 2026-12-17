using Bunit;
using GroupSplit.App.Shared.Pages;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components;
using Moq;
using MudBlazor;
using Microsoft.AspNetCore.Components.Web;

namespace GroupSplit.App.Web.Test.Components;

public class ReceiptInboxReviewTest : ComponentTest
{
    public ReceiptInboxReviewTest() => Services.AddSingleton(Mock.Of<IMerchantCommands>());

    [Fact]
    public void Pending_and_failed_receipt_loads_show_status_and_allow_retry()
    {
        var id = Guid.NewGuid();
        var pending = new TaskCompletionSource<ReceiptInboxResponse>();
        var client = new Mock<IReceiptsClient>();
        client.SetupSequence(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .Returns(pending.Task)
            .ReturnsAsync(new ReceiptInboxResponse(id, null, "USD", new SaveReceiptRequest(), []));
        client.Setup(x => x.MatchReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));
        Assert.Single(page.FindAll("[role='status'][aria-busy='true']"));
        pending.SetException(new HttpRequestException());
        page.WaitForAssertion(() => Assert.Single(page.FindAll("[role='alert']")));
        page.FindAll("button").Single(button => button.TextContent.Trim() == "Try again").Click();
        page.WaitForAssertion(() => Assert.Contains("Receipt details", page.Markup));
    }

    [Fact]
    public void A_receipt_that_is_not_there_says_so_instead_of_offering_a_retry()
    {
        var id = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(Errors.Refusals.Of(404, GroupSplit.Shared.Errors.ErrorCodes.InboxReceiptNotFound));
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));

        page.WaitForAssertion(() => Assert.Contains("That receipt is no longer here", page.Markup));
        Assert.Empty(page.FindAll("[role='alert']"));
        Assert.DoesNotContain(page.FindAll("button"), button => button.TextContent.Trim() == "Try again");
        Snackbar.Verify(x => x.Add(It.IsAny<string>(), It.IsAny<Severity>(), It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void A_previous_receipt_read_cannot_replace_the_current_route()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var pending = new TaskCompletionSource<ReceiptInboxResponse>();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(first, It.IsAny<CancellationToken>())).Returns(pending.Task);
        client.Setup(x => x.GetReceiptInboxAsync(second, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptInboxResponse(second, Guid.NewGuid(), "USD", new SaveReceiptRequest(), []) { ExpenseName = "Current expense" });
        client.Setup(x => x.MatchReceiptInboxAsync(first, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, first));
        page.Render(parameters => parameters.Add(p => p.Id, second));
        page.WaitForAssertion(() => Assert.Contains("Current expense", page.Markup));
        pending.SetResult(new ReceiptInboxResponse(first, null, "USD", new SaveReceiptRequest(), []));
        page.WaitForAssertion(() =>
        {
            client.Verify(x => x.MatchReceiptInboxAsync(first, It.IsAny<CancellationToken>()), Times.Once);
            Assert.Contains("Current expense", page.Markup);
        });
    }

    [Fact]
    public async Task Comparing_a_filed_receipt_opens_both_sides_and_keep_both_deletes_nothing()
    {
        var id = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var row = new ReceiptInboxResponse(id, null, "USD", new SaveReceiptRequest { MerchantName = "Inbox copy" }, [])
        { PossibleDuplicates = [new ReceiptDuplicateCandidate(otherId, Guid.NewGuid())] };
        var other = new ReceiptInboxResponse(otherId, Guid.NewGuid(), "USD", new SaveReceiptRequest { MerchantName = "Filed copy" }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(row);
        client.Setup(x => x.GetReceiptInboxAsync(otherId, It.IsAny<CancellationToken>())).ReturnsAsync(other);
        client.Setup(x => x.MatchReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));
        page.WaitForAssertion(() => Assert.Contains("Compare receipts", page.Markup));
        var pending = page.FindAll("button").Single(button => button.TextContent.Trim() == "Compare receipts").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Contains("Filed copy", dialogs.Markup));
        Assert.Contains("Inbox copy", dialogs.Markup);
        await dialogs.FindAll("button").Single(button => button.TextContent.Contains("Keep both")).ClickAsync(new MouseEventArgs());
        await pending;
        client.Verify(x => x.DeleteReceiptInboxAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Expense_duplicate_review_shows_itemized_bills_without_original_files()
    {
        var id = Guid.NewGuid();
        var expense = Guid.NewGuid();
        var firstFile = Guid.NewGuid();
        var secondFile = Guid.NewGuid();
        var row = new ReceiptInboxResponse(id, null, "USD", new SaveReceiptRequest { MerchantName = "Store", Total = 12, Subtotal = 12, Items = [new ReceiptItemInput { Name = "Inbox item", UnitPrice = 12, TotalPrice = 12 }] },
            [new ReceiptAttachmentResponse(firstFile, null, null, id, "inbox.jpg", "image/jpeg", 1, DateTimeOffset.UtcNow)]);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(row);
        client.Setup(x => x.MatchReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([new ReceiptExpenseCandidate(expense, "Store", 12, "USD", DateTimeOffset.UtcNow, HasReceipt: true)]);
        var receipts = new Mock<IReceiptCommands>();
        receipts.Setup(x => x.GetAsync(expense, It.IsAny<CancellationToken>())).ReturnsAsync(new ReceiptResponse(Guid.NewGuid(), expense, 12, 0, 0, 12, 0, false, false,
            [new ReceiptItemResponse(Guid.NewGuid(), "Existing item", 12, 1, 12, 0, null, null, null)]));
        Services.AddSingleton(receipts.Object);
        ReceiptAttachments.Setup(x => x.GetAsync(expense, It.IsAny<CancellationToken>())).ReturnsAsync([new ReceiptAttachmentResponse(secondFile, expense, null, null, "existing.jpg", "image/jpeg", 1, DateTimeOffset.UtcNow)]);
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));
        page.WaitForAssertion(() => Assert.Contains("Possible duplicate receipt", page.Markup));
        var pending = page.FindAll("button").Single(button => button.TextContent.Trim() == "Review").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Equal(2, dialogs.FindAll(".gs-itemized-slip").Count));
        Assert.Contains("Inbox item", dialogs.Markup);
        Assert.Contains("Existing item", dialogs.Markup);
        Assert.DoesNotContain("inbox.jpg", dialogs.Markup);
        Assert.Empty(dialogs.FindAll(".gs-pdf-preview, .gs-compare-original"));
        ReceiptAttachments.Verify(x => x.GetAsync(expense, It.IsAny<CancellationToken>()), Times.Never);
        var controls = dialogs.FindAll("button").Where(button => button.TextContent.Trim() == "See original").ToArray();
        Assert.Equal(2, controls.Length);
        await controls[0].ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Contains("inbox.jpg", dialogs.Markup));
        Assert.DoesNotContain("existing.jpg", dialogs.Markup);
        await dialogs.FindAll("button").Single(button => button.TextContent.Trim() == "See original").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Contains("existing.jpg", dialogs.Markup));
        ReceiptAttachments.Verify(x => x.GetAsync(expense, It.IsAny<CancellationToken>()), Times.Once);
        await dialogs.FindAll("button").Single(button => button.TextContent.Trim() == "Cancel").ClickAsync(new MouseEventArgs());
        await pending;
    }

    [Fact]
    public void A_match_can_be_dismissed_without_removing_the_receipt()
    {
        var id = Guid.NewGuid();
        var expense = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptInboxResponse(id, null, "USD", new SaveReceiptRequest(), []));
        client.Setup(x => x.MatchReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ReceiptExpenseCandidate(expense, "Lunch", 12, "USD", DateTimeOffset.UtcNow)]);
        client.Setup(x => x.DismissReceiptInboxMatchAsync(id, expense, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));
        page.WaitForAssertion(() => Assert.Contains("Lunch", page.Markup));
        page.FindAll("button").Single(button => button.TextContent.Trim() == "Not the same").Click();
        page.WaitForAssertion(() => Assert.DoesNotContain("Lunch", page.Markup));
        Assert.Contains("Find existing expense", page.Markup);
        client.Verify(x => x.DismissReceiptInboxMatchAsync(id, expense, It.IsAny<CancellationToken>()), Times.Once);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Original_opens_by_default_when_items_are_missing(bool hasItems)
    {
        var id = Guid.NewGuid();
        var details = new SaveReceiptRequest { Items = hasItems ? [new ReceiptItemInput { Name = "Lunch" }] : [] };
        var attachment = new ReceiptAttachmentResponse(Guid.NewGuid(), null, null, id, "receipt.pdf", "application/pdf", 10, DateTimeOffset.UtcNow);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptInboxResponse(id, null, "USD", details, [attachment]));
        client.Setup(x => x.MatchReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var bank = new Mock<IInboxClient>();
        bank.Setup(x => x.GetInboxAsync(It.IsAny<InboxStatus?>(), It.IsAny<DateOnly?>(), It.IsAny<DateOnly?>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResponseOfBankTransactionResponse([], 1, 100, 0));
        Services.AddSingleton(client.Object);
        Services.AddSingleton(bank.Object);

        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));

        page.WaitForAssertion(() => Assert.Equal(!hasItems, page.Find("details.gs-receipt-review-original").HasAttribute("open")));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unfiled_receipt_offers_the_action_for_its_status(bool ignored)
    {
        var id = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptInboxResponse(id, null, "USD", new SaveReceiptRequest(), []) { IsIgnored = ignored });
        client.Setup(x => x.MatchReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.IgnoreInboxReceiptAsync(id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        client.Setup(x => x.RestoreInboxReceiptAsync(id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));
        var action = ignored ? "Restore receipt" : "Ignore receipt";
        page.WaitForAssertion(() => Assert.Contains(action, page.Markup));
        page.FindAll("button").Single(button => button.TextContent.Trim() == action).Click();
        if (ignored)
        {
            client.Verify(x => x.RestoreInboxReceiptAsync(id, It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            client.Verify(x => x.IgnoreInboxReceiptAsync(id, It.IsAny<CancellationToken>()), Times.Once);
        }

        Assert.EndsWith(ignored ? "/inbox/receipts" : "/inbox/receipts?status=ignored", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public void Added_receipt_shows_expense_and_only_available_actions()
    {
        var id = Guid.NewGuid();
        var expense = Guid.NewGuid();
        var attachment = new ReceiptAttachmentResponse(Guid.NewGuid(), expense, null, id, "receipt.jpg", "image/jpeg", 10, DateTimeOffset.UtcNow);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptInboxResponse(id, expense, "USD", new SaveReceiptRequest(), [attachment]) { ExpenseName = "Team lunch" });
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));
        page.WaitForAssertion(() => Assert.Contains("Team lunch", page.Markup));
        Assert.Contains("View expense", page.Markup);
        Assert.DoesNotContain("Ignore receipt", page.Markup);
        Assert.DoesNotContain("Edit receipt details", page.Markup);
        Assert.Contains($"/api/transactions/{expense}/receipt-attachments/{attachment.Id}?inline=true", page.Markup);
        client.Verify(x => x.MatchReceiptInboxAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void An_unread_receipt_offers_to_read_it_and_a_failed_reading_says_what_failed()
    {
        var id = Guid.NewGuid();
        var attachment = new ReceiptAttachmentResponse(Guid.NewGuid(), null, null, id, "receipt.pdf", "application/pdf", 10, DateTimeOffset.UtcNow);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.GetReceiptInboxAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptInboxResponse(id, null, "USD", new SaveReceiptRequest(), [attachment]));
        client.Setup(x => x.MatchReceiptInboxAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.TranscribeInboxReceiptAsync(id, attachment.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(Errors.Refusals.Of(502, GroupSplit.Shared.Errors.ErrorCodes.ReceiptTranscriptionProviderUnavailable));
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInboxReview>(parameters => parameters.Add(p => p.Id, id));

        page.WaitForAssertion(() => Assert.Contains("has not been read yet", page.Markup));
        page.Find(".gs-receipt-unread button").Click();
        page.WaitForAssertion(() => Snackbar.Verify(x => x.Add(
            It.Is<string>(message => message.StartsWith("Could not read the receipt.") && message.Contains("enter the details yourself")),
            Severity.Error, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()), Times.Once));
        Assert.Contains("has not been read yet", page.Markup);
    }
}
