using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>A group's monthly contributions in its settings (#524).</summary>
public class GroupContributionsTest : ComponentTest
{
    private static readonly Guid Flat = Guid.NewGuid();
    private static readonly Guid Agreement = Guid.NewGuid();
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Ben = Guid.NewGuid();
    private static readonly Guid Groceries = Guid.NewGuid();

    private readonly Mock<IContribution_agreementsClient> _agreements = new();

    public GroupContributionsTest()
    {
        Services.AddSingleton(_agreements.Object);
        var groups = new Mock<IGroupsClient>();
        groups.Setup(client => client.GetGroupMembersAsync(Flat, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(groups.Object);
        var categories = new Mock<ICategoriesClient>();
        categories.Setup(client => client.GetCategoriesAsync(Flat, It.IsAny<bool?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(categories.Object);
    }

    [Fact]
    public async Task Each_says_who_puts_in_how_much_toward_what_and_this_months_spending()
    {
        _agreements.Setup(client => client.GetContributionAgreementsAsync(Flat, It.IsAny<CancellationToken>()))
            .ReturnsAsync([AnAgreement()]);

        var (section, _) = await RenderAsync();

        var row = section.Find("[data-testid=contribution]").TextContent;
        Assert.Contains("Ana puts in $500.00 a month", row, StringComparison.Ordinal);
        Assert.Contains("Toward Groceries", row, StringComparison.Ordinal);
        Assert.Contains("Shared with Ben", row, StringComparison.Ordinal);
        Assert.Contains("Since January 2026", row, StringComparison.Ordinal);
        Assert.Contains("This month: $320.00 of $500.00 used · $320.00 spent",
            section.Find("[data-testid=contribution-progress]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deleting_one_asks_first_and_removes_it()
    {
        _agreements.Setup(client => client.GetContributionAgreementsAsync(Flat, It.IsAny<CancellationToken>()))
            .ReturnsAsync([AnAgreement()]);

        var told = 0;
        Services.GetRequiredService<DataChangeNotifier>().TransactionsChanged += () => { told++; return Task.CompletedTask; };
        var (section, dialogs) = await RenderAsync();
        await section.FindAll("button").First(button => button.GetAttribute("aria-label") == "Delete this contribution")
            .ClickAsync(new MouseEventArgs());
        await dialogs.FindAll("button").Last(button => button.TextContent.Trim() == "Delete").ClickAsync(new MouseEventArgs());

        section.WaitForAssertion(() => Assert.Empty(section.FindAll("[data-testid=contribution]")));
        _agreements.Verify(client => client.DeleteContributionAgreementAsync(Agreement, It.IsAny<CancellationToken>()), Times.Once);
        // The balances on the other tabs are read again.
        section.WaitForAssertion(() => Assert.Equal(1, told));
    }

    private static ContributionAgreementResponse AnAgreement() => new(
        Agreement,
        new ContributionAgreementRequest
        {
            GroupId = Flat,
            ContributorId = Ana,
            Amount = 500,
            Currency = "USD",
            StartMonth = new DateOnly(2026, 1, 1),
            CategoryIds = [Groceries],
            ParticipantIds = [Ana, Ben]
        },
        "Ana",
        [new ContributionAgreementName(Groceries, "Groceries")],
        [new ContributionAgreementName(Ana, "Ana"), new ContributionAgreementName(Ben, "Ben")],
        320,
        320);

    private async Task<(IRenderedComponent<GroupContributions> Section, IRenderedComponent<MudDialogProvider> Dialogs)>
        RenderAsync()
    {
        var provider = Render<MudDialogProvider>();
        var section = Render<GroupContributions>(parameters => parameters
            .Add(component => component.Group, new GroupResponse(Flat, "The flat", 2)));
        await section.InvokeAsync(() => Task.CompletedTask);
        return (section, provider);
    }
}
