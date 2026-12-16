using System.Net.Http.Json;
using System.Text.Json;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// <c>GET /transactions</c> lists the caller's own expenses unless asked for every payer,
/// which is what finding the expense a receipt belongs to needs.
/// </summary>
public class TransactionSearchEndpointTest : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private ApiEndpointHost _host = null!;
    private HttpClient Client => _host.Client;

    public async ValueTask InitializeAsync() => _host = await ApiEndpointHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Any_payer_adds_the_expenses_others_paid_in_my_groups_and_nothing_from_outside_them()
    {
        var created = await Client.PostAsJsonAsync("/groups", new CreateGroupRequest { Name = "Home" }, Json, Ct);
        created.EnsureSuccessStatusCode();
        var group = (await created.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("id").GetGuid();

        var linked = await Client.PostAsync($"/groups/{group}/join-links", null, Ct);
        linked.EnsureSuccessStatusCode();
        var token = (await linked.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("token").GetString();

        var them = _host.ClientForAnotherUser();
        (await them.PostAsync($"/invitations/links/{token}/accept", null, Ct)).EnsureSuccessStatusCode();

        await Expense(Client, "Atlas Auto Center", group);
        await Expense(them, "Walmart", group);
        await Expense(them, "Their own lunch", null);

        var mine = await Client.GetFromJsonAsync<PagedResponse<TransactionResponse>>("/transactions", Json, Ct);
        Assert.Equal(["Atlas Auto Center"], mine!.Items.Select(expense => expense.Name));

        var everyone = await Client.GetFromJsonAsync<PagedResponse<TransactionResponse>>(
            "/transactions?anyPayer=true&search=a", Json, Ct);
        Assert.Equal(["Atlas Auto Center", "Walmart"], everyone!.Items.Select(expense => expense.Name).Order());
    }

    private static async Task Expense(HttpClient client, string name, Guid? group)
    {
        var response = await client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = name,
            Amount = 20m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = group
        }, Json, Ct);
        response.EnsureSuccessStatusCode();
    }
}
