using System.ClientModel;
using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services;
using GroupSplit.API.Test.Base;
using GroupSplit.API.Services.ReceiptTranscription;
using GroupSplit.API.Services.ReceiptTranscription.AzureOpenAI;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GroupSplit.API.Test.Receipts;

public sealed class AzureOpenAIReceiptTranscriptionProviderTest
{
    private static readonly DateOnly Today = new(2026, 12, 22);

    [Theory]
    [InlineData("2026-12-22", null, "2026-12-22")]
    // Tomorrow in UTC terms is still today at a till east of it.
    [InlineData("2026-12-23", null, "2026-12-23")]
    // Still to come whichever way round it is read.
    [InlineData("2027-01-02", null, null)]
    [InlineData("2027-01-30", null, null)]
    [InlineData(null, "2026-12-20", "2026-12-20")]
    [InlineData("12/20/2026", "2026-12-20", "2026-12-20")]
    [InlineData(null, null, null)]
    public void The_purchase_date_is_the_day_that_was_read_and_never_one_still_to_come(
        string? read, string? warehouse, string? expected)
    {
        var receipt = AzureOpenAIReceiptTranscriptionProvider.ToReceipt(
            new() { PurchaseDate = read, WarehouseDate = warehouse }, Today);

        Assert.Equal(expected is null ? null : DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            receipt.PurchaseDate);
    }

    [Fact]
    public void A_day_and_month_read_the_wrong_way_round_are_turned_back()
    {
        var receipt = AzureOpenAIReceiptTranscriptionProvider.ToReceipt(
            new() { PurchaseDate = "2026-11-05" }, new DateOnly(2026, 6, 1));

        Assert.Equal(new DateOnly(2026, 5, 11), receipt.PurchaseDate);
    }

    [Fact]
    public async Task The_model_is_told_what_day_it_is()
    {
        var client = new StubChatClient("{\"items\":[]}");
        await new AzureOpenAIReceiptTranscriptionProvider(client, PaidOperationGates.Over(), new FixedClock(Today),
                NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance)
            .Transcribe(new ReceiptSourceDocument(Guid.NewGuid(), "receipt.jpg", "image/jpeg", [1]),
                TestContext.Current.CancellationToken);

        Assert.Contains("Today is 2026-12-22.", client.Prompt, StringComparison.Ordinal);
    }

    private sealed class FixedClock(DateOnly day) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(day.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero);
    }

    [Fact]
    public void A_returned_quantity_is_kept_positive_with_the_sign_on_the_money()
    {
        var receipt = AzureOpenAIReceiptTranscriptionProvider.ToReceipt(new()
        {
            Subtotal = -20m,
            Total = -20m,
            Items = [new() { Name = "Shirt", UnitPrice = 10m, Quantity = -2m, TotalPrice = -20m }]
        }, Today);

        var item = Assert.Single(receipt.Items);
        Assert.Equal((2m, -10m, -20m), (item.Quantity, item.UnitPrice, item.TotalPrice));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void Taxable_exempt_and_unknown_status_survive_azure_mapping(bool? taxable)
    {
        var receipt = AzureOpenAIReceiptTranscriptionProvider.ToReceipt(new()
        {
            Subtotal = 10m,
            Tax = 1m,
            Total = 11m,
            Items = [new() { Name = "Item", UnitPrice = 10m, Quantity = 1m, TotalPrice = 10m,
                IsTaxable = taxable, TaxAmount = 0m }]
        }, Today);
        Assert.Equal(taxable, Assert.Single(receipt.Items).IsTaxable);
        Assert.Equal(0m, receipt.Items[0].TaxAmount);
    }

    [Fact]
    public void Missing_printed_item_tax_is_left_for_the_backend_rate_calculator()
    {
        var receipt = AzureOpenAIReceiptTranscriptionProvider.ToReceipt(new()
        {
            Subtotal = 10m,
            Tax = .8m,
            Total = 10.8m,
            Items = [new() { Name = "Item", UnitPrice = 10m, Quantity = 1m, TotalPrice = 10m,
                TaxAmount = null, TaxRate = 8m, IsTaxable = true }]
        }, Today);
        var item = Assert.Single(receipt.Items);
        Assert.Equal(0m, item.TaxAmount);
        Assert.Equal(8m, item.TaxRate);
        Assert.True(item.IsTaxable);
    }

    [Theory]
    [InlineData(0.5, 0.05, 0.5)]
    [InlineData(0.075, 0.75, 7.5)]
    [InlineData(0.5, 0, 0.5)]
    public async Task Missing_line_tax_uses_receipt_evidence_to_resolve_rate_units(
        decimal rate, decimal tax, decimal expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            subtotal = 10m,
            tax,
            tip = 0,
            total = 10m + tax,
            items = new[] { new { name = "Item", unitPrice = 10m, quantity = 1,
                totalPrice = 10m, taxAmount = 0m, taxRate = rate, isTaxable = true } }
        });
        var provider = new AzureOpenAIReceiptTranscriptionProvider(new StubChatClient(json),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);
        var receipt = await provider.Transcribe(new ReceiptSourceDocument(Guid.NewGuid(), "receipt.jpg", "image/jpeg", [1]));
        var item = Assert.Single(receipt.Items);
        Assert.Equal(expected, item.TaxRate);
        if (tax != 0)
        {
            Assert.Equal(tax, Assert.Single(ReceiptTaxes.Calculate(receipt.Tax,
                [new ReceiptTaxLine(item.TotalPrice, item.TaxAmount, item.TaxRate, item.IsTaxable)])));
        }
    }

    [Theory]
    [InlineData(0.075, 0.75, 7.5)]
    [InlineData(7.5, 0.75, 7.5)]
    [InlineData(0.5, 0.05, 0.5)]
    public async Task Tax_rates_use_percentage_points(decimal rate, decimal tax, decimal expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            subtotal = 10m,
            tax,
            tip = 0,
            total = 10m + tax,
            items = new[] { new { name = "Item", unitPrice = 10m, quantity = 1,
                totalPrice = 10m, taxAmount = tax, taxRate = rate, isTaxable = true } }
        });
        var provider = new AzureOpenAIReceiptTranscriptionProvider(new StubChatClient(json),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);
        var receipt = await provider.Transcribe(new ReceiptSourceDocument(Guid.NewGuid(), "receipt.jpg", "image/jpeg", [1]));
        Assert.Equal(expected, Assert.Single(receipt.Items).TaxRate);
    }

    [Theory]
    [InlineData(0.5, 0.55, 0.5)]
    [InlineData(0.075, 1.25, 7.5)]
    public async Task Receipt_rate_inference_accounts_for_other_rates_exemptions_and_discounts(
        decimal rate, decimal tax, decimal expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            subtotal = 25m,
            tax,
            tip = 0,
            total = 25m + tax,
            items = new[]
            {
                new { name = "Item", unitPrice = 12m, quantity = 1, totalPrice = 12m,
                    taxAmount = 0m, taxRate = rate, isTaxable = true },
                new { name = "Coupon", unitPrice = -2m, quantity = 1, totalPrice = -2m,
                    taxAmount = 0m, taxRate = rate, isTaxable = true },
                new { name = "Other rate", unitPrice = 10m, quantity = 1, totalPrice = 10m,
                    taxAmount = .5m, taxRate = 5m, isTaxable = true },
                new { name = "Exempt", unitPrice = 5m, quantity = 1, totalPrice = 5m,
                    taxAmount = 0m, taxRate = 0m, isTaxable = false }
            }
        });
        var provider = new AzureOpenAIReceiptTranscriptionProvider(new StubChatClient(json),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);
        var receipt = await provider.Transcribe(new ReceiptSourceDocument(Guid.NewGuid(), "receipt.jpg", "image/jpeg", [1]));
        Assert.Equal(expected, receipt.Items[0].TaxRate);
        Assert.Equal(expected, receipt.Items[1].TaxRate);
        Assert.Equal(5m, receipt.Items[2].TaxRate);
        Assert.Equal(tax, ReceiptTaxes.Calculate(receipt.Tax, receipt.Items.Select(item =>
            new ReceiptTaxLine(item.TotalPrice, item.TaxAmount, item.TaxRate, item.IsTaxable)).ToArray()).Sum());
    }

    [Fact]
    public async Task Sends_the_receipt_to_the_keyed_chat_client_and_maps_structured_output()
    {
        var client = new StubChatClient(
            "{\"merchantName\":\"Corner Pizza\",\"purchaseDate\":\"2026-09-23\",\"rawText\":\"PZA LG\"," +
            "\"subtotal\":16.00,\"tax\":1.60,\"tip\":0,\"total\":17.60," +
            "\"items\":[{\"name\":\"Pizza\",\"unitPrice\":18.00,\"quantity\":1," +
            "\"totalPrice\":18.00,\"taxAmount\":1.60,\"taxRate\":10,\"isTaxable\":true}," +
            "{\"name\":\"Coupon SAVE2\",\"unitPrice\":-2.00,\"quantity\":1," +
            "\"totalPrice\":-2.00,\"taxAmount\":0,\"taxRate\":null,\"isTaxable\":null}]}");
        var provider = new AzureOpenAIReceiptTranscriptionProvider(
            client,
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        var receipt = await provider.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "dinner.jpg", "image/jpeg", [1, 2, 3]),
            TestContext.Current.CancellationToken);

        Assert.Equal(17.60m, receipt.Total);
        Assert.Equal(2, receipt.Items.Count);
        var item = receipt.Items[0];
        Assert.Equal("Pizza", item.Name);
        Assert.Equal(18m, item.TotalPrice);
        Assert.Equal(1.60m, item.TaxAmount);
        Assert.Equal(10m, item.TaxRate);
        Assert.True(item.IsTaxable);
        Assert.Equal("Corner Pizza", receipt.MerchantName);
        Assert.Equal(new DateOnly(2026, 9, 23), receipt.PurchaseDate);
        Assert.Equal(-2m, receipt.Items[1].TotalPrice);
        Assert.Contains("discount", client.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("negative-priced item", client.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("evidence-based name", client.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Coupon [printed code]", client.Prompt, StringComparison.Ordinal);
        Assert.Contains("do not invent a product", client.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dinner.jpg", client.AttachmentDescription);
        Assert.Contains("Do not calculate item taxes", client.Prompt);
    }

    [Fact]
    public async Task A_date_the_model_wrote_another_way_is_dropped_rather_than_failing_the_reading()
    {
        var provider = new AzureOpenAIReceiptTranscriptionProvider(
            new StubChatClient("{\"purchaseDate\":\"23/09/2026\",\"subtotal\":5,\"tax\":0,\"tip\":0,\"total\":5," +
                "\"items\":[{\"name\":\"Soup\",\"unitPrice\":5,\"quantity\":1,\"totalPrice\":5,\"taxAmount\":0}]}"),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        var receipt = await provider.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "lunch.jpg", "image/jpeg", [1]),
            TestContext.Current.CancellationToken);

        Assert.Null(receipt.PurchaseDate);
        Assert.Equal("Soup", Assert.Single(receipt.Items).Name);
    }

    [Fact]
    public async Task Converts_chat_client_failures_to_a_retryable_bad_gateway()
    {
        var provider = new AzureOpenAIReceiptTranscriptionProvider(
            new StubChatClient(new HttpRequestException("Azure is unavailable")),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        var error = await Assert.ThrowsAsync<BadGatewayException>(() => provider.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "dinner.jpg", "image/jpeg", [1]),
            TestContext.Current.CancellationToken));

        Assert.Equal("RECEIPT_TRANSCRIPTION_PROVIDER_UNAVAILABLE", error.Code);
    }

    /// <summary>
    /// The prompt has the model work a unit price out from a total and a quantity, so thirds
    /// of a cent turn up. A bill refuses them, and the review dialog would show the rounded
    /// figure while sending this one back.
    /// </summary>
    [Fact]
    public async Task Money_comes_back_in_cents_and_quantities_and_rates_to_what_a_bill_keeps()
    {
        var provider = new AzureOpenAIReceiptTranscriptionProvider(
            new StubChatClient("{\"subtotal\":10.004,\"tax\":0.8255,\"total\":11.8345," +
                "\"charges\":[{\"name\":null,\"kind\":\"tip\",\"basis\":\"items\",\"amount\":1.005,\"rate\":null,\"taxAmount\":null,\"taxRate\":null}]," +
                "\"items\":[{\"name\":\"Bananas\",\"unitPrice\":3.33333,\"quantity\":3.00049," +
                "\"totalPrice\":10.004,\"taxAmount\":0.8255,\"taxRate\":8.250049,\"isTaxable\":true}," +
                "{\"name\":\"Bag\",\"unitPrice\":0.1,\"quantity\":0,\"totalPrice\":0.1,\"taxAmount\":0,\"taxRate\":825}]}"),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        var receipt = await provider.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "market.jpg", "image/jpeg", [1]),
            TestContext.Current.CancellationToken);

        Assert.Equal(10.00m, receipt.Subtotal);
        Assert.Equal(0.83m, receipt.Tax);
        Assert.Equal(1.01m, Assert.Single(receipt.Charges).Amount);
        Assert.Equal(11.83m, receipt.Total);
        var bananas = receipt.Items[0];
        Assert.Equal(3.33m, bananas.UnitPrice);
        Assert.Equal(3.000m, bananas.Quantity);
        Assert.Equal(10.00m, bananas.TotalPrice);
        Assert.Equal(0.83m, bananas.TaxAmount);
        Assert.Equal(8.2500m, bananas.TaxRate);
        // No quantity is one of it, and a rate past 100 % is a misreading, not a rate.
        Assert.Equal(1m, receipt.Items[1].Quantity);
        Assert.Null(receipt.Items[1].TaxRate);
    }

    [Fact]
    public async Task Null_lists_lines_and_names_are_read_rather_than_answering_a_500()
    {
        var noItems = await new AzureOpenAIReceiptTranscriptionProvider(
                new StubChatClient("{\"merchantName\":null,\"subtotal\":0,\"tax\":0,\"tip\":0,\"total\":0,\"items\":null}"),
                PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance)
            .Transcribe(new ReceiptSourceDocument(Guid.NewGuid(), "blank.jpg", "image/jpeg", [1]),
                TestContext.Current.CancellationToken);

        Assert.Empty(noItems.Items);
        Assert.Null(noItems.MerchantName);

        var receipt = await new AzureOpenAIReceiptTranscriptionProvider(
                new StubChatClient("{\"merchantName\":\"   \",\"rawText\":null,\"subtotal\":4,\"tax\":0,\"tip\":0,\"total\":4," +
                    "\"items\":[null," +
                    "{\"name\":null,\"unitPrice\":4,\"quantity\":1,\"totalPrice\":4,\"taxAmount\":0}," +
                    "{\"name\":\" \",\"unitPrice\":0,\"quantity\":1,\"totalPrice\":0,\"taxAmount\":0}]}"),
                PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance)
            .Transcribe(new ReceiptSourceDocument(Guid.NewGuid(), "smudged.jpg", "image/jpeg", [1]),
                TestContext.Current.CancellationToken);

        // The money is real, so the line stays under a name somebody will correct; a line
        // with neither a name nor any money is nothing to split.
        var item = Assert.Single(receipt.Items);
        Assert.Equal("Unnamed item", item.Name);
        Assert.Equal(4m, item.TotalPrice);
        Assert.Null(receipt.MerchantName);
    }

    [Fact]
    public async Task A_timeout_is_a_retryable_bad_gateway_but_a_caller_cancellation_stays_one()
    {
        // What the OpenAI SDK throws when its network timeout runs out.
        var timingOut = new AzureOpenAIReceiptTranscriptionProvider(
            new StubChatClient(new TaskCanceledException("The operation was cancelled because it exceeded the configured timeout.",
                new TimeoutException())),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        var error = await Assert.ThrowsAsync<BadGatewayException>(() => timingOut.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "dinner.jpg", "image/jpeg", [1]),
            TestContext.Current.CancellationToken));
        Assert.Equal("RECEIPT_TRANSCRIPTION_PROVIDER_UNAVAILABLE", error.Code);

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();
        var abandoned = new AzureOpenAIReceiptTranscriptionProvider(
            new StubChatClient(new OperationCanceledException(cancelled.Token)),
            PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        await Assert.ThrowsAsync<OperationCanceledException>(() => abandoned.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "dinner.jpg", "image/jpeg", [1]), cancelled.Token));
    }

    [Fact]
    public void Receipt_schema_and_contract_do_not_include_raw_source_text()
    {
        Assert.Null(typeof(AzureOpenAIReceiptTranscriptionProvider.AzureReceipt).GetProperty("RawText"));
        Assert.Null(typeof(SaveReceiptRequest).GetProperty("SourceValues"));
        Assert.Null(typeof(ReceiptResponse).GetProperty("SourceValues"));
    }

    [Fact]
    public void Leaves_transcription_unavailable_when_azure_openai_is_disabled()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureOpenAI:Enabled"] = "false"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddReceiptTranscription(configuration);

        using var provider = services.BuildServiceProvider();
        var transcriptionProvider = provider.GetRequiredService<IReceiptTranscriptionProvider>();

        Assert.Equal("unconfigured", transcriptionProvider.Name);
    }

    [Fact]
    public void Resolves_the_selected_provider_from_the_same_keyed_chat_client_used_in_production()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureOpenAI:Enabled"] = "true"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReceiptTranscription(configuration);
        services.AddSingleton(PaidOperationGates.Over());
        services.AddKeyedSingleton<IChatClient>(
            "receipt-transcription",
            new StubChatClient("{\"items\":[]}"));

        using var serviceProvider = services.BuildServiceProvider();
        var selected = serviceProvider.GetRequiredService<IReceiptTranscriptionProvider>();
        var keyed = serviceProvider.GetRequiredKeyedService<IReceiptTranscriptionProvider>("AzureOpenAI");

        Assert.Equal("Azure OpenAI", selected.Name);
        Assert.Same(selected, keyed);
    }

    [Fact]
    public async Task A_fast_failure_is_read_once_more_and_the_second_reading_is_kept()
    {
        var client = new StubChatClient("""{"subtotal":10,"tax":0,"tip":0,"total":10,"items":[]}""",
            new HttpRequestException("Azure is busy"));
        var gate = PaidOperationGates.Over();
        var provider = new AzureOpenAIReceiptTranscriptionProvider(client, gate, TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        var receipt = await provider.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "dinner.jpg", "image/jpeg", [1]),
            TestContext.Current.CancellationToken);

        Assert.Equal(10, receipt.Total);
        Assert.Equal(2, client.Calls);
        // One receipt, counted once against the service-wide cap (#461).
        var usage = (await gate.List(TestContext.Current.CancellationToken))
            .Single(operation => operation.Operation == PaidOperationNames.ReceiptTranscription);
        Assert.Equal(1, usage.UsedToday);
    }

    /// <summary>
    /// The day's service-wide cap running out refuses the next receipt before the model is
    /// asked (#461).
    /// </summary>
    [Fact]
    public async Task A_capped_transcription_is_refused_before_the_model_is_asked()
    {
        var gate = PaidOperationGates.Over(new() { [PaidOperationNames.ReceiptTranscription] = 0 });
        var client = new StubChatClient("""{"subtotal":10,"tax":0,"tip":0,"total":10,"items":[]}""");
        var provider = new AzureOpenAIReceiptTranscriptionProvider(client, gate, TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => provider.Transcribe(
            new ReceiptSourceDocument(Guid.NewGuid(), "dinner.jpg", "image/jpeg", [1]), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCodes.ReceiptTranscriptionUnavailable, refusal.Code);
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public async Task A_timeout_and_a_refused_request_are_not_read_again()
    {
        var timingOut = new StubChatClient(new TaskCanceledException("timed out", new TimeoutException()));
        var refused = new StubChatClient(new ClientResultException("unsupported file", new StubResponse(400)));
        foreach (var client in new[] { timingOut, refused })
        {
            var provider = new AzureOpenAIReceiptTranscriptionProvider(client, PaidOperationGates.Over(), TimeProvider.System, NullLogger<AzureOpenAIReceiptTranscriptionProvider>.Instance);
            await Assert.ThrowsAsync<BadGatewayException>(() => provider.Transcribe(
                new ReceiptSourceDocument(Guid.NewGuid(), "dinner.jpg", "image/jpeg", [1]),
                TestContext.Current.CancellationToken));
            Assert.Equal(1, client.Calls);
        }
    }

    private sealed class StubResponse(int status) : System.ClientModel.Primitives.PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => string.Empty;
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.Empty;
        protected override System.ClientModel.Primitives.PipelineResponseHeaders HeadersCore => throw new NotSupportedException();
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => BinaryData.Empty;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => new(BinaryData.Empty);
        public override void Dispose()
        {
        }
    }

    private sealed class StubChatClient : IChatClient
    {
        private readonly string? response;
        private readonly Exception? failure;
        private readonly Exception? firstFailure;

        public StubChatClient(string response) => this.response = response;

        public StubChatClient(Exception failure) => this.failure = failure;

        /// <summary>Fails the first call, then answers.</summary>
        public StubChatClient(string response, Exception firstFailure) => (this.response, this.firstFailure) = (response, firstFailure);

        public int Calls { get; private set; }

        public string Prompt { get; private set; } = string.Empty;

        public string AttachmentDescription { get; private set; } = string.Empty;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var message = messages.Single();
            Prompt = string.Join("\n", message.Contents.OfType<TextContent>().Select(content => content.Text));
            AttachmentDescription = string.Join(
                "\n",
                message.Contents.OfType<DataContent>().Select(content => content.Name ?? string.Empty));

            Calls++;
            if (failure is not null)
            {
                throw failure;
            }

            if (firstFailure is not null && Calls == 1)
            {
                throw firstFailure;
            }

            var assistant = new ChatMessage(ChatRole.Assistant, response!);
            return Task.FromResult(new ChatResponse(assistant));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
