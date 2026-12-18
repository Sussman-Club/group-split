using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.App.Shared.Services.Users;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// Filing an imported bank row as an expense: the two failures it shared with the expense
/// dialogs (#323).
/// </summary>
/// <remarks>
/// It divides the same way they do, with the same split control, so it had the same two
/// holes: hand-typed shares that did not add up closed the dialog into the API's refusal,
/// and a group picked while the last one's people were on their way was offered the last
/// one's people.
/// </remarks>
public class FileBankTransactionDialogTest : ComponentTest
{
    private static readonly GroupResponse Flat = new(Guid.NewGuid(), "Flat", 2);
    private static readonly GroupResponse Trip = new(Guid.NewGuid(), "Trip", 2);

    private static readonly UserInfo Ana = new(Guid.NewGuid(), "Ana", "Benitez", "ana@example.com");
    private static readonly UserInfo Daniel = new(Guid.NewGuid(), "Daniel", "Jones", "daniel@example.com");
    private static readonly UserInfo Flatmate = new(Guid.NewGuid(), "Flat", "Mate", null);

    private readonly Mock<IGroupsClient> _groups = new();
    private readonly Mock<ICategoriesClient> _categories = new();
    private readonly Mock<ITransactionCommands> _commands = new();
    private readonly Mock<IInboxClient> _inbox = new();

    private static readonly Guid Rent = Guid.NewGuid();
    private static readonly Guid Fuel = Guid.NewGuid();

    private static readonly BankTransactionResponse Row = new(
        Guid.NewGuid(), new DateOnly(2026, 10, 1), 100m, "USD", "LIDL 1234", "Lidl", null, null, null,
        null, null, null, null, Pending: false, InboxStatus.New, TransactionId: null, RemovedAt: null,
        "Everyday", "Test Bank");

    public FileBankTransactionDialogTest()
    {
        _groups
            .Setup(g => g.GetGroupsAsync(null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Flat, Trip]);
        _groups
            .Setup(g => g.GetGroupMembersAsync(Trip.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Ana, Daniel]);
        _groups
            .Setup(g => g.GetGroupMembersAsync(Flat.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Flatmate]);

        _categories
            .Setup(c => c.GetCategoriesAsync(Flat.Id, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CategoryResponse(Rent, Flat.Id, "Rent", null, null)]);
        _categories
            .Setup(c => c.GetCategoriesAsync(Trip.Id, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CategoryResponse(Fuel, Trip.Id, "Fuel", null, null)]);

        Services.AddSingleton(_groups.Object);
        Services.AddSingleton(_categories.Object);
        Services.AddSingleton(_inbox.Object);
        Services.AddSingleton(Mock.Of<ISplitRuleCommands>());
        Services.AddScoped(_ => _commands.Object);
    }

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference Reference)> OpenAsync(
        BankTransactionResponse? row = null)
    {
        var provider = Render<MudDialogProvider>();

        IDialogReference? reference = null;

        await provider.InvokeAsync(async () =>
            reference = await Services.GetRequiredService<IDialogService>()
                .ShowAsync<FileBankTransactionDialog>("File it", new DialogParameters<FileBankTransactionDialog>
                {
                    { dialog => dialog.Row, row ?? Row }
                }));

        return (provider, reference!);
    }

    [Fact]
    public async Task Bank_payment_waits_for_group_choices_before_showing_the_form()
    {
        var groups = new TaskCompletionSource<ICollection<GroupResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _groups.Setup(g => g.GetGroupsAsync(null, null, null, It.IsAny<CancellationToken>())).Returns(groups.Task);
        var (provider, _) = await OpenAsync();
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("[aria-busy=true][role=status]")));
        Assert.Empty(provider.FindComponents<ExpenseDecisions>());
        Assert.True(provider.FindAll("button").Single(b => b.TextContent.Trim() == "Add expense").HasAttribute("disabled"));
        groups.SetResult([Flat, Trip]);
        provider.WaitForAssertion(() => Assert.Single(provider.FindComponents<ExpenseDecisions>()));
        Assert.DoesNotContain("Loading…", provider.Markup);
    }

    [Fact]
    public async Task A_single_possible_match_is_selected_even_without_a_model_suggestion()
    {
        var candidate = new ExpenseMatchResponse(Guid.NewGuid(), "Painkillers", 100m, "USD", DateTimeOffset.UtcNow,
            null, null, "Ana", 0m, 0, MatchConfidence.Confident);
        var (provider, reference) = await OpenAsync(Row with { PossibleDuplicates = [candidate] });
        Assert.Equal("true", provider.Find("button[role=radio]").GetAttribute("aria-checked"));
        var attach = provider.FindAll("button").Single(button => button.TextContent.Trim() == "Attach to this expense");
        Assert.False(attach.HasAttribute("disabled"));
        await attach.ClickAsync(new MouseEventArgs());
        Assert.Equal(candidate.TransactionId, (await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>())!.AttachTo);
    }

    [Fact]
    public async Task Suggested_expense_is_preselected_before_attaching()
    {
        var candidate = new ExpenseMatchResponse(Guid.NewGuid(), "Groceries", 100m, "USD", DateTimeOffset.UtcNow,
            Trip.Id, Trip.Name, "Ana", 0m, 0, MatchConfidence.Confident)
        {
            IsSuggested = true
        };
        var (provider, reference) = await OpenAsync(Row with
        {
            PossibleDuplicates = [candidate]
        });
        Assert.Contains("Suggested match", provider.Markup);
        Assert.Contains("Create a new expense", provider.Markup);
        var attach = provider.FindAll("button").Single(button => button.TextContent.Trim() == "Attach to this expense");
        Assert.Equal("true", provider.Find("button[role=radio]").GetAttribute("aria-checked"));
        Assert.False(attach.HasAttribute("disabled"));
        await attach.ClickAsync(new MouseEventArgs());
        Assert.Equal(candidate.TransactionId, (await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>())!.AttachTo);
    }

    [Fact]
    public async Task Bank_tips_can_be_skipped_and_save_the_preference()
    {
        var login = new Mock<IUserLogin>();
        login.SetupGet(x => x.User).Returns(Ana);
        login.Setup(x => x.RefreshLoginAsync()).Returns(Task.CompletedTask);
        Services.AddSingleton(login.Object);
        var users = new Mock<IUsersClient>();
        users.Setup(x => x.DismissOnboardingAsync("bank", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Services.AddSingleton(users.Object);
        var (provider, _) = await OpenAsync();
        Assert.Contains("Check for an existing expense", provider.Markup);
        await provider.FindAll("button").Single(x => x.TextContent.Trim() == "Skip tips").ClickAsync(new MouseEventArgs());
        Assert.Empty(provider.FindAll(".gs-guide-tip"));
        users.Verify(x => x.DismissOnboardingAsync("bank", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Incoming_money_previews_and_files_negative_shares()
    {
        var (provider, reference) = await OpenAsync(Row with
        {
            Amount = -25.01m
        });
        var decisions = provider.FindComponent<ExpenseDecisions>();
        await provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(Trip.Id));
        var editor = provider.FindComponent<SplitEditor>();
        Assert.Equal(-25.01m, editor.Instance.Amount);
        _commands.Verify(commands => commands.PreviewAsync(
            It.Is<CreateTransactionRequest>(request => request.Amount == -25.01m && request.GroupId == Trip.Id),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        await provider.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync(
        [
            new SplitInput { UserId = Ana.Id, Amount = -12.51m },
            new SplitInput { UserId = Daniel.Id, Amount = -12.50m }
        ]));
        Assert.Contains("Money received", provider.Markup, StringComparison.Ordinal);
        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add credit")
            .ClickAsync(new MouseEventArgs());
        var answer = await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>();
        Assert.NotNull(answer?.Request);
        Assert.Equal(Trip.Id, answer!.Request!.GroupId);
        Assert.Equal(-25.01m, answer.Request.Splits!.Sum(split => split.Amount));
    }

    [Fact]
    public async Task Shares_that_do_not_add_up_are_refused_without_closing()
    {
        var (provider, reference) = await OpenAsync();
        var decisions = provider.FindComponent<ExpenseDecisions>();

        await provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(Trip.Id));

        var editor = provider.FindComponent<SplitEditor>();
        await provider.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync(
        [
            new SplitInput { UserId = Ana.Id, Amount = 70m },
            new SplitInput { UserId = Daniel.Id, Amount = 20m }
        ]));

        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add expense")
            .ClickAsync(new MouseEventArgs());

        Assert.False(reference.Result.IsCompleted);

        var remaining = provider.Find(".gs-split-remaining");
        Assert.Contains("Not saved", remaining.TextContent, StringComparison.Ordinal);
        Assert.Contains("$10.00 still to assign.", remaining.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shares_that_add_up_are_filed()
    {
        var (provider, reference) = await OpenAsync();
        var decisions = provider.FindComponent<ExpenseDecisions>();

        await provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(Trip.Id));

        var editor = provider.FindComponent<SplitEditor>();
        await provider.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync(
        [
            new SplitInput { UserId = Ana.Id, Amount = 70m },
            new SplitInput { UserId = Daniel.Id, Amount = 30m }
        ]));

        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add expense")
            .ClickAsync(new MouseEventArgs());

        var answer = await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>();

        Assert.NotNull(answer?.Request);
        Assert.Equal(100m, answer!.Request!.Splits!.Sum(split => split.Amount));
    }

    [Fact]
    public async Task A_group_picked_while_the_last_one_loads_keeps_its_own_people()
    {
        var flatMembers = new TaskCompletionSource<ICollection<UserInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _groups
            .Setup(g => g.GetGroupMembersAsync(Flat.Id, It.IsAny<CancellationToken>()))
            .Returns(flatMembers.Task);

        var (provider, _) = await OpenAsync();
        var decisions = provider.FindComponent<ExpenseDecisions>();

        var pickingFlat = provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(Flat.Id));
        await provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(Trip.Id));

        flatMembers.SetResult([Flatmate]);
        await pickingFlat;

        var editor = provider.FindComponent<SplitEditor>();
        Assert.Equal([Ana.Id, Daniel.Id], editor.Instance.Members.Select(member => member.Id));
        Assert.Equal(["Fuel"], decisions.Instance.Categories.Select(category => category.Name));
    }

    /// <summary>
    /// The row's suggestion arrives preselected -- group and category both -- and pressing
    /// the button with nothing changed files it there (#437).
    /// </summary>
    [Fact]
    public async Task A_suggested_group_and_category_arrive_preselected()
    {
        var suggested = Row with
        {
            Suggestion = new FilingSuggestionResponse(Row.Id, Trip.Id, Trip.Name, false, Fuel, "Fuel", 0.9)
        };

        var (provider, reference) = await OpenAsync(suggested);

        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add expense")
            .ClickAsync(new MouseEventArgs());

        var answer = await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>();

        Assert.Equal(Trip.Id, answer?.Request?.GroupId);
        Assert.Equal(Fuel, answer?.Request?.CategoryId);
    }

    /// <summary>
    /// A suggestion naming one of the group's rules instead of a category files by that
    /// rule, says so in the split control, and does not guess a category from the bank.
    /// </summary>
    [Fact]
    public async Task A_suggested_rule_arrives_preselected_without_a_category()
    {
        var gym = new SplitRuleResponse(Guid.NewGuid(), Trip.Id, "Ana's gym");
        var rules = new Mock<ISplitRuleCommands>();
        rules.Setup(r => r.ForGroupAsync(Trip.Id, It.IsAny<CancellationToken>())).ReturnsAsync([gym]);
        Services.AddSingleton(rules.Object);
        var suggested = Row with
        {
            ProviderCategory = "FUEL",
            Suggestion = new FilingSuggestionResponse(Row.Id, Trip.Id, Trip.Name, false, null, null, 0.9, gym.Id, gym.Name)
        };

        var (provider, reference) = await OpenAsync(suggested);

        provider.WaitForAssertion(() => Assert.Contains("Ana's gym", provider.Markup));
        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add expense")
            .ClickAsync(new MouseEventArgs());

        var answer = await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>();

        Assert.Equal(Trip.Id, answer?.Request?.GroupId);
        Assert.Equal(gym.Id, answer?.Request?.SplitRuleId);
        Assert.Null(answer?.Request?.CategoryId);
    }

    /// <summary>A group picked by hand wins over the suggestion's category.</summary>
    [Fact]
    public async Task Picking_another_group_by_hand_leaves_the_suggestion_behind()
    {
        var suggested = Row with
        {
            Suggestion = new FilingSuggestionResponse(Row.Id, Trip.Id, Trip.Name, false, Fuel, "Fuel", 0.9)
        };

        var (provider, reference) = await OpenAsync(suggested);
        var decisions = provider.FindComponent<ExpenseDecisions>();

        await provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(Flat.Id));

        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add expense")
            .ClickAsync(new MouseEventArgs());

        var answer = await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>();

        Assert.Equal(Flat.Id, answer?.Request?.GroupId);
        Assert.NotEqual(Fuel, answer?.Request?.CategoryId);
    }

    /// <summary>
    /// A row that looks like the next charge of a monthly series offers to repeat it: the
    /// listing's row does not carry the series, so the dialog reads the row's own page. The
    /// series' group is preselected, since the hint only shows there; nobody has to pick it
    /// to find out.
    /// </summary>
    [Fact]
    public async Task A_row_of_a_monthly_series_preselects_its_group_and_every_month_with_a_hint()
    {
        _inbox.Setup(client => client.GetBankTransactionAsync(Row.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row with { Repeats = new RecurringSeriesHint(Flat.Id, RepeatFrequency.Monthly, 4) });

        var (provider, reference) = await OpenAsync();

        Assert.Equal(Flat.Id, provider.FindComponent<ExpenseDecisions>().Instance.GroupId);
        var repeat = provider.FindComponent<MudSelect<RepeatFrequency?>>();
        Assert.Equal(RepeatFrequency.Monthly, repeat.Instance.Value);
        Assert.Contains("Looks like this repeats every month (4 times so far)", provider.Markup, StringComparison.Ordinal);

        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add expense")
            .ClickAsync(new MouseEventArgs());

        var answer = await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>();
        Assert.Equal(new RepeatExpenseRequest(RepeatFrequency.Monthly, Row.Date), answer?.Request?.Repeat);
    }

    [Fact]
    public async Task Another_group_than_the_series_files_it_once()
    {
        var (provider, reference) = await OpenAsync(Row with
        {
            Repeats = new RecurringSeriesHint(Flat.Id, RepeatFrequency.Monthly, 3)
        });
        var decisions = provider.FindComponent<ExpenseDecisions>();
        await provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(Trip.Id));

        Assert.Null(provider.FindComponent<MudSelect<RepeatFrequency?>>().Instance.Value);
        Assert.DoesNotContain("Looks like this repeats", provider.Markup, StringComparison.Ordinal);

        await provider.FindAll("button").First(button => button.TextContent.Trim() == "Add expense")
            .ClickAsync(new MouseEventArgs());

        var answer = await reference.GetReturnValueAsync<FileBankTransactionDialog.Answer>();
        Assert.Null(answer?.Request?.Repeat);
        _inbox.Verify(client => client.GetBankTransactionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
