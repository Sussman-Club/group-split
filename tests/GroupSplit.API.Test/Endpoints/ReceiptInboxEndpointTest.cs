using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GroupSplit.API.Test.Base;
using GroupSplit.API.Services.Banking.Suggestions;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
namespace GroupSplit.API.Test.Endpoints;

public class ReceiptInboxEndpointTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [Fact]
    public async Task Filing_a_receipt_requires_an_expense_not_a_bank_transaction()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var receipt = new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Store",
                Total = 10,
                Subtotal = 10,
                Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 10, TotalPrice = 10 }]
            }
        };
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", receipt, Json)).EnsureSuccessStatusCode();
        var response = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new
        {
            BankTransactionId = Guid.NewGuid(),
            BankExpense = new
            {
            }
        }, Json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(await host.Client.GetFromJsonAsync<ReceiptInboxResponse>($"/receipts/inbox/{id}", Json));
    }
    [Fact]
    public async Task Dismissing_a_receipt_match_is_private_persistent_and_does_not_remove_other_matches()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var id = Guid.NewGuid();
        var receipt = new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Store",
                PurchaseDate = day,
                Total = 20,
                Subtotal = 20,
                Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 20, TotalPrice = 20 }]
            }
        };
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", receipt, Json)).EnsureSuccessStatusCode();
        var ids = new List<Guid>();
        foreach (var name in new[] { "First", "Second" })
        {
            var created = await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest { Name = name, Amount = 20, Currency = "USD", DateTime = DateTimeOffset.UtcNow }, Json);
            created.EnsureSuccessStatusCode();
            ids.Add((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        }
        using var other = host.ClientForAnotherUser();
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/receipts/inbox/{id}/matches/{ids[0]}/dismiss", null)).StatusCode);
        var route = $"/receipts/inbox/{id}/matches/{ids[0]}/dismiss";
        (await host.Client.PostAsync(route, null)).EnsureSuccessStatusCode();
        (await host.Client.PostAsync(route, null)).EnsureSuccessStatusCode();
        var matches = await host.Client.GetFromJsonAsync<List<ReceiptExpenseCandidate>>($"/receipts/inbox/{id}/matches", Json);
        Assert.Equal(ids[1], Assert.Single(matches!).Id);
        Assert.NotNull(await host.Client.GetFromJsonAsync<ReceiptInboxResponse>($"/receipts/inbox/{id}", Json));
    }
    /// <summary>
    /// The inbox list asked for each row's matches on its own (#593). One request now
    /// answers for every row asked about, the same as the one-row route does, and only for
    /// the caller's receipts.
    /// </summary>
    [Fact]
    public async Task Matches_for_several_receipts_come_back_in_one_request()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        SaveReceiptInboxRequest Draft(decimal total) => new()
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Store",
                PurchaseDate = day,
                Total = total,
                Subtotal = total,
                Items = [new ReceiptItemInput { Name = "Item", UnitPrice = total, TotalPrice = total }]
            }
        };
        var (twenty, thirty, unmatched, foreign) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{twenty}", Draft(20), Json)).EnsureSuccessStatusCode();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{thirty}", Draft(30), Json)).EnsureSuccessStatusCode();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{unmatched}", Draft(99), Json)).EnsureSuccessStatusCode();
        using var other = host.ClientForAnotherUser();
        (await other.PutAsJsonAsync($"/receipts/inbox/{foreign}", Draft(20), Json)).EnsureSuccessStatusCode();
        foreach (var amount in new[] { 20m, 30m })
        {
            (await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest { Name = $"Paid {amount}", Amount = amount, Currency = "USD", DateTime = DateTimeOffset.UtcNow }, Json)).EnsureSuccessStatusCode();
        }

        var response = await host.Client.PostAsJsonAsync("/receipts/inbox/matches", new ReceiptInboxMatchesRequest { ReceiptIds = [twenty, thirty, unmatched, foreign] }, Json);
        response.EnsureSuccessStatusCode();
        var rows = (await response.Content.ReadFromJsonAsync<List<ReceiptInboxMatches>>(Json))!.ToDictionary(row => row.ReceiptId);

        Assert.Equal(new[] { twenty, thirty, unmatched }.Order(), rows.Keys.Order());
        Assert.Equal("Paid 20", Assert.Single(rows[twenty].Candidates).Name);
        Assert.Equal("Paid 30", Assert.Single(rows[thirty].Candidates).Name);
        Assert.Empty(rows[unmatched].Candidates);
        var one = await host.Client.GetFromJsonAsync<List<ReceiptExpenseCandidate>>($"/receipts/inbox/{twenty}/matches", Json);
        Assert.Equal(one!.Select(match => match.Id), rows[twenty].Candidates.Select(match => match.Id));
        Assert.False((await host.Client.PostAsJsonAsync("/receipts/inbox/matches", new ReceiptInboxMatchesRequest { ReceiptIds = Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToArray() }, Json)).IsSuccessStatusCode);
    }

    /// <summary>
    /// The navigation badge downloaded the whole inbox, with every line and file, to show its
    /// length (#593). The count route answers with the number alone.
    /// </summary>
    [Fact]
    public async Task The_inbox_count_is_the_waiting_receipts_alone()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var draft = new SaveReceiptInboxRequest { Receipt = new SaveReceiptRequest { MerchantName = "Store", Total = 1, Subtotal = 1, Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 1, TotalPrice = 1 }] } };
        var (first, second, ignored) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { first, second, ignored })
        {
            (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", draft, Json)).EnsureSuccessStatusCode();
        }
        (await host.Client.PostAsync($"/receipts/inbox/{ignored}/ignore", null)).EnsureSuccessStatusCode();
        using var other = host.ClientForAnotherUser();
        (await other.PutAsJsonAsync($"/receipts/inbox/{Guid.NewGuid()}", draft, Json)).EnsureSuccessStatusCode();

        var body = await host.Client.GetStringAsync("/receipts/inbox/count");

        Assert.Equal("2", body);
        Assert.Equal((await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json))!.Count, int.Parse(body));
        Assert.Equal("1", await other.GetStringAsync("/receipts/inbox/count"));
    }

    /// <summary>
    /// The added and ignored lists came back whole for the app and the assistant to search
    /// and cut down (#593). One page comes back now, searched and dated here.
    /// </summary>
    [Fact]
    public async Task Receipt_lists_are_searched_dated_and_paged_on_the_server()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        SaveReceiptInboxRequest Draft(string merchant, string item, DateOnly day) => new()
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = merchant,
                PurchaseDate = day,
                Total = 5,
                Subtotal = 5,
                Items = [new ReceiptItemInput { Name = item, UnitPrice = 5, TotalPrice = 5 }]
            }
        };
        var march = new DateOnly(2026, 3, 1);
        for (var day = 0; day < 30; day++)
        {
            var id = Guid.NewGuid();
            (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", Draft(day == 3 ? "Corner Cafe" : "Grocer", day == 7 ? "Oat milk" : "Bread", march.AddDays(day)), Json)).EnsureSuccessStatusCode();
            (await host.Client.PostAsync($"/receipts/inbox/{id}/ignore", null)).EnsureSuccessStatusCode();
        }
        using var other = host.ClientForAnotherUser();
        var foreign = Guid.NewGuid();
        (await other.PutAsJsonAsync($"/receipts/inbox/{foreign}", Draft("Corner Cafe", "Bread", march), Json)).EnsureSuccessStatusCode();
        (await other.PostAsync($"/receipts/inbox/{foreign}/ignore", null)).EnsureSuccessStatusCode();

        var first = await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&pageSize=25", Json);
        Assert.Equal(30, first!.TotalCount);
        Assert.Equal(25, first.Items.Count);
        Assert.Equal(march.AddDays(29), first.Items[0].Receipt.PurchaseDate);
        var second = await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&page=2&pageSize=25", Json);
        Assert.Equal(5, second!.Items.Count);
        Assert.Empty(first.Items.Select(r => r.Id).Intersect(second.Items.Select(r => r.Id)));

        var cafe = await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&search=corner", Json);
        Assert.Equal("Corner Cafe", Assert.Single(cafe!.Items).Receipt.MerchantName);
        var milk = await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&search=OAT", Json);
        Assert.Equal(march.AddDays(7), Assert.Single(milk!.Items).Receipt.PurchaseDate);
        var week = await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&from=2026-03-10&to=2026-03-16", Json);
        Assert.Equal(7, week!.TotalCount);
        Assert.Empty((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Waiting", Json))!.Items);

        // Added: what is on the caller's expenses, searched by the expense as well.
        var filed = (await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&search=corner", Json))!.Items[0].Id;
        var file = new FileReceiptInboxRequest { NewExpense = new CreateTransactionRequest { Name = "Team coffee", Amount = 5, Currency = "USD", DateTime = new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero) } };
        (await host.Client.PostAsJsonAsync($"/receipts/inbox/{filed}/file", file, Json)).EnsureSuccessStatusCode();
        var added = await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&search=team", Json);
        Assert.Equal(filed, Assert.Single(added!.Items).Id);
        Assert.Single((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&from=2026-03-04&to=2026-03-04", Json))!.Items);
        Assert.Empty((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&from=2026-03-05", Json))!.Items);
        Assert.Empty((await other.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added", Json))!.Items);
        Assert.Equal(1, (await other.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored", Json))!.TotalCount);
    }

    [Fact]
    public async Task Suggestions_are_batched_only_for_owned_waiting_receipts()
    {
        IReadOnlyList<(FilingInput Row, FilingReceipt? Receipt)>? asked = null;
        var suggester = new Mock<IFilingSuggester>();
        suggester.Setup(s => s.Suggest(It.IsAny<IReadOnlyList<(FilingInput Row, FilingReceipt? Receipt)>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<(FilingInput Row, FilingReceipt? Receipt)>, CancellationToken>((rows, _) => asked = rows)
            .ReturnsAsync((IReadOnlyList<(FilingInput Row, FilingReceipt? Receipt)> rows, CancellationToken _) =>
                rows.Select(row => new FilingSuggestionResult(row.Row.Id, new FilingDestinationSuggestion(Guid.NewGuid(), "Home", false, Guid.NewGuid(), "Food", .9))).ToArray());
        await using var host = await ApiEndpointHost.StartAsync(services => services.AddSingleton(suggester.Object));
        var own = Guid.NewGuid();
        var ignored = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var draft = new SaveReceiptInboxRequest { Receipt = new SaveReceiptRequest { MerchantName = "Store", Total = 1, Subtotal = 1, Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 1, TotalPrice = 1 }] } };
        var store = (await (await host.Client.PostAsJsonAsync("/merchants", new CreateMerchantRequest { Name = "Store" }, Json))
            .Content.ReadFromJsonAsync<MerchantResponse>(Json))!.Id;
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{own}", draft with { UpdateMerchant = true, MerchantId = store }, Json)).EnsureSuccessStatusCode();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{ignored}", draft, Json)).EnsureSuccessStatusCode();
        (await host.Client.PostAsync($"/receipts/inbox/{ignored}/ignore", null)).EnsureSuccessStatusCode();
        using var other = host.ClientForAnotherUser();
        (await other.PutAsJsonAsync($"/receipts/inbox/{foreign}", draft, Json)).EnsureSuccessStatusCode();
        var response = await host.Client.PostAsJsonAsync("/receipts/inbox/suggestions", new ReceiptInboxSuggestionsRequest { ReceiptIds = [own, ignored, foreign] }, Json);
        response.EnsureSuccessStatusCode();
        Assert.Equal(own, Assert.Single(asked!).Row.Id);
        // The receipt's merchant goes with it, so its earlier filings count as evidence.
        Assert.Equal(store, asked![0].Row.MerchantId);
        Assert.Equal(own, Assert.Single((await response.Content.ReadFromJsonAsync<List<ReceiptInboxSuggestion>>(Json))!).ReceiptId);
        Assert.False((await host.Client.PostAsJsonAsync("/receipts/inbox/suggestions", new ReceiptInboxSuggestionsRequest { ReceiptIds = Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToArray() }, Json)).IsSuccessStatusCode);
    }
    [Fact]
    public async Task Receipt_status_filters_preserve_privacy_and_restore_ignored_receipts()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var receipt = new SaveReceiptRequest
        {
            MerchantName = "Store",
            Subtotal = 10,
            Total = 10,
            Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 10, TotalPrice = 10 }]
        };
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { Receipt = receipt }, Json)).EnsureSuccessStatusCode();
        using var other = host.ClientForAnotherUser();
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/receipts/inbox/{id}/ignore", null)).StatusCode);
        (await host.Client.PostAsync($"/receipts/inbox/{id}/ignore", null)).EnsureSuccessStatusCode();
        Assert.Empty((await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json))!);
        Assert.Equal(id, Assert.Single((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&pageSize=200", Json))!.Items).Id);
        Assert.Empty((await other.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&pageSize=200", Json))!.Items);
        var file = new FileReceiptInboxRequest { NewExpense = new CreateTransactionRequest { Name = "Purchase", Amount = 10, Currency = "USD", DateTime = DateTimeOffset.UtcNow } };
        (await host.Client.PostAsync($"/receipts/inbox/{id}/restore", null)).EnsureSuccessStatusCode();
        Assert.Equal(id, Assert.Single((await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json))!).Id);
        (await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", file, Json)).EnsureSuccessStatusCode();
        Assert.Equal(id, Assert.Single((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&pageSize=200", Json))!.Items).Id);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsync($"/receipts/inbox/{id}/ignore", null)).StatusCode);
    }
    [Fact]
    public async Task Filing_a_receipt_preserves_reviewed_tax_allocation()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var receipt = new SaveReceiptRequest
        {
            MerchantName = "Store",
            Subtotal = 20m,
            Tax = 2m,
            Total = 22m,
            Items = [new ReceiptItemInput { Name = "One", UnitPrice = 10m, TotalPrice = 10m },
                new ReceiptItemInput { Name = "Two", UnitPrice = 10m, TotalPrice = 10m }]
        };
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { Receipt = receipt }, Json)).EnsureSuccessStatusCode();
        var reviewed = receipt with
        {
            Items = [receipt.Items[0] with { TaxAmount = 1.25m }, receipt.Items[1] with { TaxAmount = .75m }]
        };
        var expense = new CreateTransactionRequest
        {
            Name = "Purchase",
            Amount = 22m,
            Currency = "USD",
            DateTime = DateTimeOffset.UtcNow,
            Receipt = reviewed
        };
        expense.Receipt = reviewed with
        {
            Items = [reviewed.Items[0] with { TaxAmount = 1.26m }, reviewed.Items[1]]
        };
        var invalid = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest { NewExpense = expense }, Json);
        await AssertProblem(invalid, HttpStatusCode.UnprocessableContent, "RECEIPT_DOES_NOT_ADD_UP");
        expense.Receipt = reviewed;
        var response = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest { NewExpense = expense }, Json);
        response.EnsureSuccessStatusCode();
        var filed = await response.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json);
        Assert.Equal(new[] { 1.25m, .75m }, filed!.Receipt.Items.Select(item => item.TaxAmount));
        var stored = await host.Client.GetFromJsonAsync<ReceiptResponse>($"/transactions/{filed.ExpenseId}/receipt", Json);
        Assert.Equal(2m, stored!.Items.Sum(item => item.TaxAmount));
    }
    [Fact]
    public async Task Import_distributes_unassigned_tax_but_preserves_exempt_and_known_lines()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var receipt = new SaveReceiptRequest
        {
            Subtotal = 30m,
            Tax = 2m,
            Total = 32m,
            Items = [new ReceiptItemInput { Name = "Known", UnitPrice = 10m, TotalPrice = 10m, TaxAmount = .50m },
                new ReceiptItemInput { Name = "Unknown", UnitPrice = 10m, TotalPrice = 10m },
                new ReceiptItemInput { Name = "Exempt", UnitPrice = 10m, TotalPrice = 10m, IsTaxable = false }]
        };
        var response = await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { Receipt = receipt }, Json);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json);
        Assert.Equal(new[] { .50m, 1.50m, 0m }, result!.Receipt.Items.Select(item => item.TaxAmount));
    }
    [Fact]
    public async Task Extracted_details_do_not_replace_existing_receipt_details()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var original = new SaveReceiptRequest
        {
            MerchantName = "Original",
            Total = 10,
            Subtotal = 10,
            Items = [new ReceiptItemInput { Name = "Original item", UnitPrice = 10, TotalPrice = 10 }]
        };
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { Currency = "CAD", Receipt = original }, Json)).EnsureSuccessStatusCode();
        var replacement = new SaveReceiptRequest
        {
            MerchantName = "Replacement",
            Total = 5,
            Subtotal = 5,
            Items = [new ReceiptItemInput { Name = "Replacement item", UnitPrice = 5, TotalPrice = 5 }]
        };
        var refused = await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}/extracted", replacement, Json);
        await AssertProblem(refused, HttpStatusCode.Conflict, "RECEIPT_INVALID");
        var actual = await host.Client.GetFromJsonAsync<ReceiptInboxResponse>($"/receipts/inbox/{id}", Json);
        Assert.Equal("Original", actual!.Receipt.MerchantName);
        Assert.Equal("CAD", actual.Currency);
        Assert.Equal("Original item", Assert.Single(actual.Receipt.Items).Name);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.PutAsJsonAsync($"/receipts/inbox/{Guid.NewGuid()}/extracted", replacement, Json)).StatusCode);
    }
    [Fact]
    public async Task Receipt_merchant_can_be_selected_and_cleared_without_changing_the_source_name()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest { MerchantName = "Printed name", Total = 10, Subtotal = 10, Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 10, TotalPrice = 10 }] }
        }, Json)).EnsureSuccessStatusCode();
        var created = await host.Client.PostAsJsonAsync("/merchants", new CreateMerchantRequest { Name = "Chosen store", LogoUrl = "https://plaid-merchant-logos.plaid.com/store.png" }, Json);
        created.EnsureSuccessStatusCode();
        var merchant = await created.Content.ReadFromJsonAsync<MerchantResponse>(Json);
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            UpdateMerchant = true,
            MerchantId = merchant!.Id
        }, Json)).EnsureSuccessStatusCode();
        var saved = await host.Client.GetFromJsonAsync<ReceiptInboxResponse>($"/receipts/inbox/{id}", Json);
        Assert.Equal(merchant.Id, saved!.MerchantId);
        Assert.Equal("Chosen store", saved.MerchantDisplayName);
        Assert.Equal("https://plaid-merchant-logos.plaid.com/store.png", saved.MerchantLogoUrl);
        Assert.Equal("Printed name", saved.Receipt.MerchantName);
        (await host.Client.GetAsync($"/merchants/{merchant.Id}")).EnsureSuccessStatusCode();
        using var other = host.ClientForAnotherUser();
        Assert.Equal(HttpStatusCode.BadRequest, (await other.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            UpdateMerchant = true,
            MerchantId = merchant.Id
        }, Json)).StatusCode);
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { UpdateMerchant = true }, Json)).EnsureSuccessStatusCode();
        saved = await host.Client.GetFromJsonAsync<ReceiptInboxResponse>($"/receipts/inbox/{id}", Json);
        Assert.Null(saved!.MerchantId);
        Assert.Equal("Printed name", saved.Receipt.MerchantName);
    }

    [Fact]
    public async Task Draft_is_private_persistent_and_deletable()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var saved = await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            Currency = "CAD",
            Receipt = new()
            {
                MerchantName = "Costco",
                Total = 20,
                Subtotal = 20,
                Items = [new() { Name = "Lunch", TotalPrice = 20, UnitPrice = 20 }]
            }
        }, Json);
        saved.EnsureSuccessStatusCode();
        var rows = await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json);
        Assert.Equal("CAD", Assert.Single(rows!).Currency);
        using var other = host.ClientForAnotherUser();
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/receipts/inbox/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/receipts/inbox/{id}")).StatusCode);
        (await host.Client.DeleteAsync($"/receipts/inbox/{id}")).EnsureSuccessStatusCode();
        Assert.Empty((await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json))!);
    }
    [Fact]
    public async Task Ignored_receipt_can_be_filed_and_moves_to_added()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Store",
                Total = 20,
                Subtotal = 20,
                Items = [new ReceiptItemInput { Name = "Food", UnitPrice = 20, TotalPrice = 20 }]
            }
        }, Json)).EnsureSuccessStatusCode();
        (await host.Client.PostAsync($"/receipts/inbox/{id}/ignore", null)).EnsureSuccessStatusCode();
        var refused = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest(), Json);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&pageSize=200", Json))!.Items, row => row.Id == id);
        var result = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest
        {
            NewExpense = new CreateTransactionRequest { Name = "Food", Amount = 20, Currency = "USD", DateTime = DateTimeOffset.UtcNow }
        }, Json);
        result.EnsureSuccessStatusCode();
        Assert.DoesNotContain((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&pageSize=200", Json))!.Items, row => row.Id == id);
        Assert.Contains((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&pageSize=200", Json))!.Items, row => row.Id == id);
    }

    [Fact]
    public async Task Ignored_receipt_can_be_attached_to_an_existing_expense()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Store",
                Total = 20,
                Subtotal = 20,
                Items = [new ReceiptItemInput { Name = "Food", UnitPrice = 20, TotalPrice = 20 }]
            }
        }, Json)).EnsureSuccessStatusCode();
        (await host.Client.PostAsync($"/receipts/inbox/{id}/ignore", null)).EnsureSuccessStatusCode();
        var expense = await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = "Food",
            Amount = 20,
            Currency = "USD",
            DateTime = DateTimeOffset.UtcNow
        }, Json);
        expense.EnsureSuccessStatusCode();
        var expenseId = (await expense.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest { ExpenseId = expenseId }, Json)).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Ignored&pageSize=200", Json))!.Items, row => row.Id == id);
        Assert.Contains((await host.Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&pageSize=200", Json))!.Items, row => row.Id == id && row.ExpenseId == expenseId);
    }

    [Fact]
    public async Task Filing_is_retryable_and_preserves_existing_expense()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            Receipt = new()
            {
                MerchantName = "Store",
                Total = 20,
                Subtotal = 20,
                Items = [new() { Name = "Food", TotalPrice = 20, UnitPrice = 20 }]
            }
        }, Json)).EnsureSuccessStatusCode();
        var expense = await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = "Food",
            Amount = 20,
            Currency = "USD",
            DateTime = DateTimeOffset.UtcNow
        }, Json);
        expense.EnsureSuccessStatusCode();
        var expenseId = (await expense.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var before = await host.Client.GetStringAsync($"/transactions/{expenseId}");
        var request = new FileReceiptInboxRequest { ExpenseId = expenseId };
        (await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", request, Json)).EnsureSuccessStatusCode();
        (await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", request, Json)).EnsureSuccessStatusCode();
        Assert.Empty((await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json))!);
        var bill = await host.Client.GetFromJsonAsync<ReceiptResponse>($"/transactions/{expenseId}/receipt", Json);
        Assert.Equal(id, bill!.Id);
        Assert.Equal("Food", Assert.Single(bill.Items).Name);
    }
    [Fact]
    public async Task An_expense_with_a_receipt_is_flagged_and_cannot_receive_another()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var details = new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Store",
                PurchaseDate = today,
                Subtotal = 20m,
                Total = 20m,
                Items = [new ReceiptItemInput { Name = "Food", UnitPrice = 20m, TotalPrice = 20m }]
            }
        };
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{first}", details, Json)).EnsureSuccessStatusCode();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{second}", details, Json)).EnsureSuccessStatusCode();
        var created = await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = "Food",
            Amount = 20m,
            Currency = "USD",
            DateTime = DateTimeOffset.UtcNow
        }, Json);
        created.EnsureSuccessStatusCode();
        var expenseId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var before = await host.Client.GetFromJsonAsync<List<ReceiptExpenseCandidate>>($"/receipts/inbox/{second}/matches", Json);
        Assert.False(Assert.Single(before!, match => match.Id == expenseId).HasReceipt);
        (await host.Client.PostAsJsonAsync($"/receipts/inbox/{first}/file", new FileReceiptInboxRequest { ExpenseId = expenseId }, Json)).EnsureSuccessStatusCode();

        var after = await host.Client.GetFromJsonAsync<List<ReceiptExpenseCandidate>>($"/receipts/inbox/{second}/matches", Json);
        Assert.True(Assert.Single(after!, match => match.Id == expenseId).HasReceipt);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync($"/receipts/inbox/{second}/file", new FileReceiptInboxRequest { ExpenseId = expenseId }, Json)).StatusCode);
    }

    [Fact]
    public async Task Expense_matches_reach_two_days_before_the_purchase_and_a_week_after()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var id = Guid.NewGuid();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Store",
                PurchaseDate = day,
                Subtotal = 42m,
                Total = 42m,
                Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 42m, TotalPrice = 42m }]
            }
        }, Json)).EnsureSuccessStatusCode();
        // A week after, because an expense filed from the bank carries the day the charge
        // posted, which around a holiday can be most of a week after the purchase.
        foreach (var offset in new[] { -3, -2, 2, 3, 7, 8 })
        {
            var result = await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
            {
                Name = $"Day {offset}",
                Amount = 42m,
                Currency = "USD",
                DateTime = new DateTimeOffset(day.AddDays(offset).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            }, Json);
            result.EnsureSuccessStatusCode();
        }
        var matches = await host.Client.GetFromJsonAsync<List<ReceiptExpenseCandidate>>($"/receipts/inbox/{id}/matches", Json);
        Assert.Equal(new[] { "Day -2", "Day 2", "Day 3", "Day 7" }, matches!.Select(match => match.Name).OrderBy(name => name).ToArray());
    }

    /// <summary>
    /// More than two days out the same total is weaker evidence, so another merchant rules an
    /// expense out and the receipt's own merchant puts it first.
    /// </summary>
    [Fact]
    public async Task Past_two_days_the_merchant_decides_which_expenses_can_match()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        async Task<Guid> Merchant(string name) =>
            (await (await host.Client.PostAsJsonAsync("/merchants", new CreateMerchantRequest { Name = name }, Json))
                .Content.ReadFromJsonAsync<MerchantResponse>(Json))!.Id;
        var walmart = await Merchant("Walmart");
        var target = await Merchant("Target");

        var id = Guid.NewGuid();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest
        {
            UpdateMerchant = true,
            MerchantId = walmart,
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Walmart",
                PurchaseDate = day,
                Subtotal = 147.83m,
                Total = 147.83m,
                Items = [new ReceiptItemInput { Name = "Turkey", UnitPrice = 147.83m, TotalPrice = 147.83m }]
            }
        }, Json)).EnsureSuccessStatusCode();

        foreach (var (name, offset, merchant) in new (string, int, Guid?)[]
                 {
                     ("Typed, five days on", 5, null),
                     ("Target, next day", 1, target),
                     ("Target, five days on", 5, target),
                     ("Walmart, five days on", 5, walmart)
                 })
        {
            (await host.Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
            {
                Name = name,
                Amount = 147.83m,
                Currency = "USD",
                MerchantId = merchant,
                DateTime = new DateTimeOffset(day.AddDays(offset).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            }, Json)).EnsureSuccessStatusCode();
        }

        var matches = await host.Client.GetFromJsonAsync<List<ReceiptExpenseCandidate>>($"/receipts/inbox/{id}/matches", Json);
        Assert.Equal(["Walmart, five days on", "Target, next day", "Typed, five days on"],
            matches!.Select(match => match.Name));
    }

    [Fact]
    public async Task Creating_from_a_draft_is_retryable_and_refuses_currency_mismatch_atomically()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { Currency = "CAD", Receipt = new() { MerchantName = "Store", Subtotal = 10, Total = 10, Items = [new() { Name = "Item", UnitPrice = 10, TotalPrice = 10 }] } }, Json)).EnsureSuccessStatusCode();
        var input = new CreateTransactionRequest { Name = "Receipt purchase", Amount = 10, Currency = "USD", DateTime = DateTimeOffset.UtcNow };
        var refused = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest { NewExpense = input }, Json);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Single((await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json))!);
        input.Currency = "CAD";
        var request = new FileReceiptInboxRequest { NewExpense = input };
        var first = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", request, Json);
        first.EnsureSuccessStatusCode();
        var firstBody = await first.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json);
        var retry = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", request, Json);
        retry.EnsureSuccessStatusCode();
        Assert.Equal(firstBody!.ExpenseId, (await retry.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json))!.ExpenseId);
    }
    [Fact]
    public async Task Inbox_errors_use_the_standard_problem_contract()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var missing = await host.Client.GetAsync($"/receipts/inbox/{id}");
        await AssertProblem(missing, HttpStatusCode.NotFound, "INBOX_RECEIPT_NOT_FOUND");
        var invalid = await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new
        {
            currency = (string?)null
        }, Json);
        await AssertProblem(invalid, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { Receipt = new() { MerchantName = "Store", Subtotal = 10, Total = 10, Items = [new() { Name = "Item", UnitPrice = 10, TotalPrice = 10 }] } }, Json)).EnsureSuccessStatusCode();
        var destination = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest(), Json);
        await AssertProblem(destination, HttpStatusCode.BadRequest, "RECEIPT_INVALID");
        var mismatch = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest
        {
            NewExpense = new() { Name = "Purchase", Currency = "CAD", Amount = 10, DateTime = DateTimeOffset.UtcNow }
        }, Json);
        await mismatch.Content.LoadIntoBufferAsync();
        await AssertProblem(mismatch, HttpStatusCode.Conflict, "CURRENCY_MISMATCH");
        var body = JsonSerializer.Deserialize<JsonElement>(await mismatch.Content.ReadAsStringAsync());
        Assert.Equal("USD", body.GetProperty("receiptCurrency").GetString());
        Assert.Equal("CAD", body.GetProperty("expenseCurrency").GetString());
    }

    [Fact]
    public async Task Empty_drafts_are_refused_without_creating_an_inbox_entry()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        foreach (var input in new[] { new SaveReceiptInboxRequest(), new SaveReceiptInboxRequest { Receipt = null } })
        {
            var response = await host.Client.PutAsJsonAsync($"/receipts/inbox/{Guid.NewGuid()}", input, Json);
            await AssertProblem(response, HttpStatusCode.BadRequest, "RECEIPT_INVALID");
        }
        Assert.Empty((await host.Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json))!);
    }
    [Fact]
    public async Task Creating_expense_with_a_receipt_keeps_the_original_draft_identity()
    {
        await using var host = await ApiEndpointHost.StartAsync();
        var id = Guid.NewGuid();
        var bill = new SaveReceiptRequest
        {
            MerchantName = "Store",
            Subtotal = 10,
            Total = 10,
            Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 10, TotalPrice = 10 }]
        };
        (await host.Client.PutAsJsonAsync($"/receipts/inbox/{id}", new SaveReceiptInboxRequest { Receipt = bill }, Json)).EnsureSuccessStatusCode();
        var response = await host.Client.PostAsJsonAsync($"/receipts/inbox/{id}/file", new FileReceiptInboxRequest
        {
            NewExpense = new CreateTransactionRequest { Name = "Store", Amount = 10, DateTime = DateTimeOffset.UtcNow, Receipt = bill }
        }, Json);
        response.EnsureSuccessStatusCode();
        var filed = await response.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json);
        Assert.NotNull(filed?.ExpenseId);
        var saved = await host.Client.GetFromJsonAsync<ReceiptResponse>($"/transactions/{filed!.ExpenseId}/receipt", Json);
        Assert.Equal(id, saved!.Id);
        Assert.Equal("Item", Assert.Single(saved.Items).Name);
    }
    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
        Assert.Equal("https://groupsplit.app/errors/" + code.ToLowerInvariant().Replace('_', '-'), body.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("traceId").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("instance").GetString()));
    }
}
