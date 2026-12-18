using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// The history of an expense or a settlement (#457): who created, changed and deleted it, and
/// how it stood each time, readable by the group and nobody else.
/// </summary>
public class TransactionHistoryEndpointTest(SharedApiEndpointHost shared) : IClassFixture<SharedApiEndpointHost>, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiEndpointHost _host = shared.AsNewUser();
    private HttpClient Client => _host.Client;

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Creating_and_editing_an_expense_records_who_did_it_and_what_moved()
    {
        var (group, me, other) = await AGroupOfTwo();
        var expense = await AnExpenseAsync(group, 40m);

        await PatchAsync(expense, new { op = "replace", path = "/amount", value = 50m });

        var history = await HistoryAsync(expense);

        Assert.Equal([TransactionChangeKind.Created, TransactionChangeKind.Edited], history.Select(change => change.Kind));
        Assert.All(history, change => Assert.Equal(me, change.ByUserId));
        Assert.All(history, change => Assert.False(change.IsTransfer));

        var created = history[0];
        Assert.Null(created.Before);
        Assert.Equal(TransactionSource.Manual, created.Source);
        Assert.Equal(40m, created.After!.Amount);
        Assert.Equal("Flat", created.After.GroupName);
        Assert.Equal(40m, created.After.Splits!.Sum(split => split.Amount));

        var edited = history[1];
        Assert.Equal(40m, edited.Before!.Amount);
        Assert.Equal(50m, edited.After!.Amount);
        // Divided again by the same even split: both shares moved, and both are on record.
        Assert.Equal([20m, 20m], edited.Before.Splits!.Select(split => split.Amount));
        Assert.Equal([25m, 25m], edited.After.Splits!.Select(split => split.Amount));
        Assert.Contains(edited.After.Splits, split => split.UserId == other && split.UserName.Length > 0);
    }

    /// <summary>A note says nothing about anybody's balance, so changing it adds nothing to the history.</summary>
    [Fact]
    public async Task An_edit_that_moves_nothing_on_record_adds_nothing()
    {
        var (group, _, _) = await AGroupOfTwo();
        var expense = await AnExpenseAsync(group, 40m);

        await PatchAsync(expense, new { op = "replace", path = "/description", value = "Paid at the till" });

        Assert.Equal([TransactionChangeKind.Created], (await HistoryAsync(expense)).Select(change => change.Kind));
    }

    [Fact]
    public async Task A_refused_edit_leaves_no_history()
    {
        var (group, _, _) = await AGroupOfTwo();
        var expense = await AnExpenseAsync(group, 40m);

        var refused = await Client.PatchAsync($"/transactions/{expense}", Patch(
            new { op = "replace", path = "/paidByUserId", value = Guid.NewGuid() }), Ct);
        Assert.False(refused.IsSuccessStatusCode);

        Assert.Equal([TransactionChangeKind.Created], (await HistoryAsync(expense)).Select(change => change.Kind));
    }

    [Fact]
    public async Task A_deleted_expense_keeps_its_history_for_the_group_and_for_nobody_else()
    {
        var (group, me, _) = await AGroupOfTwo();
        var expense = await AnExpenseAsync(group, 40m);

        (await Client.DeleteAsync($"/transactions/{expense}", Ct)).EnsureSuccessStatusCode();

        var history = await HistoryAsync(expense);
        var deleted = history[^1];
        Assert.Equal(TransactionChangeKind.Deleted, deleted.Kind);
        Assert.Equal(me, deleted.ByUserId);
        Assert.Equal(40m, deleted.Before!.Amount);
        Assert.Null(deleted.After);

        using var outsider = _host.ClientFor(Guid.NewGuid().ToString(), $"{Guid.NewGuid():N}@example.test");
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/transactions/{expense}/history", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/transactions/{Guid.NewGuid()}/history", Ct)).StatusCode);
    }

    /// <summary>
    /// A settlement is somebody saying they were paid, not a payment provider saying so; the
    /// history marks it as one so it can be told apart.
    /// </summary>
    [Fact]
    public async Task A_recorded_repayment_is_marked_as_a_settlement()
    {
        var (group, me, other) = await AGroupOfTwo();
        (await Client.PostAsJsonAsync($"/groups/{group}/settle", new SettleRequest
        {
            UserId = other,
            Amount = 10m,
            Direction = SettlementDirection.TheyPaidYou
        }, Json, Ct)).EnsureSuccessStatusCode();
        var settlements = await Client.GetFromJsonAsync<JsonElement>("/users/me/settlements", Json, Ct);
        var id = settlements.GetProperty("items")[0].GetProperty("id").GetGuid();

        var created = Assert.Single(await HistoryAsync(id));

        Assert.True(created.IsTransfer);
        Assert.Equal(me, created.ByUserId);
        Assert.Equal(other, created.After!.PaidByUserId);
        Assert.Equal(me, Assert.Single(created.After.Splits!).UserId);
    }

    private async Task<List<TransactionChangeResponse>> HistoryAsync(Guid transaction)
    {
        var response = await Client.GetAsync($"/transactions/{transaction}/history", Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<TransactionChangeResponse>>(Json, Ct))!;
    }

    private async Task PatchAsync(Guid transaction, params object[] operations) =>
        (await Client.PatchAsync($"/transactions/{transaction}", Patch(operations), Ct)).EnsureSuccessStatusCode();

    private static StringContent Patch(params object[] operations) =>
        new(JsonSerializer.Serialize(operations), Encoding.UTF8, "application/json-patch+json");

    private async Task<Guid> AnExpenseAsync(Guid group, decimal amount)
    {
        var created = await Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = "Dinner",
            Amount = amount,
            DateTime = DateTimeOffset.UtcNow.AddDays(-1),
            GroupId = group
        }, Json, Ct);
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<TransactionResponse>(Json, Ct))!.Id;
    }

    private async Task<(Guid GroupId, Guid Me, Guid Other)> AGroupOfTwo()
    {
        var me = (await Client.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!;

        using var otherClient = _host.ClientForAnotherUser();
        var other = (await otherClient.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!;

        var groupResponse = await Client.PostAsJsonAsync("/groups", new CreateGroupRequest { Name = "Flat" }, Json, Ct);
        groupResponse.EnsureSuccessStatusCode();
        var groupId = (await groupResponse.Content.ReadFromJsonAsync<GroupResponse>(Json, Ct))!.Id;

        var invited = await Client.PostAsJsonAsync($"/groups/{groupId}/invitations",
            new InviteToGroupRequest { Names = ["Other"] }, Json, Ct);
        invited.EnsureSuccessStatusCode();
        var pending = (await invited.Content.ReadFromJsonAsync<GroupInvitationResponse[]>(Json, Ct))!;
        (await otherClient.PostAsync($"/invitations/claims/{pending[0].Token}", null, Ct)).EnsureSuccessStatusCode();

        return (groupId, me.Id, other.Id);
    }
}
