using System.Text.Json;
using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.RecurringExpenses;

/// <summary>
/// Expenses that repeat on a schedule (#546): setting one up, changing, pausing and stopping it.
/// <see cref="CreateDueRecurringExpensesHandler"/> creates the occurrences.
/// </summary>
/// <remarks>
/// Any member of the group may change one, as with every other expense in it; members are
/// equal. Whoever last set it up, changed it or resumed it is who the occurrences are entered
/// by and checked as, so one somebody set up before leaving the group starts working again
/// once anybody still in it saves it.
/// </remarks>
public interface IRecurringExpenseService
{
    /// <summary>A group's repeating expenses that have not been stopped, the next due first.</summary>
    Task<List<RecurringExpenseResponse>> InGroup(Guid groupId, CancellationToken ct = default);

    /// <summary>
    /// Sets one up. The first occurrence is <see cref="RecurringExpenseRequest.StartsOn"/>, or
    /// the first one from today when that is in the past: missed days are not filled in.
    /// </summary>
    Task<RecurringExpenseResponse> Create(RecurringExpenseRequest request, CancellationToken ct = default);

    /// <summary>
    /// Repeats an existing expense from the occurrence after it: same group, payer, category,
    /// split and amount, on the same day of the week, month or year.
    /// </summary>
    Task<RecurringExpenseResponse> Repeat(Guid expenseId, RepeatExpenseRequest request, CancellationToken ct = default);

    /// <summary>
    /// Sets up a monthly one its payer's bank showed, from the latest expense of the series,
    /// whose next charge, on <paramref name="chargedOn"/>, is about to be filed as its first.
    /// It gets its expenses from the bank only (<see cref="RecurringExpense.FromBank"/>).
    /// The caller is the payer, whoever paid the ones before.
    /// </summary>
    Task<RecurringExpenseResponse> FromBank(RecognizedSeries seen, DateOnly chargedOn, CancellationToken ct = default);

    /// <summary>
    /// Changes the occurrences still to come. The group stays the one it was set up in.
    /// Changing the frequency or the start moves the next occurrence to the first one of the
    /// new schedule from today.
    /// </summary>
    Task<RecurringExpenseResponse> Update(Guid id, RecurringExpenseRequest request, CancellationToken ct = default);

    Task<RecurringExpenseResponse> Pause(Guid id, CancellationToken ct = default);

    /// <summary>Resumes from the next occurrence from today; the paused ones are not created.</summary>
    Task<RecurringExpenseResponse> Resume(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Stops it for good. The expenses it already created stay as they are, and the series is
    /// not offered again from the expenses up to today (see <see cref="IRecurringSeries"/>).
    /// </summary>
    Task Stop(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Keeps an occurrence the payer's bank showed no charge for: it stays as it is and is no
    /// longer reported. Returns the repeating expense it belongs to.
    /// </summary>
    Task<RecurringExpenseResponse> Keep(Guid expenseId, CancellationToken ct = default);
}

internal sealed class RecurringExpenseService(
    ICurrentUser userContext,
    AppDbContext dbContext,
    ITransactionService transactions,
    IRecurringSeries series,
    IDueOccurrences occurrences,
    TimeProvider clock) : IRecurringExpenseService
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    public async Task<List<RecurringExpenseResponse>> InGroup(Guid groupId, CancellationToken ct = default)
    {
        var callerId = userContext.User.Id;
        if (!await dbContext.Set<Group>().AnyAsync(group => group.Id == groupId && group.Users.Any(u => u.Id == callerId), ct))
        {
            throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");
        }

        var rows = await dbContext.Set<RecurringExpense>().AsNoTracking()
            .Where(recurring => recurring.GroupId == groupId && recurring.StoppedAt == null)
            // A paused one has no next day to show, so it goes after the running ones.
            .OrderBy(recurring => recurring.PausedAt != null)
            .ThenBy(recurring => recurring.NextOn)
            .ToListAsync(ct);

        return await Describe(rows, ct);
    }

    public async Task<RecurringExpenseResponse> Create(RecurringExpenseRequest request, CancellationToken ct = default)
    {
        var template = await Checked(request with { GroupId = request.GroupId ?? userContext.User.Id }, ct);

        var recurring = new RecurringExpense
        {
            GroupId = template.GroupId!.Value,
            EnteredById = userContext.User.Id,
            Template = JsonSerializer.Serialize(template, Json),
            Frequency = template.Frequency,
            StartsOn = template.StartsOn,
            NextOn = Recurrence.OnOrAfter(template.StartsOn, template.Frequency, Today),
            CreatedAt = clock.GetUtcNow()
        };

        dbContext.Add(recurring);
        await dbContext.SaveChangesAsync(ct);
        await CreateWhatIsDue(recurring, ct);

        return (await Describe([recurring], ct))[0];
    }

    public async Task<RecurringExpenseResponse> Repeat(Guid expenseId, RepeatExpenseRequest request,
        CancellationToken ct = default)
    {
        var expense = await Repeated(expenseId, ct);
        var template = await TemplateFrom(expense, request.Frequency,
            request.From ?? DateOnly.FromDateTime(expense.DateTime.UtcDateTime), ct);

        // A monthly series it is the latest of says what its bank charges will look like:
        // whether the amount moves, and whether the name does.
        var seen = request.Frequency == RepeatFrequency.Monthly ? await series.ForExpense(expense, ct) : null;

        var recurring = new RecurringExpense
        {
            GroupId = expense.GroupId,
            EnteredById = userContext.User.Id,
            Template = JsonSerializer.Serialize(template, Json),
            Frequency = template.Frequency,
            StartsOn = template.StartsOn,
            // The expense itself is the first occurrence.
            NextOn = Recurrence.OnOrAfter(template.StartsOn, template.Frequency,
                Max(Recurrence.After(template.StartsOn, template.Frequency, template.StartsOn), Today)),
            AmountVaries = seen?.AmountVaries ?? false,
            NameDrifts = seen?.NameDrifts ?? false,
            CreatedAt = clock.GetUtcNow()
        };

        dbContext.Add(recurring);
        await dbContext.SaveChangesAsync(ct);
        await CreateWhatIsDue(recurring, ct);

        return (await Describe([recurring], ct))[0];
    }

    public async Task<RecurringExpenseResponse> FromBank(RecognizedSeries seen, DateOnly chargedOn,
        CancellationToken ct = default)
    {
        var expense = await Repeated(seen.Earlier[^1], ct);
        var template = await TemplateFrom(expense, seen.Frequency, chargedOn, ct, userContext.User.Id);

        var recurring = new RecurringExpense
        {
            GroupId = expense.GroupId,
            EnteredById = userContext.User.Id,
            Template = JsonSerializer.Serialize(template, Json),
            Frequency = template.Frequency,
            StartsOn = chargedOn,
            // The charge that was found is its first, so it is expected now.
            NextOn = chargedOn,
            AmountVaries = seen.AmountVaries,
            NameDrifts = seen.NameDrifts,
            FromBank = true,
            CreatedAt = clock.GetUtcNow()
        };

        dbContext.Add(recurring);
        await dbContext.SaveChangesAsync(ct);

        return (await Describe([recurring], ct))[0];
    }

    private async Task<Expense> Repeated(Guid expenseId, CancellationToken ct) =>
        await (await transactions.Get(expenseId, ct))
            .Include(e => e.SplitRuleVersion)
            .Include(e => e.Category)
            .Include(e => e.Group)
            .Include(e => e.Splits)
            .FirstOrDefaultAsync(ct)
        ?? throw new NotFoundException(ErrorCodes.TransactionNotFound, "Transaction not found.");

    /// <summary>
    /// An expense as the template of a repeating one from <paramref name="startsOn"/>: same
    /// group, payer (unless <paramref name="payerId"/> says another), category, tags, merchant,
    /// division and amount. Checked as the caller.
    /// </summary>
    private async Task<RecurringExpenseRequest> TemplateFrom(Expense expense, RepeatFrequency frequency,
        DateOnly startsOn, CancellationToken ct, Guid? payerId = null)
    {
        var ruleId = expense.SplitRuleVersion?.SplitRuleId;
        var usualRuleId = expense.Category is { } category ? category.DefaultSplitRuleId : expense.Group.DefaultSplitRuleId;
        var tagIds = await dbContext.Set<Tag>()
            .Where(tag => tag.Transactions.Any(tagged => tagged.Id == expense.Id))
            .Select(tag => tag.Id)
            .ToListAsync(ct);
        var template = new RecurringExpenseRequest
        {
            GroupId = expense.GroupId,
            PaidByUserId = payerId ?? expense.UserId,
            CategoryId = expense.CategoryId,
            MerchantId = expense.MerchantId,
            TagIds = tagIds.Count > 0 ? tagIds : null,
            // The rule the category (or, without one, the group) divides by anyway is left to it,
            // so changing that rule later changes the occurrences too, as it would an expense
            // typed in then.
            SplitRuleId = ruleId == usualRuleId ? null : ruleId,
            Name = expense.Name,
            Description = expense.Description,
            Currency = expense.Currency,
            Amount = expense.Amount,
            Frequency = frequency,
            StartsOn = startsOn
        };

        // Shares somebody typed in are kept as they were typed. Ones the group's usual division
        // gave are left to it, so a member who joins later is included like on any new expense.
        if (template.SplitRuleId is null && !expense.IsPersonal)
        {
            var usual = await transactions.Preview(template.On(template.StartsOn), ct);
            var stored = expense.Splits.ToDictionary(split => split.UserId, split => split.Amount);
            var same = usual.Splits.Count == stored.Count &&
                       usual.Splits.All(split => stored.TryGetValue(split.UserId, out var amount) && amount == split.Amount);
            if (!same)
            {
                template.Splits = expense.Splits.Select(split => new SplitInput { UserId = split.UserId, Amount = split.Amount })
                    .ToList();
            }
        }

        return await Checked(template, ct);
    }

    public async Task<RecurringExpenseResponse> Update(Guid id, RecurringExpenseRequest request,
        CancellationToken ct = default)
    {
        var recurring = await Existing(id, ct);
        var stored = JsonSerializer.Deserialize<RecurringExpenseRequest>(recurring.Template, Json)!;
        var template = await Checked(request with { GroupId = recurring.GroupId }, ct, stored.TagIds);

        if (template.Frequency != recurring.Frequency || template.StartsOn != recurring.StartsOn)
        {
            recurring.Frequency = template.Frequency;
            recurring.StartsOn = template.StartsOn;
            recurring.NextOn = Recurrence.OnOrAfter(template.StartsOn, template.Frequency, Today);
        }

        recurring.Template = JsonSerializer.Serialize(template, Json);
        recurring.EnteredById = userContext.User.Id;
        // Checked just now as the person who will enter it, so whatever stopped it is fixed.
        recurring.Problem = null;
        // Somebody has looked at it and saved it, so the price it says is the one they mean.
        recurring.PreviousAmount = null;
        await dbContext.SaveChangesAsync(ct);
        await CreateWhatIsDue(recurring, ct);

        return (await Describe([recurring], ct))[0];
    }

    public async Task<RecurringExpenseResponse> Pause(Guid id, CancellationToken ct = default)
    {
        var recurring = await Existing(id, ct);
        recurring.PausedAt ??= clock.GetUtcNow();
        await dbContext.SaveChangesAsync(ct);

        return (await Describe([recurring], ct))[0];
    }

    public async Task<RecurringExpenseResponse> Resume(Guid id, CancellationToken ct = default)
    {
        var recurring = await Existing(id, ct);
        if (recurring.PausedAt is not null)
        {
            recurring.PausedAt = null;
            recurring.NextOn = Recurrence.OnOrAfter(recurring.StartsOn, recurring.Frequency, Max(recurring.NextOn, Today));
            recurring.EnteredById = userContext.User.Id;
            recurring.Problem = null;
            recurring.PausedForNoCharge = false;
            recurring.MissedOn = null;
            await dbContext.SaveChangesAsync(ct);
            await CreateWhatIsDue(recurring, ct);
        }

        return (await Describe([recurring], ct))[0];
    }

    public async Task Stop(Guid id, CancellationToken ct = default)
    {
        var recurring = await Existing(id, ct);
        recurring.StoppedAt = clock.GetUtcNow();
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<RecurringExpenseResponse> Keep(Guid expenseId, CancellationToken ct = default)
    {
        var callerId = userContext.User.Id;
        var occurrence = await dbContext.Set<Expense>()
                             .Include(expense => expense.RecurringExpense)
                             .FirstOrDefaultAsync(expense => expense.Id == expenseId &&
                                                             expense.RecurringExpenseId != null &&
                                                             expense.Group.Users.Any(u => u.Id == callerId), ct)
                         ?? throw new NotFoundException(ErrorCodes.TransactionNotFound, "Transaction not found.");

        if (occurrence.BankCheck == OccurrenceBankCheck.NotSeen)
        {
            occurrence.BankCheck = OccurrenceBankCheck.Kept;
            await dbContext.SaveChangesAsync(ct);
        }

        return (await Describe([occurrence.RecurringExpense!], ct))[0];
    }

    /// <summary>
    /// The template with the payer filled in, once a first occurrence of it has been divided
    /// as the caller: what would be refused on its day is refused now, with the same code.
    /// A tag that is not one of the group's is refused as on an expense, unless the template
    /// already carried it: a tag deleted since is dropped, so the rent can still be edited.
    /// </summary>
    private async Task<RecurringExpenseRequest> Checked(RecurringExpenseRequest request, CancellationToken ct,
        IReadOnlyList<Guid>? storedTagIds = null)
    {
        var template = request with { PaidByUserId = request.PaidByUserId ?? userContext.User.Id };
        await transactions.Preview(template.On(template.StartsOn), ct);

        if (template.TagIds is { Count: > 0 } tagIds)
        {
            var found = (await TagService.ForExpense(dbContext, template.GroupId!.Value, tagIds, ct, skipMissing: true))
                .Select(tag => tag.Id)
                .ToList();
            if (tagIds.Except(found).Except(storedTagIds ?? []).Any())
            {
                throw new NotFoundException(ErrorCodes.TagNotFound, "Tag not found.");
            }

            template = template with { TagIds = found.Count > 0 ? [.. tagIds.Distinct().Where(found.Contains)] : null };
        }

        return template;
    }

    private async Task<RecurringExpense> Existing(Guid id, CancellationToken ct)
    {
        var callerId = userContext.User.Id;
        return await dbContext.Set<RecurringExpense>()
                   .FirstOrDefaultAsync(recurring => recurring.Id == id && recurring.StoppedAt == null &&
                                                     recurring.Group.Users.Any(u => u.Id == callerId), ct)
               // Another group's says what a missing one says.
               ?? throw new NotFoundException(ErrorCodes.RecurringExpenseNotFound, "Repeating expense not found.");
    }

    private async Task<List<RecurringExpenseResponse>> Describe(IReadOnlyList<RecurringExpense> rows,
        CancellationToken ct)
    {
        var templates = rows.Select(row => JsonSerializer.Deserialize<RecurringExpenseRequest>(row.Template, Json)!).ToList();
        var payerIds = templates.Select(template => template.PaidByUserId).OfType<Guid>().Distinct().ToList();
        var payers = await dbContext.Set<User>().AsNoTracking()
            .Where(user => payerIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, People.Display, ct);

        // Two per repeating expense at most: its latest occurrence, and its latest one the
        // payer's bank has not shown.
        var ids = rows.Select(row => row.Id).ToList();
        var occurrences = await dbContext.Set<Expense>().AsNoTracking()
            .Where(expense => expense.RecurringExpenseId != null && ids.Contains(expense.RecurringExpenseId.Value))
            .Select(expense => new
            {
                RecurringId = expense.RecurringExpenseId!.Value,
                expense.Id,
                expense.DateTime,
                expense.Amount,
                expense.BankCheck
            })
            .ToListAsync(ct);
        var byRecurring = occurrences
            .GroupBy(occurrence => occurrence.RecurringId)
            .ToDictionary(same => same.Key, same => same.OrderByDescending(occurrence => occurrence.DateTime).ToList());

        RecurringOccurrenceResponse? Occurrence(Guid id, bool notSeenOnly) =>
            byRecurring.GetValueOrDefault(id)?
                .Where(occurrence => !notSeenOnly || occurrence.BankCheck == OccurrenceBankCheck.NotSeen)
                .Select(occurrence => new RecurringOccurrenceResponse(occurrence.Id,
                    DateOnly.FromDateTime(occurrence.DateTime.UtcDateTime), occurrence.Amount, occurrence.BankCheck))
                .FirstOrDefault();

        return rows.Select((row, i) => new RecurringExpenseResponse(
                row.Id,
                row.GroupId,
                templates[i] with { Frequency = row.Frequency, StartsOn = row.StartsOn },
                templates[i].PaidByUserId is { } payer && payers.TryGetValue(payer, out var name) ? name : "",
                row.EnteredById,
                row.NextOn,
                row.PausedAt is not null,
                row.Problem,
                row.PausedForNoCharge,
                Occurrence(row.Id, notSeenOnly: false),
                Occurrence(row.Id, notSeenOnly: true),
                row.PreviousAmount,
                row.FromBank,
                row.MissedOn))
            .ToList();
    }

    /// <summary>
    /// A day that has already come is created now rather than at the job's next daily run,
    /// the way the job would create it.
    /// </summary>
    private async Task CreateWhatIsDue(RecurringExpense recurring, CancellationToken ct)
    {
        if (recurring.FromBank || recurring.PausedAt is not null || recurring.NextOn > Today)
        {
            return;
        }

        await occurrences.CatchUp(recurring.Id, ct);
        await dbContext.Entry(recurring).ReloadAsync(ct);
    }

    private static DateOnly Max(DateOnly a, DateOnly b) => a > b ? a : b;
}
