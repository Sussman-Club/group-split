using AngleSharp.Dom;
using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.App.Shared.Services.Users;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// A group's repeating expenses in its settings (#546), the only place one is added: what
/// comes round next, why one is held back, the ones found in the bank, and adding, pausing,
/// changing and stopping one.
/// </summary>
public class GroupRecurringExpensesTest : ComponentTest
{
    private static readonly Guid Flat = Guid.NewGuid();
    private static readonly Guid Rent = Guid.NewGuid();
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly Mock<IRecurring_expensesClient> _recurring = new();
    private readonly Mock<ITransactionCommands> _transactions = new();

    public GroupRecurringExpensesTest()
    {
        Services.AddSingleton(_recurring.Object);
        var groups = new Mock<IGroupsClient>();
        groups.Setup(client => client.GetGroupMembersAsync(Flat, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(groups.Object);
        var categories = new Mock<ICategoriesClient>();
        categories.Setup(client => client.GetCategoriesAsync(Flat, It.IsAny<bool?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(categories.Object);
        Services.AddSingleton(_transactions.Object);
        Services.AddScoped<IRecurringExpenseCommands, RecurringExpenseCommands>();
    }

    [Fact]
    public async Task Each_says_how_much_how_often_who_pays_and_when_next()
    {
        Listing(ARent());

        var (section, _) = await RenderAsync();

        var row = section.Find("[data-testid=recurring-expense]").TextContent;
        Assert.Contains("Rent", row, StringComparison.Ordinal);
        Assert.Contains("$900.00", row, StringComparison.Ordinal);
        Assert.Contains("Every month", row, StringComparison.Ordinal);
        Assert.Contains("Paid by Ana", row, StringComparison.Ordinal);
        Assert.Contains("Next on 1 Dec 2026", row, StringComparison.Ordinal);
        Assert.Empty(section.FindAll("[data-testid=recurring-problem]"));
    }

    [Fact]
    public async Task One_held_back_says_why()
    {
        Listing(ARent() with { Problem = "The paying user is neither a member of the group nor invited to it." });

        var (section, _) = await RenderAsync();

        Assert.Contains("The one on 1 Dec 2026 could not be added: The paying user is neither",
            section.Find("[data-testid=recurring-problem]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pausing_marks_it_paused()
    {
        Listing(ARent());
        _recurring.Setup(client => client.PauseRecurringExpenseAsync(Rent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ARent() with { Paused = true });

        var (section, _) = await RenderAsync();
        await Action(section, "Pause Rent").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() =>
            Assert.Contains("Paused", section.Find("[data-testid=recurring-expense]").TextContent, StringComparison.Ordinal));
        Assert.NotNull(Action(section, "Resume Rent"));
    }

    [Fact]
    public async Task Stopping_after_confirming_takes_it_off_the_list()
    {
        Listing(ARent());

        var (section, dialogs) = await RenderAsync();
        await Action(section, "Stop Rent").ClickAsync(new MouseEventArgs());
        await dialogs.FindAll("button").Last(button => button.TextContent.Trim() == "Stop").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() => Assert.Empty(section.FindAll("[data-testid=recurring-expense]")));
        _recurring.Verify(client => client.StopRecurringExpenseAsync(Rent, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task One_matched_with_the_bank_says_so()
    {
        Listing(ARent() with
        {
            LastOccurrence = new RecurringOccurrenceResponse(Guid.NewGuid(), new DateOnly(2026, 11, 3), 900, OccurrenceBankCheck.Confirmed)
        });

        var (section, _) = await RenderAsync();

        Assert.Contains("Matched with the bank", section.Find("[data-testid=recurring-matched]").TextContent, StringComparison.Ordinal);
        Assert.Empty(section.FindAll("[data-testid=recurring-not-seen]"));
    }

    [Fact]
    public async Task One_paused_for_no_charge_says_why()
    {
        Listing(ARent() with { Paused = true, PausedForNoCharge = true });

        var (section, _) = await RenderAsync();

        Assert.Contains("Paused: no charge seen for two months",
            section.Find("[data-testid=recurring-paused-no-charge]").TextContent, StringComparison.Ordinal);
        Assert.NotNull(Action(section, "Resume Rent"));
    }

    [Fact]
    public async Task A_price_change_shows_both_prices()
    {
        Listing(ARent() with { PreviousAmount = 850 });

        var (section, _) = await RenderAsync();

        Assert.Contains("Price changed from $850.00 to $900.00",
            section.Find("[data-testid=recurring-price-changed]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_not_seen_in_the_bank_can_be_kept()
    {
        var missing = new RecurringOccurrenceResponse(Guid.NewGuid(), new DateOnly(2026, 11, 1), 900, OccurrenceBankCheck.NotSeen);
        Listing(ARent() with { NotSeen = missing });
        _recurring.Setup(client => client.KeepRecurringOccurrenceAsync(missing.ExpenseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ARent());

        var (section, _) = await RenderAsync();
        var alert = section.Find("[data-testid=recurring-not-seen]");
        Assert.Contains("No charge in Ana's bank matched the one on 1 Nov 2026 ($900.00).", alert.TextContent, StringComparison.Ordinal);

        await Button(section, "Keep it").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() => Assert.Empty(section.FindAll("[data-testid=recurring-not-seen]")));
    }

    [Fact]
    public async Task The_payer_reads_not_seen_about_their_own_bank()
    {
        Services.AddSingleton(Mock.Of<IUserLogin>(login => login.User == new UserInfo(Ana, "Ana", null, null)));
        var missing = new RecurringOccurrenceResponse(Guid.NewGuid(), new DateOnly(2026, 11, 1), 900, OccurrenceBankCheck.NotSeen);
        Listing(ARent() with { NotSeen = missing });

        var (section, _) = await RenderAsync();

        Assert.Contains("No charge in your bank matched the one on 1 Nov 2026 ($900.00).",
            section.Find("[data-testid=recurring-not-seen]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_not_seen_in_the_bank_can_have_its_expense_deleted_after_confirming()
    {
        var missing = new RecurringOccurrenceResponse(Guid.NewGuid(), new DateOnly(2026, 11, 1), 900, OccurrenceBankCheck.NotSeen);
        _recurring.SetupSequence(client => client.GetRecurringExpensesAsync(Flat, It.IsAny<CancellationToken>()))
            .ReturnsAsync([ARent() with { NotSeen = missing }])
            .ReturnsAsync([ARent()]);
        _transactions.Setup(commands => commands.DeleteAsync(missing.ExpenseId, "Rent", "expense", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var (section, dialogs) = await RenderAsync();
        await Button(section, "Delete the expense").ClickAsync(new MouseEventArgs());
        await dialogs.FindAll("button").Last(button => button.TextContent.Trim() == "Delete").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() => Assert.Empty(section.FindAll("[data-testid=recurring-not-seen]")));
        _transactions.Verify(commands => commands.DeleteAsync(missing.ExpenseId, "Rent", "expense", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task One_not_seen_in_the_bank_can_be_paused_from_the_notice()
    {
        var missing = new RecurringOccurrenceResponse(Guid.NewGuid(), new DateOnly(2026, 11, 1), 900, OccurrenceBankCheck.NotSeen);
        Listing(ARent() with { NotSeen = missing });
        _recurring.Setup(client => client.PauseRecurringExpenseAsync(Rent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ARent() with { Paused = true, NotSeen = missing });

        var (section, _) = await RenderAsync();
        await Button(section, "Pause it").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() => Assert.NotNull(Action(section, "Resume Rent")));
    }

    [Fact]
    public async Task One_found_in_the_bank_says_it_is_filed_when_the_bank_charges_it()
    {
        Listing(ARent() with { FromBank = true });

        var (section, _) = await RenderAsync();

        Assert.Contains("Found in the bank", section.Find("[data-testid=recurring-from-bank]").TextContent, StringComparison.Ordinal);
        Assert.Equal("Filed when the bank charges it, next around 1 Dec 2026",
            section.Find("[data-testid=recurring-next]").TextContent.Trim());
    }

    [Fact]
    public async Task One_found_in_the_bank_whose_charge_did_not_come_says_so_and_can_be_paused()
    {
        Listing(ARent() with { FromBank = true, MissedOn = new DateOnly(2026, 11, 1) });
        _recurring.Setup(client => client.PauseRecurringExpenseAsync(Rent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ARent() with { FromBank = true, Paused = true, MissedOn = new DateOnly(2026, 11, 1) });

        var (section, _) = await RenderAsync();

        Assert.Contains("No charge came from Ana's bank around 1 Nov 2026.",
            section.Find("[data-testid=recurring-missed]").TextContent, StringComparison.Ordinal);
        await Button(section, "Pause it").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() => Assert.NotNull(Action(section, "Resume Rent")));
    }

    [Fact]
    public async Task One_set_up_by_hand_is_not_marked_as_found_in_the_bank()
    {
        Listing(ARent());

        var (section, _) = await RenderAsync();

        Assert.Empty(section.FindAll("[data-testid=recurring-from-bank]"));
    }

    [Fact]
    public async Task Adding_one_sets_it_up_in_the_group_and_lists_it()
    {
        _recurring.SetupSequence(client => client.GetRecurringExpensesAsync(Flat, It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([ARent()]);
        _recurring.Setup(client => client.CreateRecurringExpenseAsync(It.IsAny<RecurringExpenseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ARent());

        var (section, dialogs) = await RenderAsync();
        await Button(section, "New repeating expense").ClickAsync(new MouseEventArgs());
        var inputs = dialogs.FindAll("input");
        await inputs[0].InputAsync(new ChangeEventArgs { Value = "Rent" });
        await dialogs.FindAll("input")[1].ChangeAsync(new ChangeEventArgs { Value = "900" });
        await dialogs.FindAll("button").Last(button => button.TextContent.Trim() == "Add").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() => Assert.Single(section.FindAll("[data-testid=recurring-expense]")));
        _recurring.Verify(client => client.CreateRecurringExpenseAsync(It.Is<RecurringExpenseRequest>(request =>
                request.GroupId == Flat && request.Name == "Rent" && request.Amount == 900 &&
                request.Frequency == RepeatFrequency.Monthly && request.StartsOn != default),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private static IElement Button(IRenderedComponent<GroupRecurringExpenses> section, string text) =>
        section.FindAll("button").First(button => button.TextContent.Trim() == text);

    private static RecurringExpenseResponse ARent() => new(
        Rent,
        Flat,
        new RecurringExpenseRequest
        {
            GroupId = Flat,
            PaidByUserId = Ana,
            Name = "Rent",
            Amount = 900,
            Frequency = RepeatFrequency.Monthly,
            StartsOn = new DateOnly(2026, 9, 1)
        },
        "Ana",
        Ana,
        new DateOnly(2026, 12, 1),
        false,
        null);

    private void Listing(params RecurringExpenseResponse[] items) =>
        _recurring.Setup(client => client.GetRecurringExpensesAsync(Flat, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);

    private static IElement Action(IRenderedComponent<GroupRecurringExpenses> section, string label) =>
        section.FindAll("button").First(button => button.GetAttribute("aria-label") == label);

    private async Task<(IRenderedComponent<GroupRecurringExpenses> Section, IRenderedComponent<MudDialogProvider> Dialogs)>
        RenderAsync()
    {
        var provider = Render<MudDialogProvider>();
        var section = Render<GroupRecurringExpenses>(parameters => parameters
            .Add(component => component.Group, new GroupResponse(Flat, "The flat", 2)));
        await section.InvokeAsync(() => Task.CompletedTask);
        return (section, provider);
    }
}
