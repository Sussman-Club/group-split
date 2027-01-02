using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// Who added an expense, who changed it since and what each change moved (#457).
/// </summary>
public class TransactionHistoryListTest : ComponentTest
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Loraine = Guid.NewGuid();
    private static readonly Guid Flat = Guid.NewGuid();
    private readonly Guid _expense = Guid.NewGuid();
    private readonly Mock<ITransactionsClient> _transactions = new();

    public TransactionHistoryListTest() => Services.AddSingleton(_transactions.Object);

    private static TransactionStateResponse State(decimal amount, Guid paidBy, params (Guid Who, string Name, decimal Share)[] shares) =>
        new("Dinner", amount, "EUR", new DateTimeOffset(2026, 9, 3, 20, 0, 0, TimeSpan.Zero),
            paidBy, paidBy == Me ? "Ana Benitez" : "Loraine Monteagudo", Flat, "Flat", null, null,
            shares.Select(share => new TransactionSplitResponse(share.Who, share.Name, share.Share, false)).ToList());

    private static TransactionChangeResponse Change(TransactionChangeKind kind, Guid? by, string? byName,
        TransactionStateResponse? before, TransactionStateResponse? after, int minutes,
        TransactionSource? source = null, bool transfer = false) =>
        new(Guid.NewGuid(), kind, new DateTimeOffset(2026, 9, 3, 20, minutes, 0, TimeSpan.Zero), by, byName,
            source, transfer, before, after);

    private IRenderedComponent<TransactionHistoryList> Show(params TransactionChangeResponse[] changes)
    {
        _transactions.Setup(client => client.GetTransactionHistoryAsync(_expense, It.IsAny<CancellationToken>()))
            .ReturnsAsync(changes);
        return Render<TransactionHistoryList>(parameters => parameters
            .Add(list => list.TransactionId, _expense)
            .Add(list => list.Me, Me));
    }

    [Fact]
    public void Says_who_changed_what_newest_first()
    {
        var added = State(40m, Me, (Me, "Ana Benitez", 20m), (Loraine, "Loraine Monteagudo", 20m));
        var changed = State(50m, Loraine, (Me, "Ana Benitez", 25m), (Loraine, "Loraine Monteagudo", 25m));

        var list = Show(
            Change(TransactionChangeKind.Created, Me, "Ana Benitez", null, added, 0, TransactionSource.Manual),
            Change(TransactionChangeKind.Edited, Loraine, "Loraine Monteagudo", added, changed, 5));

        var entries = list.FindAll(".gs-history-entry");
        Assert.Equal(2, entries.Count);
        Assert.Contains("Loraine Monteagudo changed this", entries[0].TextContent);
        Assert.Contains("You added this", entries[1].TextContent);
        Assert.Contains("Changed once since it was added", list.Find("summary").TextContent);

        var lines = entries[0].QuerySelectorAll(".gs-history-line").Select(line => line.TextContent).ToList();
        Assert.Contains(lines, line => line.Contains("Total") && line.Contains("40") && line.Contains("50"));
        Assert.Contains(lines, line => line.Contains("Payer") && line.Contains("You") && line.Contains("Loraine Monteagudo"));
        Assert.Contains(lines, line => line.Contains("Your share") && line.Contains("20") && line.Contains("25"));
        Assert.Contains(lines, line => line.Contains("Loraine Monteagudo's share"));
        // Nothing about what stayed put.
        Assert.DoesNotContain(lines, line => line.Contains("Name") || line.Contains("Group") || line.Contains("Date"));
        Assert.Empty(entries[1].QuerySelectorAll(".gs-history-line"));
    }

    [Fact]
    public void A_repeating_expense_says_it_was_added_on_its_day()
    {
        var day = State(40m, Me, (Me, "Ana Benitez", 40m));

        var scheduled = Show(Change(TransactionChangeKind.Created, null, null, null, day, 0, TransactionSource.Schedule));
        Assert.Contains("Added on its day by a repeating expense", scheduled.Find(".gs-history-who").TextContent);
        Assert.Contains("Not changed since it was added", scheduled.Find("summary").TextContent);
    }

    [Fact]
    public void A_settlement_is_recorded_not_confirmed()
    {
        var paid = State(10m, Loraine, (Me, "Ana Benitez", 10m));

        var list = Show(Change(TransactionChangeKind.Created, Loraine, "Loraine Monteagudo", null, paid, 0,
            TransactionSource.Manual, transfer: true));

        Assert.Equal("Loraine Monteagudo recorded this repayment", list.Find(".gs-history-who").TextContent);
    }

    [Fact]
    public void A_deleted_account_and_a_move_from_another_group_still_read_as_sentences()
    {
        var before = State(40m, Me, (Me, "Ana Benitez", 20m), (Loraine, "", 20m));
        var after = State(50m, Me, (Me, "Ana Benitez", 25m), (Loraine, "", 25m));

        var entries = Show(
            Change(TransactionChangeKind.Edited, Me, "Ana Benitez", null, before, 0),
            Change(TransactionChangeKind.Edited, Loraine, "", before, after, 5)).FindAll(".gs-history-entry");

        Assert.Contains("Deleted account changed this", entries[0].TextContent);
        Assert.Contains("Deleted account's share", entries[0].TextContent);
        Assert.Contains("You moved this here from another group", entries[1].TextContent);
    }

    /// <summary>Recorded before histories were kept, or not readable: no section at all.</summary>
    [Fact]
    public void Nothing_to_show_shows_nothing()
    {
        Assert.Empty(Show().FindAll("[data-testid=transaction-history]"));

        _transactions.Setup(client => client.GetTransactionHistoryAsync(_expense, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));
        var failed = Render<TransactionHistoryList>(parameters => parameters.Add(list => list.TransactionId, _expense));
        Assert.Empty(failed.FindAll("[data-testid=transaction-history]"));

        // A request that timed out is as unreadable, not an error over the expense.
        _transactions.Setup(client => client.GetTransactionHistoryAsync(_expense, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("timed out"));
        var timedOut = Render<TransactionHistoryList>(parameters => parameters.Add(list => list.TransactionId, _expense));
        Assert.Empty(timedOut.FindAll("[data-testid=transaction-history]"));
    }
}
