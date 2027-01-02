using GroupSplit.App.Shared.Models;
using GroupSplit.App.Shared.Services;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.App.Shared.Services.Errors;
using GroupSplit.App.Shared.Services.Groups;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.State;

/// <summary>
/// The groups page state is a copy of the server's. These pin that a write made through
/// it, through the commands, or announced by a dialog that wrote on its own reaches it --
/// the bug they were written against was an expense edited elsewhere whose new amount did
/// not show on the group page until the page was reloaded -- and that a write made while
/// no group page is open waits for one to open rather than reading for nobody.
/// </summary>
public class PageStateRefreshTest
{
    // ---- A server in memory ------------------------------------------------------------------
    //
    // The generated clients are mocked over these lists, and every write mutates them, so
    // a state service only sees the change if it actually re-reads.

    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Trip = Guid.NewGuid();
    private static readonly Guid Flat = Guid.NewGuid();

    private readonly List<GroupResponse> _groups =
    [
        new(Trip, "Weekend in Miami", 3),
        new(Flat, "Flat", 2)
    ];

    private readonly List<TransactionResponse> _transactions =
    [
        Expense(Trip, "Weekend in Miami", "Dinner", 96m),
        Expense(Trip, "Weekend in Miami", "Taxi", 24m),
        Expense(Flat, "Flat", "Groceries", 40m)
    ];

    private static TransactionResponse Expense(Guid groupId, string groupName, string name, decimal amount) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Amount = amount,
        DateTime = DateTimeOffset.UtcNow,
        GroupId = groupId,
        GroupName = groupName,
        PaidByUserId = Me,
        PaidByUserName = "Me"
    };

    private UserGroupBalanceResponse BalanceOf(Guid groupId) => new()
    {
        NetBalances =
        [
            new GroupNetBalance
            {
                UserId = Me,
                UserName = "Me",
                Balance = _transactions.Where(t => t.GroupId == groupId).Sum(t => t.Amount)
            }
        ]
    };

    /// <summary>
    /// A server that really pages, so the states can be held to what they ask for rather
    /// than to what they would get from a list handed over whole.
    /// </summary>
    private static PagedResponseOfTransactionResponse Page(
        IEnumerable<TransactionResponse> scope, DateTimeOffset? from, DateTimeOffset? to, string? search,
        string? sortBy, bool? sortDescending, int? page, int? pageSize)
    {
        var matched = Within(Search(scope, search), from, to).ToList();

        var descending = sortDescending ?? true;

        IEnumerable<TransactionResponse> sorted = sortBy switch
        {
            "amount" => descending
                ? matched.OrderByDescending(t => t.Amount)
                : matched.OrderBy(t => t.Amount),
            "name" => descending ? matched.OrderByDescending(t => t.Name) : matched.OrderBy(t => t.Name),
            _ => descending
                ? matched.OrderByDescending(t => t.DateTime)
                : matched.OrderBy(t => t.DateTime)
        };

        var size = pageSize ?? PageRequest.DefaultPageSize;
        var number = page ?? 1;

        var items = sorted.Skip((number - 1) * size).Take(size).ToList();

        return new PagedResponseOfTransactionResponse(items, number, size, matched.Count);
    }

    private static IEnumerable<TransactionResponse> Within(
        IEnumerable<TransactionResponse> scope, DateTimeOffset? from, DateTimeOffset? to) =>
        scope.Where(t => (from is null || t.DateTime >= from) && (to is null || t.DateTime <= to));

    private static IEnumerable<TransactionResponse> Search(IEnumerable<TransactionResponse> scope, string? search) =>
        string.IsNullOrWhiteSpace(search)
            ? scope
            : scope.Where(t =>
                t.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.GroupName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.PaidByUserName.Contains(search, StringComparison.OrdinalIgnoreCase));

    private static TransactionSummaryResponse SummaryOf(
        IEnumerable<TransactionResponse> scope, string? search, DateTimeOffset? from, DateTimeOffset? to)
    {
        var matched = Within(Search(scope, search), from, to).ToList();

        return new TransactionSummaryResponse(matched.Count, matched.Sum(t => t.Amount));
    }

    // ---- The clients, the presenter and the state over it -----------------------------------

    private readonly Mock<ITransactionsClient> _transactionsClient = new();
    private readonly Mock<IGroupsClient> _groupsClient = new();
    private readonly Mock<IUsersClient> _usersClient = new();
    private readonly Mock<IInvitationsClient> _invitationsClient = new();
    private readonly Mock<ISnackbar> _snackbar = new();
    private readonly DataChangeNotifier _changes = new();
    private readonly TransactionCommands _transactionCommands;
    private readonly GroupsPageStateService _groupsPage;

    /// <summary>A group page on screen, which is what a write re-reads the state for.</summary>
    private readonly Action _pageOpen = () => { };

    public PageStateRefreshTest()
    {
        _transactionsClient
            .Setup(c => c.GetTransactionsAsync(It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<bool?>(),
                It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int?>(), It.IsAny<int?>(),
                It.IsAny<bool?>(),
                It.IsAny<CancellationToken>()))
            .Returns((DateTimeOffset? from, DateTimeOffset? to, Guid? _, Guid? _, string? _, bool? personal,
                    string? search, Guid? _, double? _, double? _, Guid? _, string? sortBy, bool? sortDescending, int? page, int? pageSize,
                    bool? _, CancellationToken _) =>
                Task.FromResult(Page(Scoped(_transactions.Where(t => t.PaidByUserId == Me), personal), from, to, search, sortBy,
                    sortDescending, page, pageSize)));

        _transactionsClient
            .Setup(c => c.GetTransactionsSummaryAsync(It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<string?>(),
                It.IsAny<Guid?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTimeOffset? from, DateTimeOffset? to, Guid? _, Guid? _, string? _, bool? personal,
                    string? search, Guid? _, double? _, double? _, Guid? _, CancellationToken _) =>
                SummaryOf(Scoped(_transactions.Where(t => t.PaidByUserId == Me), personal), search, from, to));

        _transactionsClient
            .Setup(c => c.CreateTransactionAsync(It.IsAny<CreateTransactionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateTransactionRequest request, CancellationToken _) =>
            {
                var group = _groups.Single(g => g.Id == request.GroupId);
                var created = Expense(group.Id, group.Name, request.Name, request.Amount);
                _transactions.Add(created);
                return created;
            });

        // Nothing is linked to a bank here, so recording an expense finds no imported row
        // that could be the same money. Set up all the same, because the command asks after
        // every create and an unconfigured mock answers null.
        _transactionsClient
            .Setup(c => c.GetTransactionBankMatchesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _transactionsClient
            .Setup(c => c.UpdateTransactionAsync(It.IsAny<Guid>(),
                It.IsAny<JsonPatchDocument<UpdateTransactionRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, JsonPatchDocument<UpdateTransactionRequest> patch, CancellationToken _) =>
            {
                var index = _transactions.FindIndex(t => t.Id == id);
                var edited = new UpdateTransactionRequest { Amount = _transactions[index].Amount };
                patch.ApplyTo(edited);
                _transactions[index] = _transactions[index] with
                {
                    Amount = edited.Amount
                };
                var current = _transactions[index];
                return new TransactionDetailsResponse
                {
                    Id = current.Id,
                    Name = current.Name,
                    Description = current.Description,
                    Amount = current.Amount,
                    DateTime = current.DateTime,
                    GroupId = current.GroupId,
                    GroupName = current.GroupName,
                    PaidByUserId = current.PaidByUserId,
                    PaidByUserName = current.PaidByUserName,
                    CategoryId = current.CategoryId,
                    Category = current.Category,
                    MerchantName = current.MerchantName,
                    MerchantLogoUrl = current.MerchantLogoUrl,
                    Splits = []
                };
            });

        _transactionsClient
            .Setup(c => c.DeleteTransactionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken _) =>
            {
                _transactions.RemoveAll(t => t.Id == id);
                return Task.CompletedTask;
            });

        _usersClient
            .Setup(c => c.GetCurrentUserPositionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new UserPositionResponse(0m, 0m, 0m, []));

        _groupsClient
            .Setup(c => c.GetGroupsAsAsyncEnumerable(null, null, null, It.IsAny<CancellationToken>()))
            .Returns(() => _groups.ToList().ToAsyncEnumerable());

        _groupsClient
            .Setup(c => c.GetGroupTransactionsAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>(),
                It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int?>(),
                It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, DateTimeOffset? from, DateTimeOffset? to, Guid? _, Guid? _, string? _,
                    bool? _, string? search, Guid? _, double? _, double? _, Guid? _, string? sortBy, bool? sortDescending, int? page, int? pageSize,
                    CancellationToken _) =>
                Task.FromResult(Page(_transactions.Where(t => t.GroupId == id), from, to, search, sortBy, sortDescending,
                    page, pageSize)));

        _groupsClient
            .Setup(c => c.GetGroupTransactionsSummaryAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<bool?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, DateTimeOffset? from, DateTimeOffset? to, Guid? _, Guid? _, bool? _,
                    string? search, string? _, Guid? _, double? _, double? _, Guid? _, CancellationToken _) =>
                SummaryOf(_transactions.Where(t => t.GroupId == id), search, from, to));

        _groupsClient
            .Setup(c => c.ArchiveGroupAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => SetArchived(id, archived: true));

        _groupsClient
            .Setup(c => c.UnarchiveGroupAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => SetArchived(id, archived: false));

        _groupsClient
            .Setup(c => c.GetGroupUserBalanceAsync(It.IsAny<Guid>(), It.IsAny<DateOnly?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, DateOnly? _, int? _, CancellationToken _) => BalanceOf(id));

        _groupsClient
            .Setup(c => c.CreateGroupAsync(It.IsAny<CreateGroupRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateGroupRequest request, CancellationToken _) =>
            {
                var created = new GroupResponse(Guid.NewGuid(), request.Name, 1);
                _groups.Add(created);
                return created;
            });

        _groupsClient
            .Setup(c => c.UpdateGroupAsync(It.IsAny<Guid>(), It.IsAny<JsonPatchDocument<CreateGroupRequest>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, JsonPatchDocument<CreateGroupRequest> patch, CancellationToken _) =>
            {
                var index = _groups.FindIndex(g => g.Id == id);
                var edited = new CreateGroupRequest { Name = _groups[index].Name };
                patch.ApplyTo(edited);
                _groups[index] = _groups[index] with
                {
                    Name = edited.Name
                };

                for (var i = 0; i < _transactions.Count; i++)
                {
                    if (_transactions[i].GroupId == id)
                    {
                        _transactions[i] = _transactions[i] with
                        {
                            GroupName = edited.Name
                        };
                    }
                }

                return _groups[index];
            });

        var presenter = new ApiErrorPresenter(new Mock<NavigationManager>().Object,
            _snackbar.Object);
        var guard = new LoadGuard(presenter);

        // Real commands over the mocked clients, rather than mocked commands: a write and
        // the re-read it triggers are the thing under test, and the announcement that joins
        // them lives in the command.
        var groupCommands = new GroupCommands(_groupsClient.Object, _invitationsClient.Object, presenter,
            _snackbar.Object, _changes);
        _transactionCommands = new TransactionCommands(_transactionsClient.Object, presenter,
            _snackbar.Object, Mock.Of<IDialogService>(), Mock.Of<IReceiptAttachmentCommands>(),
            Mock.Of<IReceiptCommands>(), _changes);

        _groupsPage = new GroupsPageStateService(new GroupsTracker(), _groupsClient.Object, _usersClient.Object,
            guard, presenter, _changes, groupCommands, _transactionCommands);
        _groupsPage.OnGroupsChanged += _pageOpen;
    }

    private GroupResponse SetArchived(Guid id, bool archived)
    {
        var index = _groups.FindIndex(g => g.Id == id);
        _groups[index] = _groups[index] with
        {
            IsArchive = archived
        };
        return _groups[index];
    }

    /// <summary>
    /// The personal filter, as the fake listing applies it: null keeps everything, true
    /// keeps what belongs to no group, false keeps what belongs to one.
    /// </summary>
    private static IEnumerable<TransactionResponse> Scoped(
        IEnumerable<TransactionResponse> transactions, bool? personal) =>
        personal switch
        {
            null => transactions,
            true => transactions.Where(t => t.GroupId is null),
            false => transactions.Where(t => t.GroupId is not null)
        };

    private Task ReadyAsync() => _groupsPage.IsReadyTask;

    private int Reads =>
        _groupsClient.Invocations.Count(i => i.Method.Name.StartsWith("Get", StringComparison.Ordinal)) +
        _usersClient.Invocations.Count(i => i.Method.Name.StartsWith("Get", StringComparison.Ordinal));

    private int BalanceReads =>
        _groupsClient.Invocations.Count(i => i.Method.Name == nameof(IGroupsClient.GetGroupUserBalanceAsync));

    private static JsonPatchDocument<UpdateTransactionRequest> AmountPatch(decimal amount)
    {
        var patch = new JsonPatchDocument<UpdateTransactionRequest>();
        patch.Replace(x => x.Amount, amount);
        return patch;
    }


    private TransactionResponse Named(string name) => _transactions.Single(t => t.Name == name);

    // ---- Expenses ---------------------------------------------------------------------------

    [Fact]
    public async Task An_edited_amount_shows_on_the_group_page_without_a_reload()
    {
        await ReadyAsync();
        Assert.Equal(Trip, _groupsPage.SelectedGroup?.Id);
        var balanceReadsBefore = BalanceReads;

        var done = await _transactionCommands.UpdateAsync(Named("Dinner").Id, AmountPatch(120m), "Dinner");

        Assert.True(done);
        Assert.Equal(120m, _groupsPage.Transactions!.Items.Single(t => t.Name == "Dinner").Amount);
        Assert.Equal(144m, _groupsPage.Balance!.NetBalances.Single().Balance);
        Assert.Equal(balanceReadsBefore + 1, BalanceReads);
    }

    [Fact]
    public async Task Adding_an_expense_on_the_group_page_shows_on_it()
    {
        await ReadyAsync();

        var done = await _groupsPage.CreateTransactionAsync(new CreateTransactionRequest
        {
            GroupId = Trip,
            Name = "Museum",
            Amount = 30m
        });

        Assert.True(done);
        Assert.Contains(_groupsPage.Transactions!.Items, t => t.Name == "Museum");
        Assert.Equal(150m, _groupsPage.Balance!.NetBalances.Single().Balance);
    }

    [Fact]
    public async Task Deleting_an_expense_removes_it_from_the_group_page()
    {
        await ReadyAsync();
        var taxi = Named("Taxi");

        var done = await _transactionCommands.DeleteAsync(taxi.Id, taxi.Name);

        Assert.True(done);
        Assert.DoesNotContain(_groupsPage.Transactions!.Items, t => t.Id == taxi.Id);
        Assert.Equal(96m, _groupsPage.Balance!.NetBalances.Single().Balance);
    }

    /// <summary>
    /// The details dialog writes through the client itself and announces the change; this
    /// is that announcement, with the write already on the server.
    /// </summary>
    [Fact]
    public async Task A_change_announced_by_a_dialog_reaches_the_group_page()
    {
        await ReadyAsync();
        var index = _transactions.FindIndex(t => t.Name == "Dinner");
        _transactions[index] = _transactions[index] with
        {
            Amount = 200m
        };

        await _changes.NotifyTransactionsChangedAsync();

        Assert.Equal(200m, _groupsPage.Transactions!.Items.Single(t => t.Name == "Dinner").Amount);
        Assert.Equal(224m, _groupsPage.Balance!.NetBalances.Single().Balance);
    }

    [Fact]
    public async Task The_group_page_is_told_to_render_once_the_change_has_landed()
    {
        await ReadyAsync();
        var groupsRendered = 0;
        _groupsPage.OnTransactionsChanged += () => groupsRendered++;

        await _changes.NotifyTransactionsChangedAsync();

        Assert.True(groupsRendered >= 1);
    }

    /// <summary>
    /// A component handed the previous list only looks again when the reference changes;
    /// a list edited in place left the old amount on screen.
    /// </summary>
    [Fact]
    public async Task A_refresh_hands_out_a_new_list_rather_than_editing_the_old_one()
    {
        await ReadyAsync();
        var groupBefore = _groupsPage.Transactions;

        await _transactionCommands.UpdateAsync(Named("Dinner").Id, AmountPatch(1m), "Dinner");

        Assert.NotSame(groupBefore, _groupsPage.Transactions);
    }

    // ---- Nobody looking ---------------------------------------------------------------------

    /// <summary>
    /// Every expense saved anywhere re-read the selected group's expenses, its balance and
    /// the position, whether or not a group page was open (#593).
    /// </summary>
    [Fact]
    public async Task A_write_with_no_group_page_open_reads_nothing()
    {
        await ReadyAsync();
        _groupsPage.OnGroupsChanged -= _pageOpen;
        var readsBefore = Reads;

        await _changes.NotifyTransactionsChangedAsync();
        await _changes.NotifyGroupsChangedAsync();

        Assert.Equal(readsBefore, Reads);
    }

    [Fact]
    public async Task A_group_page_opening_after_a_write_reads_what_it_missed()
    {
        await ReadyAsync();
        _groupsPage.OnGroupsChanged -= _pageOpen;
        var index = _transactions.FindIndex(t => t.Name == "Dinner");
        _transactions[index] = _transactions[index] with
        {
            Amount = 200m
        };
        await _changes.NotifyTransactionsChangedAsync();
        await _changes.NotifyTransactionsChangedAsync();

        _groupsPage.OnGroupsChanged += _pageOpen;
        await _groupsPage.CatchUpAsync();

        Assert.Equal(200m, _groupsPage.Transactions!.Items.Single(t => t.Name == "Dinner").Amount);
        Assert.Equal(224m, _groupsPage.Balance!.NetBalances.Single().Balance);

        // Two writes, one catch-up; and once caught up, opening again reads nothing.
        var readsAfter = Reads;
        await _groupsPage.CatchUpAsync();
        Assert.Equal(readsAfter, Reads);
    }

    [Fact]
    public async Task A_group_page_opening_with_nothing_written_reads_nothing()
    {
        await ReadyAsync();
        var readsBefore = Reads;

        await _groupsPage.CatchUpAsync();

        Assert.Equal(readsBefore, Reads);
    }

    // ---- Groups -----------------------------------------------------------------------------

    [Fact]
    public async Task Creating_a_group_lands_on_it_with_its_own_figures()
    {
        await ReadyAsync();

        var done = await _groupsPage.CreateGroupAsync(new CreateGroupRequest { Name = "Five-a-side" });

        Assert.True(done);
        var created = Assert.Single(_groupsPage.Groups, g => g.Name == "Five-a-side");
        Assert.Equal(created.Id, _groupsPage.SelectedGroup?.Id);
        Assert.Empty(_groupsPage.Transactions!.Items);
        Assert.Equal(0, _groupsPage.Transactions.TotalCount);
        Assert.Equal(0m, _groupsPage.Balance!.NetBalances.Single().Balance);
    }

    [Fact]
    public async Task Renaming_a_group_renames_it_on_every_expense_row()
    {
        await ReadyAsync();
        var patch = new JsonPatchDocument<CreateGroupRequest>();
        patch.Replace(x => x.Name, "Miami 2026");

        var done = await _groupsPage.UpdateGroupAsync(patch);

        Assert.True(done);
        Assert.Equal("Miami 2026", _groupsPage.SelectedGroup?.Name);
        Assert.Equal("Miami 2026", Assert.Single(_groupsPage.Groups, g => g.Id == Trip).Name);
        Assert.All(_groupsPage.Transactions!.Items, t => Assert.Equal("Miami 2026", t.GroupName));
    }

    [Fact]
    public async Task A_group_change_keeps_the_selection_by_id_across_the_new_list()
    {
        await ReadyAsync();
        _groupsPage.SelectedGroup = _groupsPage.Groups.Single(g => g.Id == Flat);

        await _changes.NotifyGroupsChangedAsync();

        Assert.Equal(Flat, _groupsPage.SelectedGroup?.Id);
        Assert.Single(_groupsPage.Transactions!.Items);
        Assert.Equal(40m, _groupsPage.Balance!.NetBalances.Single().Balance);
    }

    /// <summary>
    /// The card on the group page shows the newest few, so that is what is fetched -- and
    /// the header's count comes from the total rather than from how many arrived.
    /// </summary>
    [Fact]
    public async Task Selecting_a_group_reads_its_newest_expenses_and_how_many_there_are()
    {
        await ReadyAsync();

        for (var i = 0; i < 10; i++)
        {
            _transactions.Add(Expense(Trip, "Weekend in Miami", $"Extra {i}", 5m));
        }

        await _changes.NotifyTransactionsChangedAsync();

        var page = _groupsPage.Transactions!;

        Assert.Equal(GroupsPageStateService.RecentPageSize, page.Items.Count);
        Assert.Equal(12, page.TotalCount);

        _groupsClient.Verify(c => c.GetGroupTransactionsAsync(Trip,
            It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(),
            It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<Guid?>(), "dateTime", true,
            1, GroupsPageStateService.RecentPageSize, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    // ---- Archiving --------------------------------------------------------------------------

    /// <summary>
    /// Archiving is this person's own view of the group, so it is their copy of the list
    /// that changes -- and the group stays selected, because hiding it from a list is not
    /// a change of subject.
    /// </summary>
    [Fact]
    public async Task Archiving_a_group_shows_on_it_and_on_the_list()
    {
        await ReadyAsync();

        var done = await _groupsPage.ArchiveGroupAsync();

        Assert.True(done);
        Assert.True(_groupsPage.SelectedGroup!.IsArchive);
        Assert.True(_groupsPage.Groups.Single(g => g.Id == Trip).IsArchive);

        // Still the group that was selected: archiving is not a change of subject.
        Assert.Equal(Trip, _groupsPage.SelectedGroup.Id);
    }

    [Fact]
    public async Task Unarchiving_takes_it_back()
    {
        await ReadyAsync();
        await _groupsPage.ArchiveGroupAsync();

        var done = await _groupsPage.UnarchiveGroupAsync();

        Assert.True(done);
        Assert.False(_groupsPage.SelectedGroup!.IsArchive);
        // The message names the group. "Group unarchived." told somebody who had just
        // pressed a button the one thing they already knew.
        _snackbar.Verify(sb => sb.Add("Weekend in Miami is back in your list.", Severity.Success,
            It.IsAny<Action<SnackbarOptions>?>(), It.IsAny<string?>()), Times.Once);
    }

    /// <summary>
    /// A refusal says why and changes nothing: the list must not show a group as archived
    /// because the app asked, only because the server agreed.
    /// </summary>
    [Fact]
    public async Task A_refused_archive_is_reported_and_leaves_the_group_alone()
    {
        await ReadyAsync();

        _groupsClient
            .Setup(c => c.ArchiveGroupAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException("nope", 409, "", new Dictionary<string, IEnumerable<string>>(), null));

        var done = await _groupsPage.ArchiveGroupAsync();

        Assert.False(done);
        Assert.False(_groupsPage.SelectedGroup!.IsArchive);
        _snackbar.Verify(sb => sb.Add(It.Is<string>(m => m.StartsWith("Could not archive the group.")),
            Severity.Error, It.IsAny<Action<SnackbarOptions>?>(), It.IsAny<string?>()), Times.Once);
    }

    // ---- Failure ----------------------------------------------------------------------------

    /// <summary>
    /// The write landed; it is the re-read afterwards that failed. Saying "could not update"
    /// would be untrue, and the person might redo a change the server already has.
    /// </summary>
    [Fact]
    public async Task A_failed_refresh_is_reported_as_a_load_failure_not_a_failed_write()
    {
        await ReadyAsync();
        _groupsClient
            .Setup(c => c.GetGroupUserBalanceAsync(It.IsAny<Guid>(), It.IsAny<DateOnly?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException("down", 503, "", new Dictionary<string, IEnumerable<string>>(), null));

        var done = await _transactionCommands.UpdateAsync(Named("Dinner").Id, AmountPatch(120m), "Dinner");

        Assert.True(done);
        Assert.Equal(120m, Named("Dinner").Amount);
        _snackbar.Verify(s => s.Add(It.Is<string>(m => m.StartsWith("Could not load this group.")),
            Severity.Error, It.IsAny<Action<SnackbarOptions>?>(), It.IsAny<string?>()), Times.Once);
        _snackbar.Verify(s => s.Add(It.Is<string>(m => m.StartsWith("Could not update")),
            It.IsAny<Severity>(), It.IsAny<Action<SnackbarOptions>?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Announcing_a_change_with_nobody_listening_completes()
    {
        var changes = new DataChangeNotifier();

        await changes.NotifyTransactionsChangedAsync();
        await changes.NotifyGroupsChangedAsync();
    }
}
