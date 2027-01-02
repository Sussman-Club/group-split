using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

public class ReceiptDraftDialogTest : ComponentTest
{
    private readonly Mock<IReceiptCommands> _receipts = new();
    private readonly Guid _expense = Guid.NewGuid();

    public ReceiptDraftDialogTest()
    {
        Services.AddSingleton(_receipts.Object);
    }

    private ReceiptResponse Bill() => new(
        Guid.NewGuid(), _expense, 30m, 0m, 0m, 30m, 0, false, false,
        [
            Line("Water", 10m, "WATER 40 PK"),
            Line("Pizza", 20m, "LARGE CHEESE")
        ])
    {
        CanEdit = true
    };

    private static ReceiptItemResponse Line(string name, decimal price, string description) =>
        new(Guid.NewGuid(), name, price, 1m, price, 0m, null, null, null)
        {
            Description = description
        };

    private static SaveReceiptRequest Draft() => new()
    {
        Subtotal = 28m,
        Total = 28m,
        Items =
        [
            new ReceiptItemInput { Name = "Water", Description = "WATER 40 PK", UnitPrice = 10m, TotalPrice = 10m },
            new ReceiptItemInput { Name = "Pizza", Description = "LARGE CHEESE", UnitPrice = 20m, TotalPrice = 20m },
            new ReceiptItemInput { Name = "Coupon", UnitPrice = -2m, TotalPrice = -2m },
            new ReceiptItemInput { Name = "Free sample", UnitPrice = 0m, TotalPrice = 0m }
        ]
    };

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference Reference)> OpenAsync(
        ReceiptResponse bill)
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;

        await provider.InvokeAsync(async () =>
            reference = await Services.GetRequiredService<IDialogService>().ShowAsync<ReceiptDraftDialog>(
                "Edit itemized receipt",
                new DialogParameters<ReceiptDraftDialog>
                {
                    { dialog => dialog.TransactionId, _expense },
                    { dialog => dialog.ExpenseAmount, bill.Total },
                    { dialog => dialog.Receipt, bill }
                }));

        return (provider, reference!);
    }

    /// <summary>A coupon taken back lowers the refund, so its line is the positive one.</summary>
    private static SaveReceiptRequest Refund() => new()
    {
        Subtotal = -25m,
        Tax = -2m,
        Total = -27m,
        Items =
        [
            new ReceiptItemInput { Name = "Shirt", UnitPrice = -20m, TotalPrice = -20m },
            new ReceiptItemInput { Name = "Coupon", UnitPrice = 5m, TotalPrice = 5m },
            new ReceiptItemInput { Name = "Socks", UnitPrice = -10m, TotalPrice = -10m }
        ]
    };

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference Reference)> ReviewAsync(
        SaveReceiptRequest receipt, bool dateFromPhoto = false)
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { dialog => dialog.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", receipt)
                    { PurchaseDateFromPhoto = dateFromPhoto } }
            }));
        return (provider, reference!);
    }

    private static AngleSharp.Dom.IElement UseThisReceipt(IRenderedComponent<MudDialogProvider> provider) =>
        provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"));

    [Fact]
    public async Task A_refund_can_be_used_and_its_tax_goes_on_the_returned_items()
    {
        var (provider, reference) = await ReviewAsync(Refund());

        Assert.Contains("Total received", provider.Markup);
        await UseThisReceipt(provider).ClickAsync(new MouseEventArgs());

        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.Equal(-27m, result!.Total);
        Assert.Equal([-1.33m, 0m, -.67m], result.Items.Select(item => item.TaxAmount));
    }

    public static TheoryData<string, decimal[], decimal, decimal[]> Returns => new()
    {
        { "one item", [-20m], -1.60m, [-1.60m] },
        { "no tax", [-20m, -10m], 0m, [0m, 0m] },
        { "a fee kept by the store", [-50m, 5m], -4m, [-4m, 0m] },
        { "an exchange that costs more", [50m, -20m], 2.40m, [2.40m, 0m] },
        { "an exchange that gives money back", [20m, -50m], -2.40m, [0m, -2.40m] },
        { "food bought and a taxed item returned", [50m, -20m], -1.60m, [0m, -1.60m] },
        { "food returned and a taxed item bought", [10m, -30m], .80m, [.80m, 0m] },
        { "an even exchange", [20m, -20m], 0m, [0m, 0m] }
    };

    /// <summary>Negative lines and a negative tax are all a return needs; nothing has to be marked.</summary>
    [Theory]
    [MemberData(nameof(Returns))]
    public async Task A_receipt_with_returns_can_be_used_as_it_was_read(string scenario, decimal[] lines, decimal tax, decimal[] lineTaxes)
    {
        var (provider, reference) = await ReviewAsync(new SaveReceiptRequest
        {
            Subtotal = lines.Sum(),
            Tax = tax,
            Total = lines.Sum() + tax,
            Items = lines.Select(price => new ReceiptItemInput { Name = scenario, UnitPrice = price, TotalPrice = price }).ToArray()
        });

        Assert.Empty(provider.FindComponents<MudSwitch<bool>>());
        await UseThisReceipt(provider).ClickAsync(new MouseEventArgs());

        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.Equal(lines.Sum() + tax, result!.Total);
        Assert.Equal(lineTaxes, result.Items.Select(item => item.TaxAmount));
    }

    [Fact]
    public async Task A_refund_read_without_its_minus_signs_can_be_corrected_by_typing_them()
    {
        var (provider, reference) = await ReviewAsync(new SaveReceiptRequest
        {
            Subtotal = 30m,
            Tax = 2m,
            Total = 32m,
            Items =
            [
                new ReceiptItemInput { Name = "Shirt", UnitPrice = 20m, TotalPrice = 20m },
                new ReceiptItemInput { Name = "Socks", UnitPrice = 10m, TotalPrice = 10m }
            ]
        });
        async Task Type(string label, decimal value, int index = 0)
        {
            var field = provider.FindComponents<DecimalField<decimal>>().Where(field => field.Instance.Label == label).ElementAt(index);
            await provider.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(value));
        }

        await Type("Line total", -20m);
        await Type("Line total", -10m, 1);
        await Type("Tax", -2m);
        await UseThisReceipt(provider).ClickAsync(new MouseEventArgs());

        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.Equal((-30m, -2m, -32m), (result!.Subtotal, result.Tax, result.Total));
        Assert.Equal([-20m, -10m], result.Items.Select(item => item.TotalPrice));
        Assert.Equal([-20m, -10m], result.Items.Select(item => item.UnitPrice));
        Assert.Equal([-1.33m, -.67m], result.Items.Select(item => item.TaxAmount));
    }

    [Fact]
    public async Task A_tip_on_a_bill_that_paid_money_back_is_named_as_the_problem()
    {
        var (provider, _) = await ReviewAsync(Refund() with { Tip = 1m, Total = -26m });

        Assert.Contains("A tip or fee must go the way the total goes: positive when you paid, negative when money came back.", provider.Markup);
        Assert.True(UseThisReceipt(provider).HasAttribute("disabled"));
    }

    /// <summary>
    /// A card surcharge is printed as a percentage of the bill as it stands. Typing the
    /// percentage works the amount out on the items and the tax, and the total follows.
    /// </summary>
    [Fact]
    public async Task A_fee_typed_as_a_percentage_of_the_total_so_far_is_worked_out_and_sent()
    {
        var (provider, reference) = await ReviewAsync(new SaveReceiptRequest
        {
            Subtotal = 100m,
            Tax = 8m,
            Total = 108m,
            Items = [new() { Name = "Dinner", UnitPrice = 100m, TotalPrice = 100m, TaxAmount = 8m, IsTaxable = true }]
        });

        await provider.FindAll("button").Single(button => button.TextContent.Contains("Add fee")).ClickAsync(new MouseEventArgs());
        var rate = provider.FindComponents<DecimalField<decimal?>>().Single(field => field.Instance.Label == "Percentage");
        await provider.InvokeAsync(() => rate.Instance.ValueChanged.InvokeAsync(3m));
        await UseThisReceipt(provider).ClickAsync(new MouseEventArgs());

        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        var fee = Assert.Single(result!.Charges);
        Assert.Equal((ReceiptChargeKind.Fee, ReceiptChargeBasis.RunningTotal, 3.24m, 3m), (fee.Kind, fee.Basis, fee.Amount, fee.Rate));
        Assert.Equal(111.24m, result.Total);
    }

    /// <summary>
    /// The receipt's tax includes the tax on a fee, but the fee is not charged on its own
    /// tax: the total so far is the items and their tax.
    /// </summary>
    [Fact]
    public async Task A_taxed_fee_is_not_charged_on_its_own_tax()
    {
        var (provider, reference) = await ReviewAsync(new SaveReceiptRequest
        {
            Subtotal = 100m,
            Tax = 8.40m,
            Total = 113.40m,
            Items = [new() { Name = "Dinner", UnitPrice = 100m, TotalPrice = 100m, TaxAmount = 8m, IsTaxable = true }],
            Charges = [new ReceiptChargeDto { Kind = ReceiptChargeKind.Fee, Basis = ReceiptChargeBasis.RunningTotal, Amount = 5m, TaxAmount = .40m }]
        });

        var rate = provider.FindComponents<DecimalField<decimal?>>().Single(field => field.Instance.Label == "Percentage");
        await provider.InvokeAsync(() => rate.Instance.ValueChanged.InvokeAsync(3m));
        await UseThisReceipt(provider).ClickAsync(new MouseEventArgs());

        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.Equal(3.24m, Assert.Single(result!.Charges).Amount);
    }

    /// <summary>A caller that only knows the tip still has it shown, as a tip on the items.</summary>
    [Fact]
    public async Task A_tip_sent_without_charges_is_shown_as_one()
    {
        var (provider, reference) = await ReviewAsync(new SaveReceiptRequest
        {
            Subtotal = 20m,
            Tip = 3m,
            Total = 23m,
            Items = [new() { Name = "Lunch", UnitPrice = 20m, TotalPrice = 20m }]
        });

        await UseThisReceipt(provider).ClickAsync(new MouseEventArgs());

        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        var tip = Assert.Single(result!.Charges);
        Assert.Equal((ReceiptChargeKind.Tip, 3m), (tip.Kind, tip.Amount));
    }

    [Fact]
    public async Task A_date_that_was_not_on_the_receipt_is_said_to_be_missing_or_guessed()
    {
        var (missing, _) = await ReviewAsync(Refund());
        Assert.Contains("find a date on this receipt. Add the day", missing.Markup);

        var (guessed, _) = await ReviewAsync(Refund() with { PurchaseDate = new DateOnly(2026, 12, 22) }, dateFromPhoto: true);
        Assert.Contains("so we used the day the photo was taken", guessed.Markup);

        var (read, _) = await ReviewAsync(Refund() with { PurchaseDate = new DateOnly(2026, 12, 22) });
        Assert.DoesNotContain("find a date on this receipt", read.Markup);
    }

    [Fact]
    public async Task Changing_numbers_offers_manual_tax_recalculation_for_taxable_items()
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference reference = null!;
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", new SaveReceiptRequest
                {
                    Subtotal = 15m, Tax = 1m, Total = 16m,
                    Items = [new() { Name = "A", UnitPrice = 4m, TotalPrice = 4m, IsTaxable = true },
                        new() { Name = "B", UnitPrice = 8m, TotalPrice = 8m, IsTaxable = true },
                        new() { Name = "Exempt", UnitPrice = 3m, TotalPrice = 3m, IsTaxable = false }]
                }) }
            }));
        Assert.DoesNotContain("Spread tax across items", provider.Markup);
        var tax = provider.FindComponents<DecimalField<decimal>>().Single(field => field.Instance.Label == "Tax");
        var total = provider.FindComponents<DecimalField<decimal>>().Single(field => field.Instance.Label == "Total paid");
        await provider.InvokeAsync(() => tax.Instance.ValueChanged.InvokeAsync(.97m));
        await provider.InvokeAsync(() => total.Instance.ValueChanged.InvokeAsync(15.97m));
        await provider.FindAll("button").Single(button => button.TextContent.Contains("Spread tax across items"))
            .ClickAsync(new MouseEventArgs());
        await provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"))
            .ClickAsync(new MouseEventArgs());
        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.Equal(.32m, result!.Items[0].TaxAmount);
        Assert.Equal(.65m, result.Items[1].TaxAmount);
        Assert.Equal(0m, result.Items[2].TaxAmount);
    }

    [Fact]
    public async Task Receipt_with_only_total_tax_can_be_accepted_without_a_tax_decision()
    {
        var draft = new SaveReceiptRequest
        {
            Subtotal = 28m,
            Tax = .96m,
            Total = 28.96m,
            Items = Draft().Items.Select(item => new ReceiptItemInput
            {
                Name = item.Name,
                UnitPrice = item.UnitPrice,
                TotalPrice = item.TotalPrice,
                IsTaxable = item.TotalPrice > 0 ? true : null
            }).ToArray()
        };
        var provider = Render<MudDialogProvider>();
        IDialogReference reference = null!;
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", draft) }
            }));
        var accept = () => provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"));
        Assert.False(accept().HasAttribute("disabled"));
        await accept().ClickAsync(new MouseEventArgs());
        var result = await reference.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.Equal(.96m, result!.Tax);
        Assert.DoesNotContain("Spread tax across items", provider.Markup);
        Assert.All(result.Items.Where(item => item.TotalPrice > 0), item => Assert.True(item.IsTaxable));
        Assert.All(result.Items.Where(item => item.TotalPrice <= 0), item => Assert.Null(item.IsTaxable));
    }

    [Fact]
    public async Task Rates_with_missing_line_taxes_show_calculated_values_without_an_error_or_manual_distribution()
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;
        var receipt = new SaveReceiptRequest
        {
            Subtotal = 10m,
            Tax = .75m,
            Total = 10.75m,
            Items = [new ReceiptItemInput { Name = "Milk", UnitPrice = 4m, TotalPrice = 4m, TaxRate = 7.5m },
                new ReceiptItemInput { Name = "Bread", UnitPrice = 3m, TotalPrice = 3m, TaxRate = 7.5m },
                new ReceiptItemInput { Name = "Apples", UnitPrice = 3m, TotalPrice = 3m, TaxRate = 7.5m }]
        };
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", receipt) }
            }));
        var taxes = provider.FindComponents<MudNumericField<decimal>>()
            .Where(field => field.Instance.Label == "Line tax").ToArray();
        Assert.Equal(["0.30", "0.22", "0.23"], taxes.Select(field => field.Find("input").GetAttribute("value")));
        Assert.DoesNotContain("Line tax must add up", provider.Markup);
        Assert.Single(provider.FindAll("button").Where(button => button.TextContent.Contains("Distribute tax")));
        await provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"))
            .ClickAsync(new MouseEventArgs());
        var result = await reference!.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.NotNull(result);
        Assert.Equal(.75m, result.Items.Sum(item => item.TaxAmount));
    }

    [Theory]
    [InlineData("Quantity", 0, "Quantities must be positive")]
    [InlineData("Quantity", -1, "Quantities must be positive")]
    [InlineData("Quantity", 1.0001, "Quantities must be positive")]
    [InlineData("Tax rate", -1, "Tax rates must be between")]
    [InlineData("Tax rate", 101, "Tax rates must be between")]
    public async Task Invalid_numeric_edits_stay_in_review_instead_of_closing_the_draft(
        string label, decimal value, string message)
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", Draft()) }
            }));
        if (label == "Tax rate")
        {
            var field = provider.FindComponents<MudNumericField<decimal?>>()
                .First(field => field.Instance.Label == label);
            await provider.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(value));
        }
        else
        {
            var field = provider.FindComponents<MudNumericField<decimal>>()
                .First(field => field.Instance.Label == label);
            await provider.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(value));
        }
        Assert.Contains(message, provider.Markup);
        var save = provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"));
        Assert.True(save.HasAttribute("disabled"));
        Assert.False(reference!.Result!.IsCompleted);
    }

    [Fact]
    public async Task An_unparseable_amount_cannot_silently_save_the_previous_value()
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", Draft()) }
            }));
        var field = provider.FindComponents<MudNumericField<decimal>>()
            .First(field => field.Instance.Label == "Line total");
        await field.Find("input").ChangeAsync(new ChangeEventArgs { Value = "1.234,56" });
        await provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"))
            .ClickAsync(new MouseEventArgs());
        Assert.False(reference!.Result!.IsCompleted);
        Assert.Contains("Correct the highlighted", provider.Markup);
    }

    [Fact]
    public async Task Single_unidentified_item_receives_receipt_tax_without_manual_distribution()
    {
        var receipt = new SaveReceiptRequest
        {
            Subtotal = 10m,
            Tax = .75m,
            Total = 10.75m,
            Items = [new ReceiptItemInput { Name = "Milk", UnitPrice = 10m, TotalPrice = 10m }]
        };
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", receipt) }
            }));

        Assert.Single(provider.FindAll("button").Where(button => button.TextContent.Contains("Distribute tax")));
        Assert.Equal("0.75", provider.FindComponents<MudNumericField<decimal>>()
            .Single(field => field.Instance.Label == "Line tax").Find("input").GetAttribute("value"));
        await provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"))
            .ClickAsync(new MouseEventArgs());
        var result = await reference!.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.Equal(.75m, Assert.Single(result!.Items).TaxAmount);
    }

    [Fact]
    public async Task Single_tax_exempt_item_does_not_receive_receipt_tax()
    {
        var receipt = new SaveReceiptRequest
        {
            Subtotal = 10m,
            Tax = .75m,
            Total = 10.75m,
            Items = [new ReceiptItemInput { Name = "Milk", UnitPrice = 10m, TotalPrice = 10m, IsTaxable = false }]
        };
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(async () => await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", receipt) }
            }));
        Assert.Contains("Line tax must add up", provider.Markup);
        Assert.True(provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"))
            .HasAttribute("disabled"));
    }

    [Fact]
    public async Task Unassigned_scanned_tax_is_distributed_before_using_the_receipt()
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;
        var receipt = new SaveReceiptRequest
        {
            Subtotal = 10m,
            Tax = .75m,
            Total = 10.75m,
            Items = [new ReceiptItemInput { Name = "Milk", UnitPrice = 4m, TotalPrice = 4m },
                new ReceiptItemInput { Name = "Bread", UnitPrice = 3m, TotalPrice = 3m },
                new ReceiptItemInput { Name = "Apples", UnitPrice = 3m, TotalPrice = 3m }]
        };
        await provider.InvokeAsync(async () => reference = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReceiptDraftDialog>("Check receipt", new DialogParameters<ReceiptDraftDialog>
            {
                { component => component.Transcription, new ReceiptTranscriptionResponse(Guid.Empty, "test", receipt) }
            }));
        Assert.Contains("Tax was distributed by item price", provider.Markup);
        await provider.FindAll("button").Single(button => button.TextContent.Contains("Use this receipt"))
            .ClickAsync(new MouseEventArgs());
        var result = await reference!.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.NotNull(result);
        Assert.Equal([.30m, .23m, .22m], result.Items.Select(item => item.TaxAmount));
        Assert.Equal(result.Tax, result.Items.Sum(item => item.TaxAmount));
    }

    [Fact]
    public async Task A_new_scan_returns_to_the_expense_sheet_instead_of_saving_a_receipt()
    {
        var provider = Render<MudDialogProvider>();
        IDialogReference? reference = null;

        await provider.InvokeAsync(async () =>
            reference = await Services.GetRequiredService<IDialogService>().ShowAsync<ReceiptDraftDialog>(
                "Check receipt",
                new DialogParameters<ReceiptDraftDialog>
                {
                    { dialog => dialog.Transcription,
                        new ReceiptTranscriptionResponse(Guid.NewGuid(), "test", Draft()) }
                }));

        Assert.Contains("Check receipt", provider.Markup, StringComparison.Ordinal);
        var useReceipt = provider.FindAll("button")
            .Single(button => button.TextContent.Contains("Use this receipt", StringComparison.Ordinal));

        await useReceipt.ClickAsync(new MouseEventArgs());

        var result = await reference!.GetReturnValueAsync<SaveReceiptRequest>();
        Assert.NotNull(result);
        Assert.Equal(28m, result!.Total);
        Assert.Equal(-2m, result.Items[2].TotalPrice);
        Assert.Equal(0m, result.Items[3].TotalPrice);
        _receipts.Verify(receipts => receipts.SaveAsync(It.IsAny<Guid>(), It.IsAny<SaveReceiptRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Multiple_text_changes_use_one_atomic_whole_receipt_save()
    {
        var bill = Bill();
        _receipts
            .Setup(receipts => receipts.SaveAsync(_expense, It.Is<SaveReceiptRequest>(request =>
                    request.Items[0].Description == "WATER 40 PK"
                    && request.Items[1].Description == "LARGE CHEESE"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(bill);

        var (provider, reference) = await OpenAsync(bill);
        var names = provider.FindComponents<MudTextField<string>>()
            .Where(field => field.Instance.Label == "Item")
            .ToList();

        await provider.InvokeAsync(() => names[0].Instance.ValueChanged.InvokeAsync("Bottled water"));
        await provider.InvokeAsync(() => names[1].Instance.ValueChanged.InvokeAsync("Cheese pizza"));
        await provider.FindAll("button")
            .Single(button => button.TextContent.Contains("Save receipt", StringComparison.Ordinal))
            .ClickAsync(new MouseEventArgs());

        _receipts.Verify(receipts => receipts.SaveAsync(_expense, It.IsAny<SaveReceiptRequest>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _receipts.Verify(receipts => receipts.PatchItemAsync(It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.IsAny<Microsoft.AspNetCore.JsonPatch.SystemTextJson.JsonPatchDocument<ReceiptItemPatch>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(reference.Result.IsCompleted);
    }

    [Fact]
    public async Task Financial_changes_use_the_whole_receipt_save()
    {
        var bill = Bill();
        _receipts
            .Setup(receipts => receipts.SaveAsync(_expense, It.Is<SaveReceiptRequest>(request =>
                    request.Items[0].TotalPrice == 11m
                    && request.Items[1].TotalPrice == 19m),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(bill);

        var (provider, reference) = await OpenAsync(bill);
        var totals = provider.FindComponents<MudNumericField<decimal>>()
            .Where(field => field.Instance.Label == "Line total")
            .ToList();

        await provider.InvokeAsync(() => totals[0].Instance.ValueChanged.InvokeAsync(11m));
        await provider.InvokeAsync(() => totals[1].Instance.ValueChanged.InvokeAsync(19m));
        await provider.FindAll("button")
            .Single(button => button.TextContent.Contains("Save receipt", StringComparison.Ordinal))
            .ClickAsync(new MouseEventArgs());

        _receipts.Verify(receipts => receipts.SaveAsync(_expense, It.Is<SaveReceiptRequest>(request =>
                request.Items[0].TotalPrice == 11m
                && request.Items[1].TotalPrice == 19m),
            It.IsAny<CancellationToken>()), Times.Once);
        _receipts.Verify(receipts => receipts.PatchItemAsync(It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.IsAny<Microsoft.AspNetCore.JsonPatch.SystemTextJson.JsonPatchDocument<ReceiptItemPatch>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(reference.Result.IsCompleted);
    }

    [Fact]
    public async Task A_single_text_change_uses_the_item_patch()
    {
        var bill = Bill();
        _receipts
            .Setup(receipts => receipts.PatchItemAsync(_expense, bill.Items[0].Id,
                It.IsAny<Microsoft.AspNetCore.JsonPatch.SystemTextJson.JsonPatchDocument<ReceiptItemPatch>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(bill);

        var (provider, reference) = await OpenAsync(bill);
        var name = provider.FindComponents<MudTextField<string>>()
            .First(field => field.Instance.Label == "Item");

        await provider.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync("Bottled water"));
        await provider.FindAll("button")
            .Single(button => button.TextContent.Contains("Save receipt", StringComparison.Ordinal))
            .ClickAsync(new MouseEventArgs());

        _receipts.Verify(receipts => receipts.PatchItemAsync(_expense, bill.Items[0].Id,
            It.IsAny<Microsoft.AspNetCore.JsonPatch.SystemTextJson.JsonPatchDocument<ReceiptItemPatch>>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _receipts.Verify(receipts => receipts.SaveAsync(It.IsAny<Guid>(),
            It.IsAny<SaveReceiptRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(reference.Result.IsCompleted);
    }

    [Fact]
    public async Task Editing_a_coupon_line_and_one_item_name_saves_both_changes()
    {
        var original = Bill();
        var coupon = Line("Old coupon", -2m, "SAVE2");
        var bill = original with
        {
            Subtotal = 28m,
            Total = 28m,
            Items = [.. original.Items, coupon]
        };
        _receipts.Setup(receipts => receipts.SaveAsync(_expense, It.IsAny<SaveReceiptRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(bill);

        var (provider, _) = await OpenAsync(bill);
        var names = provider.FindComponents<MudTextField<string>>()
            .Where(field => field.Instance.Label == "Item").ToList();
        await provider.InvokeAsync(() => names[2].Instance.ValueChanged.InvokeAsync("New coupon"));
        await provider.InvokeAsync(() => names[0].Instance.ValueChanged.InvokeAsync("Bottled water"));
        await provider.FindAll("button")
            .Single(button => button.TextContent.Contains("Save receipt", StringComparison.Ordinal))
            .ClickAsync(new MouseEventArgs());

        _receipts.Verify(receipts => receipts.SaveAsync(_expense, It.Is<SaveReceiptRequest>(request =>
                request.Items[0].Name == "Bottled water"
                && request.Items[2].Name == "New coupon"
                && request.Items[2].TotalPrice == -2m),
            It.IsAny<CancellationToken>()), Times.Once);
        _receipts.Verify(receipts => receipts.PatchItemAsync(It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.IsAny<Microsoft.AspNetCore.JsonPatch.SystemTextJson.JsonPatchDocument<ReceiptItemPatch>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Marking_an_item_tax_exempt_hides_and_clears_its_tax_rate()
    {
        var original = Bill();
        var bill = original with
        {
            Items = [original.Items[0] with { TaxRate = 10m, IsTaxable = true }, original.Items[1]]
        };
        _receipts.Setup(receipts => receipts.SaveAsync(_expense, It.IsAny<SaveReceiptRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(bill);

        var (provider, _) = await OpenAsync(bill);
        Assert.Equal(2, provider.FindComponents<MudNumericField<decimal?>>()
            .Count(field => field.Instance.Label == "Tax rate"));

        var status = provider.FindComponents<MudSelect<bool?>>().First();
        await provider.InvokeAsync(() => status.Instance.ValueChanged.InvokeAsync(false));

        Assert.Single(provider.FindComponents<MudNumericField<decimal?>>()
            .Where(field => field.Instance.Label == "Tax rate"));

        await provider.FindAll("button")
            .Single(button => button.TextContent.Contains("Save receipt", StringComparison.Ordinal))
            .ClickAsync(new MouseEventArgs());

        _receipts.Verify(receipts => receipts.SaveAsync(_expense, It.Is<SaveReceiptRequest>(request =>
                request.Items[0].IsTaxable == false && request.Items[0].TaxRate == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
