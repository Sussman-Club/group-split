using AngleSharp.Dom;
using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.App.Shared.Services.Users;
using GroupSplit.Shared;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson.Operations;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

public class UpdateTransactionDialogTest : ComponentTest
{
    private static readonly Guid GroupId = Guid.NewGuid();
    private static readonly Guid FoodCategoryId = Guid.NewGuid();
    private static readonly Guid RentCategoryId = Guid.NewGuid();
    private static readonly Guid MeId = Guid.NewGuid();
    private static readonly Guid DanielId = Guid.NewGuid();

    private readonly Mock<IGroupsClient> _groups = new();
    private readonly Mock<ITransactionsClient> _transactions = new();
    private readonly Mock<ICategoriesClient> _categories = new();
    private readonly Mock<ISplitRuleCommands> _splitRules = new();
    private readonly Mock<IMerchantsClient> _merchants = new();
    private readonly Mock<ITransactionCommands> _commands = new();
    private readonly Mock<IUserLogin> _login = new();

    public UpdateTransactionDialogTest()
    {
        _login.SetupGet(l => l.User).Returns(new UserInfo(MeId, "Ana", "Benitez", "ana@example.com"));

        _groups
            .Setup(g => g.GetGroupsAsync(null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GroupResponse(GroupId, "Trip", 2)]);

        _groups
            .Setup(g => g.GetGroupsAsAsyncEnumerable(null, null, null, It.IsAny<CancellationToken>()))
            .Returns(() => new[] { new GroupResponse(GroupId, "Trip", 2) }.ToAsyncEnumerable());

        _groups
            .Setup(g => g.GetGroupMembersAsync(GroupId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new UserInfo(MeId, "Ana", "Benitez", "ana@example.com"),
                new UserInfo(DanielId, "Daniel", "Jones", "daniel@example.com")
            ]);

        _groups
            .Setup(g => g.GetGroupMembersAsAsyncEnumerable(GroupId, It.IsAny<CancellationToken>()))
            .Returns(() => new[]
            {
                new UserInfo(MeId, "Ana", "Benitez", "ana@example.com"),
                new UserInfo(DanielId, "Daniel", "Jones", "daniel@example.com")
            }.ToAsyncEnumerable());

        // Any other group -- the personal one a personal expense reads its categories
        // from -- has none, rather than the mock's null.
        _categories
            .Setup(c => c.GetCategoriesAsync(It.IsAny<Guid>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _categories
            .Setup(c => c.GetCategoriesAsAsyncEnumerable(It.IsAny<Guid>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(() => AsyncEnumerable.Empty<CategoryResponse>());

        _categories
            .Setup(c => c.GetCategoriesAsync(GroupId, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CategoryResponse(FoodCategoryId, GroupId, "Food", null, null)]);

        _categories
            .Setup(c => c.GetCategoriesAsAsyncEnumerable(GroupId, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(() => new[] { new CategoryResponse(FoodCategoryId, GroupId, "Food", null, null) }.ToAsyncEnumerable());

        _merchants
            .Setup(m => m.GetMerchantsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _commands.Setup(c => c.PreviewUpdateAsync(It.IsAny<Guid>(), It.IsAny<UpdateTransactionRequest>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, UpdateTransactionRequest request, bool redivide, CancellationToken token) =>
                new SplitPreviewResponse([new TransactionSplitResponse(MeId, "Ana Benitez", request.Amount)], null));

        Services.AddSingleton(_groups.Object);
        Services.AddSingleton(_transactions.Object);
        Services.AddSingleton(_categories.Object);
        Services.AddSingleton(_splitRules.Object);
        Services.AddSingleton(_merchants.Object);
        Services.AddSingleton(_login.Object);

        // The merchant picker reaches the API through the real command over a mocked
        // client, the way GroupSplitsTabTest does.
        Services.AddSingleton<IMerchantCommands, MerchantCommands>();

        // The transaction commands are mocked rather than real, and not for convenience:
        // TransactionCommands takes IDialogService, which MudBlazor registers as scoped, so
        // a singleton registration of it cannot be constructed at all -- the dialog then
        // fails to render and the test reads as an empty page rather than as a container
        // error. What this test wants from it is one method anyway.
        Services.AddScoped(_ => _commands.Object);
    }

    /// <summary>
    /// Nothing, now that there is nowhere to go.
    /// </summary>
    /// <remarks>
    /// The dialog was two steps and this pressed Next to reach the division. It is one
    /// screen: the division is under the amount that decides it. The call survives as a
    /// no-op so that each test still says where in the flow it is standing, and so that the
    /// diff that collapsed the steps did not also rewrite twelve unrelated tests.
    /// </remarks>
    private static Task ToSplitStepAsync(IRenderedComponent<MudDialogProvider> provider) =>
        Task.CompletedTask;

    /// <summary>Opens one chip's picker, which is where its control now lives.</summary>
    private static async Task OpenChipAsync(IRenderedComponent<MudDialogProvider> provider, string label)
    {
        var chip = provider.FindAll("button.gs-expense-chip")
            .First(candidate => candidate.GetAttribute("aria-label")!
                .Contains(label, StringComparison.Ordinal));

        _ = chip.ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() => Assert.True(provider.FindComponents<ExpenseChoiceDialog>().Count > 0
            || provider.FindComponents<ExpenseDetailsChoiceDialog>().Count > 0));
    }

    private static Task UseSelectionAsync(IRenderedComponent<MudDialogProvider> provider) =>
        provider.FindAll("button").Single(button => button.TextContent.Trim() == "Use selection")
            .ClickAsync(new MouseEventArgs());

    private static async Task ReviewAndConfirmAsync(IRenderedComponent<MudDialogProvider> provider)
    {
        var submission = provider.FindAll("button").First(button => button.TextContent.Trim() == "Review changes")
            .ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() => Assert.True(submission.IsCompleted || provider.FindComponents<ExpenseReviewDialog>().Count > 0));
        if (provider.FindComponents<ExpenseReviewDialog>().Count > 0)
        {
            var confirm = provider.FindAll("button").Single(button => button.TextContent.Trim() == "Confirm changes");
            Assert.False(confirm.HasAttribute("disabled"), "The test submitted an unchanged expense; no patch should be sent.");
            await confirm.ClickAsync(new MouseEventArgs());
        }
        await submission.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference DialogRef)> OpenAsync(
        TransactionResponse original)
    {
        var provider = Render<MudDialogProvider>();

        var parameters = new DialogParameters<UpdateTransactionDialog>
        {
            { dialog => dialog.Original, original }
        };

        IDialogReference? dialogRef = null;
        await provider.InvokeAsync(async () =>
        {
            dialogRef = await Services.GetRequiredService<IDialogService>()
                .ShowAsync<UpdateTransactionDialog>("Edit Transaction", parameters);
        });

        return (provider, dialogRef!);
    }

    /// <summary>
    /// An expense paid for by somebody who has since left names them as its payer, marked as
    /// gone. They are not one of the group's members, which is where the picker used to look,
    /// so the chip read "paid by" and nothing else.
    /// </summary>
    [Fact]
    public async Task A_payer_who_has_left_is_named_and_marked_as_gone()
    {
        var transactionId = Guid.NewGuid();
        var gone = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 60m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = GroupId,
                PaidByUserId = gone,
                PaidByUserName = "Sofia Kovacs",
                Splits =
                [
                    new TransactionSplitResponse(MeId, "Ana Benitez", 30m),
                    new TransactionSplitResponse(gone, "Sofia Kovacs", 30m)
                ]
            });

        var (provider, _) = await OpenAsync(new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 60m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = gone,
            PaidByUserName = "Sofia Kovacs"
        });

        provider.WaitForAssertion(() =>
        {
            var chip = provider.FindAll("button.gs-expense-chip")
                .Single(candidate => candidate.GetAttribute("aria-label")!.StartsWith("payer:", StringComparison.Ordinal));

            Assert.Contains("Sofia Kovacs (left the group)", chip.GetAttribute("aria-label"), StringComparison.Ordinal);
        });

        // And the amount is locked, with the reason beside it: what she paid is the amount,
        // so no new figure could leave her part as it was. It used to be editable and was
        // refused only after Save, as "the shares have to add up".
        provider.WaitForAssertion(() =>
        {
            Assert.True(provider.Find(".gs-amount input").HasAttribute("readonly"));
            Assert.Contains("Sofia Kovacs paid this and has left the group, so the amount stays.",
                provider.Markup, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// An edit with a field the API will refuse does not close the dialog.
    /// </summary>
    /// <remarks>
    /// The two-step version validated on the way into step two. Collapsing the steps onto
    /// one screen took the check with it, and nothing put it back: clearing the name and
    /// pressing Save closed the dialog, the patch came back a 400, and the amount and the
    /// payer and everything else the person had just changed went with the dialog that was
    /// already gone. The snackbar told them it failed, over a screen they could not get
    /// back to.
    /// </remarks>
    [Fact]
    public async Task An_edit_the_api_would_refuse_does_not_close_over_the_rest_of_it()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 100m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = GroupId,
                PaidByUserId = MeId,
                CategoryId = FoodCategoryId,
                Category = "Food",
                Splits =
                [
                    new TransactionSplitResponse(MeId, "Ana Benitez", 50m),
                    new TransactionSplitResponse(Guid.NewGuid(), "Daniel Jones", 50m)
                ]
            });

        var (provider, dialogRef) = await OpenAsync(new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = MeId,
            CategoryId = FoodCategoryId,
            Category = "Food"
        });

        var name = provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "What was it?");

        await provider.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync(string.Empty));

        await ReviewAndConfirmAsync(provider);

        // Still open, and still holding the edit: the dialog is the only place left where
        // the name can be put back.
        Assert.NotEmpty(provider.FindComponents<UpdateTransactionDialog>());
        Assert.False(dialogRef.Result.IsCompleted);
    }

    /// <summary>
    /// The same failure for the shares, which the name test above did not cover: a
    /// hand-split 70/30 on 100, corrected to 120 (#323).
    /// </summary>
    /// <remarks>
    /// The shares summed to the old amount and not to the new one, Save closed the dialog,
    /// and the API refused the patch -- taking the rename and the note with it.
    /// </remarks>
    [Fact]
    public async Task Hand_typed_shares_that_no_longer_add_up_are_refused_without_closing()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 100m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = GroupId,
                PaidByUserId = MeId,
                CategoryId = FoodCategoryId,
                Category = "Food",
                // No rule version: the shares are the expense's own, so it opens on them.
                Splits =
                [
                    new TransactionSplitResponse(MeId, "Ana Benitez", 70m),
                    new TransactionSplitResponse(DanielId, "Daniel Jones", 30m)
                ]
            });

        var (provider, dialogRef) = await OpenAsync(new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = MeId,
            CategoryId = FoodCategoryId,
            Category = "Food"
        });

        var name = provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "What was it?");
        var amount = provider.FindComponents<DecimalField<decimal>>()
            .Single(field => field.Instance.Label == "How much?");

        await provider.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync("Dinner with the cousins"));
        await provider.InvokeAsync(() => amount.Instance.ValueChanged.InvokeAsync(120m));

        await ReviewAndConfirmAsync(provider);

        Assert.False(dialogRef.Result.IsCompleted);

        var remaining = provider.Find(".gs-split-remaining");
        Assert.Contains("Not saved", remaining.TextContent, StringComparison.Ordinal);
        Assert.Contains("$20.00 still to assign.", remaining.TextContent, StringComparison.Ordinal);

        Assert.Equal("Dinner with the cousins", name.Instance.Value);
        Assert.Equal(120m, amount.Instance.Value);
    }

    /// <summary>
    /// And once they add up again, Save goes through.
    /// </summary>
    [Fact]
    public async Task Hand_typed_shares_that_add_up_again_are_saved()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 100m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = GroupId,
                PaidByUserId = MeId,
                CategoryId = FoodCategoryId,
                Category = "Food",
                Splits =
                [
                    new TransactionSplitResponse(MeId, "Ana Benitez", 70m),
                    new TransactionSplitResponse(DanielId, "Daniel Jones", 30m)
                ]
            });

        var (provider, dialogRef) = await OpenAsync(new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = MeId,
            CategoryId = FoodCategoryId,
            Category = "Food"
        });

        var amount = provider.FindComponents<DecimalField<decimal>>()
            .Single(field => field.Instance.Label == "How much?");

        await provider.InvokeAsync(() => amount.Instance.ValueChanged.InvokeAsync(120m));

        var save = () => ReviewAndConfirmAsync(provider);

        await save();
        Assert.False(dialogRef.Result.IsCompleted);

        var editor = provider.FindComponent<SplitEditor>();
        await provider.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync(
        [
            new SplitInput { UserId = MeId, Amount = 84m },
            new SplitInput { UserId = DanielId, Amount = 36m }
        ]));

        await save();

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(patch);
        Assert.Contains(patch!.Operations, operation => operation.path == "/Amount");
    }

    /// <summary>
    /// Moving the expense to a group and then to another before the first one's people have
    /// arrived leaves it with the second group's (#323).
    /// </summary>
    [Fact]
    public async Task A_group_moved_to_while_the_last_one_loads_keeps_its_own_people()
    {
        var transactionId = Guid.NewGuid();
        var flat = new GroupResponse(Guid.NewGuid(), "Flat", 2);
        var trip = new GroupResponse(Guid.NewGuid(), "Miami", 2);
        var flatmate = new UserInfo(Guid.NewGuid(), "Flat", "Mate", null);
        var traveller = new UserInfo(MeId, "Ana", "Benitez", "ana@example.com");
        var flatMembers = new TaskCompletionSource<ICollection<UserInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _groups
            .Setup(g => g.GetGroupsAsync(null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GroupResponse(GroupId, "Trip", 2), flat, trip]);
        _groups
            .Setup(g => g.GetGroupMembersAsync(flat.Id, It.IsAny<CancellationToken>()))
            .Returns(flatMembers.Task);
        _groups
            .Setup(g => g.GetGroupMembersAsync(trip.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([traveller]);
        _categories
            .Setup(c => c.GetCategoriesAsAsyncEnumerable(flat.Id, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(() => new[] { new CategoryResponse(Guid.NewGuid(), flat.Id, "Rent", null, null) }.ToAsyncEnumerable());
        _categories
            .Setup(c => c.GetCategoriesAsAsyncEnumerable(trip.Id, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(() => new[] { new CategoryResponse(Guid.NewGuid(), trip.Id, "Fuel", null, null) }.ToAsyncEnumerable());

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 100m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = GroupId,
                PaidByUserId = MeId,
                Splits = []
            });

        var (provider, _) = await OpenAsync(new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = MeId
        });

        var decisions = provider.FindComponent<ExpenseDecisions>();

        var movingToFlat = provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(flat.Id));
        await provider.InvokeAsync(() => decisions.Instance.GroupIdChanged.InvokeAsync(trip.Id));

        flatMembers.SetResult([flatmate]);
        await movingToFlat;

        var editor = provider.FindComponent<SplitEditor>();
        Assert.Equal([traveller.Id], editor.Instance.Members.Select(member => member.Id));
        Assert.Equal(["Fuel"], decisions.Instance.Categories.Select(category => category.Name));
    }

    /// <summary>
    /// The expenses page lists rows with no category on them. Opening one for editing has
    /// to find the category anyway, or saving any other field would file the expense under
    /// nothing -- and it has to find it without writing on the row the page is showing.
    /// </summary>
    [Fact]
    public async Task An_expense_opened_from_a_listing_that_carries_no_category_keeps_it_anyway()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 100m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = GroupId,
                PaidByUserId = MeId,
                CategoryId = FoodCategoryId,
                Category = "Food",
                Splits =
                [
                    new TransactionSplitResponse(MeId, "Ana Benitez", 50m),
                    new TransactionSplitResponse(Guid.NewGuid(), "Daniel Jones", 50m)
                ]
            });

        var original = new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = MeId,
            CategoryId = null, // Empty from ledger
            Category = "Food"
        };

        var (provider, dialogRef) = await OpenAsync(original);

        // Backfilled into the dialog and not into the row it was handed. The row belongs to
        // the grid that is still showing it, and writing the category back onto it meant
        // cancelling an edit left a category on a line nobody had saved.
        Assert.Null(original.CategoryId);

        // Submit to verify the patch does not inadvertently wipe the category
        await ToSplitStepAsync(provider);

        // Make a real note edit while asserting unrelated fields remain untouched.
        await provider.InvokeAsync(() => provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "Note").Instance.ValueChanged.InvokeAsync("Updated note"));
        await ReviewAndConfirmAsync(provider);

        var result = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(result);

        // No fields changed, so patch operations shouldn't remove categoryId.
        //
        // Compared without regard to case, which is not fussiness: the paths come out
        // PascalCase, so the exact-match version of this assertion could never have found
        // the operation it was written to forbid and passed whether or not the bug was
        // there.
        Assert.DoesNotContain(result.Operations, op => Touches(op, "categoryId"));
    }

    [Fact]
    public async Task A_personal_expense_edit_includes_existing_receipt_attachments()
    {
        var transactionId = Guid.NewGuid();
        var attachment = new ReceiptAttachmentResponse(
            Guid.NewGuid(), transactionId, null, null, "dinner.jpg", "image/jpeg", 2048,
            DateTimeOffset.UtcNow);

        ReceiptAttachments
            .Setup(client => client.GetAsync(transactionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([attachment]);

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 100m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = null,
                PaidByUserId = MeId,
                Splits = []
            });

        var (provider, _) = await OpenAsync(new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = null,
            PaidByUserId = MeId
        });

        await provider.FindAll("button").Single(button => button.TextContent.Trim() == "Open receipts")
            .ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() => Assert.Contains("dinner.jpg", provider.Markup));
        Assert.Contains("Receipts", provider.Markup);
        Assert.Contains("Original receipt", provider.Markup);

        // A panel of the same dialog, with the way back to the expense and nothing lost.
        Assert.Single(provider.FindAll(".mud-dialog"));
        Assert.DoesNotContain("Review changes", provider.Find(".mud-dialog-actions").TextContent);
        await provider.FindAll(".mud-dialog-actions button").Single(button => button.TextContent.Trim() == "Back")
            .ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() => Assert.Contains("Review changes", provider.Find(".mud-dialog-actions").TextContent));
        Assert.DoesNotContain("Original receipt", provider.Markup);
    }

    /// <summary>
    /// The place an expense names is editable everywhere else -- the API takes it, MCP
    /// sets and clears it -- and was unreachable from the app, because the read that fed
    /// this dialog carried the merchant's name and not its id.
    /// </summary>
    [Fact]
    public async Task The_place_it_was_spent_is_loaded_and_sent_when_it_changes()
    {
        var transactionId = Guid.NewGuid();
        var lidl = Guid.NewGuid();
        var corner = Guid.NewGuid();

        _merchants
            .Setup(m => m.GetMerchantAsync(lidl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchantResponse(lidl, "Lidl", null, DateTimeOffset.UtcNow, 3));

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId, merchantId: lidl));

        var original = Row(transactionId);

        var (provider, dialogRef) = await OpenAsync(original);

        // Read off the detail response, which is the only thing that carries the id: the
        // listing row the edit was opened from does not.
        provider.WaitForAssertion(() =>
            Assert.Contains("Lidl", provider.Markup, StringComparison.Ordinal));

        // The merchant search lives behind its chip, like every other thing you pick.
        await OpenChipAsync(provider, "where");

        var picker = provider.FindComponent<MerchantPicker>();
        await provider.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(corner));
        await UseSelectionAsync(provider);

        await ToSplitStepAsync(provider);
        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(patch);

        var operation = Assert.Single(patch!.Operations, op => Touches(op, "merchantId"));

        Assert.Equal(corner, Assert.IsType<Guid>(operation.value));
    }

    /// <summary>
    /// The tags an expense carries (#565) are read off its details, shown open, and sent
    /// whole when they change: the patch replaces the list, it does not add or remove one.
    /// </summary>
    [Fact]
    public async Task Changing_the_tags_replaces_them_in_the_patch()
    {
        var transactionId = Guid.NewGuid();
        var mexico = new GroupTagResponse(Guid.NewGuid(), GroupId, "Mexico trip", 1);
        var wedding = new GroupTagResponse(Guid.NewGuid(), GroupId, "Wedding", 0);

        Tags.Setup(client => client.GetTagsAsync(GroupId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<GroupTagResponse> { mexico, wedding });

        var details = Details(transactionId);
        details.Tags = [new TagResponse(mexico.Id, mexico.Name)];
        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(details);

        var (provider, dialogRef) = await OpenAsync(Row(transactionId));

        provider.WaitForAssertion(() => Assert.Equal("true", provider.FindAll("button.gs-tag-choice")
            .Single(button => button.TextContent.Contains("Mexico trip")).GetAttribute("aria-pressed")));

        await provider.FindAll("button.gs-tag-choice").Single(button => button.TextContent.Contains("Mexico trip")).ClickAsync(new MouseEventArgs());
        await provider.FindAll("button.gs-tag-choice").Single(button => button.TextContent.Contains("Wedding")).ClickAsync(new MouseEventArgs());

        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        var operation = Assert.Single(patch!.Operations, op => Touches(op, "tagIds"));
        Assert.Equal("replace", operation.op);
        Assert.Equal([wedding.Id], Assert.IsAssignableFrom<IEnumerable<Guid>>(operation.value));
    }

    /// <summary>
    /// The split step asks the endpoint made for an edit, not the one the create dialog
    /// uses.
    /// </summary>
    /// <remarks>
    /// The two answer differently and the difference is the whole point: an edit is divided
    /// again by the version of the rule the expense was written under, so previewing it as
    /// though it were a new expense would show today's rule and the save would then produce
    /// other numbers.
    /// </remarks>
    [Fact]
    public async Task The_split_step_previews_the_edit_rather_than_a_new_expense()
    {
        var transactionId = Guid.NewGuid();

        // Divided by a rule, which is the only expense the notice below can be about: it
        // says the rule has moved on since, and an expense with no rule version behind it
        // has no rule to have moved on. The dialog opens on the automatic division for
        // exactly those, and that branch is where the notice lives.
        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId, splitRuleVersionId: Guid.NewGuid()));

        _commands
            .Setup(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitPreviewResponse(
                [new TransactionSplitResponse(MeId, "Ana Benitez", 100m)],
                "Rent",
                DateTimeOffset.UtcNow));

        var (provider, _) = await OpenAsync(Row(transactionId));

        await ToSplitStepAsync(provider);

        _commands.Verify(c => c.PreviewUpdateAsync(transactionId,
            It.Is<UpdateTransactionRequest>(request => request.Amount == 100m),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);

        _commands.Verify(c => c.PreviewAsync(It.IsAny<CreateTransactionRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);

        // And the answer reaches the split editor, including the part only an edit can say.
        provider.WaitForAssertion(() =>
            Assert.Contains("The rule has changed since this was recorded", provider.Markup,
                StringComparison.Ordinal));
    }

    /// <summary>
    /// Editing an expense must use the same current-member rule list as adding one. A
    /// departed member's built-in rule may still explain the stored expense, but it is not
    /// a valid choice for a new division made from this editor.
    /// </summary>
    [Fact]
    public async Task An_edit_does_not_offer_an_all_for_rule_for_a_departed_member()
    {
        var transactionId = Guid.NewGuid();
        var departed = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        _splitRules
            .Setup(rules => rules.ForGroupAsync(GroupId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SplitRuleResponse(
                Guid.NewGuid(), GroupId, "All for departed", BuiltIn: true,
                AllForUserId: departed)]);

        var (provider, _) = await OpenAsync(Row(transactionId));

        provider.WaitForAssertion(() =>
        {
            var editor = provider.FindComponent<SplitEditor>();
            Assert.Empty(editor.Instance.MemberRules);
            Assert.DoesNotContain("All for departed", provider.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task An_edit_explains_how_to_repair_an_expense_using_a_departed_members_rule()
    {
        var transactionId = Guid.NewGuid();
        var departed = Guid.NewGuid();
        var departedRule = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId) with
            {
                SplitRuleId = departedRule
            });

        _splitRules
            .Setup(rules => rules.ForGroupAsync(GroupId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SplitRuleResponse(
                departedRule, GroupId, "All for departed", BuiltIn: true,
                AllForUserId: departed)]);

        var (provider, _) = await OpenAsync(Row(transactionId));

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("This expense uses the built-in rule for a member who has left the group.",
                provider.Markup, StringComparison.Ordinal);
            Assert.Contains("choose By hand", provider.Markup, StringComparison.Ordinal);
            Assert.Contains("the current shares will be filled in for you.", provider.Markup,
                StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// The split control opens on the shares the expense actually has when no rule put them
    /// there.
    /// </summary>
    /// <remarks>
    /// It opened on "Automatically" for every expense, because the model it reads starts
    /// with no shares stated and that is what the control takes as automatic. So an expense
    /// somebody had split 70/30 was presented as divided by a rule, with "Divided evenly
    /// between everyone in the group" written over amounts that are not even and came from
    /// nobody's rule. Which it is, is a question only the API can answer -- the amounts do
    /// not say who chose them -- and the answer is the rule version on the detail read.
    /// </remarks>
    [Fact]
    public async Task The_split_control_opens_on_the_shares_when_no_rule_divided_them()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        var (provider, _) = await OpenAsync(Row(transactionId));

        await ToSplitStepAsync(provider);

        // The editor is holding the expense's own shares, which is what "By hand" means and
        // what the fields are filled with.
        var editor = provider.FindComponent<SplitEditor>();

        Assert.NotNull(editor.Instance.Value);
        var share = Assert.Single(editor.Instance.Value!, split => split.UserId == MeId);
        Assert.Equal(100m, share.Amount);

        // And no claim about where they came from, which is the sentence that was false.
        Assert.DoesNotContain("Divided evenly between everyone in the group", provider.Markup,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Choosing "Automatically" sends the one operation that asks for the division again.
    /// </summary>
    /// <remarks>
    /// The control could not change anything: the patch named the shares only when there
    /// were shares to name, so choosing "Automatically" sent nothing at all, the endpoint
    /// read the silence as "keep them" -- which is what it has meant since 47c6904 -- and
    /// the expense was never re-divided.
    /// <para>
    /// Explicit null and not silence, and only when somebody chose it. Sending it on every
    /// edit is the bulk re-division of 2026-09-08 with a dialog in front of it, so the test
    /// above is half of this one: an edit nobody made a choice in says nothing here.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Choosing_to_divide_it_automatically_asks_for_that_in_the_patch_and_the_preview()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        _commands
            .Setup(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitPreviewResponse(
                [new TransactionSplitResponse(MeId, "Ana Benitez", 50m)], "Food"));

        var (provider, dialogRef) = await OpenAsync(Row(transactionId));

        await ToSplitStepAsync(provider);

        var editor = provider.FindComponent<SplitEditor>();
        await provider.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync(null));

        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(patch);

        var operation = Assert.Single(patch!.Operations, op => Touches(op, "splits"));
        Assert.Null(operation.value);

        // And the preview was asked the same question, or the numbers on screen would be
        // the shares being replaced rather than the ones about to be stored.
        _commands.Verify(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
            true, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    /// <summary>
    /// The category select names the rule each category divides by, beside the category.
    /// </summary>
    /// <remarks>
    /// Issue #245. "Groceries" says nothing about how Groceries is divided, and the person
    /// picking it is choosing both -- so the choice was being made half blind, and the half
    /// nobody could see is the half that moves money.
    /// <para>
    /// A category naming no rule reads "even split" rather than nothing. The blank was not
    /// a gap in the data: a category with no rule divides evenly, which is an answer, and
    /// leaving it out made the commonest arrangement in the app the one the dropdown said
    /// least about.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task The_category_select_says_how_each_category_divides()
    {
        var transactionId = Guid.NewGuid();

        WithCategories(
            new CategoryResponse(FoodCategoryId, GroupId, "Food", null, null),
            new CategoryResponse(RentCategoryId, GroupId, "Rent", Guid.NewGuid(), "By room size"));

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        // The options live in a popover, which needs its host rendered: without one the
        // select shows only what is already chosen, and the list this test is about is
        // never built at all.
        var popovers = Render<MudPopoverProvider>();

        var (provider, _) = await OpenAsync(Row(transactionId));

        await OpenChipAsync(provider, "category");

        Assert.Contains("By room size", provider.Markup, StringComparison.Ordinal);
        Assert.Contains("even split", provider.Markup, StringComparison.Ordinal);
        Assert.Contains("No category", provider.Markup, StringComparison.Ordinal);
        await provider.FindAll("button").Last(button => button.TextContent.Trim() == "Cancel")
            .ClickAsync(new MouseEventArgs());

    }

    /// <summary>
    /// Clearing a category is an edit in its own right: it writes a null category id and
    /// asks the API to reapply the group's default, rather than silently retaining the
    /// category's former rule.
    /// </summary>
    [Fact]
    public async Task Clearing_the_category_files_the_expense_as_uncategorized()
    {
        var transactionId = Guid.NewGuid();

        WithCategories(new CategoryResponse(FoodCategoryId, GroupId, "Food", null, null));

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        _commands
            .Setup(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitPreviewResponse(
                [new TransactionSplitResponse(MeId, "Ana Benitez", 100m)], "Even"));

        var (provider, dialogRef) = await OpenAsync(Row(transactionId));

        await OpenChipAsync(provider, "category");
        await provider.FindAll(".gs-selection-option").Single(option => option.TextContent.Contains("No category"))
            .ClickAsync(new MouseEventArgs());
        await UseSelectionAsync(provider);

        await ToSplitStepAsync(provider);
        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(patch);
        Assert.Null(Assert.Single(patch!.Operations, op => Touches(op, "categoryId")).value);
        Assert.Null(Assert.Single(patch.Operations, op => Touches(op, "splits")).value);
    }

    /// <summary>
    /// Picking a different category asks for the expense to be divided again -- in the
    /// patch, and in the preview that claims to show what the patch will do.
    /// </summary>
    /// <remarks>
    /// The other half of issue #245, and the half a label alone cannot deliver: a picker
    /// that changed the name and nothing else let somebody move an expense from Rent to
    /// Groceries, read Groceries' rule on the row, and keep Rent's division for ever.
    /// <para>
    /// An explicit null and not silence. Silence means "keep the shares it has" -- that is
    /// what 47c6904 made it mean, after a pass that read it the other way moved 1,394.72
    /// onto one member -- so the operation below is emitted because somebody chose a
    /// category, and an edit that touches no category still sends nothing at all.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Picking_a_different_category_asks_for_the_division_again()
    {
        var transactionId = Guid.NewGuid();

        WithCategories(
            new CategoryResponse(FoodCategoryId, GroupId, "Food", null, null),
            new CategoryResponse(RentCategoryId, GroupId, "Rent", Guid.NewGuid(), "By room size"));

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        _commands
            .Setup(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitPreviewResponse(
                [new TransactionSplitResponse(MeId, "Ana Benitez", 60m)], "By room size"));

        var (provider, dialogRef) = await OpenAsync(Row(transactionId));

        await PickCategoryAsync(provider, RentCategoryId);

        await ToSplitStepAsync(provider);

        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(patch);

        // The new category, and the instruction that makes picking it mean anything.
        Assert.Equal(RentCategoryId, Assert.IsType<Guid>(
            Assert.Single(patch!.Operations, op => Touches(op, "categoryId")).value));

        Assert.Null(Assert.Single(patch.Operations, op => Touches(op, "splits")).value);

        // And the numbers on screen are the ones about to be stored, rather than the
        // shares being replaced.
        _commands.Verify(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
            true, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    /// <summary>
    /// And the override still wins: shares typed on the split step after a category was
    /// picked are what gets stored.
    /// </summary>
    /// <remarks>
    /// The third acceptance criterion of issue #245, and the reason re-dividing on a pick
    /// is safe to do at all. The pick is a default rather than a verdict -- it is made on
    /// step one and step two is still ahead, pre-filled with what the expense holds -- so
    /// the last word belongs to whoever spoke last.
    /// </remarks>
    [Fact]
    public async Task Shares_stated_after_a_category_was_picked_beat_the_category()
    {
        var transactionId = Guid.NewGuid();
        var daniel = Guid.NewGuid();

        WithCategories(
            new CategoryResponse(FoodCategoryId, GroupId, "Food", null, null),
            new CategoryResponse(RentCategoryId, GroupId, "Rent", Guid.NewGuid(), "By room size"));

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        _commands
            .Setup(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitPreviewResponse(
                [new TransactionSplitResponse(MeId, "Ana Benitez", 100m)], "By room size"));

        var (provider, dialogRef) = await OpenAsync(Row(transactionId));

        await PickCategoryAsync(provider, RentCategoryId);

        await ToSplitStepAsync(provider);

        // "By hand", with the amounts somebody typed.
        var editor = provider.FindComponent<SplitEditor>();

        await provider.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync(
        [
            new SplitInput { UserId = MeId, Amount = 70m },
            new SplitInput { UserId = daniel, Amount = 30m }
        ]));

        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(patch);

        var splits = Assert.IsAssignableFrom<IReadOnlyList<SplitInput>>(
            Assert.Single(patch!.Operations, op => Touches(op, "splits")).value);

        Assert.Equal(70m, Assert.Single(splits, split => split.UserId == MeId).Amount);
        Assert.Equal(30m, Assert.Single(splits, split => split.UserId == daniel).Amount);

        // The pick is still in the patch: overriding the division does not un-file it.
        Assert.Equal(RentCategoryId, Assert.IsType<Guid>(
            Assert.Single(patch.Operations, op => Touches(op, "categoryId")).value));

        // And the preview was asked for the stated shares rather than the category's rule.
        _commands.Verify(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
            false, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    /// <summary>
    /// Picking a category, changing your mind, and picking the one it was already under
    /// leaves the expense exactly as an untouched dialog would.
    /// </summary>
    /// <remarks>
    /// The ask latched: the first pick set it and no pick ever cleared it, so an expense
    /// with shares somebody had typed by hand came back from a there-and-back through the
    /// picker as a patch of exactly <c>replace /Splits = null</c> -- the one operation that
    /// discards them -- for an edit that changed nothing. The <c>Clearable</c> X followed by
    /// re-picking is the same path.
    /// <para>
    /// Every other field here is sent only when it ended up different. This one has to be
    /// too, and more so than the others, because it is the only one that moves money. What
    /// it may still send is the shares the expense already holds, which is what an untouched
    /// dialog sends for a hand-split expense and what the API reads as no change at all.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Picking_a_category_and_changing_your_mind_back_asks_for_no_division()
    {
        var transactionId = Guid.NewGuid();

        WithCategories(
            new CategoryResponse(FoodCategoryId, GroupId, "Food", null, null),
            new CategoryResponse(RentCategoryId, GroupId, "Rent", Guid.NewGuid(), "By room size"));

        // Shares with no rule behind them, which is what the dialog opens on "By hand" for
        // and what the latch threw away.
        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId));

        _commands
            .Setup(c => c.PreviewUpdateAsync(transactionId, It.IsAny<UpdateTransactionRequest>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SplitPreviewResponse(
                [new TransactionSplitResponse(MeId, "Ana Benitez", 100m)], "By room size"));

        var (provider, dialogRef) = await OpenAsync(Row(transactionId));

        await PickCategoryAsync(provider, RentCategoryId);
        await PickCategoryAsync(provider, FoodCategoryId);

        await ToSplitStepAsync(provider);

        // And the editor is back on the expense's own shares rather than left on
        // "Automatically" over a division the save is not going to make.
        var editor = provider.FindComponent<SplitEditor>();

        Assert.NotNull(editor.Instance.Value);
        Assert.Equal(100m, Assert.Single(editor.Instance.Value!, split => split.UserId == MeId).Amount);

        // Make a real note edit while asserting unrelated fields remain untouched.
        await provider.InvokeAsync(() => provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "Note").Instance.ValueChanged.InvokeAsync("Updated note"));
        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(patch);

        // No ask to divide it again -- that is the null the latch was sending -- and the
        // only thing it may say about the shares is the ones the expense already holds.
        foreach (var operation in patch!.Operations.Where(op => Touches(op, "splits")))
        {
            var stated = Assert.IsAssignableFrom<IReadOnlyList<SplitInput>>(operation.value);

            Assert.Equal(100m, Assert.Single(stated, split => split.UserId == MeId).Amount);
        }

        // And nothing about the category either, since it ended up where it started.
        Assert.DoesNotContain(patch.Operations, op => Touches(op, "categoryId"));
    }

    /// <summary>What the group's categories listing answers, for a test that needs more than one.</summary>
    private void WithCategories(params CategoryResponse[] categories)
    {
        _categories
            .Setup(c => c.GetCategoriesAsync(GroupId, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(categories);

        _categories
            .Setup(c => c.GetCategoriesAsAsyncEnumerable(GroupId, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(() => categories.ToAsyncEnumerable());
    }

    /// <summary>
    /// Chooses a category the way the select does, so <c>@bind-Value:after</c> runs and the
    /// dialog reacts rather than the field merely being assigned.
    /// </summary>
    private static async Task PickCategoryAsync(
        IRenderedComponent<MudDialogProvider> provider, Guid categoryId)
    {
        await OpenChipAsync(provider, "category");
        await provider.FindAll(".gs-selection-option").Single(option => option.QuerySelector("strong")!.TextContent ==
            provider.FindComponent<ExpenseChoiceDialog>().Instance.Items.Single(item => item.Id == categoryId.ToString()).Label)
            .ClickAsync(new MouseEventArgs());
        await UseSelectionAsync(provider);

    }

    /// <summary>
    /// Whether a patch operation addresses one member, whatever case the serializer wrote
    /// the path in.
    /// </summary>
    private static bool Touches(Operation<UpdateTransactionRequest> operation, string member) =>
        string.Equals(operation.path, $"/{member}", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The edit dialog says nothing about what divided an expense, whatever it was divided
    /// by and however long ago.
    /// </summary>
    /// <remarks>
    /// There was a strip here naming the rule and the window its version stood for, with a
    /// panel behind it for correcting either. Both are gone, and this is what keeps them
    /// gone: the sentence was resolved through the category's rule <em>as it is now</em>, so
    /// a group that re-pointed Groceries from an even split to one by income had every
    /// Groceries expense of the previous three years describing itself in the words of a
    /// rule that had never touched it. A screen that cannot tell the truth about an old
    /// expense is better silent -- the shares themselves are records and are still here, and
    /// the split control below states what the <em>next</em> save will do in its own words.
    /// </remarks>
    [Fact]
    public async Task Nothing_here_says_what_divided_the_expense()
    {
        var transactionId = Guid.NewGuid();

        var version = Guid.NewGuid();

        // Divided by a rule, and recorded as such: the case the strip had the most to say
        // about.
        var details = Details(transactionId, splitRuleVersionId: version) with
        {
            Amount = 48.50m,
            Splits =
            [
                new TransactionSplitResponse(MeId, "Ana Benitez", 12.14m),
                new TransactionSplitResponse(Guid.NewGuid(), "Lu Ferrer", 12.12m),
                new TransactionSplitResponse(Guid.NewGuid(), "Dani Rivero", 12.12m),
                new TransactionSplitResponse(Guid.NewGuid(), "Omar Rivero", 12.12m)
            ]
        };

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(details);

        var (provider, _) = await OpenAsync(Row(transactionId));

        await ToSplitStepAsync(provider);

        Assert.DoesNotContain("gs-provenance", provider.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Amounts set by hand", provider.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(">Correct<", provider.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Where did these amounts come from?", provider.Markup, StringComparison.Ordinal);
    }

    private static TransactionDetailsResponse Details(
        Guid id, Guid? merchantId = null, Guid? splitRuleVersionId = null) => new()
        {
            SplitRuleVersionId = splitRuleVersionId,
            Id = id,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = MeId,
            CategoryId = FoodCategoryId,
            Category = "Food",
            MerchantId = merchantId,
            Splits = [new TransactionSplitResponse(MeId, "Ana Benitez", 100m)]
        };

    private static TransactionResponse Row(Guid id) => new()
    {
        Id = id,
        Name = "Dinner",
        Amount = 100m,
        DateTime = DateTimeOffset.UtcNow,
        GroupId = GroupId,
        PaidByUserId = MeId,
        CategoryId = FoodCategoryId,
        Category = "Food"
    };

    [Fact]
    public async Task When_category_was_deleted_from_group_it_preserves_category_in_dropdown_list()
    {
        var transactionId = Guid.NewGuid();
        var deletedCatId = Guid.NewGuid();

        // CategoriesClient returns empty (category deleted from group)
        _categories
            .Setup(c => c.GetCategoriesAsync(GroupId, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _categories
            .Setup(c => c.GetCategoriesAsAsyncEnumerable(GroupId, It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(() => AsyncEnumerable.Empty<CategoryResponse>());

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner",
                Amount = 100m,
                DateTime = DateTimeOffset.UtcNow,
                GroupId = GroupId,
                PaidByUserId = MeId,
                CategoryId = deletedCatId,
                Category = "Archived Food",
                Splits = []
            });

        var original = new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner",
            Amount = 100m,
            DateTime = DateTimeOffset.UtcNow,
            GroupId = GroupId,
            PaidByUserId = MeId,
            CategoryId = deletedCatId,
            Category = "Archived Food"
        };

        var (provider, dialogRef) = await OpenAsync(original);

        // The dialog markup should still render the preserved category name
        Assert.Contains("Archived Food", provider.Markup);
    }

    // ---- Moving an expense in another currency (#320) -----------------------------------

    /// <summary>A personal expense in euros, the way a bank row kept personal now lands.</summary>
    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference DialogRef)> OpenEuroDinnerAsync()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionDetailsResponse
            {
                Id = transactionId,
                Name = "Dinner in Miami",
                Amount = 20m,
                Currency = "EUR",
                DateTime = DateTimeOffset.UtcNow,
                GroupId = null,
                PaidByUserId = MeId,
                Splits = []
            });

        return await OpenAsync(new TransactionResponse
        {
            Id = transactionId,
            Name = "Dinner in Miami",
            Amount = 20m,
            Currency = "EUR",
            DateTime = DateTimeOffset.UtcNow,
            GroupId = null,
            PaidByUserId = MeId
        });
    }

    private static Task PickGroupAsync(IRenderedComponent<MudDialogProvider> provider, Guid? groupId) =>
        provider.InvokeAsync(() =>
            provider.FindComponent<ExpenseDecisions>().Instance.GroupIdChanged.InvokeAsync(groupId));

    /// <summary>
    /// The API refuses to put a euro expense into a dollar group, and the dialog closes on
    /// Save -- so a refusal learned from the save would arrive over a screen that is gone,
    /// with every other change in the edit gone with it. It is said beside the group picker
    /// instead, and the dialog stays open holding the edit.
    /// </summary>
    [Fact]
    public async Task Moving_a_euro_expense_into_a_dollar_group_is_refused_in_the_dialog_without_losing_the_edit()
    {
        var (provider, dialogRef) = await OpenEuroDinnerAsync();

        var name = provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "What was it?");
        await provider.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync("Dinner at Ramiro"));

        await PickGroupAsync(provider, GroupId);

        var refusal = provider.WaitForElement("[data-testid=currency-refusal]");
        Assert.Contains("This expense is in EUR and Trip keeps its balances in USD", refusal.TextContent);

        var save = provider.FindAll("button").First(button => button.TextContent.Trim() == "Review changes");
        Assert.True(save.HasAttribute("disabled"));

        await save.ClickAsync(new MouseEventArgs());

        Assert.False(dialogRef.Result.IsCompleted);
        Assert.Equal("Dinner at Ramiro", provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "What was it?").Instance.Value);

        // And no division asked for a move that cannot happen: that is the API refusing
        // the same thing a second time, in a snackbar.
        _commands.Verify(c => c.PreviewUpdateAsync(It.IsAny<Guid>(),
            It.Is<UpdateTransactionRequest>(request => request.GroupId == GroupId),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Taking_the_group_back_off_clears_the_refusal_and_saving_works_again()
    {
        var (provider, dialogRef) = await OpenEuroDinnerAsync();

        await PickGroupAsync(provider, GroupId);
        provider.WaitForElement("[data-testid=currency-refusal]");

        await PickGroupAsync(provider, null);

        Assert.Empty(provider.FindAll("[data-testid=currency-refusal]"));

        var name = provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "What was it?");
        await provider.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync("Dinner at Ramiro"));

        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(patch);
        Assert.DoesNotContain(patch!.Operations, op => Touches(op, "groupId"));
    }

    [Fact]
    public async Task The_amount_field_shows_the_currency_the_expense_is_in()
    {
        var (provider, _) = await OpenEuroDinnerAsync();

        provider.WaitForAssertion(() => Assert.Contains("€", provider.Find(".gs-amount").TextContent));
    }

    // ---- a bank row's date (#252) ---------------------------------------------------------

    /// <summary>How an expense filed from a bank row is stored: the posting date at midnight UTC.</summary>
    private static readonly DateTimeOffset PostedOnTheNinth = new(2026, 10, 9, 0, 0, 0, TimeSpan.Zero);

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference DialogRef)> OpenBankRowAsync()
    {
        var transactionId = Guid.NewGuid();

        _transactions
            .Setup(t => t.GetTransactionAsync(transactionId, It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Details(transactionId) with
            {
                DateTime = PostedOnTheNinth
            });

        Render<MudPopoverProvider>();

        return await OpenAsync(Row(transactionId) with
        {
            DateTime = PostedOnTheNinth
        });
    }

    /// <summary>
    /// It opens on the bank's day, with the time left empty, in New York as much as in
    /// Sydney -- not on 19:00 of the 8th, which is what midnight UTC is in New York.
    /// </summary>
    [Theory]
    [InlineData(-5)]
    [InlineData(10)]
    public async Task A_bank_row_opens_on_the_banks_day_with_no_time(int hours)
    {
        ReaderAt(TimeSpan.FromHours(hours));

        var (provider, _) = await OpenBankRowAsync();

        await OpenChipAsync(provider, "when");

        var date = provider.FindComponents<MudDatePicker>().Single(picker => picker.Instance.Label == "Date");
        var time = provider.FindComponents<MudTimePicker>().Single(picker => picker.Instance.Label == "Time");

        Assert.Equal(new DateTime(2026, 10, 9), date.Instance.Date);
        Assert.Null(time.Instance.Time);
    }

    /// <summary>
    /// Saved without a day or a time picked, its date is left exactly as stored. Made into
    /// a moment it would have become local midnight -- 05:00 UTC in New York -- and every
    /// list would then show it with a time the bank never gave.
    /// </summary>
    [Theory]
    [InlineData(-5)]
    [InlineData(10)]
    public async Task A_bank_row_saved_without_a_new_day_or_time_keeps_its_date(int hours)
    {
        ReaderAt(TimeSpan.FromHours(hours));

        var (provider, dialogRef) = await OpenBankRowAsync();

        // Make a real note edit while asserting unrelated fields remain untouched.
        await provider.InvokeAsync(() => provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "Note").Instance.ValueChanged.InvokeAsync("Updated note"));
        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(patch);
        Assert.DoesNotContain(patch!.Operations, op => Touches(op, "dateTime"));
    }

    /// <summary>A time picked for it makes it a moment, where the person is.</summary>
    [Fact]
    public async Task A_time_picked_for_a_bank_row_makes_it_a_moment()
    {
        var clock = ReaderAt(TimeSpan.FromHours(-5));

        var (provider, dialogRef) = await OpenBankRowAsync();

        await OpenChipAsync(provider, "when");

        var time = provider.FindComponents<MudTimePicker>().Single(picker => picker.Instance.Label == "Time");
        await provider.InvokeAsync(() => time.Instance.TimeChanged.InvokeAsync(new TimeSpan(14, 15, 0)));
        await UseSelectionAsync(provider);

        await ReviewAndConfirmAsync(provider);

        var patch = await dialogRef.GetReturnValueAsync<JsonPatchDocument<UpdateTransactionRequest>>().WaitAsync(TimeSpan.FromSeconds(5));

        var operation = Assert.Single(patch!.Operations, op => Touches(op, "dateTime"));

        // 14:15 in New York on the 9th.
        Assert.Equal(new DateTimeOffset(2026, 10, 9, 19, 15, 0, TimeSpan.Zero),
            Assert.IsType<DateTimeOffset>(operation.value));
        Assert.Equal(clock.At(new DateTime(2026, 10, 9), new TimeSpan(14, 15, 0)), operation.value);
    }
}
