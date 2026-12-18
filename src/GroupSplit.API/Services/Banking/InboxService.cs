using GroupSplit.API.Errors;
using GroupSplit.API.Services;
using GroupSplit.API.Services.Banking.Suggestions;
using GroupSplit.API.Services.RecurringExpenses;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.Banking;

public interface IInboxService
{
    /// <summary>
    /// The imported rows the caller may see, filtered by what has been done with them.
    /// Superseded rows are never among them.
    /// </summary>
    Task<IQueryable<BankTransaction>> List(InboxFilter? filter, CancellationToken ct = default);

    /// <summary>
    /// How many rows are waiting, and -- when asked -- how many of those look like an
    /// expense already recorded.
    /// </summary>
    /// <param name="withDuplicates">
    /// Whether to run the matcher over the waiting rows as well as counting them. Off by
    /// default because the nav badge reads this on every page and only needs the count.
    /// </param>
    /// <remarks>
    /// The duplicate count is of rows carrying a <see cref="MatchConfidence.Confident"/>
    /// match, not of rows carrying any. A screen or a badge that says some of these may
    /// already be recorded should be right about it, and a possible match is not that claim
    /// -- it is a question asked of whoever files the row.
    /// </remarks>
    Task<InboxSummaryResponse> Summary(bool withDuplicates = false, CancellationToken ct = default);

    /// <summary>
    /// Turns a row into an expense: copies the bank's facts, applies the category's
    /// division, and links the two.
    /// </summary>
    Task<Expense> File(Guid id, FileBankTransactionRequest request, CancellationToken ct = default);

    /// <summary>
    /// Expenses already recorded that this row could be, best first. A suggestion, and
    /// nothing happens on the strength of it.
    /// </summary>
    Task<IReadOnlyList<DuplicateMatch>> Matches(Guid id, CancellationToken ct = default);

    /// <summary>
    /// The same question for several rows at once, keyed by row id, for a listing that has
    /// to say it on every row it shows.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<DuplicateMatch>>> Matches(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// Attaches the row to an expense that is already there, instead of making a second one.
    /// </summary>
    Task<Expense> Link(Guid id, LinkBankTransactionRequest request, CancellationToken ct = default);

    /// <summary>
    /// Records that the row and that expense are not the same money, so the pair is not
    /// suggested again.
    /// </summary>
    Task DismissMatch(Guid id, DismissBankMatchRequest request, CancellationToken ct = default);

    /// <summary>
    /// Where each of these rows probably goes. Only rows still waiting, going out, and not
    /// possibly recorded already are asked about -- the question for a possible duplicate
    /// is whether to record anything at all -- and the rest are simply not in the answer.
    /// </summary>
    Task<IReadOnlyList<FilingSuggestionResponse>> Suggest(SuggestFilingsRequest request, CancellationToken ct = default);

    /// <summary>Takes a row out of the inbox without making anything of it.</summary>
    Task Ignore(Guid id, CancellationToken ct = default);

    /// <summary>Puts an ignored row back.</summary>
    Task Restore(Guid id, CancellationToken ct = default);

    /// <summary>
    /// The monthly series a waiting row looks like the latest of, so filing it can offer to
    /// repeat it; null when there is none, or the row is not waiting.
    /// </summary>
    Task<RecurringSeriesHint?> Repeats(Guid id, CancellationToken ct = default);
}

/// <summary>
/// What a person does with the rows a sync brought in.
/// </summary>
/// <remarks>
/// Filing goes through <see cref="ITransactionService.Create"/> rather than building an
/// expense here, so the category default, the even fallback, the membership checks and the
/// splits-must-sum rule are the ones a typed expense already meets. What this adds is the
/// link back and the row's new status, and the guards that only make sense for imported
/// money: a row already filed must not become a second one, and
/// a row that looks like an expense somebody has already recorded is not filed until they
/// have been told and have said which it is.
/// <para>
/// What counts as looking like one is <see cref="IDuplicateMatcher"/>'s and not this
/// class's. Everything here does with a match is raise it, act on the answer, or remember
/// that the answer was no.
/// </para>
/// </remarks>
public sealed class InboxService(
    ICurrentUser userContext,
    AppDbContext dbContext,
    ITransactionService transactions,
    IDuplicateMatcher matcher,
    IFilingSuggester suggester,
    IAccountDataGuard accountData,
    IRecurringSeries series,
    IRecurringExpenseService recurring) : IInboxService
{
    public Task<IQueryable<BankTransaction>> List(InboxFilter? filter, CancellationToken ct = default)
    {
        var wanted = Stored(filter?.Status ?? InboxStatus.New);

        // Hoisted out of the expression so the comparison is against a parameter rather than
        // a property read the provider would have to translate. Both ends are inclusive: a
        // person narrowing to a month means the whole month, last day included.
        var after = filter?.From;
        var before = filter?.To;
        var search = string.IsNullOrWhiteSpace(filter?.Search) ? null : filter.Search.Trim().ToLowerInvariant();

        // Against the authorized date where the provider knows it, which is the date the row
        // shows and therefore the one somebody is filtering by. A card charge often posts
        // days after it was spent, and matching on the posting date would put a row dated
        // the 30th of last month inside "this month" -- the row would then sit under a
        // heading naming a span its own date is outside of. InboxApi.Sort orders by the same
        // date for the same reason: what is filtered, ordered and shown has to be one date.
        return Task.FromResult(Owned().Where(row =>
            row.Status == wanted &&
            (after == null || (row.AuthorizedDate ?? row.Date) >= after) &&
            (before == null || (row.AuthorizedDate ?? row.Date) <= before) &&
            (search == null || row.Description.ToLower().Contains(search) ||
             (row.MerchantName != null && row.MerchantName.ToLower().Contains(search)) ||
             row.Account.Name.ToLower().Contains(search))));
    }

    public async Task<InboxSummaryResponse> Summary(bool withDuplicates = false,
        CancellationToken ct = default)
    {
        // Counted where the rows are. A first bank link brings in about two years of them, and
        // this is read on every page and again after every write.
        var waiting = Owned().Where(row => row.Status == BankTransactionStatus.New);
        var count = await waiting.CountAsync(ct);

        if (!withDuplicates)
        {
            return new InboxSummaryResponse(count);
        }

        return new InboxSummaryResponse(count, await matcher.CountConfident(waiting, ct));
    }

    public async Task<Expense> File(Guid id, FileBankTransactionRequest request, CancellationToken ct = default)
    {
        // Held across both saves, and the row read after it: a second request for the same
        // row (two tabs, a bulk run, an agent's retry) waits here and then finds it filed,
        // instead of passing the check too and adding a second expense.
        await using var lease = await accountData.Acquire(userContext.User.Id, ct: ct);
        var retrying = false;

        return await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (retrying)
            {
                dbContext.StartOver(userContext.User);
            }

            retrying = true;
            return await FileAttempt(id, request, ct);
        });
    }

    /// <summary>
    /// The expense and the row's link to it, in one transaction. Creating the expense saves
    /// it, and the link and the row's status are a second save; a request that stopped
    /// between them left the expense with the row still waiting, and filing the row again
    /// recorded the money twice (#595).
    /// </summary>
    private async Task<Expense> FileAttempt(Guid id, FileBankTransactionRequest request, CancellationToken ct)
    {
        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(ct)
            : null;
        var row = await Existing(id, ct);

        if (row.Status == BankTransactionStatus.Filed)
        {
            throw new ConflictException(ErrorCodes.BankTransactionAlreadyFiled,
                "This imported transaction has already been added as an expense.");
        }

        // Bank credits already use the ledger's refund sign: negative amounts and
        // negative shares reduce spending and reverse the recipient's group balance.
        await RefuseCurrencyMismatch(row, request.GroupId, ct);

        // Before the expense exists, not after: a duplicate discovered afterwards is a
        // wrong balance somebody has to notice and undo. The refusal names what it matched,
        // and the person answers it -- by filing anyway, because they really did pay twice,
        // or by pointing the row at the expense that is already there through Link.
        //
        // Over either grade, deliberately. A tip added to a dinner is the likeliest
        // duplicate there is and it is only ever a possible match, so a guard that asked for
        // a confident one would let the commonest case through in silence. What the grade
        // decides is how loudly a suggestion is announced to somebody who has not touched
        // the row -- not whether the money can be recorded twice without a word.
        if (!request.FileAnyway)
        {
            var matches = await matcher.ExpensesLike(row, ct);

            if (matches.Count > 0)
            {
                throw new ConflictException(ErrorCodes.PossibleDuplicateExpense, Refusal(matches))
                    .WithExtension(ProblemDetails.MatchesExtension, matches.ToResponses());
            }
        }

        var expense = await transactions.Create(new CreateTransactionRequest
        {
            GroupId = request.GroupId,
            CategoryId = request.CategoryId,
            // The row's owner, always: a bank row is their card charge, so it is never
            // somebody else's payment (#607).
            SplitRuleId = request.SplitRuleId,
            Splits = request.Splits,
            Name = Named(request.Name, row),
            Description = request.Description,
            Amount = row.Amount,
            // What the bank said it was in. Left out, a row kept personal was stamped with
            // the default currency, so a 20.00 EUR charge became a 20.00 USD expense; a
            // personal expense may be in any currency, and a group's was checked above.
            Currency = row.Currency,
            // A statement has a date and not an instant. Midnight UTC keeps it the day the
            // bank said, whichever zone it is later read in.
            DateTime = row.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
        }, TransactionSource.Bank, ct);

        expense.BankTransaction = row;
        expense.BankTransactionId = row.Id;
        // Where it was spent, carried onto the ledger. A link and not a name, so an expense
        // filed today shows the logo a provider only supplies next month.
        expense.MerchantId = row.MerchantId;
        row.Status = BankTransactionStatus.Filed;

        await dbContext.SaveChangesAsync(ct);

        // In the same transaction, so a repeat that is refused leaves the row waiting.
        if (request.Repeat is { } repeat)
        {
            await recurring.Repeat(expense.Id, repeat with { From = row.Date }, ct);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }

        return expense;
    }

    public async Task<RecurringSeriesHint?> Repeats(Guid id, CancellationToken ct = default)
    {
        var row = await Owned().AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == id && row.Status == BankTransactionStatus.New, ct);

        return row is null ? null : await series.ForRow(row, userContext.User.Id, ct);
    }

    /// <summary>
    /// How sure to sound about it. The same refusal carries both grades, and claiming the
    /// row *is* an expense already recorded when the amounts merely sit within a quarter of
    /// each other is how a person learns to stop reading the sentence.
    /// </summary>
    private static string Refusal(IReadOnlyList<DuplicateMatch> matches) =>
        matches.Any(match => match.Confidence == MatchConfidence.Confident)
            ? "This looks like an expense you have already recorded."
            : "This could be an expense you have already recorded.";

    public async Task<IReadOnlyList<DuplicateMatch>> Matches(Guid id, CancellationToken ct = default)
    {
        var row = await Existing(id, ct);

        return await matcher.ExpensesLike(row, ct);
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DuplicateMatch>>> Matches(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<DuplicateMatch>>();
        }

        // Through the caller's own rows, like every other read here: ids that are not
        // theirs simply do not come back, and nothing says whether they exist.
        var rows = await Owned().Where(row => ids.Contains(row.Id)).ToListAsync(ct);

        return await matcher.ExpensesLike(rows, ct);
    }

    public async Task<Expense> Link(Guid id, LinkBankTransactionRequest request, CancellationToken ct = default)
    {
        // The same lock as File, so a link racing a filing of the same row waits for it.
        await using var lease = await accountData.Acquire(userContext.User.Id, ct: ct);
        var row = await Existing(id, ct);

        if (row.Status == BankTransactionStatus.Filed)
        {
            throw new ConflictException(ErrorCodes.BankTransactionAlreadyFiled,
                "This imported transaction has already been added as an expense.");
        }

        if (row.Amount < 0)
        {
            throw new UnprocessableException(ErrorCodes.BankTransactionIsCredit,
                    "This is money coming in, so it is not an expense to attach to one.")
                .WithExtension("amount", row.Amount);
        }

        var expense = await Mine(request.TransactionId, ct);

        // Paying for it is not enough: linking writes the shop and the bank row onto an
        // expense every member of its group sees, and somebody who left that group may
        // read what they paid there but no longer change it.
        var stillIn = await dbContext.Entry(userContext.User).Collection(user => user.Groups).Query()
            .AnyAsync(group => group.Id == expense.GroupId, ct);

        if (!stillIn)
        {
            throw new ConflictException(ErrorCodes.TransactionGroupLeft,
                "You are no longer in this expense's group, so it cannot be changed.");
        }

        if (expense.BankTransactionId is not null
            && await DuplicateMatcher.Holding(dbContext, expense.BankTransactionId).AnyAsync(ct))
        {
            throw new ConflictException(ErrorCodes.TransactionAlreadyImported,
                "That expense already came from a bank transaction.");
        }

        if (!string.Equals(expense.Currency, row.Currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException(ErrorCodes.CurrencyMismatch,
                    $"This is in {row.Currency} and that expense is in {expense.Currency}.")
                .WithExtension("transactionCurrency", row.Currency)
                .WithExtension("expenseCurrency", expense.Currency);
        }

        await TakeOverFromAsync(expense, row, ct);

        // The same link filing makes, and nothing else. The expense keeps the amount, the
        // date and the division it was recorded with: the person wrote those down, and the
        // bank settling for a different figure is not a correction anybody asked for.
        expense.BankTransaction = row;
        expense.BankTransactionId = row.Id;
        // The merchant comes across on a link too. Pointing a row at an expense somebody
        // typed in is how that expense learns where it happened -- the amount and the date
        // it keeps, because those were written down on purpose, but nobody typed a shop.
        expense.MerchantId = row.MerchantId;
        row.Status = BankTransactionStatus.Filed;

        // An occurrence of a repeating expense now has its charge, which is what its list
        // shows and what stops it being reported as not seen in the bank.
        if (expense.RecurringExpenseId is not null)
        {
            expense.BankCheck = OccurrenceBankCheck.Confirmed;
        }

        await dbContext.SaveChangesAsync(ct);

        return expense;
    }

    /// <summary>
    /// Linking a row to an expense whose own row the bank withdrew: the new row takes over
    /// from the old one, the way a posted row takes over from its pending one.
    /// </summary>
    /// <remarks>
    /// The case the matcher now raises. A pending row filed as an expense, withdrawn, and
    /// re-posted under a new id without naming it, is the same money arriving twice -- and
    /// the answer "that is the same payment" has to be one linking can act on. The old row
    /// is marked superseded rather than left filed with no expense, so it never reads as a
    /// filing nobody can undo, and the receipt files that came with the expense now name
    /// the row the expense points at.
    /// </remarks>
    private async Task TakeOverFromAsync(Expense expense, BankTransaction row, CancellationToken ct)
    {
        if (expense.BankTransactionId is not { } previousId)
        {
            return;
        }

        // Only a row of the caller's own. The expense's old row can be another member's --
        // one they filed naming the caller as payer -- and a link is no licence to change
        // somebody else's bank data (#456).
        var previous = await dbContext.Set<BankTransaction>().FirstOrDefaultAsync(
            old => old.Id == previousId && old.Account.Connection.UserId == userContext.User.Id, ct);

        if (previous is null)
        {
            return;
        }

        if (previous.Status is BankTransactionStatus.Filed)
        {
            previous.Status = BankTransactionStatus.Superseded;
        }

        if (row.ReplacesId is null)
        {
            row.Replaces = previous;
            row.ReplacesId = previous.Id;
        }
    }

    public async Task<IReadOnlyList<FilingSuggestionResponse>> Suggest(
        SuggestFilingsRequest request, CancellationToken ct = default)
    {
        var receipts = request.Rows
            .GroupBy(row => row.Id)
            .ToDictionary(same => same.Key, same => same.First().Receipt);

        var ids = receipts.Keys.ToList();

        var rows = await Owned()
            .Include(row => row.Account)
            .Where(row => ids.Contains(row.Id)
                          && (row.Status == BankTransactionStatus.New || row.Status == BankTransactionStatus.Ignored)
                          && row.Amount >= 0)
            .ToListAsync(ct);

        var duplicates = await matcher.ExpensesLike(rows, ct);

        var suggestions = await suggester.Suggest(
            [.. rows
                .Where(row => duplicates.GetValueOrDefault(row.Id) is not { Count: > 0 })
                .Select(row => (new FilingInput(row.Id, row.AuthorizedDate ?? row.Date,
                    row.Amount, row.Currency, row.Description, row.MerchantName, row.MerchantId,
                    row.ProviderCategory, row.ProviderCategoryDetailed, row.Account.Name,
                    row.PaymentChannel, row.City), receipts[row.Id]))],
            ct);
        return [.. suggestions.Select(result => new FilingSuggestionResponse(result.SourceId,
            result.Destination.GroupId, result.Destination.GroupName, result.Destination.IsPersonal,
            result.Destination.CategoryId, result.Destination.CategoryName, result.Destination.Confidence,
            result.Destination.SplitRuleId, result.Destination.SplitRuleName))];
    }

    public async Task DismissMatch(Guid id, DismissBankMatchRequest request, CancellationToken ct = default)
    {
        var row = await Existing(id, ct);
        var expense = await Mine(request.TransactionId, ct);

        await matcher.Dismiss(row, expense, ct);
    }

    public async Task Ignore(Guid id, CancellationToken ct = default)
    {
        // The same lock as File: an Ignore racing a filing would otherwise read the row as
        // new and save Ignored over Filed, and restoring it then lets it be filed again.
        await using var lease = await accountData.Acquire(userContext.User.Id, ct: ct);
        var row = await Existing(id, ct);

        if (row.Status == BankTransactionStatus.Filed)
        {
            throw new ConflictException(ErrorCodes.BankTransactionAlreadyFiled,
                "This one is already an expense. Delete the expense and it comes back here.");
        }

        row.Status = BankTransactionStatus.Ignored;
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task Restore(Guid id, CancellationToken ct = default)
    {
        await using var lease = await accountData.Acquire(userContext.User.Id, ct: ct);
        var row = await Existing(id, ct);

        if (row.Status == BankTransactionStatus.Ignored)
        {
            row.Status = BankTransactionStatus.New;
            await dbContext.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// The rows belonging to the caller's own connections. Bank data is a person's, so this
    /// is not scoped by group and never widens to one.
    /// </summary>
    private IQueryable<BankTransaction> Owned() =>
        dbContext.Set<BankTransaction>()
            .Where(row => row.Account.Connection.UserId == userContext.User.Id
                          && row.Status != BankTransactionStatus.Superseded);

    private async Task<BankTransaction> Existing(Guid id, CancellationToken ct) =>
        await Owned().FirstOrDefaultAsync(row => row.Id == id, ct)
        // Somebody else's row, and a superseded one, take this path too: both say the same
        // thing, which is that it is not the caller's to act on.
        ?? throw new NotFoundException(ErrorCodes.BankTransactionNotFound, "Imported transaction not found.");

    /// <summary>
    /// The caller's own expense, by id: one they paid for, wherever it sits.
    /// </summary>
    /// <remarks>
    /// Narrower than what they may read. A bank row is one person's card charge, so the
    /// only expense it can be the same money as is one they are down as having paid --
    /// anything else is somebody else's, and a 404 says that the way the rest of the API
    /// says it.
    /// </remarks>
    private async Task<Expense> Mine(Guid transactionId, CancellationToken ct) =>
        await dbContext.Set<Expense>()
            .FirstOrDefaultAsync(expense => expense.Id == transactionId
                                            && expense.UserId == userContext.User.Id, ct)
        ?? throw new NotFoundException(ErrorCodes.TransactionNotFound, "Transaction not found.");

    /// <summary>
    /// A group's balances are one currency, and conversion is out of scope, so a row in
    /// another one cannot join them. Checked before the expense is created rather than
    /// after, and only for a group the caller is actually in -- otherwise the group's own
    /// 404 is the answer, and this must not leak that the group exists. Never for the
    /// caller's personal group, null or named, which takes any currency: nothing sums it
    /// with anybody else's.
    /// </summary>
    private async Task RefuseCurrencyMismatch(BankTransaction row, Guid? groupId, CancellationToken ct)
    {
        if (groupId is not { } id || id == userContext.User.Id)
        {
            return;
        }

        var currency = await dbContext.Entry(userContext.User).Collection(user => user.Groups).Query()
            .Where(group => group.Id == id)
            .Select(group => group.Currency)
            .FirstOrDefaultAsync(ct);

        if (currency is null || string.Equals(currency, row.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new ConflictException(ErrorCodes.CurrencyMismatch,
                $"This is in {row.Currency} and the group keeps its balances in {currency}.")
            .WithExtension("transactionCurrency", row.Currency)
            .WithExtension("groupCurrency", currency);
    }

    private static string Named(string? requested, BankTransaction row) =>
        string.IsNullOrWhiteSpace(requested)
            ? Clip(string.IsNullOrWhiteSpace(row.MerchantName) ? BankDescriptions.Readable(row.Description) : row.MerchantName, TransactionNames.MaxLength)
            : requested;

    private static string Clip(string value, int maxLength) =>
        value.Length > maxLength ? value[..maxLength] : value;

    /// <summary>The stored status a wire one asks for.</summary>
    private static BankTransactionStatus Stored(InboxStatus status) => status switch
    {
        InboxStatus.New => BankTransactionStatus.New,
        InboxStatus.Filed => BankTransactionStatus.Filed,
        InboxStatus.Ignored => BankTransactionStatus.Ignored,
        _ => BankTransactionStatus.New
    };
}
