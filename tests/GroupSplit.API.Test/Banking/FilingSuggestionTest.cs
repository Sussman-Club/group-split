using System.Text.Json;
using GroupSplit.API.Services;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services.Banking;
using GroupSplit.API.Services.Banking.Suggestions;
using GroupSplit.API.Test.Base;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Banking;

/// <summary>
/// The classifier that suggests a group and category for an imported row (#437). The model
/// is faked: what is pinned here is what it is asked, and what of its answer survives --
/// never a destination the person cannot file into, never a guess it is unsure of, and
/// never a suggestion on a row that could already be recorded.
/// </summary>
public class FilingSuggestionTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private readonly FakeBankConnector _bank = new();
    private readonly FakeDecisionClient _model = new();

    private bool _configured = true;
    private int? _modelCallLimit;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IInboxService Inbox => GetService<IInboxService>();

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.AddKeyedSingleton<IBankConnector>(FakeBankConnector.Name, _bank);
        services.AddSingleton<IDecisionClient>(_model);
        services.Configure<ApiRateLimits>(options => { if (_modelCallLimit is { } limit) { options.SuggestionModelCalls.PermitLimit = limit; } });
        services.Configure<FilingSuggestionOptions>(options =>
        {
            if (!_configured)
            {
                return;
            }

            options.Deployment = "Decision-1";
            options.Endpoint = new Uri("https://decision.test/");
            options.Key = "test-key";
        });
    }

    [Fact]
    public async Task Cached_suggestions_remain_available_after_model_call_limit_is_reached()
    {
        _modelCallLimit = 1;
        var (group, _) = await Home();
        _model.Answer("Home · Groceries", .9);
        var request = new SuggestReceiptFilingRequest
        {
            GroupId = group.Id,
            Currency = "USD",
            Receipt = new SaveReceiptRequest { MerchantName = "Shop", Total = 12m, Items = [new ReceiptItemInput { Name = "Milk" }] }
        };
        var service = GetService<IFilingSuggester>();
        Assert.NotNull(await service.SuggestReceipt(request, Ct));
        Assert.NotNull(await service.SuggestReceipt(request, Ct));
        Assert.Null(await service.SuggestReceipt(request with
        {
            Receipt = request.Receipt with
            {
                Total = 24m
            }
        }, Ct));
        Assert.Single(_model.Asked);
    }

    [Fact]
    public async Task Receipt_suggestions_are_limited_to_the_selected_group_and_do_not_import_a_row()
    {
        var (group, groceries) = await Home();
        _model.Answer("Home · Groceries", 0.9);
        var before = await GetService<GroupSplit.Data.AppDbContext>().Set<BankTransaction>().CountAsync(Ct);
        var suggestion = await GetService<IFilingSuggester>().SuggestReceipt(new SuggestReceiptFilingRequest
        {
            GroupId = group.Id,
            Currency = "USD",
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Corner shop",
                Total = 12m,
                Items = [new ReceiptItemInput { Name = "Milk" }]
            }
        }, Ct);
        Assert.NotNull(suggestion);
        Assert.Equal(groceries, suggestion.CategoryId);
        Assert.DoesNotContain(Assert.Single(_model.Asked).Options.Keys, label => label.StartsWith("Personal"));
        Assert.Equal(before, await GetService<GroupSplit.Data.AppDbContext>().Set<BankTransaction>().CountAsync(Ct));
    }

    [Fact]
    public async Task An_expense_typed_by_hand_is_classified_from_its_name_and_note_within_the_chosen_group()
    {
        var (group, groceries) = await Home();
        _model.Answer("Home · Groceries", 0.9);

        var suggestion = await GetService<IFilingSuggester>().SuggestExpense(new SuggestExpenseFilingRequest
        {
            Name = "Weekly shop",
            Description = "milk, eggs and bread",
            Amount = 42m,
            Currency = "USD",
            GroupId = group.Id
        }, Ct);

        Assert.NotNull(suggestion);
        Assert.Equal(groceries, suggestion.CategoryId);
        var asked = Assert.Single(_model.Asked);
        Assert.Contains("Weekly shop", asked.State);
        Assert.Contains("milk, eggs and bread", asked.State);
        Assert.DoesNotContain(asked.Options.Keys, label => label.StartsWith("Personal"));
    }

    [Fact]
    public async Task A_different_note_is_a_new_question_and_an_empty_name_is_none()
    {
        var (group, _) = await Home();
        _model.Answer("Home · Groceries", 0.9);
        var request = new SuggestExpenseFilingRequest { Name = "Weekly shop", Amount = 42m, Currency = "USD", GroupId = group.Id };
        var service = GetService<IFilingSuggester>();

        Assert.NotNull(await service.SuggestExpense(request, Ct));
        Assert.NotNull(await service.SuggestExpense(request, Ct));
        Assert.NotNull(await service.SuggestExpense(request with { Description = "for the party" }, Ct));
        Assert.Null(await service.SuggestExpense(request with { Name = "  " }, Ct));

        Assert.Equal(2, _model.Asked.Count);
    }

    [Fact]
    public async Task Receipt_suggestions_cache_the_spending_facts_and_refresh_when_the_amount_changes()
    {
        var (group, _) = await Home();
        _model.Answer("Home · Groceries", .9);
        var request = new SuggestReceiptFilingRequest
        {
            GroupId = group.Id,
            Currency = "USD",
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Corner shop",
                Total = 12m,
                Items = [new ReceiptItemInput { Name = "Milk" }]
            }
        };
        var service = GetService<IFilingSuggester>();
        Assert.NotNull(await service.SuggestReceipt(request, Ct));
        Assert.NotNull(await service.SuggestReceipt(request, Ct));
        Assert.Single(_model.Asked);
        Assert.NotNull(await service.SuggestReceipt(request with
        {
            Receipt = request.Receipt with
            {
                Total = 24m
            }
        }, Ct));
        Assert.Equal(2, _model.Asked.Count);
    }

    [Fact]
    public async Task Suggests_the_group_and_category_the_model_picks()
    {
        var (group, groceries) = await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        var suggestion = Assert.Single(await Suggest(row));

        Assert.Equal(row.Id, suggestion.BankTransactionId);
        Assert.Equal(group.Id, suggestion.GroupId);
        Assert.Equal(groceries, suggestion.CategoryId);
        Assert.False(suggestion.IsPersonal);
        Assert.Equal("Home · Groceries", suggestion.Destination);
        Assert.Equal(0.9, suggestion.Confidence);
    }

    [Fact]
    public async Task A_rule_no_category_divides_by_is_offered_and_suggested_without_a_category()
    {
        var (group, _) = await Home();
        var gym = await GymRule(group.Id);
        var row = await Row(30m);
        _model.Answer("Home · rule Ana's gym", 0.9);

        var suggestion = Assert.Single(await Suggest(row));

        Assert.Equal(group.Id, suggestion.GroupId);
        Assert.Null(suggestion.CategoryId);
        Assert.Equal(gym, suggestion.SplitRuleId);
        Assert.Equal("Home · Ana's gym", suggestion.Destination);
        // Groceries' own rule comes with the category, and built-in rules are never offered.
        var asked = Assert.Single(_model.Asked);
        Assert.Equal(["Home · rule Ana's gym"], asked.Options.Keys.Where(option => option.Contains(" · rule ")));
    }

    [Fact]
    public async Task A_rule_a_bills_lines_divide_by_is_not_offered()
    {
        var (group, _) = await Home();
        var lines = await GymRule(group.Id, "Items: Ana");
        var version = await DbContext.Set<SplitRuleVersion>().SingleAsync(v => v.SplitRuleId == lines, Ct);
        var receipt = new Receipt { OwnerUserId = GetService<ICurrentUser>().User.Id, Currency = "USD", Subtotal = 5m, Total = 5m };
        receipt.Items.Add(new ReceiptItem { Name = "Milk", NormalizedName = "milk", UnitPrice = 5m, TotalPrice = 5m, SplitRuleVersionId = version.Id });
        DbContext.Add(receipt);
        await DbContext.SaveChangesAsync(Ct);
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        await Suggest(row);

        var asked = Assert.Single(_model.Asked);
        Assert.DoesNotContain(asked.Options.Keys, option => option.Contains("Items: Ana"));
    }

    [Fact]
    public async Task Accepting_a_rule_suggestion_files_by_that_rule_and_no_category()
    {
        var (group, _) = await Home();
        await GymRule(group.Id);
        var row = await Row(30m);
        _model.Answer("Home · rule Ana's gym", 0.9);

        var suggestion = Assert.Single(await Suggest(row));
        var expense = await Inbox.File(row.Id, new FileBankTransactionRequest
        {
            GroupId = suggestion.GroupId,
            CategoryId = suggestion.CategoryId,
            SplitRuleId = suggestion.SplitRuleId
        }, Ct);

        Assert.Null(expense.CategoryId);
        var split = Assert.Single(await DbContext.Set<TransactionSplit>().Where(split => split.TransactionId == expense.Id).ToListAsync(Ct));
        Assert.Equal(GetService<ICurrentUser>().User.Id, split.UserId);
    }

    [Fact]
    public async Task An_earlier_charge_filed_by_a_rule_alone_is_given_as_evidence()
    {
        var (group, _) = await Home();
        var gym = await GymRule(group.Id);
        var lidl = await Merchant("Lidl");

        var earlier = await Row(18m, providerId: "earlier", date: new DateOnly(2026, 8, 1), merchant: lidl);
        await Inbox.File(earlier.Id, new FileBankTransactionRequest { GroupId = group.Id, SplitRuleId = gym }, Ct);

        var row = await Row(30m, merchant: lidl);
        _model.Answer("Home · rule Ana's gym", 0.9);

        await Suggest(row);

        var asked = Assert.Single(_model.Asked);
        Assert.Contains("Home · rule Ana's gym: 1 of the last 1", asked.State);
    }

    [Fact]
    public async Task Every_option_is_somewhere_the_person_can_file_and_cannot_tell_is_one_of_them()
    {
        await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        await Suggest(row);

        var asked = Assert.Single(_model.Asked);
        Assert.Contains("Home · Groceries", asked.Options.Keys);
        Assert.Contains(FilingSuggester.CannotTell, asked.Options.Keys);
    }

    [Fact]
    public async Task An_answer_that_was_not_offered_is_dropped()
    {
        await Home();
        var row = await Row(30m);
        _model.Answer("Somebody Else's · Holiday", 0.99);

        Assert.Empty(await Suggest(row));
    }

    [Fact]
    public async Task Cannot_tell_is_no_suggestion()
    {
        await Home();
        var row = await Row(30m);
        _model.Answer(FilingSuggester.CannotTell, 0.95);

        Assert.Empty(await Suggest(row));
    }

    [Fact]
    public async Task An_answer_below_the_threshold_is_treated_as_abstaining()
    {
        await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.4);

        Assert.Empty(await Suggest(row));
    }

    [Fact]
    public async Task A_row_that_could_already_be_recorded_gets_none_and_the_model_is_not_asked()
    {
        await Home();

        // Typed in by hand: an expense filed from another bank row is that row's, and is
        // never offered as a duplicate of this one.
        await GetService<ITransactionService>().Create(new CreateTransactionRequest
        {
            Name = "Lidl",
            Amount = 30m,
            DateTime = new DateTime(2026, 9, 1, 20, 30, 0, DateTimeKind.Utc)
        }, Ct);

        var again = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        Assert.Empty(await Suggest(again));
        Assert.Empty(_model.Asked);
    }

    [Fact]
    public async Task Money_coming_in_is_not_asked_about()
    {
        await Home();
        var refund = await Row(-12m);
        _model.Answer("Home · Groceries", 0.9);

        Assert.Empty(await Suggest(refund));
        Assert.Empty(_model.Asked);
    }

    [Fact]
    public async Task A_group_in_another_currency_is_not_offered()
    {
        await Home();
        var row = await Row(30m, currency: "EUR");
        _model.Answer("Home · Groceries", 0.9);

        await Suggest(row);

        // Asked only if the personal group has categories; either way, Home is not offered.
        Assert.DoesNotContain(_model.Asked, asked => asked.Options.ContainsKey("Home · Groceries"));
    }

    [Fact]
    public async Task What_earlier_charges_from_the_merchant_became_is_given_as_evidence()
    {
        var (group, groceries) = await Home();
        var lidl = await Merchant("Lidl");

        var earlier = await Row(18m, providerId: "earlier", date: new DateOnly(2026, 8, 1), merchant: lidl);
        await Inbox.File(earlier.Id, new FileBankTransactionRequest { GroupId = group.Id, CategoryId = groceries }, Ct);

        var row = await Row(30m, merchant: lidl);
        _model.Answer("Home · Groceries", 0.9);

        await Suggest(row);

        var asked = Assert.Single(_model.Asked);
        Assert.Contains("Home · Groceries: 1 of the last 1", asked.State);
    }

    /// <summary>
    /// A merchant's history goes to the model, counted, and the model is told that a
    /// consistent history is the household's habit for that merchant, to follow even when
    /// no destination's name describes the purchase. It used to abstain on a pizza with no
    /// dining category on offer though every earlier order had been filed the same way.
    /// </summary>
    [Fact]
    public async Task A_merchants_consistent_history_is_given_to_the_model_as_its_strongest_evidence()
    {
        var (group, groceries) = await Home();
        var lidl = await Merchant("Lidl");
        foreach (var (amount, day) in new[] { (18m, 1), (22m, 8), (31m, 15) })
        {
            var earlier = await Row(amount, providerId: $"earlier-{day}", date: new DateOnly(2026, 8, day), merchant: lidl);
            await Inbox.File(earlier.Id, new FileBankTransactionRequest { GroupId = group.Id, CategoryId = groceries }, Ct);
        }

        var row = await Row(30m, merchant: lidl);
        _model.Answer("Home · Groceries", 0.9);

        var suggestion = Assert.Single(await Suggest(row));

        Assert.Equal(groceries, suggestion.CategoryId);
        var asked = Assert.Single(_model.Asked);
        Assert.Contains("Home · Groceries: 3 of the last 3", asked.State);
        Assert.Contains("habit for the merchant", asked.Instructions);
    }

    [Fact]
    public async Task Earlier_filings_that_disagree_are_left_to_the_model_as_evidence()
    {
        var (group, groceries) = await Home();
        var household = await CreateEvenCategory(group.Id, "Household");
        var lidl = await Merchant("Lidl");
        foreach (var (category, day) in new[] { (groceries, 1), (groceries, 8), (household, 15) })
        {
            var earlier = await Row(18m + day, providerId: $"earlier-{day}", date: new DateOnly(2026, 8, day), merchant: lidl);
            await Inbox.File(earlier.Id, new FileBankTransactionRequest { GroupId = group.Id, CategoryId = category }, Ct);
        }

        var row = await Row(30m, merchant: lidl);
        _model.Answer("Home · Household", 0.9);

        var suggestion = Assert.Single(await Suggest(row));

        Assert.Equal(household, suggestion.CategoryId);
        Assert.Contains("Home · Groceries: 2 of the last 3", Assert.Single(_model.Asked).State);
    }

    /// <summary>
    /// In a shared group the other members' filings say as much about where a merchant goes
    /// as the caller's own, and the caller can read them all.
    /// </summary>
    [Fact]
    public async Task What_another_member_filed_at_the_merchant_is_given_as_evidence()
    {
        var group = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Home" }, Ct);
        var other = await CreateNewUser();
        await JoinGroup(group.Id, other);
        var groceries = await CreateEvenCategory(group.Id, "Groceries");
        var lidl = await Merchant("Lidl");

        await GetService<ITransactionService>().Create(new CreateTransactionRequest
        {
            Name = "Weekly shop",
            Amount = 41m,
            DateTime = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero),
            GroupId = group.Id,
            PaidByUserId = other.Id,
            CategoryId = groceries,
            MerchantId = lidl.Id
        }, Ct);

        var row = await Row(30m, merchant: lidl);
        _model.Answer("Home · Groceries", 0.9);

        await Suggest(row);

        Assert.Contains("Home · Groceries: 1 of the last 1", Assert.Single(_model.Asked).State);
    }

    [Fact]
    public async Task The_receipt_read_for_the_row_is_given_as_evidence()
    {
        await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        await Inbox.Suggest(new SuggestFilingsRequest
        {
            Rows =
            [
                new SuggestFilingRow
                {
                    Id = row.Id,
                    Receipt = new FilingReceipt { MerchantName = "LIDL", Items = ["Nappies", "Whole milk"] }
                }
            ]
        }, Ct);

        var asked = Assert.Single(_model.Asked);
        Assert.Contains("Nappies", asked.State);
        Assert.Contains("Whole milk", asked.State);
    }

    [Fact]
    public async Task A_description_is_sent_with_the_option_when_one_is_set()
    {
        var (group, groceries) = await Home();
        var category = await DbContext.Set<Category>().SingleAsync(candidate => candidate.Id == groceries, Ct);
        group.Description = "The flat we share near the station";
        category.Description = "Food and household supplies";
        await DbContext.SaveChangesAsync(Ct);
        var row = await Row(30m);
        _model.Answer("Home � Groceries", 0.9);

        await Suggest(row);

        var asked = Assert.Single(_model.Asked);
        var options = asked.Options.Values;
        Assert.Contains(options, option => option.Contains("The flat we share near the station"));
        Assert.Contains(options, option => option.Contains("Food and household supplies"));
        Assert.Contains("Give substantial weight", asked.Instructions);
        Assert.Contains("group description and category description", asked.Instructions);
        Assert.Contains("outweigh", asked.Instructions);
    }

    [Fact]
    public async Task The_same_inputs_are_answered_from_the_cache()
    {
        await Home();
        var row = await Row(30m);
        _model.Answer("Home � Groceries", 0.9);

        await Suggest(row);
        await Suggest(row);

        Assert.Single(_model.Asked);
    }

    [Fact]
    public async Task Changing_a_destination_description_gets_a_fresh_answer()
    {
        var (_, groceries) = await Home();
        var row = await Row(30m);
        _model.Answer("Home � Groceries", 0.9);

        await Suggest(row);
        var category = await DbContext.Set<Category>().SingleAsync(candidate => candidate.Id == groceries, Ct);
        category.Description = "Food for everybody in the flat";
        await DbContext.SaveChangesAsync(Ct);
        await Suggest(row);

        Assert.Equal(2, _model.Asked.Count);
    }

    [Fact]
    public async Task Member_names_never_go_to_the_model()
    {
        var (group, _) = await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        await Suggest(row);

        var asked = Assert.Single(_model.Asked);
        var everything = asked.State + string.Join(" ", asked.Options.Values);

        var members = await DbContext.Set<Data.Entities.User>()
            .Where(user => user.Groups.Any(g => g.Id == group.Id))
            .ToListAsync(Ct);

        Assert.NotEmpty(members);

        foreach (var name in members.SelectMany(user => new[] { user.FirstName, user.LastName, user.Email }).OfType<string>())
        {
            Assert.DoesNotContain(name, everything);
        }
    }

    [Fact]
    public async Task A_failed_call_is_no_suggestion_rather_than_an_error()
    {
        await Home();
        var row = await Row(30m);
        _model.Fail();

        Assert.Empty(await Suggest(row));
    }

    [Fact]
    public async Task A_failed_call_is_not_cached()
    {
        await Home();
        var row = await Row(30m);
        _model.Fail();

        Assert.Empty(await Suggest(row));

        _model.AnswerWithFirstOption(0.9);
        Assert.Single(await Suggest(row));
        Assert.Equal(2, _model.Asked.Count);
    }

    [Fact]
    public async Task With_no_model_configured_nothing_is_asked()
    {
        _configured = false;
        await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        Assert.Empty(await Suggest(row));
        Assert.Empty(_model.Asked);
    }

    [Fact]
    public async Task Somebody_elses_row_gets_nothing()
    {
        await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        await CreateNewUser();
        using var scope = ServiceProvider.CreateScope();
        await InitializeCurrentUser(scope.ServiceProvider);
        var stranger = scope.ServiceProvider.GetRequiredService<IInboxService>();

        Assert.Empty(await stranger.Suggest(new SuggestFilingsRequest { Rows = [new SuggestFilingRow { Id = row.Id }] }, Ct));
    }

    [Fact]
    public async Task Accepting_a_suggestion_files_exactly_as_picking_it_by_hand_would()
    {
        var (group, groceries) = await Home();
        var row = await Row(30m);
        _model.Answer("Home · Groceries", 0.9);

        var suggestion = Assert.Single(await Suggest(row));
        var expense = await Inbox.File(row.Id, new FileBankTransactionRequest
        {
            GroupId = suggestion.GroupId,
            CategoryId = suggestion.CategoryId
        }, Ct);

        Assert.Equal(group.Id, expense.GroupId);
        Assert.Equal(groceries, expense.CategoryId);
        Assert.Equal(2, await DbContext.Set<TransactionSplit>().CountAsync(split => split.TransactionId == expense.Id, Ct));
    }

    private Task<IReadOnlyList<FilingSuggestionResponse>> Suggest(BankTransaction row) =>
        Inbox.Suggest(new SuggestFilingsRequest { Rows = [new SuggestFilingRow { Id = row.Id }] }, Ct);

    /// <summary>A two-person group with an evenly divided Groceries category.</summary>
    private async Task<(Data.Entities.Group Group, Guid Groceries)> Home()
    {
        var group = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Home" }, Ct);
        await JoinGroup(group.Id, await CreateNewUser());

        return (group, await CreateEvenCategory(group.Id, "Groceries"));
    }

    /// <summary>A rule the group wrote for itself that no category divides by: all on the caller.</summary>
    private async Task<Guid> GymRule(Guid groupId, string name = "Ana's gym")
    {
        var rule = await GetService<ISplitRuleService>().Create(new CreateSplitRuleRequest
        {
            GroupId = groupId,
            Name = name,
            Definition = new PercentSplitRuleDto
            {
                Percentages = new Dictionary<Guid, decimal> { [GetService<ICurrentUser>().User.Id] = 100 }
            }
        }, Ct);

        return rule.Id;
    }

    private async Task<Merchant> Merchant(string name)
    {
        var merchant = new Merchant { Name = name, NormalizedName = name.ToLowerInvariant(), FirstSeenAt = DateTimeOffset.UtcNow };
        DbContext.Add(merchant);
        await DbContext.SaveChangesAsync(Ct);
        return merchant;
    }

    /// <summary>One imported row on the caller's own connection, waiting in the inbox.</summary>
    private async Task<BankTransaction> Row(decimal amount, string currency = "USD", string providerId = "t1",
        DateOnly? date = null, Merchant? merchant = null)
    {
        var me = GetService<ICurrentUser>().User;

        var connection = await DbContext.Set<BankConnection>()
            .Include(candidate => candidate.Accounts)
            .FirstOrDefaultAsync(candidate => candidate.UserId == me.Id, Ct);

        if (connection is null)
        {
            connection = new BankConnection
            {
                User = me,
                Provider = FakeBankConnector.Name,
                ProviderItemId = $"item-{Guid.NewGuid():N}",
                InstitutionName = "Fake Bank",
                AccessTokenCiphertext = GetService<IAccessTokenProtector>().Protect(FakeBankConnector.AccessToken),
                LinkedAt = DateTimeOffset.UtcNow
            };

            connection.Accounts.Add(new LinkedAccount { ProviderAccountId = "acc-1", Name = "Everyday", Type = "depository" });

            DbContext.Add(connection);
            await DbContext.SaveChangesAsync(Ct);
        }

        var row = new BankTransaction
        {
            Account = connection.Accounts.First(),
            ProviderTransactionId = providerId,
            Date = date ?? new DateOnly(2026, 9, 1),
            Amount = amount,
            Currency = currency,
            Description = "LIDL 1234",
            MerchantName = merchant?.Name ?? "Lidl",
            Merchant = merchant,
            ProviderCategory = "FOOD_AND_DRINK",
            RawJson = "{}",
            ImportedAt = DateTimeOffset.UtcNow
        };

        DbContext.Add(row);
        await DbContext.SaveChangesAsync(Ct);

        return row;
    }

    /// <summary>
    /// Answers with whatever it was told to, and keeps what it was asked -- the state as the
    /// JSON the real client would send, so a test can look for a word in it.
    /// </summary>
    private sealed class FakeDecisionClient : IDecisionClient
    {
        /// <summary>Unescaped, so "Home · Groceries" can be looked for as written.</summary>
        private static readonly JsonSerializerOptions Readable = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private DecisionAnswer? _answer;
        private bool _fail;
        private double? _firstOptionConfidence;

        public List<(string State, IReadOnlyDictionary<string, string> Options, string Instructions)> Asked { get; } = [];

        public void Answer(string choice, double confidence)
        {
            _fail = false;
            _firstOptionConfidence = null;
            _answer = new DecisionAnswer(choice, confidence);
        }

        public void AnswerWithFirstOption(double confidence)
        {
            _fail = false;
            _answer = null;
            _firstOptionConfidence = confidence;
        }

        public void Fail() => _fail = true;

        public Task<DecisionAnswer?> ChooseAsync(
            object state, string instructions, IReadOnlyDictionary<string, string> options, CancellationToken ct = default)
        {
            lock (Asked)
            {
                Asked.Add((JsonSerializer.Serialize(state, Readable), options, instructions));
            }

            return _fail
                ? Task.FromException<DecisionAnswer?>(new HttpRequestException("model unavailable"))
                : Task.FromResult(_firstOptionConfidence is { } confidence
                    ? new DecisionAnswer(options.Keys.First(choice => choice != FilingSuggester.CannotTell), confidence)
                    : _answer);
        }
    }
}
