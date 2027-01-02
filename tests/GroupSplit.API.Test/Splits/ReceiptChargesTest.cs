using GroupSplit.API.Errors;
using GroupSplit.API.Services;
using GroupSplit.API.Test.Base;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Test.Splits;

/// <summary>
/// What a bill adds that is not an item -- tips, fees, a card surcharge -- and splits typed
/// on a line rather than picked from the group's rules.
/// </summary>
public class ReceiptChargesTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private IReceiptService Receipts => GetService<IReceiptService>();
    private ISplitRuleService Rules => GetService<ISplitRuleService>();
    private ITransactionService Transactions => GetService<ITransactionService>();
    private IGroupService Groups => GetService<IGroupService>();
    private Guid Self => GetService<ICurrentUser>().User.Id;

    private static ReceiptItemInput Item(string name, decimal price, Guid rule, decimal tax = 0m, decimal? rate = null) =>
        new() { Name = name, UnitPrice = price, TotalPrice = price, TaxAmount = tax, TaxRate = rate, SplitRuleVersionId = rule };

    private static ReceiptChargeDto Tip(decimal amount) =>
        new() { Kind = ReceiptChargeKind.Tip, Basis = ReceiptChargeBasis.Items, Amount = amount };

    private static ReceiptChargeDto Fee(decimal amount, ReceiptChargeBasis basis, decimal tax = 0m, decimal? taxRate = null) =>
        new() { Name = "Fee", Kind = ReceiptChargeKind.Fee, Basis = basis, Amount = amount, TaxAmount = tax, TaxRate = taxRate };

    /// <summary>
    /// The worked example: a tip on the food, then a 3% card surcharge on everything above it.
    /// </summary>
    [Fact]
    public async Task A_tip_goes_on_the_items_and_a_card_surcharge_on_what_each_line_came_to()
    {
        var (group, mine, theirs, other) = await TwoPeople();

        var expense = await Divided(group, 77.87m, tax: 4.80m,
            [Item("Burger", 20m, mine, 1.60m), Item("Steak", 40m, theirs, 3.20m)],
            [Tip(10.80m), Fee(2.27m, ReceiptChargeBasis.RunningTotal)]);

        Assert.Equal(25.96m, expense.Splits.Single(split => split.UserId == Self).Amount);
        Assert.Equal(51.91m, expense.Splits.Single(split => split.UserId == other).Amount);
    }

    /// <summary>
    /// Where the two bases differ: a surcharge on the total falls more on the taxed line,
    /// because that is where more of the total was.
    /// </summary>
    [Theory]
    [InlineData(ReceiptChargeBasis.RunningTotal, 56.65, 51.50)]
    [InlineData(ReceiptChargeBasis.Items, 56.58, 51.57)]
    public async Task A_surcharge_on_the_total_weighs_the_taxed_lines_by_their_tax(
        ReceiptChargeBasis basis, decimal mineOwes, decimal theirsOwe)
    {
        var (group, mine, theirs, other) = await TwoPeople();

        var expense = await Divided(group, 108.15m, tax: 5m,
            [Item("Wine", 50m, mine, 5m), Item("Groceries", 50m, theirs)],
            [Fee(3.15m, basis)]);

        Assert.Equal(mineOwes, expense.Splits.Single(split => split.UserId == Self).Amount);
        Assert.Equal(theirsOwe, expense.Splits.Single(split => split.UserId == other).Amount);
    }

    [Fact]
    public async Task A_taxed_fee_carries_its_tax_in_the_bill_tax_and_splits_with_it()
    {
        var (group, mine, theirs, other) = await TwoPeople();

        var expense = await Divided(group, 59.40m, tax: 4.40m,
            [Item("Pasta", 20m, mine, rate: 8m), Item("Pizza", 30m, theirs, rate: 8m)],
            [Fee(5m, ReceiptChargeBasis.Items, taxRate: 8m)]);

        Assert.Equal(23.76m, expense.Splits.Single(split => split.UserId == Self).Amount);
        Assert.Equal(35.64m, expense.Splits.Single(split => split.UserId == other).Amount);
        var bill = await Receipts.ForExpense(expense.Id, Ct);
        Assert.Equal(.40m, Assert.Single(bill.Charges).TaxAmount);
        Assert.Equal(4m, bill.Items.Sum(item => item.TaxAmount));
    }

    [Fact]
    public async Task A_tip_that_is_not_the_charges_added_up_is_refused()
    {
        var (group, mine, _, _) = await TwoPeople();

        var refusal = await Assert.ThrowsAsync<ValidationException>(() =>
            Divided(group, 25m, tax: 0m, [Item("Soup", 20m, mine)], [Tip(5m)], tip: 3m));

        Assert.Equal(ErrorCodes.ReceiptInvalid, refusal.Code);
    }

    [Fact]
    public async Task A_fee_against_the_way_the_money_went_is_refused()
    {
        var (group, mine, _, _) = await TwoPeople();

        var refusal = await Assert.ThrowsAsync<ValidationException>(() =>
            Divided(group, -45m, tax: 0m, [Item("Shirt", -50m, mine)], [Fee(5m, ReceiptChargeBasis.Items)]));

        Assert.Equal(ErrorCodes.ReceiptInvalid, refusal.Code);
    }

    /// <summary>
    /// Charges are rows with no order of their own, so a second save has to take the old
    /// ones away and the bill has to read them back as printed.
    /// </summary>
    [Fact]
    public async Task Saving_the_bill_again_replaces_its_charges_and_reads_them_back_in_order()
    {
        var (group, mine, theirs, _) = await TwoPeople();
        var expense = await Divided(group, 66m, tax: 0m,
            [Item("Soup", 30m, mine), Item("Fish", 30m, theirs)],
            [Tip(4m), Fee(2m, ReceiptChargeBasis.RunningTotal)]);

        await Receipts.SaveForExpense(expense.Id, new SaveReceiptRequest
        {
            Items = [Item("Soup", 30m, mine), Item("Fish", 30m, theirs)],
            Subtotal = 60m,
            Tax = 0m,
            Charges = [Fee(1m, ReceiptChargeBasis.Items) with { Name = "Service" }, Tip(5m)],
            Total = 66m
        }, Ct);
        DbContext.ChangeTracker.Clear();

        var stored = await DbContext.Set<Receipt>().AsNoTracking().SingleAsync(receipt => receipt.ExpenseId == expense.Id, Ct);
        Assert.Equal(new (string?, decimal)[] { ("Service", 1m), (null, 5m) },
            stored.ChargesInOrder().Select(charge => (charge.Name, charge.Amount)));
        Assert.Equal(2, await DbContext.Set<ReceiptCharge>().CountAsync(charge => charge.ReceiptId == stored.Id, Ct));
    }

    /// <summary>
    /// A client that predates charges read the bill's tip as every charge added up, and sends
    /// that back with no charges when it corrects a line. The fees it never saw are kept --
    /// their names, bases and taxes -- rather than rewritten as one untaxed tip on the items,
    /// which would also leave the fee's tax on no line and the bill not adding up.
    /// </summary>
    [Fact]
    public async Task A_tip_sent_back_as_the_charges_added_up_keeps_the_stored_charges()
    {
        var (group, mine, theirs, _) = await TwoPeople();
        var expense = await Divided(group, 59.40m, tax: 4.40m,
            [Item("Pasta", 20m, mine, rate: 8m), Item("Pizza", 30m, theirs, rate: 8m)],
            [Fee(5m, ReceiptChargeBasis.RunningTotal, taxRate: 8m)]);

        await Receipts.SaveForExpense(expense.Id, new SaveReceiptRequest
        {
            Items = [Item("Pasta al pesto", 20m, mine, rate: 8m), Item("Pizza", 30m, theirs, rate: 8m)],
            Subtotal = 50m,
            Tax = 4.40m,
            Tip = 5m,
            Total = 59.40m
        }, Ct);

        var fee = Assert.Single((await Receipts.ForExpense(expense.Id, Ct)).Charges);
        Assert.Equal(("Fee", ReceiptChargeKind.Fee, ReceiptChargeBasis.RunningTotal, 5m, .40m),
            (fee.Name, fee.Kind, fee.Basis, fee.Amount, fee.TaxAmount));
    }

    /// <summary>A tip-only request that is not what the stored charges come to is one tip, as before.</summary>
    [Fact]
    public async Task A_tip_that_is_not_the_stored_charges_added_up_replaces_them_with_one_tip()
    {
        var (group, mine, theirs, _) = await TwoPeople();
        var expense = await Divided(group, 66m, tax: 0m,
            [Item("Soup", 30m, mine), Item("Fish", 30m, theirs)],
            [Tip(4m), Fee(2m, ReceiptChargeBasis.RunningTotal)]);

        await Receipts.SaveForExpense(expense.Id, new SaveReceiptRequest
        {
            Items = [Item("Soup", 31m, mine), Item("Fish", 30m, theirs)],
            Subtotal = 61m,
            Tip = 5m,
            Total = 66m
        }, Ct);

        var tip = Assert.Single((await Receipts.ForExpense(expense.Id, Ct)).Charges);
        Assert.Equal((ReceiptChargeKind.Tip, ReceiptChargeBasis.Items, 5m), (tip.Kind, tip.Basis, tip.Amount));
    }

    /// <summary><c>"charges": null</c> is no charges, not a null every reader has to guard.</summary>
    [Fact]
    public void Null_charges_in_a_request_read_as_none()
    {
        var request = System.Text.Json.JsonSerializer.Deserialize<SaveReceiptRequest>(
            """{"subtotal":10,"total":10,"charges":null,"items":[]}""", System.Text.Json.JsonSerializerOptions.Web);

        Assert.NotNull(request);
        Assert.Empty(request.Charges);
    }

    [Fact]
    public void An_amount_edit_moves_the_last_tip_and_leaves_the_fees()
    {
        var bill = new Receipt
        {
            Subtotal = 40m,
            Total = 46m,
            Charges =
            [
                new ReceiptCharge { Kind = ReceiptChargeKind.Tip, Amount = 4m },
                new ReceiptCharge { Kind = ReceiptChargeKind.Fee, Basis = ReceiptChargeBasis.RunningTotal, Amount = 2m }
            ]
        };

        BillRetotal.To(bill, 50m);

        Assert.Equal([8m, 2m], bill.Charges.Select(charge => charge.Amount));
        Assert.Equal(50m, bill.Total);
    }

    [Fact]
    public void An_amount_edit_on_a_bill_with_no_tip_gives_it_one()
    {
        var bill = new Receipt
        {
            Subtotal = 40m,
            Total = 42m,
            Charges = [new ReceiptCharge { Kind = ReceiptChargeKind.Fee, Amount = 2m }]
        };

        BillRetotal.To(bill, 45m);

        var tip = Assert.Single(bill.Charges, charge => charge.Kind == ReceiptChargeKind.Tip);
        Assert.Equal(3m, tip.Amount);
        Assert.Equal(ReceiptChargeBasis.Items, tip.Basis);
        Assert.Throws<UnprocessableException>(() => BillRetotal.To(bill, 41m));
    }

    [Fact]
    public async Task A_split_typed_on_a_line_is_one_hidden_rule_whatever_order_it_was_typed_in()
    {
        var (group, _, _, other) = await TwoPeople();

        var first = await Rules.Inline(new InlineSplitRuleRequest
        {
            GroupId = group,
            Definition = new SharesSplitRuleDto { Shares = new() { [Self] = 2, [other] = 1 } }
        }, Ct);
        var again = await Rules.Inline(new InlineSplitRuleRequest
        {
            GroupId = group,
            Definition = new SharesSplitRuleDto { Shares = new() { [other] = 1, [Self] = 2 } }
        }, Ct);
        var different = await Rules.Inline(new InlineSplitRuleRequest
        {
            GroupId = group,
            Definition = new SharesSplitRuleDto { Shares = new() { [other] = 2, [Self] = 1 } }
        }, Ct);

        Assert.True(first.Inline);
        Assert.Equal(first.Id, again.Id);
        Assert.NotEqual(first.Id, different.Id);
        // The people it names, cut to fit, and a few characters that keep it unique.
        Assert.Matches(@" · [0-9a-f]{6}$", first.Name);
        Assert.InRange(first.Name.Length, 1, 64);

        var edit = await Assert.ThrowsAsync<ConflictException>(() => Rules.Update(first.Id, new UpdateSplitRuleRequest
        {
            Name = "Renamed",
            Definition = new SharesSplitRuleDto { Shares = new() { [Self] = 1, [other] = 1 } }
        }, Ct));
        Assert.Equal(ErrorCodes.SplitRuleNotEditable, edit.Code);
    }

    [Fact]
    public async Task A_line_split_by_the_bill_is_refused_as_an_inline_split()
    {
        var (group, _, _, _) = await TwoPeople();

        var refusal = await Assert.ThrowsAsync<ValidationException>(() => Rules.Inline(
            new InlineSplitRuleRequest { GroupId = group, Definition = new ItemizedSplitRuleDto() }, Ct));

        Assert.Equal(ErrorCodes.SplitRuleInvalid, refusal.Code);
    }

    [Fact]
    public async Task A_line_divides_by_the_split_typed_on_it()
    {
        var (group, _, theirs, other) = await TwoPeople();
        var shared = await Rules.Inline(new InlineSplitRuleRequest
        {
            GroupId = group,
            Definition = new SharesSplitRuleDto { Shares = new() { [Self] = 2, [other] = 1 } }
        }, Ct);

        var expense = await Divided(group, 40m, tax: 0m,
            [Item("Wine", 30m, shared.Current!.Id), Item("Dessert", 10m, theirs)], []);

        Assert.Equal(20m, expense.Splits.Single(split => split.UserId == Self).Amount);
        Assert.Equal(20m, expense.Splits.Single(split => split.UserId == other).Amount);
        var bill = await Receipts.ResponseFor(await Receipts.ForExpense(expense.Id, Ct), ct: Ct);
        Assert.True(bill.Items.Single(item => item.Name == "Wine").SplitRuleInline);
        Assert.False(bill.Items.Single(item => item.Name == "Dessert").SplitRuleInline);
    }

    private async Task<(Guid Group, Guid Mine, Guid Theirs, Guid Other)> TwoPeople()
    {
        var group = await Groups.CreateGroup(new CreateGroupRequest { Name = "Dinner" }, Ct);
        var other = await CreateNewUser();
        await JoinGroup(group.Id, other);
        var mine = await Rules.Create(new CreateSplitRuleRequest
        {
            GroupId = group.Id,
            Name = "Mine",
            Definition = new SoleSplitRuleDto(Self)
        }, Ct);
        var theirs = await Rules.Create(new CreateSplitRuleRequest
        {
            GroupId = group.Id,
            Name = "Theirs",
            Definition = new SoleSplitRuleDto(other.Id)
        }, Ct);
        return (group.Id, mine.Current!.Id, theirs.Current!.Id, other.Id);
    }

    private async Task<Expense> Divided(Guid group, decimal amount, decimal tax, ReceiptItemInput[] items,
        ReceiptChargeDto[] charges, decimal tip = 0m)
    {
        var itemized = await DbContext.Set<ItemizedSplitRuleVersion>()
            .SingleAsync(version => version.SplitRule.Group.Id == group && version.SupersededAt == null, Ct);
        return await Transactions.Create(new CreateTransactionRequest
        {
            GroupId = group,
            Name = "Dinner",
            Amount = amount,
            DateTime = DateTimeOffset.UtcNow,
            SplitRuleId = itemized.SplitRuleId,
            Receipt = new SaveReceiptRequest
            {
                Items = items,
                Subtotal = items.Sum(item => item.TotalPrice),
                Tax = tax,
                Tip = tip,
                Charges = charges,
                Total = amount
            }
        }, Ct);
    }
}
