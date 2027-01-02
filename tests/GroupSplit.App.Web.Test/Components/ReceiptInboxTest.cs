using Bunit;
using GroupSplit.App.Shared.Pages;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Models;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using GroupSplit.App.Web.Test.Errors;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using Microsoft.AspNetCore.Components.Web;

namespace GroupSplit.App.Web.Test.Components;

public class ReceiptInboxTest : ComponentTest
{
    [Fact]
    public async Task Unavailable_importer_offers_installation_instructions()
    {
        var module = JSInterop.SetupModule("./_content/GroupSplit.App.Shared/js/receipt-importer.js");
        module.Setup<bool>("openReceiptImporter", _ => true).SetResult(false);
        var page = Render<ReceiptInbox>();

        await page.Find("button.gs-receipt-import-action").ClickAsync(new MouseEventArgs());

        var link = page.Find(".gs-receipt-import-help a");
        Assert.Equal("/receipt-importer/install", link.GetAttribute("href"));
        Assert.Contains("Install or update", link.TextContent);
        var instructions = Render<ReceiptImporterInstall>();
        var links = instructions.FindAll("a[target='_blank']").Select(a => a.GetAttribute("href")).ToArray();
        Assert.Contains("https://microsoftedge.microsoft.com/addons/detail/aaclkbbjgicajpnjoigfjnlmpiocngmp", links);
        Assert.Contains("https://chromewebstore.google.com/detail/groupsplit-receipt-import/ajofnofdakhcjkgjijkdenieilgndpeb", links);
        Assert.Contains("Microsoft Edge", instructions.Markup);
    }

    [Fact]
    public async Task Android_explains_computer_import_and_offers_receipt_capture()
    {
        Services.AddSingleton(new GroupSplit.App.Shared.Services.AppLinks(new Uri("https://groupsplit.example/")) { IsAndroidNative = true });
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Import store receipts on a computer", page.Markup));
        Assert.Contains("same account", page.Markup);
        Assert.Empty(page.FindAll(".gs-receipt-import-action"));
        Assert.DoesNotContain("Import from a store", page.Markup);
        await page.FindAll("button").Single(button => button.TextContent.Contains("Upload a receipt")).ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindComponents<ReceiptFilePicker>()));
    }

    [Fact]
    public async Task Empty_waiting_inbox_offers_upload_and_store_import()
    {
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".gs-receipt-empty-actions button").Count));
        Assert.Contains("Import from a store", page.Find(".gs-receipt-empty-actions").TextContent);
        await page.FindAll(".gs-receipt-empty-actions button").Single(b => b.TextContent.Contains("Upload a receipt")).ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindComponents<ReceiptFilePicker>()));
    }

    private static Task Choose(IRenderedComponent<MudDialogProvider> dialogs, string name = "receipt.jpg", string type = "image/jpeg") =>
        dialogs.InvokeAsync(() => dialogs.FindComponent<ReceiptFilePicker>().Instance.FileChanged.InvokeAsync(
            new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs(
                [new BufferedBrowserFile(name, type, DateTimeOffset.UtcNow, [1])])));

    [Fact]
    public async Task Upload_shows_only_the_dialog_loading_indicator()
    {
        var pending = new TaskCompletionSource<ReceiptImportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>())).Returns(pending.Task);
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();
        await page.Find(".gs-fab").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindComponents<ReceiptFilePicker>()));

        var upload = Choose(dialogs);
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindAll(".gs-file-picker-status[role='status']")));
        Assert.Empty(page.FindAll(".mud-progress-linear"));
        Assert.DoesNotContain("Importing receipt", page.Markup);

        pending.SetResult(new ReceiptImportResponse(ReceiptImportOutcome.Added, Guid.NewGuid(), null));
        await upload;
    }

    [Fact]
    public async Task Upload_imports_a_receipt_in_one_call_and_opens_it()
    {
        var receiptId = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptImportResponse(ReceiptImportOutcome.Added, receiptId, null));
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();

        await page.Find(".gs-fab").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindComponents<ReceiptFilePicker>()));
        await Choose(dialogs);

        client.Verify(x => x.UploadInboxReceiptFileAsync(It.IsAny<Guid>(), It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.EndsWith($"/inbox/receipts/{receiptId}", Services.GetRequiredService<NavigationManager>().Uri);
        Snackbar.Verify(x => x.Add(It.IsAny<string>(), It.IsAny<Severity>(), It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Uploading_a_receipt_already_in_the_inbox_opens_the_original()
    {
        var original = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInInbox, original, null));
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();

        await page.Find(".gs-fab").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindComponents<ReceiptFilePicker>()));
        await Choose(dialogs, "receipt.pdf", "application/pdf");

        Assert.EndsWith($"/inbox/receipts/{original}", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task A_receipt_that_could_not_be_read_says_why_and_still_opens()
    {
        var receiptId = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptImportResponse(ReceiptImportOutcome.AddedUnread, receiptId, null)
            {
                ReadFailureCode = ErrorCodes.ReceiptTranscriptionProviderUnavailable,
                ReadFailure = "The reader is busy."
            });
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();

        await page.Find(".gs-fab").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindComponents<ReceiptFilePicker>()));
        await Choose(dialogs);

        Snackbar.Verify(x => x.Add(
            It.Is<string>(message => message.StartsWith("Could not read the receipt.") && message.Contains("enter the details yourself")),
            Severity.Error, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()), Times.Once);
        Assert.EndsWith($"/inbox/receipts/{receiptId}", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task The_list_reloads_when_receipts_change_elsewhere()
    {
        var gone = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Deleted elsewhere" }, []);
        var client = new Mock<IReceiptsClient>();
        client.SetupSequence(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([gone])
            .ReturnsAsync([]);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Deleted elsewhere", page.Markup));

        await Services.GetRequiredService<GroupSplit.App.Shared.Services.DataChangeNotifier>().NotifyReceiptsChangedAsync();

        page.WaitForAssertion(() => Assert.DoesNotContain("Deleted elsewhere", page.Markup));
    }

    [Fact]
    public void A_receipt_whose_file_was_never_read_is_marked_in_the_list()
    {
        var unread = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest(),
            [new ReceiptAttachmentResponse(Guid.NewGuid(), null, null, null, "a.pdf", "application/pdf", 1, DateTimeOffset.UtcNow)]);
        var read = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Market", Total = 5 },
            [new ReceiptAttachmentResponse(Guid.NewGuid(), null, null, null, "b.pdf", "application/pdf", 1, DateTimeOffset.UtcNow)]);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([unread, read]);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Single(page.FindAll(".gs-receipt-unread-label")));
        Assert.Contains("Market", page.Markup);
    }

    [Theory]
    [InlineData("Costco")]
    [InlineData("Costco Wholesale")]
    [InlineData(" costco wholesale ")]
    public void Costco_receipts_use_the_bundled_logo(string merchant)
    {
        var client = new Mock<IReceiptsClient>();
        var row = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = merchant }, []);
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([row]);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("costco.svg", page.Markup));
    }

    [Fact]
    public async Task Duplicate_comparison_identifies_both_receipts_and_the_originals()
    {
        var first = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "First", Total = 12 },
            [new ReceiptAttachmentResponse(Guid.NewGuid(), null, null, Guid.NewGuid(), "first.pdf", "application/pdf", 1, DateTimeOffset.UtcNow)]);
        var second = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Second", Total = 12 },
            [new ReceiptAttachmentResponse(Guid.NewGuid(), null, null, Guid.NewGuid(), "second.pdf", "application/pdf", 1, DateTimeOffset.UtcNow)]);
        first = first with { SuggestedDuplicateOfId = second.Id };
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([first]);
        client.Setup(x => x.GetReceiptInboxAsync(second.Id, It.IsAny<CancellationToken>())).ReturnsAsync(second);
        Services.AddSingleton(client.Object);
        var dialog = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Compare receipts", page.Markup));
        var review = page.FindAll("button").Single(x => x.TextContent.Contains("Compare receipts")).ClickAsync(new MouseEventArgs());
        dialog.WaitForAssertion(() => Assert.Contains("This receipt", dialog.Markup));
        Assert.Contains("Possible duplicate", dialog.Markup);
        Assert.DoesNotContain("first.pdf", dialog.Markup);
        Assert.DoesNotContain("second.pdf", dialog.Markup);
        Assert.Empty(dialog.FindAll(".gs-pdf-preview, img"));
        Assert.Contains("Keep both", dialog.Markup);
        await dialog.FindAll("button").Single(x => x.TextContent.Contains("Keep both")).ClickAsync(new MouseEventArgs());
        await review;
        client.Verify(x => x.DeleteReceiptInboxAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Duplicate_review_can_delete_the_other_unfiled_receipt()
    {
        var first = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "First" }, []);
        var second = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Second" }, []);
        first = first with { PossibleDuplicates = [new ReceiptDuplicateCandidate(second.Id, null)] };
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([first]);
        client.Setup(x => x.GetReceiptInboxAsync(second.Id, It.IsAny<CancellationToken>())).ReturnsAsync(second);
        client.Setup(x => x.DeleteReceiptInboxAsync(second.Id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Compare receipts", page.Markup));
        var pending = page.FindAll("button").Single(x => x.TextContent.Trim() == "Compare receipts").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Equal(2, dialogs.FindAll("input[type=radio]").Count));
        Assert.True(dialogs.FindAll("button").Single(x => x.TextContent.Trim() == "Delete receipt").HasAttribute("disabled"));
        dialogs.FindAll("input[type=radio]")[1].Change(true);
        await dialogs.FindAll("button").Single(x => x.TextContent.Trim() == "Delete receipt").ClickAsync(new MouseEventArgs());
        await pending;
        client.Verify(x => x.DeleteReceiptInboxAsync(second.Id, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(x => x.DeleteReceiptInboxAsync(first.Id, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Selection_mode_hides_controls_until_enabled_and_selects_dragged_rows()
    {
        var first = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "First" }, []);
        var second = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Second" }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([first, second]);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("First", page.Markup));
        Assert.Empty(page.FindAll("input[type=checkbox]"));
        Assert.Single(page.FindAll(".gs-fab"));
        await page.FindAll("button").Single(x => x.TextContent.Trim() == "Select").ClickAsync(new MouseEventArgs());
        Assert.Empty(page.FindAll(".gs-fab"));
        await page.InvokeAsync(() => page.Instance.SelectDraggedRows([first.Id.ToString(), second.Id.ToString()]));
        Assert.Equal(2, page.FindAll("input[type=checkbox]:checked").Count);
        Assert.Contains("Delete selected", page.Markup);
        await page.Find(".gs-selection-actions").QuerySelectorAll("button").Single(x => x.TextContent.Trim() == "Done").ClickAsync(new MouseEventArgs());
        Assert.Empty(page.FindAll("input[type=checkbox]"));
        Assert.Single(page.FindAll(".gs-fab"));
        client.Verify(x => x.DeleteReceiptInboxAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Bulk_delete_requires_confirmation_before_deleting_selected_receipts()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Store" }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([receipt]);
        client.Setup(x => x.DeleteReceiptInboxAsync(receipt.Id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Services.AddSingleton(client.Object);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Store", page.Markup));
        page.FindAll("button").Single(x => x.TextContent.Trim() == "Select").Click();
        page.Find("input[type=checkbox]").Change(true);
        var pending = page.FindAll("button").Single(x => x.TextContent.Trim() == "Delete selected").ClickAsync(new MouseEventArgs());
        dialogs.WaitForAssertion(() => Assert.Contains("Delete selected receipts?", dialogs.Markup));
        client.Verify(x => x.DeleteReceiptInboxAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        await dialogs.FindAll("button").Single(x => x.TextContent.Trim() == "Delete").ClickAsync(new MouseEventArgs());
        await pending;
        client.Verify(x => x.DeleteReceiptInboxAsync(receipt.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Shows_a_possible_duplicate_warning_in_the_receipt_list()
    {
        var client = new Mock<IReceiptsClient>();
        var row = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Shop" }, [])
        {
            PossibleDuplicates = [new ReceiptDuplicateCandidate(Guid.NewGuid(), null)]
        };
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([row]);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Possible duplicate receipt", page.Markup));
    }

    [Fact]
    public void A_confirmed_duplicate_suggests_review_before_deleting()
    {
        var client = new Mock<IReceiptsClient>();
        var row = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Shop" }, [])
        {
            SuggestedDuplicateOfId = Guid.NewGuid()
        };
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([row]);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Compare receipts", page.Markup));
        client.Verify(x => x.DeleteReceiptInboxAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Search_matches_items_and_date_range_filters_receipts()
    {
        var client = new Mock<IReceiptsClient>();
        var first = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Shop", PurchaseDate = new DateOnly(2026, 1, 15), Items = [new ReceiptItemInput { Name = "Storage bins" }] }, []);
        var second = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Market", PurchaseDate = new DateOnly(2026, 2, 15), Items = [new ReceiptItemInput { Name = "Milk" }] }, []);
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([first, second]);
        client.Setup(x => x.SuggestReceiptInboxFilingsAsync(It.IsAny<ReceiptInboxSuggestionsRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Market", page.Markup));
        page.Find("input[aria-label='Search merchants or items']").Input("BINS");
        page.WaitForAssertion(() => { Assert.Contains("Shop", page.Markup); Assert.DoesNotContain("Market", page.Markup); });
        Assert.Contains("q=BINS", Services.GetRequiredService<NavigationManager>().Uri);
        var picker = page.FindComponent<DateRangeFilter>();
        await page.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(new DateFilter(DateFilterPreset.Custom, new DateTime(2026, 2, 1), new DateTime(2026, 2, 28))));
        page.WaitForAssertion(() => Assert.Contains("No receipts match your filters.", page.Markup));
        Assert.Contains("from=2026-02-01", Services.GetRequiredService<NavigationManager>().Uri);
        page.FindAll("button").Single(b => b.TextContent.Trim() == "Clear filters").Click();
        page.WaitForAssertion(() => { Assert.Contains("Shop", page.Markup); Assert.Contains("Market", page.Markup); });
    }
    [Fact]
    public void Opens_the_status_search_and_dates_given_in_the_address()
    {
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        // The server narrows the ignored list; the page passes on what the address asks for.
        client.Setup(x => x.PageReceiptInboxAsync(ReceiptInboxListStatus.Ignored, "milk", new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28), 1, 25, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(1, new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Market", PurchaseDate = new DateOnly(2026, 2, 15), Items = [new ReceiptItemInput { Name = "Milk" }] }, [])));
        Services.AddSingleton(client.Object);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/inbox/receipts?status=ignored&q=milk&from=2026-02-01&to=2026-02-28");
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Market", page.Markup));
        client.Verify(x => x.PageReceiptInboxAsync(It.IsAny<ReceiptInboxListStatus>(), It.IsAny<string>(), It.IsAny<DateOnly?>(), It.IsAny<DateOnly?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static PagedResponseOfReceiptInboxResponse Page(int total, params ReceiptInboxResponse[] rows) => new(rows, 1, 25, total);

    private static ReceiptInboxResponse Added(int day) => new(Guid.NewGuid(), Guid.NewGuid(), "USD",
        new SaveReceiptRequest { MerchantName = $"Store {day}", PurchaseDate = new DateOnly(2026, 1, day) }, []);

    /// <summary>
    /// The added list came back whole, every expense with a receipt ever, to show twenty-five
    /// of them (#593). It comes a page at a time now, and a search is the server's to run.
    /// </summary>
    [Fact]
    public void Added_receipts_come_a_page_at_a_time_and_are_searched_on_the_server()
    {
        var first = Enumerable.Range(1, 25).Select(Added).ToArray();
        var second = Enumerable.Range(26, 5).Select(Added).ToArray();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.PageReceiptInboxAsync(ReceiptInboxListStatus.Added, null!, null, null, 1, 25, It.IsAny<CancellationToken>())).ReturnsAsync(Page(30, first));
        client.Setup(x => x.PageReceiptInboxAsync(ReceiptInboxListStatus.Added, null!, null, null, 2, 25, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResponseOfReceiptInboxResponse(second, 2, 25, 30));
        client.Setup(x => x.PageReceiptInboxAsync(ReceiptInboxListStatus.Added, "coffee", null, null, 1, 25, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(1, Added(30) with { Receipt = new SaveReceiptRequest { MerchantName = "Coffee bar", PurchaseDate = new DateOnly(2026, 1, 30) } }));
        Services.AddSingleton(client.Object);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/inbox/receipts?status=added");

        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Contains("Show more (25 of 30)", page.Markup));
        page.FindAll("button").Single(b => b.TextContent.Contains("Show more")).Click();
        page.WaitForAssertion(() => Assert.Contains("Store 29", page.Markup));
        Assert.DoesNotContain("Show more", page.Markup);

        page.Find("input[aria-label='Search merchants or items']").Input("coffee");
        page.WaitForAssertion(() => Assert.Contains("Coffee bar", page.Markup), TimeSpan.FromSeconds(2));
        Assert.DoesNotContain("Store 1<", page.Markup);
    }
    [Fact]
    public void Ignored_filter_shows_restore_and_refreshes_after_restoring()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Store" }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.SetupSequence(x => x.PageReceiptInboxAsync(ReceiptInboxListStatus.Ignored, It.IsAny<string>(), null, null, 1, 25, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(1, receipt)).ReturnsAsync(Page(0));
        client.Setup(x => x.RestoreInboxReceiptAsync(receipt.Id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.FindAll("button").Single(b => b.TextContent.Trim() == "Ignored").Click();
        page.WaitForAssertion(() => Assert.Contains("Store", page.Markup));
        page.FindAll("button").Single(b => b.TextContent.Trim() == "Restore").Click();
        page.WaitForAssertion(() => Assert.Contains("Nothing ignored", page.Markup));
        client.Verify(x => x.RestoreInboxReceiptAsync(receipt.Id, It.IsAny<CancellationToken>()), Times.Once);
    }
    [Fact]
    public void Waiting_receipt_without_a_match_or_suggestion_offers_add_to_group()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest { MerchantName = "Shop" }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([receipt]);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Contains("Add to group", page.Markup));
    }

    [Fact]
    public void Shows_receipts_at_once_and_holds_their_action_until_matches_and_suggestions_are_in()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Total = 10m,
            PurchaseDate = new DateOnly(2026, 11, 4),
            Items = [new ReceiptItemInput { Name = "Milk" }]
        }, []);
        var matches = new TaskCompletionSource<ICollection<ReceiptInboxMatches>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var suggestions = new TaskCompletionSource<ICollection<ReceiptInboxSuggestion>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([receipt]);
        client.Setup(x => x.MatchReceiptInboxRowsAsync(It.IsAny<ReceiptInboxMatchesRequest>(), It.IsAny<CancellationToken>())).Returns(matches.Task);
        client.Setup(x => x.SuggestReceiptInboxFilingsAsync(It.IsAny<ReceiptInboxSuggestionsRequest>(), It.IsAny<CancellationToken>())).Returns(suggestions.Task);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Shop", page.Markup));
        Assert.Contains("Checking for matches", page.Markup);
        Assert.DoesNotContain("Add to group", page.Markup);
        matches.SetResult([new ReceiptInboxMatches(receipt.Id, [new ReceiptExpenseCandidate(Guid.NewGuid(), "Groceries", 10m, "USD", new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero))])]);
        Assert.Contains("Checking for matches", page.Markup);
        suggestions.SetResult([]);
        page.WaitForAssertion(() => Assert.Contains("Groceries", page.Markup));
        Assert.DoesNotContain("Checking for matches", page.Markup);
        Assert.DoesNotContain("Add to group", page.Markup);
    }

    /// <summary>
    /// Each waiting receipt asked for its matches on its own, so the requests grew with the
    /// inbox (#593). Thirty rows are one request now.
    /// </summary>
    [Fact]
    public void Matches_for_every_row_are_one_request()
    {
        var rows = Enumerable.Range(1, 30).Select(day => new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest
        {
            MerchantName = $"Shop {day}",
            Total = day,
            PurchaseDate = new DateOnly(2026, 11, day)
        }, [])).ToArray();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rows);
        client.Setup(x => x.MatchReceiptInboxRowsAsync(It.IsAny<ReceiptInboxMatchesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ReceiptInboxMatches(rows[4].Id, [new ReceiptExpenseCandidate(Guid.NewGuid(), "Groceries", 5m, "USD", new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero))])]);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Contains("Groceries", page.Markup));
        client.Verify(x => x.MatchReceiptInboxRowsAsync(It.Is<ReceiptInboxMatchesRequest>(request => request.ReceiptIds.Count == 30), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(x => x.MatchReceiptInboxAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The prerender's rows would be read again once the page is live (#593).</summary>
    [Fact]
    public void A_prerender_reads_no_receipts()
    {
        var client = new Mock<IReceiptsClient>();
        Services.AddSingleton(client.Object);
        RenderAsPrerender();

        Render<ReceiptInbox>();

        Assert.Empty(client.Invocations);
    }

    [Fact]
    public void Matching_expense_replaces_add_to_group()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Total = 10m,
            PurchaseDate = new DateOnly(2026, 11, 4)
        }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([receipt]);
        client.Setup(x => x.MatchReceiptInboxRowsAsync(It.IsAny<ReceiptInboxMatchesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ReceiptInboxMatches(receipt.Id, [new ReceiptExpenseCandidate(Guid.NewGuid(), "Groceries", 10m, "USD", new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero))])]);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Contains("Groceries", page.Markup));
        Assert.DoesNotContain("Add to group", page.Markup);
    }

    [Fact]
    public void A_matching_expense_wins_over_an_unconfirmed_lookalike()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Total = 10m,
            PurchaseDate = new DateOnly(2026, 11, 4)
        }, [])
        {
            PossibleDuplicates = [new ReceiptDuplicateCandidate(Guid.NewGuid(), null)]
        };
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([receipt]);
        client.Setup(x => x.MatchReceiptInboxRowsAsync(It.IsAny<ReceiptInboxMatchesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ReceiptInboxMatches(receipt.Id, [new ReceiptExpenseCandidate(Guid.NewGuid(), "Painkillers", 10m, "USD", new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero))])]);
        Services.AddSingleton(client.Object);

        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Contains("Painkillers", page.Markup));
        Assert.DoesNotContain("Compare receipts", page.Markup);
        Assert.Contains("Possible duplicate receipt", page.Markup);
    }

    [Fact]
    public async Task Attach_review_allows_selecting_a_different_match()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Total = 10m,
            PurchaseDate = new DateOnly(2026, 11, 4)
        }, []);
        var first = new ReceiptExpenseCandidate(Guid.NewGuid(), "Groceries", 10m, "USD", DateTimeOffset.UtcNow);
        var second = new ReceiptExpenseCandidate(Guid.NewGuid(), "Lunch", 10m, "USD", DateTimeOffset.UtcNow);
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptMatchDialog>("Review", new DialogParameters<ReceiptMatchDialog>
            { { x => x.Row, receipt }, { x => x.Matches, new[] { first, second } }, { x => x.InitialId, first.Id } }));
        provider.WaitForAssertion(() => Assert.Contains("Lunch", provider.Markup));
        Assert.Contains("Find another expense", provider.Markup);
        Assert.Contains("Create a new expense", provider.Markup);
        Assert.Contains("Suggested match", provider.Markup);
        Assert.Equal("true", provider.FindAll("button[role=radio]").Single(button => button.TextContent.Contains("Groceries")).GetAttribute("aria-checked"));
        Assert.False(provider.FindAll("button").Single(button => button.TextContent.Trim() == "Attach to this expense").HasAttribute("disabled"));
        provider.FindAll("button[role=radio]").Single(button => button.TextContent.Contains("Lunch")).Click();
        provider.FindAll("button").Single(button => button.TextContent.Trim() == "Attach to this expense").Click();
        var answer = await reference!.GetReturnValueAsync<ReceiptMatchDialog.Answer>();
        Assert.Equal(ReceiptMatchDialog.Action.Attach, answer!.Action);
        Assert.Equal(second.Id, answer.ExpenseId);
    }

    [Fact]
    public void Expense_with_receipt_is_suggested_as_a_possible_duplicate()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD", new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Total = 10m,
            PurchaseDate = new DateOnly(2026, 11, 4)
        }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([receipt]);
        client.Setup(x => x.MatchReceiptInboxRowsAsync(It.IsAny<ReceiptInboxMatchesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ReceiptInboxMatches(receipt.Id, [new ReceiptExpenseCandidate(Guid.NewGuid(), "Groceries", 10m, "USD", new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero), HasReceipt: true)])]);
        Services.AddSingleton(client.Object);
        var page = Render<ReceiptInbox>();

        page.WaitForAssertion(() => Assert.Contains("Groceries", page.Markup));
        Assert.Contains("Possible duplicate receipt", page.Markup);
    }

    [Fact]
    public void A_receipt_is_shown_at_once_and_its_suggestion_when_it_arrives()
    {
        var receipt = new ReceiptInboxResponse(Guid.NewGuid(), null, "USD",
            new SaveReceiptRequest
            {
                MerchantName = "Amazon",
                Total = 19.34m,
                Items = [new ReceiptItemInput { Name = "Storage bins" }]
            }, []);
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([receipt]);
        Services.AddSingleton(client.Object);
        var pending = new TaskCompletionSource<ICollection<ReceiptInboxSuggestion>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(x => x.SuggestReceiptInboxFilingsAsync(It.IsAny<ReceiptInboxSuggestionsRequest>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);

        var page = Render<ReceiptInbox>();
        page.WaitForAssertion(() => Assert.Contains("Amazon", page.Markup));
        Assert.Contains("Checking for matches", page.Markup);
        pending.SetResult([new ReceiptInboxSuggestion(receipt.Id, new FilingDestinationSuggestion(Guid.NewGuid(), "Home", false, Guid.NewGuid(), "Groceries", .95))]);
        page.WaitForAssertion(() => Assert.Contains("Home · Groceries", page.Markup));
        Assert.DoesNotContain("Checking for matches", page.Markup);
    }

    private static readonly UserInfo Reader = new(Guid.NewGuid(), "Ana", "Benitez", "ana@example.com");

    private static BufferedBrowserFile Shared(string name) => new(name, "image/jpeg", DateTimeOffset.UtcNow, [1]);

    /// <summary>One receipt shared from another app opens the way one chosen with Add receipt does (#547).</summary>
    [Fact]
    public void A_shared_receipt_is_imported_and_opened()
    {
        var receiptId = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptImportResponse(ReceiptImportOutcome.Added, receiptId, null));
        Services.AddSingleton(client.Object);
        var shared = new GroupSplit.App.Shared.Services.SharedReceipts();
        shared.Offer(new(new[] { Shared("photo.jpg") }, Refused: 0));
        Services.AddSingleton(shared);

        var page = Render<ReceiptInbox>(parameters => parameters.AddCascadingValue(Reader));

        var nav = Services.GetRequiredService<NavigationManager>();
        page.WaitForAssertion(() => Assert.EndsWith($"/inbox/receipts/{receiptId}", nav.Uri));
        Assert.False(shared.HasPending);
    }

    /// <summary>Several land in the inbox, and whatever could not be read as a receipt is counted, not dropped.</summary>
    [Fact]
    public void Several_shared_receipts_land_in_the_inbox_and_the_refused_are_counted()
    {
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ReceiptImportResponse(ReceiptImportOutcome.Added, Guid.NewGuid(), null));
        Services.AddSingleton(client.Object);
        var shared = new GroupSplit.App.Shared.Services.SharedReceipts();
        shared.Offer(new(new[] { Shared("one.jpg"), Shared("two.jpg") }, Refused: 1));
        Services.AddSingleton(shared);

        var page = Render<ReceiptInbox>(parameters => parameters.AddCascadingValue(Reader));

        page.WaitForAssertion(() => Assert.Contains("Finished: 2 uploaded", page.Markup));
        Assert.Contains("1 file was left out", page.Markup);
        client.Verify(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.DoesNotContain("/inbox/receipts/", Services.GetRequiredService<NavigationManager>().Uri);
    }

    /// <summary>No dialog covers a shared import, so the page says how it goes, and that it failed.</summary>
    [Fact]
    public async Task A_shared_import_shows_its_progress_and_frees_the_page_when_it_fails()
    {
        var import = new TaskCompletionSource<ReceiptImportResponse>();
        var client = new Mock<IReceiptsClient>();
        client.SetupSequence(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]).ThrowsAsync(new HttpRequestException("Offline"));
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>())).Returns(import.Task);
        Services.AddSingleton(client.Object);
        var shared = new GroupSplit.App.Shared.Services.SharedReceipts();
        shared.Offer(new(new[] { Shared("photo.jpg") }, Refused: 0));
        Services.AddSingleton(shared);

        var page = Render<ReceiptInbox>(parameters => parameters.AddCascadingValue(Reader));

        page.WaitForAssertion(() => Assert.Contains("Reading receipt…", page.Markup));
        Assert.True(page.Find(".gs-receipt-filters button").HasAttribute("disabled"));
        await page.InvokeAsync(() => import.SetException(new HttpRequestException("Offline")));
        page.WaitForAssertion(() => Assert.Contains("1 failed", page.Markup));
        page.WaitForAssertion(() => Assert.False(page.Find(".gs-receipt-filters button").HasAttribute("disabled")));
    }

    /// <summary>Signed out, the files wait for the sign-in, which comes back to the inbox.</summary>
    [Fact]
    public void A_receipt_shared_while_signed_out_waits_for_the_sign_in()
    {
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(client.Object);
        var shared = new GroupSplit.App.Shared.Services.SharedReceipts();
        shared.Offer(new(new[] { Shared("photo.jpg") }, Refused: 0));
        Services.AddSingleton(shared);

        var page = Render<ReceiptInbox>();

        var nav = Services.GetRequiredService<NavigationManager>();
        page.WaitForAssertion(() => Assert.EndsWith("/login?returnUrl=%2Finbox%2Freceipts", nav.Uri));
        Assert.True(shared.HasPending);
        client.Verify(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A share that arrives while the inbox is already open is imported there.</summary>
    [Fact]
    public void A_receipt_shared_into_an_open_inbox_is_imported()
    {
        var receiptId = Guid.NewGuid();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptImportResponse(ReceiptImportOutcome.Added, receiptId, null));
        Services.AddSingleton(client.Object);
        var shared = new GroupSplit.App.Shared.Services.SharedReceipts();
        Services.AddSingleton(shared);
        var page = Render<ReceiptInbox>(parameters => parameters.AddCascadingValue(Reader));

        shared.Offer(new(new[] { Shared("photo.jpg") }, Refused: 0));

        var nav = Services.GetRequiredService<NavigationManager>();
        page.WaitForAssertion(() => Assert.EndsWith($"/inbox/receipts/{receiptId}", nav.Uri));
    }

    /// <summary>
    /// A share that arrives during an import waits for it, and keeps the page on the inbox, so
    /// its summary shows instead of the first receipt opening over it.
    /// </summary>
    [Fact]
    public async Task A_share_that_arrives_during_an_import_is_imported_after_it_on_the_inbox()
    {
        var first = new TaskCompletionSource<ReceiptImportResponse>();
        var client = new Mock<IReceiptsClient>();
        client.Setup(x => x.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.SetupSequence(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()))
            .Returns(first.Task)
            .ReturnsAsync(new ReceiptImportResponse(ReceiptImportOutcome.Added, Guid.NewGuid(), null))
            .ReturnsAsync(new ReceiptImportResponse(ReceiptImportOutcome.Added, Guid.NewGuid(), null));
        Services.AddSingleton(client.Object);
        var shared = new GroupSplit.App.Shared.Services.SharedReceipts();
        shared.Offer(new(new[] { Shared("first.jpg") }, Refused: 0));
        Services.AddSingleton(shared);
        var page = Render<ReceiptInbox>(parameters => parameters.AddCascadingValue(Reader));
        page.WaitForAssertion(() => Assert.Contains("Reading receipt…", page.Markup));

        shared.Offer(new(new[] { Shared("two.jpg"), Shared("three.jpg") }, Refused: 0));
        Assert.True(shared.HasPending);
        await page.InvokeAsync(() => first.SetResult(new ReceiptImportResponse(ReceiptImportOutcome.Added, Guid.NewGuid(), null)));

        page.WaitForAssertion(() => Assert.Contains("Finished: 2 uploaded", page.Markup));
        Assert.False(shared.HasPending);
        client.Verify(x => x.ImportInboxReceiptAsync(It.IsAny<FileParameter>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        Assert.DoesNotContain("/inbox/receipts/", Services.GetRequiredService<NavigationManager>().Uri);
    }
}
