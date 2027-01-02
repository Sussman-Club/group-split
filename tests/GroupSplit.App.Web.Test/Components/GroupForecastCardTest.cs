using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// The group's month on its balances tab (#566): spent so far against a usual month, what is
/// still due, and where the balances land.
/// </summary>
public class GroupForecastCardTest : ComponentTest
{
    private static readonly Guid Group = Guid.NewGuid();
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Pat = Guid.NewGuid();

    private readonly Mock<IGroupsClient> _groups = new();

    public GroupForecastCardTest() => Services.AddSingleton(_groups.Object);

    private void Answer(GroupForecastResponse forecast) =>
        _groups.Setup(client => client.GetGroupForecastAsync(Group, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(forecast);

    private static GroupForecastResponse Forecast(ForecastUsual? usual, IReadOnlyList<ForecastOccurrence> due,
        decimal spent = 120m) => new(2026, 6, "UTC",
        DateTimeOffset.Parse("2026-06-01T00:00:00Z"), DateTimeOffset.Parse("2026-07-01T00:00:00Z"),
        new DateOnly(2026, 6, 15), "USD",
        new ForecastSpending(spent, spent == 0m ? 0 : 3, []),
        usual, due,
        [
            new ForecastBalance(Me, "Ana", false, 20m, 470m),
            new ForecastBalance(Pat, "Pat", true, -20m, -470m)
        ]);

    private static ForecastOccurrence Rent => new(Guid.NewGuid(), "Rent", new DateOnly(2026, 6, 20), 900m, Me, "Ana",
        false, false, [new TransactionSplitResponse(Me, "Ana", 450m), new TransactionSplitResponse(Pat, "Pat", 450m, true)]);

    private IRenderedComponent<GroupForecastCard> RenderCard() =>
        Render<GroupForecastCard>(parameters => parameters.Add(card => card.GroupId, Group).Add(card => card.UserId, Me));

    /// <summary>
    /// A host that asks the browser for the time zone only asynchronously (the server, MAUI)
    /// has not asked yet on the card's first load, which then reads the month in the reader's
    /// zone rather than UTC.
    /// </summary>
    [Fact]
    public void The_month_is_read_in_the_browsers_time_zone_before_the_layout_asks_for_it()
    {
        var browser = new Mock<IJSRuntime>();
        browser.Setup(js => js.InvokeAsync<int>("gs.tzOffsetMinutes", It.IsAny<object?[]?>())).ReturnsAsync(60);
        browser.Setup(js => js.InvokeAsync<string?>("gs.timeZone", It.IsAny<object?[]?>())).ReturnsAsync("Europe/Madrid");
        Services.AddSingleton(new LocalClock(browser.Object));
        Answer(Forecast(null, []));

        var card = RenderCard();

        card.WaitForAssertion(() => _groups.Verify(client =>
            client.GetGroupForecastAsync(Group, "Europe/Madrid", It.IsAny<CancellationToken>()), Times.Once));
    }

    [Fact]
    public void A_month_ahead_of_usual_says_by_how_much_and_where_it_is_heading()
    {
        Answer(Forecast(new ForecastUsual(3, 80m, 300m, 340m), [Rent]));

        var card = RenderCard();

        card.WaitForAssertion(() =>
        {
            Assert.Contains("Spent so far", card.Markup, StringComparison.Ordinal);
            Assert.Contains("$40.00 more than usual by now", card.Markup, StringComparison.Ordinal);
            Assert.Contains("$340.00", card.Markup, StringComparison.Ordinal);
            Assert.Contains("a usual month comes to $300.00", card.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void What_is_still_due_is_listed_with_the_balances_it_leads_to()
    {
        Answer(Forecast(new ForecastUsual(1, 120m, 200m, 200m), [Rent]));

        var card = RenderCard();

        card.WaitForAssertion(() =>
        {
            Assert.Contains("Still due this month", card.Markup, StringComparison.Ordinal);
            Assert.Contains("Rent", card.Markup, StringComparison.Ordinal);
            Assert.Contains("20 Jun · Paid by you", card.Markup, StringComparison.Ordinal);
            Assert.Contains("Once they", card.Markup, StringComparison.Ordinal);
            Assert.Contains("+$470.00", card.Markup, StringComparison.Ordinal);
            Assert.Contains("about usual for this point of the month", card.Markup, StringComparison.Ordinal);
            Assert.Contains("last month came to $200.00", card.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Without_a_full_month_behind_it_there_is_no_projection_and_it_says_why()
    {
        Answer(Forecast(null, []));

        var card = RenderCard();

        card.WaitForAssertion(() =>
            Assert.Contains("A projection appears once the group has a full month", card.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("On track for", card.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Still due", card.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_group_with_nothing_this_month_and_nothing_to_compare_shows_nothing()
    {
        Answer(Forecast(null, [], spent: 0m));

        var card = RenderCard();

        card.WaitForAssertion(() => _groups.Verify(client => client.GetGroupForecastAsync(Group, It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once));
        Assert.Empty(card.FindAll(".gs-forecast"));
    }

    [Fact]
    public async Task A_change_to_the_expenses_reads_it_again()
    {
        Answer(Forecast(null, []));
        var card = RenderCard();
        card.WaitForAssertion(() => Assert.NotEmpty(card.FindAll(".gs-forecast")));

        await card.InvokeAsync(() => Changes.NotifyTransactionsChangedAsync());

        _groups.Verify(client => client.GetGroupForecastAsync(Group, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }
}
