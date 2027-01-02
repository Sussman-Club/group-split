using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// Tags (#565): a group's labels beside an expense's category. They are managed like
/// categories, filter every listing and total, and never change how an expense divides.
/// </summary>
public class TagEndpointTest(SharedApiEndpointHost shared) : IClassFixture<SharedApiEndpointHost>, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ApiEndpointHost _host = shared.AsNewUser();
    private HttpClient Client => _host.Client;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<Guid> AGroup(HttpClient? client = null)
    {
        var response = await (client ?? Client).PostAsJsonAsync("/groups", new CreateGroupRequest { Name = "Flat" }, Json, Ct);
        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadFromJsonAsync<GroupResponse>(Json, Ct))!.Id;
    }

    private async Task<GroupTagResponse> ATag(Guid groupId, string name, HttpClient? client = null)
    {
        var response = await (client ?? Client).PostAsJsonAsync("/tags", new CreateTagRequest { GroupId = groupId, Name = name }, Json, Ct);
        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadFromJsonAsync<GroupTagResponse>(Json, Ct))!;
    }

    private async Task<TransactionResponse> AnExpense(Guid groupId, string name, decimal amount, params Guid[] tags)
    {
        var response = await Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = name,
            Amount = amount,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = groupId,
            TagIds = tags
        }, Json, Ct);
        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadFromJsonAsync<TransactionResponse>(Json, Ct))!;
    }

    private Task<HttpResponseMessage> Patch(Guid id, object operation) =>
        Client.PatchAsync($"/transactions/{id}",
            new StringContent(JsonSerializer.Serialize(new[] { operation }, Json), Encoding.UTF8, "application/json-patch+json"), Ct);

    private Task<TransactionDetailsResponse?> Read(Guid id) =>
        Client.GetFromJsonAsync<TransactionDetailsResponse>($"/transactions/{id}", Json, Ct);

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("code").GetString();

    [Fact]
    public async Task A_tagged_expense_divides_exactly_as_an_untagged_one()
    {
        var group = await AGroup();
        var trip = await ATag(group, "Mexico trip");

        var plain = await AnExpense(group, "Dinner", 30m);
        var tagged = await AnExpense(group, "Dinner", 30m, trip.Id);

        var plainRead = (await Read(plain.Id))!;
        var taggedRead = (await Read(tagged.Id))!;
        Assert.Equal(["Mexico trip"], taggedRead.Tags.Select(tag => tag.Name));
        Assert.Empty(plainRead.Tags);
        Assert.Equal(plainRead.CategoryId, taggedRead.CategoryId);
        Assert.Equal(plainRead.SplitRuleVersionId, taggedRead.SplitRuleVersionId);
        Assert.Equal(plainRead.Splits.Select(split => (split.UserId, split.Amount)),
            taggedRead.Splits.Select(split => (split.UserId, split.Amount)));

        var tags = await Client.GetFromJsonAsync<List<GroupTagResponse>>($"/tags?groupId={group}", Json, Ct);
        Assert.Equal(1, Assert.Single(tags!).ExpenseCount);
    }

    [Fact]
    public async Task One_call_totals_what_a_tag_cost_and_the_listings_narrow_to_it()
    {
        var group = await AGroup();
        var trip = await ATag(group, "Mexico trip");
        await AnExpense(group, "Flights", 400m, trip.Id);
        await AnExpense(group, "Tacos", 25m, trip.Id);
        await AnExpense(group, "Rent", 1000m);

        var summary = await Client.GetFromJsonAsync<TransactionSummaryResponse>(
            $"/groups/{group}/transactions/summary?tagId={trip.Id}", Json, Ct);
        Assert.Equal(2, summary!.Count);
        Assert.Equal(425m, summary.Total);

        var byCategory = await Client.GetFromJsonAsync<CategorySpendingSummaryResponse>(
            $"/groups/{group}/transactions/by-category?tagId={trip.Id}", Json, Ct);
        Assert.Equal(425m, byCategory!.Categories.Sum(row => row.Total));

        var listed = await Client.GetFromJsonAsync<PagedResponse<TransactionResponse>>(
            $"/groups/{group}/transactions?tagId={trip.Id}", Json, Ct);
        Assert.Equal(["Flights", "Tacos"], listed!.Items.Select(row => row.Name).Order());
        Assert.All(listed.Items, row => Assert.Equal(["Mexico trip"], row.Tags.Select(tag => tag.Name)));

        var activity = await Client.GetFromJsonAsync<PagedResponse<GroupLedgerEntryResponse>>(
            $"/groups/{group}/activity?tagId={trip.Id}", Json, Ct);
        Assert.Equal(["Flights", "Tacos"], activity!.Items.Select(row => row.Name).Order());
        Assert.All(activity.Items, row => Assert.Equal(trip.Id, Assert.Single(row.Tags).Id));

        var searched = await Client.GetFromJsonAsync<PagedResponse<GroupLedgerEntryResponse>>(
            $"/groups/{group}/activity?search=mexico", Json, Ct);
        Assert.Equal(2, searched!.Items.Count);
    }

    [Fact]
    public async Task An_edit_that_says_nothing_about_tags_keeps_them_and_an_empty_list_removes_them()
    {
        var group = await AGroup();
        var trip = await ATag(group, "Trip");
        var expense = await AnExpense(group, "Hotel", 200m, trip.Id);

        (await Patch(expense.Id, new { op = "replace", path = "/name", value = "Hotel, two nights" })).EnsureSuccessStatusCode();
        Assert.Equal([trip.Id], (await Read(expense.Id))!.Tags.Select(tag => tag.Id));

        (await Patch(expense.Id, new { op = "replace", path = "/tagIds", value = Array.Empty<Guid>() })).EnsureSuccessStatusCode();
        var read = (await Read(expense.Id))!;
        Assert.Empty(read.Tags);
        Assert.Equal(200m, read.Splits.Sum(split => split.Amount));
    }

    [Fact]
    public async Task Moving_an_expense_to_another_group_leaves_its_tags_behind()
    {
        var from = await AGroup();
        var to = await AGroup();
        var trip = await ATag(from, "Trip");
        var expense = await AnExpense(from, "Museum", 18m, trip.Id);

        (await Patch(expense.Id, new { op = "replace", path = "/groupId", value = to })).EnsureSuccessStatusCode();

        var read = (await Read(expense.Id))!;
        Assert.Equal(to, read.GroupId);
        Assert.Empty(read.Tags);
    }

    [Fact]
    public async Task Deleting_a_tag_takes_it_off_its_expenses_and_leaves_them()
    {
        var group = await AGroup();
        var trip = await ATag(group, "Trip");
        var expense = await AnExpense(group, "Ferry", 40m, trip.Id);

        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"/tags/{trip.Id}", Ct)).StatusCode);

        var read = (await Read(expense.Id))!;
        Assert.Empty(read.Tags);
        Assert.Equal(40m, read.Amount);
        Assert.Empty((await Client.GetFromJsonAsync<List<GroupTagResponse>>($"/tags?groupId={group}", Json, Ct))!);
    }

    [Fact]
    public async Task Names_are_one_per_group_without_case_and_renaming_keeps_the_expenses()
    {
        var group = await AGroup();
        var trip = await ATag(group, "Trip");
        var expense = await AnExpense(group, "Ferry", 40m, trip.Id);

        var twin = await Client.PostAsJsonAsync("/tags", new CreateTagRequest { GroupId = group, Name = "TRIP" }, Json, Ct);
        Assert.Equal(HttpStatusCode.Conflict, twin.StatusCode);
        Assert.Equal(ErrorCodes.TagNameTaken, await CodeOf(twin));

        var renamed = await Client.PutAsJsonAsync($"/tags/{trip.Id}", new UpdateTagRequest { Name = "Lisbon 2027" }, Json, Ct);
        renamed.EnsureSuccessStatusCode();
        Assert.Equal(["Lisbon 2027"], (await Read(expense.Id))!.Tags.Select(tag => tag.Name));
    }

    [Fact]
    public async Task A_repeated_expense_keeps_its_tags_and_outlives_them()
    {
        var group = await AGroup();
        var tag = await ATag(group, "Tax deductible");
        var insurance = await AnExpense(group, "Insurance", 30m, tag.Id);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        // A week in, so the next one is due today and is created at once.
        (await Client.PostAsJsonAsync($"/recurring-expenses/from-expense/{insurance.Id}",
            new RepeatExpenseRequest(RepeatFrequency.Weekly, today.AddDays(-7)), Json, Ct)).EnsureSuccessStatusCode();
        var old = await ATag(group, "Old flat");
        var rent = await (await Client.PostAsJsonAsync("/recurring-expenses", new RecurringExpenseRequest
        {
            GroupId = group,
            Name = "Rent",
            Amount = 900m,
            Frequency = RepeatFrequency.Monthly,
            StartsOn = today,
            TagIds = [tag.Id, old.Id]
        }, Json, Ct)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<RecurringExpenseResponse>(Json, Ct);

        // One of its tags is deleted, and the rent is edited with the tags it already had.
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"/tags/{old.Id}", Ct)).StatusCode);
        var edited = await (await Client.PutAsJsonAsync($"/recurring-expenses/{rent!.Id}",
                rent.Details with { Amount = 950m }, Json, Ct))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<RecurringExpenseResponse>(Json, Ct);

        Assert.Equal([tag.Id], edited!.Details.TagIds);
        var tagged = await Client.GetFromJsonAsync<PagedResponse<TransactionResponse>>(
            $"/groups/{group}/transactions?tagId={tag.Id}", Json, Ct);
        Assert.Equal(["Insurance", "Insurance", "Rent"], tagged!.Items.Select(row => row.Name).Order());
    }

    [Fact]
    public async Task A_repeated_expense_with_a_tag_the_group_does_not_have_is_refused()
    {
        var group = await AGroup();

        var response = await Client.PostAsJsonAsync("/recurring-expenses", new RecurringExpenseRequest
        {
            GroupId = group,
            Name = "Rent",
            Amount = 900m,
            Frequency = RepeatFrequency.Monthly,
            StartsOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1),
            TagIds = [Guid.NewGuid()]
        }, Json, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty((await Client.GetFromJsonAsync<List<RecurringExpenseResponse>>($"/recurring-expenses?groupId={group}", Json, Ct))!);
    }

    [Fact]
    public async Task A_tag_can_be_appended_with_a_patch()
    {
        var group = await AGroup();
        var tag = await ATag(group, "Mexico trip");
        var expense = await AnExpense(group, "Tacos", 30m);

        (await Patch(expense.Id, new { op = "add", path = "/tagIds/-", value = tag.Id })).EnsureSuccessStatusCode();

        Assert.Equal(tag.Id, Assert.Single((await Read(expense.Id))!.Tags).Id);
    }

    [Fact]
    public async Task Another_groups_tags_are_not_seen_used_or_changed()
    {
        await using var outsider = shared.AsNewUser();
        var theirs = await AGroup(outsider.Client);
        var theirTag = await ATag(theirs, "Their trip", outsider.Client);

        Assert.Empty((await Client.GetFromJsonAsync<List<GroupTagResponse>>("/tags", Json, Ct))!);

        var mine = await AGroup();
        var used = await Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = "Dinner",
            Amount = 10m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = mine,
            TagIds = [theirTag.Id]
        }, Json, Ct);
        Assert.Equal(HttpStatusCode.NotFound, used.StatusCode);
        Assert.Equal(ErrorCodes.TagNotFound, await CodeOf(used));

        var renamed = await Client.PutAsJsonAsync($"/tags/{theirTag.Id}", new UpdateTagRequest { Name = "Mine now" }, Json, Ct);
        Assert.Equal(HttpStatusCode.NotFound, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.DeleteAsync($"/tags/{theirTag.Id}", Ct)).StatusCode);
    }
}
