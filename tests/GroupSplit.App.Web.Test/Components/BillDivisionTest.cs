using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// The bill as the body of a split option: one line, one rule.
/// </summary>
/// <remarks>
/// The thing to hold onto here is what saves when. A line's rule is a fact about the receipt
/// and is written as it is picked; whether the expense divides by that receipt is a fact
/// about the expense and waits for Save. So there is no Apply button on this component at
/// all, and the tests below say so.
/// </remarks>
public class BillDivisionTest : ComponentTest
{
    [Fact]
    public async Task A_draft_line_rule_is_kept_locally_until_the_expense_is_created()
    {
        ReceiptResponse? changed = null;
        var page = Render<BillDivision>(parameters => parameters
            .Add(component => component.Receipt, Bill(Line("Dinner", 20m, null, null)))
            .Add(component => component.IsDraft, true)
            .Add(component => component.GroupId, _group)
            .Add(component => component.Amount, 20m)
            .Add(component => component.ReceiptChanged, bill => changed = bill));
        page.WaitForAssertion(() => Assert.Single(page.FindComponents<MudSelect<Guid?>>()));
        await page.InvokeAsync(() => page.FindComponent<MudSelect<Guid?>>().Instance.ValueChanged.InvokeAsync(_versionId));
        Assert.NotNull(changed);
        Assert.Equal(_versionId, changed.Items[0].SplitRuleVersionId);
        Assert.Equal(0, changed.MissingRuleItemCount);
        _bills.Verify(service => service.SetRuleAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>()), Times.Never);
    }

    /// <summary>
    /// Tapping who had a line is the whole of the common case: no rule to name on another
    /// page first. Each tap is the division as it stands, so one person is that person's
    /// line and the second makes it theirs equally.
    /// </summary>
    [Fact]
    public async Task Tapping_who_had_a_line_gives_it_an_inline_split()
    {
        var ana = new UserInfo(Guid.NewGuid(), "Ana", null, "ana@example.com");
        var luis = new UserInfo(Guid.NewGuid(), "Luis", null, "luis@example.com");
        var sent = new List<SplitRuleDto>();
        _rules.Setup(r => r.InlineAsync(It.IsAny<InlineSplitRuleRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InlineSplitRuleRequest request, CancellationToken _) =>
            {
                sent.Add(request.Definition);
                return new SplitRuleDetailsResponse
                {
                    Id = Guid.NewGuid(),
                    GroupId = request.GroupId,
                    Name = "Ana, Luis · 0a1b2c",
                    VersionId = Guid.NewGuid(),
                    Definition = request.Definition
                };
            });
        ReceiptResponse? changed = null;
        var page = Render<BillDivision>(parameters => parameters
            .Add(component => component.Receipt, Bill(Line("Wine", 20m, null, null)))
            .Add(component => component.IsDraft, true)
            .Add(component => component.GroupId, _group)
            .Add(component => component.Amount, 20m)
            .Add(component => component.Members, [ana, luis])
            .Add(component => component.ReceiptChanged, bill => changed = bill));
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".gs-line-split-person").Count));

        await page.FindAll(".gs-line-split-person")[0].ClickAsync(new());
        await page.FindAll(".gs-line-split-person")[1].ClickAsync(new());

        Assert.Equal(ana.Id, Assert.IsType<SoleSplitRuleDto>(sent[0]).UserId);
        Assert.Equal([ana.Id, luis.Id], Assert.IsType<EvenSplitRuleDto>(sent[1]).Among);
        var line = Assert.Single(changed!.Items);
        Assert.True(line.SplitRuleInline);
        Assert.Equal(0, changed.MissingRuleItemCount);
        Assert.All(page.FindAll(".gs-line-split-person"), person => Assert.Equal("true", person.GetAttribute("aria-pressed")));
    }

    /// <summary>
    /// Shares wait for Apply: a half-set stepper is not a division anybody meant.
    /// </summary>
    [Fact]
    public async Task Shares_on_a_line_are_sent_when_applied()
    {
        var ana = new UserInfo(Guid.NewGuid(), "Ana", null, "ana@example.com");
        var luis = new UserInfo(Guid.NewGuid(), "Luis", null, "luis@example.com");
        SplitRuleDto? split = null;
        var page = Render<LineSplitPicker>(parameters => parameters
            .Add(component => component.ItemName, "Wine")
            .Add(component => component.Members, [ana, luis])
            .Add(component => component.Definition, new EvenSplitRuleDto([ana.Id, luis.Id]))
            .Add(component => component.OnSplit, (SplitRuleDto? value) => split = value));

        await page.FindAll("[role=radio]").Single(mode => mode.TextContent == "Shares").ClickAsync(new());
        await page.Find("[aria-label='One share more for Ana']").ClickAsync(new());
        Assert.Null(split);
        await page.FindAll("button").Single(button => button.TextContent == "Apply").ClickAsync(new());

        var shares = Assert.IsType<SharesSplitRuleDto>(split).Shares;
        Assert.Equal((2, 1), (shares[ana.Id], shares[luis.Id]));
    }

    /// <summary>One share each is an even split: no steppers for a line nobody weighted.</summary>
    [Fact]
    public void Equal_shares_on_a_line_read_as_an_even_split()
    {
        var ana = new UserInfo(Guid.NewGuid(), "Ana", null, "ana@example.com");
        var luis = new UserInfo(Guid.NewGuid(), "Luis", null, "luis@example.com");
        var page = Render<LineSplitPicker>(parameters => parameters
            .Add(component => component.ItemName, "Bread")
            .Add(component => component.Members, [ana, luis])
            .Add(component => component.Definition, new SharesSplitRuleDto { Shares = new() { [ana.Id] = 1, [luis.Id] = 1 } }));

        Assert.Equal("true", page.FindAll("[role=radio]").Single(mode => mode.TextContent == "Equally").GetAttribute("aria-checked"));
        Assert.Empty(page.FindAll(".gs-line-split-weights"));
    }

    /// <summary>
    /// Saving another line hands every line its division again, as new objects that say the
    /// same thing. Shares being set here, not yet applied, are not thrown away for that.
    /// </summary>
    [Fact]
    public async Task Another_lines_save_keeps_shares_not_yet_applied()
    {
        var ana = new UserInfo(Guid.NewGuid(), "Ana", null, "ana@example.com");
        var luis = new UserInfo(Guid.NewGuid(), "Luis", null, "luis@example.com");
        var page = Render<LineSplitPicker>(parameters => parameters
            .Add(component => component.ItemName, "Wine")
            .Add(component => component.Members, [ana, luis])
            .Add(component => component.Definition, new EvenSplitRuleDto([ana.Id, luis.Id])));

        await page.FindAll("[role=radio]").Single(mode => mode.TextContent == "Shares").ClickAsync(new());
        await page.Find("[aria-label='One share more for Ana']").ClickAsync(new());
        page.Render(parameters => parameters.Add(component => component.Definition, new EvenSplitRuleDto([luis.Id, ana.Id])));

        Assert.Contains(page.FindAll(".gs-line-split-weight"), weight => weight.TextContent == "×2");
        Assert.Contains(page.FindAll("button"), button => button.TextContent == "Apply");
    }

    /// <summary>
    /// A tap that was not saved -- the request failed, or another save was still going --
    /// leaves the line as it was, not showing people it never got.
    /// </summary>
    [Fact]
    public async Task A_tap_that_was_not_saved_shows_the_line_as_it_is()
    {
        var ana = new UserInfo(Guid.NewGuid(), "Ana", null, "ana@example.com");
        var luis = new UserInfo(Guid.NewGuid(), "Luis", null, "luis@example.com");
        var page = Render<LineSplitPicker>(parameters => parameters
            .Add(component => component.ItemName, "Wine")
            .Add(component => component.Members, [ana, luis])
            .Add(component => component.Definition, new SoleSplitRuleDto(ana.Id))
            .Add(component => component.OnSplit, (SplitRuleDto? _) => { }));

        await page.FindAll(".gs-line-split-person")[1].ClickAsync(new());

        var people = page.FindAll(".gs-line-split-person");
        Assert.Equal(("true", "false"), (people[0].GetAttribute("aria-pressed"), people[1].GetAttribute("aria-pressed")));
    }

    private readonly Mock<ISplitRuleCommands> _rules = new();
    private readonly Mock<IReceiptCommands> _bills = new();
    private readonly Guid _group = Guid.NewGuid();
    private readonly Guid _expense = Guid.NewGuid();
    private readonly Guid _ruleId = Guid.NewGuid();
    private readonly Guid _versionId = Guid.NewGuid();

    public BillDivisionTest()
    {
        Services.AddSingleton(_rules.Object);
        Services.AddSingleton(_bills.Object);

        _rules.Setup(r => r.ForGroupAsync(_group, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SplitRuleResponse(_ruleId, _group, "Everyone evenly")]);

        _rules.Setup(r => r.GetAsync(_ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitRuleDetailsResponse
            {
                Id = _ruleId,
                GroupId = _group,
                Name = "Everyone evenly",
                VersionId = _versionId,
                Definition = new EvenSplitRuleDto()
            });
    }

    private static ReceiptItemResponse Line(string name, decimal price, Guid? version, string? rule) =>
        new(Guid.NewGuid(), name, price, 1, price, 0, version, rule, rule is null ? null : new EvenSplitRuleDto());

    private ReceiptResponse Bill(params ReceiptItemResponse[] items) =>
        new(Guid.NewGuid(), _expense, items.Sum(i => i.TotalPrice), 0, 0, items.Sum(i => i.TotalPrice),
            items.Count(i => i.SplitRuleVersionId is null), false, true, items)
        {
            CanEdit = true
        };

    private IRenderedComponent<BillDivision> Open(ReceiptResponse bill, decimal? amount = null) =>
        Render<BillDivision>(p => p
            .Add(c => c.Receipt, bill)
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.GroupId, _group)
            .Add(c => c.Amount, amount ?? bill.Total));

    /// <summary>
    /// What is left to do, before the lines rather than under them: the count going down is
    /// the whole of the progress there is here.
    /// </summary>
    [Fact]
    public void It_counts_the_lines_still_to_answer_for()
    {
        var page = Open(Bill(
            Line("Bacalhau", 22, null, null),
            Line("Vinho verde", 18, Guid.NewGuid(), "Everyone evenly")));

        page.WaitForAssertion(() => Assert.Contains("1 of 2 items need a split rule", page.Markup));
        Assert.Contains("before this expense can be divided", page.Markup);
    }

    /// <summary>
    /// Nothing here applies anything. The division reaches the expense through Save, so a
    /// button that moved money on this component would be a second commit on one screen --
    /// which is the whole reason the bill stopped being a dialog of its own.
    /// </summary>
    [Fact]
    public void It_offers_no_way_to_apply_anything()
    {
        var page = Open(Bill(Line("Bacalhau", 22, null, null)));

        page.WaitForAssertion(() => Assert.Contains("Bacalhau", page.Markup));
        Assert.DoesNotContain("Apply", page.Markup);
        Assert.DoesNotContain("Preview", page.Markup);
        Assert.Contains("Save the expense to divide it this way", page.Markup);
    }

    /// <summary>
    /// A wrong price is fixed from the bill being divided, and a line split differently is
    /// tapped on the line: there is no button here for making a group rule.
    /// </summary>
    [Fact]
    public void The_bill_can_be_edited_from_here_and_offers_no_new_group_rule()
    {
        var bill = Bill(Line("Bacalhau", 22, null, null));
        ReceiptResponse? edited = null;
        var page = Render<BillDivision>(p => p
            .Add(c => c.Receipt, bill)
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.GroupId, _group)
            .Add(c => c.Amount, bill.Total)
            .Add(c => c.EditRequested, value => edited = value));

        page.WaitForAssertion(() => Assert.Contains("Bacalhau", page.Markup));
        Assert.DoesNotContain("New split rule", page.Markup);
        page.FindAll("button").Single(button => button.TextContent.Trim() == "Edit receipt").Click();

        Assert.Same(bill, edited);
    }

    /// <summary>A draft has no saved bill to edit yet: it is checked before the expense exists.</summary>
    [Fact]
    public void A_draft_bill_offers_no_edit()
    {
        var page = Render<BillDivision>(p => p
            .Add(c => c.Receipt, Bill(Line("Bacalhau", 22, null, null)))
            .Add(c => c.IsDraft, true)
            .Add(c => c.GroupId, _group)
            .Add(c => c.Amount, 22m)
            .Add(c => c.EditRequested, _ => { }));

        page.WaitForAssertion(() => Assert.Contains("Bacalhau", page.Markup));
        Assert.DoesNotContain("Edit receipt", page.Markup);
    }

    /// <summary>
    /// The division refuses outright when the paper and the expense disagree -- see
    /// ItemizedSplitRuleHandler, which raises ReceiptDoesNotAddUp. Said here rather than met
    /// at the Save button.
    /// </summary>
    [Fact]
    public void A_bill_that_does_not_match_the_expense_says_so_before_saving()
    {
        var page = Open(Bill(Line("Bacalhau", 22, Guid.NewGuid(), "Everyone evenly")), amount: 30m);

        page.WaitForAssertion(() => Assert.Contains("The difference is", page.Markup));
        Assert.Contains("$8.00", page.Markup);
    }

    /// <summary>
    /// An edit to the amount of an expense whose bill came to the saved amount is one the
    /// save carries out, the difference on the tip -- so the screen says that, and not that
    /// the two have to match.
    /// </summary>
    [Fact]
    public void An_edited_amount_says_the_bill_follows_it_on_the_tip()
    {
        var page = Render<BillDivision>(p => p
            .Add(c => c.Receipt, Bill(Line("Bacalhau", 22, Guid.NewGuid(), "Everyone evenly")))
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.GroupId, _group)
            .Add(c => c.Amount, 25m)
            .Add(c => c.SavedAmount, 22m));

        page.WaitForAssertion(() => Assert.Contains("Saving changes the bill's tip from", page.Markup));
        Assert.Contains("$3.00", page.Markup);
        Assert.Contains("$25.00", page.Markup);
        Assert.DoesNotContain("They have to match", page.Markup);
    }

    /// <summary>
    /// Lowering it by more than the tip is refused by the save, and said before it.
    /// </summary>
    [Fact]
    public void A_lowered_amount_beyond_the_tip_says_to_edit_the_items()
    {
        var page = Render<BillDivision>(p => p
            .Add(c => c.Receipt, Bill(Line("Bacalhau", 22, Guid.NewGuid(), "Everyone evenly")))
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.GroupId, _group)
            .Add(c => c.Amount, 20m)
            .Add(c => c.SavedAmount, 22m));

        page.WaitForAssertion(() => Assert.Contains("Edit the receipt's items instead.", page.Markup));
        Assert.DoesNotContain("Saving changes the bill's tip", page.Markup);
    }

    [Fact]
    public void A_bill_that_matches_the_expense_says_nothing_about_it()
    {
        var page = Open(Bill(Line("Bacalhau", 22, Guid.NewGuid(), "Everyone evenly")));

        page.WaitForAssertion(() => Assert.Contains("Every line has a rule", page.Markup));
        Assert.DoesNotContain("The difference is", page.Markup);
        Assert.DoesNotContain("the bill is over by", page.Markup);
    }

    /// <summary>
    /// Pointing a line at a rule is written as it is picked, and the answer is the whole bill
    /// back -- so the count above the lines follows without a second read.
    /// </summary>
    [Fact]
    public async Task Choosing_a_rule_for_a_line_writes_it_and_raises_the_new_bill()
    {
        var before = Bill(Line("Bacalhau", 22, null, null));
        var after = Bill(Line("Bacalhau", 22, _versionId, "Everyone evenly"));

        _bills.Setup(b => b.SetRuleAsync(_expense, It.IsAny<Guid>(), _versionId)).ReturnsAsync(after);

        ReceiptResponse? raised = null;

        var page = Render<BillDivision>(p => p
            .Add(c => c.Receipt, before)
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.GroupId, _group)
            .Add(c => c.Amount, before.Total)
            .Add(c => c.ReceiptChanged, bill => raised = bill));

        // The line's control appearing is what says the rules finished loading. The option
        // text itself lives in a popover that is not open, so it is not in the markup.
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindComponents<MudSelect<Guid?>>()));

        // Through the binding the markup actually declares, rather than by reaching into the
        // component: this is the callback the line's select fires when somebody picks.
        var select = page.FindComponent<MudSelect<Guid?>>();
        await page.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(_versionId));

        page.WaitForAssertion(() => Assert.NotNull(raised));
        _bills.Verify(b => b.SetRuleAsync(_expense, before.Items[0].Id, _versionId), Times.Once);
    }

    /// <summary>
    /// The bill's own rule is never an option on one of its lines: a line dividing by "divide
    /// it by the bill" is the expense pointing at itself.
    /// </summary>
    [Fact]
    public void The_bill_rule_is_not_offered_as_a_rule_for_a_line()
    {
        var billRule = Guid.NewGuid();
        var billVersion = Guid.NewGuid();

        _rules.Setup(r => r.ForGroupAsync(_group, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SplitRuleResponse(_ruleId, _group, "Everyone evenly"),
                new SplitRuleResponse(billRule, _group, "Divide by the bill", DividesByBill: true)
            ]);

        _rules.Setup(r => r.GetAsync(billRule, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitRuleDetailsResponse
            {
                Id = billRule,
                GroupId = _group,
                Name = "Divide by the bill",
                VersionId = billVersion,
                Definition = new ItemizedSplitRuleDto()
            });

        var page = Open(Bill(Line("Bacalhau", 22, null, null)));

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindComponents<MudSelectItem<Guid?>>()));

        // By the version each option carries, not by its label: the labels live inside a
        // popover that is closed, so an option that is offered still renders no text.
        var offered = page.FindComponents<MudSelectItem<Guid?>>()
            .Select(item => item.Instance.Value)
            .ToList();

        Assert.Contains(_versionId, offered);
        Assert.DoesNotContain(billVersion, offered);
    }

    /// <summary>
    /// A receipt line is another expense split picker. It must not resurrect the built-in
    /// rule belonging to somebody who has left merely because the rule is still historical.
    /// </summary>
    [Fact]
    public void A_departed_members_built_in_rule_is_not_offered_for_a_line()
    {
        var departed = Guid.NewGuid();
        var departedRule = Guid.NewGuid();
        var departedVersion = Guid.NewGuid();

        _rules
            .Setup(r => r.ForGroupAsync(_group, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SplitRuleResponse(_ruleId, _group, "Everyone evenly"),
                new SplitRuleResponse(departedRule, _group, "All for departed", BuiltIn: true,
                    AllForUserId: departed)
            ]);

        _rules
            .Setup(r => r.GetAsync(departedRule, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitRuleDetailsResponse
            {
                Id = departedRule,
                GroupId = _group,
                Name = "All for departed",
                VersionId = departedVersion,
                Definition = new SoleSplitRuleDto(departed)
            });

        var page = Open(Bill(Line("Bacalhau", 22, null, null)));

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindComponents<MudSelectItem<Guid?>>()));

        var offered = page.FindComponents<MudSelectItem<Guid?>>()
            .Select(item => item.Instance.Value)
            .ToList();

        Assert.Contains(_versionId, offered);
        Assert.DoesNotContain(departedVersion, offered);
    }

    /// <summary>A rule for "Groceries" beside the group's Even, both offered for a line.</summary>
    private (Guid Rule, Guid Version) AGroceriesRule()
    {
        var rule = Guid.NewGuid();
        var version = Guid.NewGuid();

        _rules.Setup(r => r.ForGroupAsync(_group, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SplitRuleResponse(_ruleId, _group, "Everyone evenly"),
                new SplitRuleResponse(rule, _group, "Groceries split")
            ]);

        _rules.Setup(r => r.GetAsync(rule, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitRuleDetailsResponse
            {
                Id = rule,
                GroupId = _group,
                Name = "Groceries split",
                VersionId = version,
                Definition = new EvenSplitRuleDto()
            });

        return (rule, version);
    }

    private IRenderedComponent<BillDivision> OpenUnder(ReceiptResponse bill, Guid? categoryRule) =>
        Render<BillDivision>(p => p
            .Add(c => c.Receipt, bill)
            .Add(c => c.TransactionId, _expense)
            .Add(c => c.GroupId, _group)
            .Add(c => c.Amount, bill.Total)
            .Add(c => c.CategoryRuleId, categoryRule)
            .Add(c => c.CategoryName, "Groceries"));

    /// <summary>
    /// The API starts a line nobody gave a rule on the category's, so a bill arrives with
    /// nothing wanting. A line on that rule says where it came from, and the exceptions --
    /// the steak somebody pointed elsewhere -- are the lines without the hint.
    /// </summary>
    [Fact]
    public void A_line_on_the_categorys_rule_says_so_and_an_exception_does_not()
    {
        var (groceries, groceriesVersion) = AGroceriesRule();
        var page = OpenUnder(Bill(
            Line("Bananas", 3, groceriesVersion, "Groceries split"),
            Line("Milk", 2, groceriesVersion, "Groceries split"),
            Line("Steak", 15, _versionId, "Everyone evenly")), groceries);

        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".gs-divide-line-note").Count));
        Assert.All(page.FindAll(".gs-divide-line-note"), note => Assert.Equal("from Groceries", note.TextContent));
        Assert.Contains("Every line has a rule", page.Markup);
        _bills.Verify(b => b.SetRuleAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>()), Times.Never);
    }

    /// <summary>
    /// Pointing a line somewhere else writes that one line, and the hint goes with it.
    /// </summary>
    [Fact]
    public async Task Pointing_a_line_elsewhere_takes_its_hint_away()
    {
        var (groceries, groceriesVersion) = AGroceriesRule();
        var before = Bill(
            Line("Bananas", 3, groceriesVersion, "Groceries split"),
            Line("Wine", 12, groceriesVersion, "Groceries split"));
        var after = before with
        {
            Items = [before.Items[0], before.Items[1] with { SplitRuleVersionId = _versionId, SplitRuleName = "Everyone evenly" }]
        };
        _bills.Setup(b => b.SetRuleAsync(_expense, before.Items[1].Id, _versionId)).ReturnsAsync(after);

        var page = OpenUnder(before, groceries);
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".gs-divide-line-note").Count));

        var wine = page.FindComponents<MudSelect<Guid?>>()[1];
        await page.InvokeAsync(() => wine.Instance.ValueChanged.InvokeAsync(_versionId));

        page.WaitForAssertion(() => Assert.Single(page.FindAll(".gs-divide-line-note")));
        _bills.Verify(b => b.SetRuleAsync(_expense, before.Items[0].Id, It.IsAny<Guid?>()), Times.Never);
    }

    /// <summary>
    /// With no category there is nothing to say a line came from, and a line with no rule
    /// is left for a person: this component writes nothing on its own.
    /// </summary>
    [Fact]
    public void Under_no_category_no_line_is_hinted_and_nothing_is_written()
    {
        var page = OpenUnder(Bill(Line("Bacalhau", 22, _versionId, "Everyone evenly"), Line("Vinho", 8, null, null)), null);

        page.WaitForAssertion(() => Assert.Contains("1 of 2 items need a split rule", page.Markup));
        Assert.Empty(page.FindAll(".gs-divide-line-note"));
        _bills.Verify(b => b.SetRuleAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>()), Times.Never);
    }
}
