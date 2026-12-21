using System.Net.Http.Json;
using System.Text.Json;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// <c>GET /receipts/items</c> finds a product on the receipts the caller can read: those on
/// an expense they can open, and their own inbox's.
/// </summary>
public class ReceiptLineSearchEndpointTest : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private ApiEndpointHost _host = null!;
    private HttpClient Client => _host.Client;

    public async ValueTask InitializeAsync() => _host = await ApiEndpointHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Lines_come_from_readable_receipts_and_nobody_elses()
    {
        var created = await Client.PostAsJsonAsync("/groups", new CreateGroupRequest { Name = "Home" }, Json, Ct);
        created.EnsureSuccessStatusCode();
        var group = (await created.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("id").GetGuid();

        var linked = await Client.PostAsync($"/groups/{group}/join-links", null, Ct);
        linked.EnsureSuccessStatusCode();
        var token = (await linked.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("token").GetString();

        var them = _host.ClientForAnotherUser();
        (await them.PostAsync($"/invitations/links/{token}/accept", null, Ct)).EnsureSuccessStatusCode();

        var mine = await Expense(Client, "My lunch", null);
        var shared = await Expense(them, "Their shop for the flat", group);
        var theirs = await Expense(them, "Their own pasta", null);

        using (var scope = _host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var me = await db.Set<Expense>().Where(expense => expense.Id == mine)
                .Select(expense => expense.UserId).SingleAsync(Ct);
            var other = await db.Set<Expense>().Where(expense => expense.Id == theirs)
                .Select(expense => expense.UserId).SingleAsync(Ct);

            db.AddRange(
                Receipt("Oat milk on my expense", expense: mine),
                Receipt("Oat milk in our group", expense: shared),
                Receipt("Oat milk on their own expense", expense: theirs),
                Receipt("Oat milk in my inbox", owner: me),
                Receipt("Oat milk I ignored", owner: me, ignored: true),
                Receipt("Oat milk in their inbox", owner: other));
            await db.SaveChangesAsync(Ct);
        }

        var found = await Client.GetFromJsonAsync<ReceiptLineSearchResponse>(
            "/receipts/items?search=oat%20milk", Json, Ct);

        Assert.Equal(
            ["Oat milk in my inbox", "Oat milk in our group", "Oat milk on my expense"],
            found!.Items.Select(line => line.Name).Order());
    }

    private static Receipt Receipt(string line, Guid? expense = null, Guid? owner = null, bool ignored = false)
    {
        var receipt = new Receipt
        {
            ExpenseId = expense,
            OwnerUserId = owner,
            IsIgnored = ignored,
            Subtotal = 3m,
            Total = 3m
        };
        receipt.Items.Add(new ReceiptItem
        {
            Name = line,
            NormalizedName = line.ToLowerInvariant(),
            UnitPrice = 3m,
            TotalPrice = 3m
        });
        return receipt;
    }

    private static async Task<Guid> Expense(HttpClient client, string name, Guid? group)
    {
        var response = await client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = name,
            Amount = 3m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = group
        }, Json, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("id").GetGuid();
    }
}
