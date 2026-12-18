using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// A group's month forecast (#566): spending so far against the same point of the months
/// before, what repeating expenses are still due, and the balances once they are recorded.
/// </summary>
public class GroupForecastEndpointTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Halfway through 15 June 2026, so this month has run fourteen and a half days.</summary>
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-15T12:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ApiEndpointHost> HostAsync() =>
        ApiEndpointHost.StartAsync(services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now)));

    [Fact]
    public async Task This_month_is_read_against_the_same_point_of_the_full_months_before_it()
    {
        await using var host = await HostAsync();
        var group = await GroupWithGuestAsync(host);

        // The group's first expense is in March, so March is not a full month of history:
        // April and May are compared, and March is not.
        await ExpenseAsync(host, group, "2026-03-02T12:00:00Z", 50m);
        await ExpenseAsync(host, group, "2026-04-05T12:00:00Z", 100m);
        await ExpenseAsync(host, group, "2026-04-20T12:00:00Z", 60m);
        await ExpenseAsync(host, group, "2026-05-03T12:00:00Z", 80m);
        await ExpenseAsync(host, group, "2026-05-25T12:00:00Z", 40m);
        await ExpenseAsync(host, group, "2026-06-10T12:00:00Z", 30m);

        var forecast = await ForecastAsync(host, group);

        Assert.Equal((2026, 6), (forecast.Year, forecast.Month));
        Assert.Equal(new DateOnly(2026, 6, 15), forecast.Today);
        Assert.Equal(30m, forecast.Spent.Total);
        Assert.Equal(1, forecast.Spent.Count);

        var usual = Assert.IsType<ForecastUsual>(forecast.Usual);
        Assert.Equal(2, usual.MonthsCompared);
        // By the 15th at noon April had spent 100 and May 80; in full, 160 and 120.
        Assert.Equal(90m, usual.SoFar);
        Assert.Equal(140m, usual.WholeMonth);
        // 30 so far, and the 50 that the months compared went on to spend after this point.
        Assert.Equal(80m, usual.Projected);

        var uncategorized = Assert.Single(forecast.Spent.Categories);
        Assert.Null(uncategorized.CategoryId);
        Assert.Equal(30m, uncategorized.Spent);
        Assert.Equal(90m, uncategorized.Usual);
    }

    [Fact]
    public async Task Repeating_expenses_still_due_this_month_move_the_expected_balances()
    {
        await using var host = await HostAsync();
        var group = await GroupWithGuestAsync(host);
        await ExpenseAsync(host, group, "2026-06-01T12:00:00Z", 40m);

        await RepeatingAsync(host, group, "Rent", 900m, "Monthly", new DateOnly(2026, 6, 20));
        await RepeatingAsync(host, group, "Cleaner", 30m, "Weekly", new DateOnly(2026, 6, 16));
        // Next month's first: nothing of it is due in this one.
        await RepeatingAsync(host, group, "Insurance", 120m, "Monthly", new DateOnly(2026, 7, 2));

        var forecast = await ForecastAsync(host, group);

        Assert.Equal(
        [
            ("Cleaner", new DateOnly(2026, 6, 16)),
            ("Rent", new DateOnly(2026, 6, 20)),
            ("Cleaner", new DateOnly(2026, 6, 23)),
            ("Cleaner", new DateOnly(2026, 6, 30))
        ], forecast.Due.Select(due => (due.Name, due.On)));
        Assert.All(forecast.Due, due => Assert.Equal(due.Amount, due.Splits.Sum(split => split.Amount)));
        Assert.All(forecast.Due, due => Assert.False(string.IsNullOrEmpty(due.PaidByUserName)));

        // Expected is today's balance with each occurrence's payment added and shares taken off.
        foreach (var person in forecast.Balances)
        {
            var paid = forecast.Due.Where(due => due.PaidByUserId == person.UserId).Sum(due => due.Amount);
            var owed = forecast.Due.SelectMany(due => due.Splits).Where(split => split.UserId == person.UserId).Sum(split => split.Amount);
            Assert.Equal(person.Balance + paid - owed, person.Expected);
        }

        Assert.Equal(0m, forecast.Balances.Sum(person => person.Expected));
        Assert.NotEqual(forecast.Balances.Select(person => person.Balance), forecast.Balances.Select(person => person.Expected));
    }

    [Fact]
    public async Task A_paused_repeating_expense_is_not_due()
    {
        await using var host = await HostAsync();
        var group = await GroupWithGuestAsync(host);
        var rent = await RepeatingAsync(host, group, "Rent", 900m, "Monthly", new DateOnly(2026, 6, 20));
        (await host.Client.PostAsync($"/recurring-expenses/{rent.Id}/pause", null, Ct)).EnsureSuccessStatusCode();

        var forecast = await ForecastAsync(host, group);

        Assert.Empty(forecast.Due);
        Assert.All(forecast.Balances, person => Assert.Equal(person.Balance, person.Expected));
    }

    /// <summary>
    /// Two weeks of history is no "usual month", and an average of nothing would read as one.
    /// </summary>
    [Fact]
    public async Task A_group_without_a_full_month_behind_it_gets_no_projection()
    {
        await using var host = await HostAsync();
        var group = await GroupWithGuestAsync(host);
        await ExpenseAsync(host, group, "2026-05-20T12:00:00Z", 70m);
        await ExpenseAsync(host, group, "2026-06-03T12:00:00Z", 25m);

        var forecast = await ForecastAsync(host, group);

        Assert.Null(forecast.Usual);
        Assert.Equal(25m, forecast.Spent.Total);
        Assert.All(forecast.Spent.Categories, category => Assert.Null(category.Usual));
    }

    [Fact]
    public async Task An_unknown_time_zone_is_refused_and_another_group_is_not_found()
    {
        await using var host = await HostAsync();
        var group = await GroupWithGuestAsync(host);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Client.GetAsync($"/groups/{group}/forecast?timeZone=Not%2FAZone", Ct)).StatusCode);

        using var outsider = host.ClientForAnotherUser();
        Assert.Equal(HttpStatusCode.NotFound,
            (await outsider.GetAsync($"/groups/{group}/forecast?timeZone=UTC", Ct)).StatusCode);
    }

    private static async Task<Guid> GroupWithGuestAsync(ApiEndpointHost host)
    {
        var group = await Read<GroupResponse>(await host.Client.PostAsJsonAsync("/groups",
            new CreateGroupRequest { Name = "Home" }, Json, Ct));
        (await host.Client.PostAsJsonAsync($"/groups/{group.Id}/guests", new AddGuestsRequest { Names = ["Pat"] }, Json, Ct))
            .EnsureSuccessStatusCode();
        return group.Id;
    }

    private static async Task ExpenseAsync(ApiEndpointHost host, Guid group, string at, decimal amount) =>
        (await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = "Groceries",
            GroupId = group,
            Amount = amount,
            DateTime = DateTimeOffset.Parse(at)
        }, Json, Ct)).EnsureSuccessStatusCode();

    private static async Task<RecurringExpenseResponse> RepeatingAsync(ApiEndpointHost host, Guid group, string name,
        decimal amount, string frequency, DateOnly startsOn) =>
        await Read<RecurringExpenseResponse>(await host.Client.PostAsJsonAsync("/recurring-expenses", new
        {
            groupId = group,
            name,
            amount,
            frequency,
            startsOn
        }, Json, Ct));

    private static async Task<GroupForecastResponse> ForecastAsync(ApiEndpointHost host, Guid group) =>
        await Read<GroupForecastResponse>(await host.Client.GetAsync($"/groups/{group}/forecast?timeZone=UTC", Ct));

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(Json, Ct))!;
    }
}
