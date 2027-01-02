using System.Net;
using System.Text;
using GroupSplit.API.Errors;
using GroupSplit.API.Services;
using GroupSplit.API.Services.Plans;
using GroupSplit.API.Services.ReceiptTranscription;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace GroupSplit.API.Test.Receipts;

public class ReceiptTranscriptionServiceTest
{
    /// <summary>The caller on Connected, which every reading needs.</summary>
    internal static PlanService ConnectedPlan()
    {
        var user = new Data.Entities.User { Plan = new Data.Entities.AccountPlan { Kind = PlanKind.Connected } };
        return new PlanService(null!, Mock.Of<ICurrentUser>(current => current.User == user), TimeProvider.System);
    }

    [Theory]
    [InlineData("receipt.png", "image/png", "image/png")]
    [InlineData("receipt.JPG", "image/jpeg", "image/jpeg")]
    [InlineData("receipt.jpeg", "image/jpeg", "image/jpeg")]
    [InlineData("receipt.jpe", "image/jpeg", "image/jpeg")]
    [InlineData("receipt.jpge", "application/octet-stream", "image/jpeg")]
    [InlineData("receipt.jpg", "image/jpg", "image/jpeg")]
    [InlineData("receipt.webp", "image/webp", "image/webp")]
    [InlineData("receipt.pdf", "application/pdf", "application/pdf")]
    [InlineData("scanner.pdf", "application/octet-stream", "application/pdf")]
    [InlineData("scanner.png", "", "image/png")]
    public async Task Supported_files_and_generic_scanner_types_use_the_canonical_provider_type(
        string name, string type, string expected)
    {
        var provider = new StubProvider(new TranscribedReceipt(1m, 0m, 1m,
            [new TranscribedReceiptItem("Item", 1m, 1m, 1m, 0m)]));
        await using var content = new MemoryStream(ReceiptFileBytes.Named(name, 1, 2, 3));
        var file = new FormFile(content, 0, content.Length, "receipt", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = type
        };
        await new ReceiptTranscriptionService(Mock.Of<IReceiptAttachmentService>(), provider, ConnectedPlan())
            .Transcribe(file, TestContext.Current.CancellationToken);
        Assert.Equal(expected, provider.Document!.ContentType);
        Assert.Equal(name, provider.Document.FileName);
    }

    [Theory]
    [InlineData("receipt.gif", "image/gif")]
    [InlineData("receipt.exe", "image/png")]
    [InlineData("receipt.png", "application/pdf")]
    [InlineData("receipt.jpg", "text/html")]
    public async Task Unsupported_extensions_and_conflicting_types_are_refused_before_the_provider(
        string name, string type)
    {
        var provider = new StubProvider(new TranscribedReceipt(0m, 0m, 0m, []));
        await using var content = new MemoryStream([1, 2, 3]);
        var file = new FormFile(content, 0, content.Length, "receipt", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = type
        };
        await Assert.ThrowsAsync<ValidationException>(() =>
            new ReceiptTranscriptionService(Mock.Of<IReceiptAttachmentService>(), provider, ConnectedPlan())
                .Transcribe(file, TestContext.Current.CancellationToken));
        Assert.Null(provider.Document);
    }

    /// <summary>
    /// A file whose name and declared type are a receipt's but whose bytes are something
    /// else is refused before the provider sees it.
    /// </summary>
    [Theory]
    [InlineData("receipt.pdf", "application/pdf", new byte[] { 0x4D, 0x5A, 0x90, 0x00 })]
    [InlineData("receipt.png", "image/png", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 })]
    [InlineData("receipt.jpg", "image/jpeg", new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D })]
    [InlineData("receipt.webp", "image/webp", new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x41, 0x56, 0x45 })]
    [InlineData("receipt.jpg", "image/jpeg", new byte[] { 0xFF, 0xD8 })]
    public async Task A_file_that_is_not_what_its_name_says_is_refused_before_the_provider(
        string name, string type, byte[] bytes)
    {
        var provider = new StubProvider(new TranscribedReceipt(0m, 0m, 0m, []));
        await using var content = new MemoryStream(bytes);
        var file = new FormFile(content, 0, content.Length, "receipt", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = type
        };

        var refusal = await Assert.ThrowsAsync<ValidationException>(() =>
            new ReceiptTranscriptionService(Mock.Of<IReceiptAttachmentService>(), provider, ConnectedPlan())
                .Transcribe(file, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCodes.ReceiptAttachmentInvalid, refusal.Code);
        Assert.Null(provider.Document);
    }

    [Fact]
    public async Task A_scan_with_rates_but_no_item_taxes_returns_calculated_taxes_before_review()
    {
        var provider = new StubProvider(new TranscribedReceipt(10m, .75m, 10.75m,
            [new TranscribedReceiptItem("Milk", 4m, 1m, 4m, 0m) { TaxRate = 7.5m },
                new TranscribedReceiptItem("Bread", 3m, 1m, 3m, 0m) { TaxRate = 7.5m },
                new TranscribedReceiptItem("Apples", 3m, 1m, 3m, 0m) { TaxRate = 7.5m }]));
        await using var content = new MemoryStream(ReceiptFileBytes.Named("receipt.jpg", 1));
        var file = new FormFile(content, 0, content.Length, "receipt", "receipt.jpg")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };
        var result = await new ReceiptTranscriptionService(Mock.Of<IReceiptAttachmentService>(), provider, ConnectedPlan())
            .Transcribe(file, TestContext.Current.CancellationToken);
        Assert.Equal([.30m, .22m, .23m], result.Receipt.Items.Select(item => item.TaxAmount));
        Assert.Equal(result.Receipt.Tax, result.Receipt.Items.Sum(item => item.TaxAmount));
    }

    /// <summary>
    /// "IVA 21% incluido" is a rate with no tax to add, on a purchase and on a return, also when
    /// the tax block below is read as a net subtotal and a tax. An even exchange adds no tax
    /// either, but its lines keep theirs.
    /// </summary>
    [Theory]
    [InlineData(29.95, 39.95, 0, 0, 0)]
    [InlineData(-29.95, -39.95, 0, 0, 0)]
    [InlineData(60.50, 12.10, 12.60, 0, 0)]
    [InlineData(-60.50, -12.10, -12.60, 0, 0)]
    [InlineData(20, -20, 0, 4.20, -4.20)]
    public async Task Tax_already_in_the_prices_is_not_charged_again_on_each_line(
        decimal first, decimal second, decimal readTax, decimal firstTax, decimal secondTax)
    {
        var provider = new StubProvider(new TranscribedReceipt(first + second - readTax, readTax, first + second,
            [new TranscribedReceiptItem("Shirt", first, 1m, first, 0m) { TaxRate = 21m, IsTaxable = true },
                new TranscribedReceiptItem("Trousers", second, 1m, second, 0m) { TaxRate = 21m, IsTaxable = true }]));
        await using var content = new MemoryStream(ReceiptFileBytes.Named("receipt.jpg", 1));
        var file = new FormFile(content, 0, content.Length, "receipt", "receipt.jpg")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };

        var receipt = (await new ReceiptTranscriptionService(Mock.Of<IReceiptAttachmentService>(), provider, ConnectedPlan())
            .Transcribe(file, TestContext.Current.CancellationToken)).Receipt;

        Assert.Equal((first + second, 0m, first + second), (receipt.Subtotal, receipt.Tax, receipt.Total));
        Assert.Equal([firstTax, secondTax], receipt.Items.Select(item => item.TaxAmount));
        Assert.Equal(0m, ReceiptTaxes.Calculate(receipt.Tax, receipt.Items.Select(item =>
            new ReceiptTaxLine(item.TotalPrice, item.TaxAmount, item.TaxRate, item.IsTaxable)).ToArray()).Sum());
    }

    [Fact]
    public async Task It_keeps_storage_and_provider_details_behind_the_transcription_boundary()
    {
        var expenseId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var attachments = new Mock<IReceiptAttachmentService>(MockBehavior.Strict);
        attachments.Setup(service => service.Download(expenseId, attachmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptAttachmentDownload([1, 2, 3], "image/jpeg", "dinner.jpg"));
        var provider = new StubProvider(new TranscribedReceipt(18m, 1.5m, 22.5m,
            [new TranscribedReceiptItem("Pizza, large", 18m, 1m, 18m, 1.5m)
                { NormalizedName = "pizza large", Description = "PZA LG" }])
        { Charges = [Tip(3m)] });

        var response = await new ReceiptTranscriptionService(attachments.Object, provider, ConnectedPlan())
            .Transcribe(expenseId, attachmentId, TestContext.Current.CancellationToken);

        Assert.Equal(attachmentId, response.AttachmentId);
        Assert.Equal("stub", response.Provider);
        Assert.Equal(22.5m, response.Receipt.Total);
        var item = Assert.Single(response.Receipt.Items);
        Assert.Equal("Pizza, large", item.Name);
        Assert.Equal("pizza large", item.NormalizedName);
        Assert.Equal("PZA LG", item.Description);
        Assert.Null(item.SplitRuleVersionId);
        attachments.VerifyAll();
        Assert.Equal(attachmentId, provider.Document!.AttachmentId);
        Assert.Equal("dinner.jpg", provider.Document.FileName);
    }

    [Fact]
    public async Task It_keeps_receipt_metadata_signed_lines_and_tax_context_in_the_editable_draft()
    {
        var attachmentId = Guid.NewGuid();
        var attachments = new Mock<IReceiptAttachmentService>(MockBehavior.Strict);
        attachments.Setup(service => service.Download(Guid.Empty, attachmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptAttachmentDownload([1], "image/jpeg", "store.jpg"));
        var provider = new StubProvider(new TranscribedReceipt(17.50m, 1.35m, 18.85m,
            [new TranscribedReceiptItem("Coffee", 20m, 1m, 20m, 1.35m)
            {
                TaxRate = 6.75m, IsTaxable = true
            }, new TranscribedReceiptItem("Loyalty coupon SAVE250", -2.50m, 1m, -2.50m, 0m)])
        {
            MerchantName = "Corner Store",
            PurchaseDate = new DateOnly(2026, 9, 23),
        });

        var response = await new ReceiptTranscriptionService(attachments.Object, provider, ConnectedPlan())
            .Transcribe(Guid.Empty, attachmentId, TestContext.Current.CancellationToken);

        Assert.Equal("Corner Store", response.Receipt.MerchantName);
        Assert.Equal(new DateOnly(2026, 9, 23), response.Receipt.PurchaseDate);
        Assert.Equal(2, response.Receipt.Items.Count);
        var item = response.Receipt.Items[0];
        Assert.Equal(6.75m, item.TaxRate);
        Assert.Equal(true, item.IsTaxable);
        Assert.Equal(-2.50m, response.Receipt.Items[1].TotalPrice);
    }

    [Theory]
    [InlineData(null, "2026-12-22", true)]
    [InlineData("2026-12-20", "2026-12-20", false)]
    public async Task A_receipt_with_no_date_is_dated_by_its_photo_and_says_so(string? read, string expected, bool fromPhoto)
    {
        var provider = new StubProvider(new TranscribedReceipt(18m, 0m, 18m,
            [new TranscribedReceiptItem("Pizza", 18m, 1m, 18m, 0m)])
        {
            PurchaseDate = read is null ? null : DateOnly.Parse(read, System.Globalization.CultureInfo.InvariantCulture)
        });
        await using var content = new MemoryStream(PhotoDateTest.Photo("2026:12:22 16:09:37"));
        var file = new FormFile(content, 0, content.Length, "receipt", "dinner.jpg")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };

        var response = await new ReceiptTranscriptionService(Mock.Of<IReceiptAttachmentService>(), provider, ConnectedPlan())
            .Transcribe(file, TestContext.Current.CancellationToken);

        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), response.Receipt.PurchaseDate);
        Assert.Equal(fromPhoto, response.PurchaseDateFromPhoto);
    }

    [Fact]
    public async Task It_can_read_a_receipt_before_an_expense_exists()
    {
        var provider = new StubProvider(new TranscribedReceipt(18m, 1.5m, 22.5m,
            [new TranscribedReceiptItem("Pizza, large", 18m, 1m, 18m, 1.5m)])
        { Charges = [Tip(3m)] });
        await using var content = new MemoryStream(ReceiptFileBytes.Named("dinner.jpg", 1, 2, 3));
        var file = new FormFile(content, 0, content.Length, "receipt", "dinner.jpg")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };

        var response = await new ReceiptTranscriptionService(
                Mock.Of<IReceiptAttachmentService>(), provider, ConnectedPlan())
            .Transcribe(file, TestContext.Current.CancellationToken);

        Assert.Equal("stub", response.Provider);
        Assert.Equal(22.5m, response.Receipt.Total);
        Assert.NotEqual(Guid.Empty, provider.Document!.AttachmentId);
        Assert.Equal("dinner.jpg", provider.Document.FileName);
        Assert.Equal("image/jpeg", provider.Document.ContentType);
        Assert.Equal(ReceiptFileBytes.Named("dinner.jpg", 1, 2, 3), provider.Document.Content);
    }

    [Theory]
    [InlineData(PlanKind.Free, null)]
    [InlineData(PlanKind.Connected, -1)]
    public async Task An_account_without_connected_is_refused_before_anything_reaches_the_model(PlanKind kind, int? endedDaysAgo)
    {
        var provider = new StubProvider(new TranscribedReceipt(1m, 0m, 1m, []));
        var user = new Data.Entities.User
        {
            Plan = new Data.Entities.AccountPlan
            {
                Kind = kind,
                EndsAt = endedDaysAgo is { } days ? DateTimeOffset.UtcNow.AddDays(days) : null
            }
        };
        var plans = new PlanService(null!, Mock.Of<ICurrentUser>(current => current.User == user), TimeProvider.System);
        await using var content = new MemoryStream(ReceiptFileBytes.Named("receipt.png", 1, 2, 3));
        var file = new FormFile(content, 0, content.Length, "receipt", "receipt.png")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png"
        };
        var service = new ReceiptTranscriptionService(Mock.Of<IReceiptAttachmentService>(), provider, plans);

        var fromFile = await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.Transcribe(file, TestContext.Current.CancellationToken));
        var fromAttachment = await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.Transcribe(Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCodes.ConnectedPlanRequired, fromFile.Code);
        Assert.Equal(ErrorCodes.ConnectedPlanRequired, fromAttachment.Code);
        Assert.Null(provider.Document);
    }

    private static ReceiptChargeDto Tip(decimal amount) =>
        new() { Kind = ReceiptChargeKind.Tip, Basis = ReceiptChargeBasis.Items, Amount = amount };

    private sealed class StubProvider(TranscribedReceipt response) : IReceiptTranscriptionProvider
    {
        public string Name => "stub";
        public ReceiptSourceDocument? Document { get; private set; }

        public Task<TranscribedReceipt> Transcribe(ReceiptSourceDocument document, CancellationToken ct = default)
        {
            Document = document;
            return Task.FromResult(response);
        }
    }

}
