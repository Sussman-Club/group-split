using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services.SplitRuleHandlers;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services;

public interface IReceiptService
{
    /// <summary>Builds and validates a receipt for creation or preview without saving it.</summary>
    Task<Receipt> PrepareDraft(Expense expense, SaveReceiptRequest request, CancellationToken ct = default);
    Task<Receipt> ForExpense(Guid expenseId, CancellationToken ct = default);
    Task<Receipt> SaveForExpense(Guid expenseId, SaveReceiptRequest request, CancellationToken ct = default);

    Task<Receipt> PatchItem(Guid expenseId, Guid itemId, JsonPatchDocument<ReceiptItemPatch> patch,
        CancellationToken ct = default);

    Task<Receipt> SetRule(Guid expenseId, Guid itemId, SetReceiptItemRuleRequest request,
        CancellationToken ct = default);

    Task<ReceiptDivisionResponse> Preview(Guid expenseId, CancellationToken ct = default);
    Task<Expense> Divide(Guid expenseId, CancellationToken ct = default);
    Task<ReceiptResponse> ResponseFor(Receipt receipt, Guid? expenseId = null, CancellationToken ct = default);
    Task DeleteForExpense(Guid expenseId, CancellationToken ct = default);
}

public class ReceiptService(
    AppDbContext dbContext,
    ICurrentUser userContext,
    IGroupParticipants participants,
    IExpenseSplitter splitter,
    ISplitRuleHandler handlers,
    IEvenSplitRule evenRule) : IReceiptService
{
    public async Task<Receipt> ForExpense(Guid expenseId, CancellationToken ct = default)
    {
        await VisibleExpense(expenseId, ct);
        return await Loaded().FirstOrDefaultAsync(r => r.ExpenseId == expenseId, ct)
               ?? throw new NotFoundException(ErrorCodes.ReceiptNotFound, "This expense has no itemized bill.");
    }

    /// <summary>
    /// The bill on the wire, with the flag that says whether dividing by it would work.
    /// </summary>
    /// <remarks>
    /// Answered by actually dividing it and throwing the answer away, rather than by a second
    /// set of checks that would eventually disagree with the first: a screen offering a
    /// button that then refuses is worse than one that never offered it. The three refusals
    /// caught here are the three the division raises about the bill -- a line with no rule, a
    /// rule that no longer fits, figures that do not add up -- and each of them means "not
    /// yet", not "something went wrong".
    /// </remarks>
    public async Task<ReceiptResponse> ResponseFor(Receipt receipt, Guid? expenseId = null,
        CancellationToken ct = default)
    {
        var expense = await VisibleExpense(receipt.ExpenseId ?? throw new InvalidOperationException("Receipt is not filed."), ct);
        // Personal receipts are useful as itemized records even though they never produce
        // a group division. They remain editable by their owner, while division stays a
        // shared-expense concern.
        var canEdit = await StillInTheGroup(expense, ct);
        var canDivide = !expense.IsPersonal && canEdit;
        if (canDivide)
        {
            try
            {
                await Calculate(expense, receipt, ct);
            }
            catch (ValidationException)
            {
                canDivide = false;
            }
            catch (UnprocessableException)
            {
                canDivide = false;
            }
            catch (ConflictException)
            {
                canDivide = false;
            }
        }

        return receipt.ToResponse(handlers, canDivide, await splitter.DividesByItsBill(expense, ct), expense.GroupId)
            with
        {
            CanEdit = canEdit
        };
    }

    public async Task<Receipt> PrepareDraft(Expense expense, SaveReceiptRequest request, CancellationToken ct = default)
    {
        var members = await participants.IdsOf(expense.GroupId, ct);
        return await BuildDraft(expense, request, null, members, ct);
    }

    private async Task<Receipt> BuildDraft(Expense expense, SaveReceiptRequest request, Receipt? existing,
        IReadOnlyCollection<Guid> members, CancellationToken ct)
    {
        var versions = await VersionsIn(expense.GroupId)
            .Where(v => request.Items.Select(i => i.SplitRuleVersionId).Contains(v.Id))
            .ToListAsync(ct);
        // An id on an incoming line says "this is that stored line, corrected", so it has to
        // name a line of this bill and name it once. One from another bill would move a line
        // between receipts, and the same id twice would leave the update writing two lines
        // over one.
        var ids = request.Items.Where(i => i.Id is not null).Select(i => i.Id!.Value).ToList();
        if (ids.Count != ids.Distinct().Count() || ids.Any(id => existing?.Items.All(i => i.Id != id) != false))
        {
            throw new ValidationException(ErrorCodes.ReceiptInvalid,
                "An item id is repeated or does not belong to this bill.");
        }
        // Validate a detached draft first: a refused request never mutates the tracked bill.
        var draft = new Receipt
        {
            ExpenseId = expense.Id,
            Subtotal = request.Subtotal,
            MerchantName = Clean(request.MerchantName, 128),
            PurchaseDate = request.PurchaseDate,
            Tax = request.Tax,
            Charges = request.ChargesToSave(existing),
            Total = request.Total
        };
        // Worked out once, and only if some line needs it.
        SplitRuleVersion? lineDefault = null;
        var lineDefaultKnown = false;
        for (var position = 0; position < request.Items.Count; position++)
        {
            var input = request.Items[position];
            var stored = existing?.Items.FirstOrDefault(item => item.Id == input.Id);
            var savedDescription = stored?.Description;
            var version = input.SplitRuleVersionId is { } versionId
                ? versions.FirstOrDefault(v => v.Id == versionId)
                  ?? throw new ValidationException(ErrorCodes.ReceiptInvalid,
                      "The item's split rule version was not found.")
                : null;
            if (version is not null)
            {
                ReceiptSplitCalculator.ValidateRule(version, expense.GroupId, members, handlers);
            }
            // A line new to the bill and sent without a rule starts on the rule the expense's
            // kind of spending usually divides by. A stored line keeps what it has -- even
            // none, which somebody may have chosen by clearing it.
            else if (stored is null)
            {
                if (!lineDefaultKnown)
                {
                    lineDefault = await LineDefault(expense, members, ct);
                    lineDefaultKnown = true;
                }

                version = lineDefault;
            }
            draft.Items.Add(new ReceiptItem
            {
                Id = input.Id ?? Guid.NewGuid(),
                Position = position,
                Name = input.Name?.Trim() ?? "",
                NormalizedName = input.NormalizedName?.Trim().ToLowerInvariant()
                                 ?? input.Name?.Trim().ToLowerInvariant() ?? "",
                Description = input.Description is null ? savedDescription :
                    string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(),
                UnitPrice = input.UnitPrice,
                Quantity = input.Quantity,
                TotalPrice = input.TotalPrice,
                TaxAmount = input.TaxAmount,
                TaxRate = input.TaxRate,
                IsTaxable = input.IsTaxable,
                SplitRuleVersionId = version?.Id,
                SplitRuleVersion = version
            });
        }

        ReceiptSplitCalculator.CalculateLineTaxes(draft);
        ReceiptSplitCalculator.RefuseIfFiguresDisagree(draft);
        if (draft.Total != expense.Amount)
        {
            throw new UnprocessableException(ErrorCodes.ReceiptDoesNotAddUp,
                    "The bill total must equal the expense amount.")
                .WithExtension("total", draft.Total)
                .WithExtension("amount", expense.Amount)
                .WithExtension("difference", expense.Amount - draft.Total);
        }

        return draft;
    }

    public async Task<Receipt> SaveForExpense(Guid expenseId, SaveReceiptRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var expense = await MineToChange(expenseId, ct);
        var existing = await Loaded().FirstOrDefaultAsync(r => r.ExpenseId == expenseId, ct);
        // A receipt can be edited before anybody divides by it. Once it is the source of
        // the stored ledger shares, though, keeping the paper and the money in separate
        // saves would leave balances describing the old bill. Capture that state before the
        // draft is applied; a hand-stated division must remain hand-stated.
        var redivide = await ReceiptCurrentlyDrivesLedger(expense, ct);
        var members = await participants.IdsOf(expense.GroupId, ct);
        var draft = await BuildDraft(expense, request, existing, members, ct);

        // Keep an incomplete receipt editable without making the receipt endpoint refuse it
        // merely because the expense was already divided. The existing ledger remains the
        // last valid answer until every line has a rule, and whichever call gives the last
        // line its rule recalculates it -- see ReceiptCurrentlyDrivesLedger.
        var canRedivide = redivide && await CanDivide(draft, expense, members, ct);

        if (existing is null)
        {
            draft.Expense = expense;
            dbContext.Add(draft);
        }
        else
        {
            // Updated in place rather than replaced, so a line keeps its id: the ids are how
            // the next correction names these lines, and dropping and re-adding the bill
            // would silently clear every line's rule on the way through.
            existing.Subtotal = draft.Subtotal;
            existing.MerchantName = draft.MerchantName;
            existing.PurchaseDate = draft.PurchaseDate;
            existing.Tax = draft.Tax;
            // Replaced rather than matched: nothing points at a charge, so it keeps no id worth
            // keeping, and a new row is marked Added because EF cannot tell it from an old one.
            dbContext.RemoveRange(existing.Charges);
            existing.Charges.Clear();
            foreach (var charge in draft.Charges)
            {
                charge.ReceiptId = existing.Id;
                existing.Charges.Add(charge);
                dbContext.Entry(charge).State = EntityState.Added;
            }
            existing.Total = draft.Total;
            foreach (var removed in existing.Items.Where(i => draft.Items.All(d => d.Id != i.Id)).ToList())
            {
                dbContext.Remove(removed);
                existing.Items.Remove(removed);
            }

            foreach (var line in draft.Items)
            {
                var stored = existing.Items.FirstOrDefault(i => i.Id == line.Id);
                if (stored is null)
                {
                    line.ReceiptId = existing.Id;
                    existing.Items.Add(line);
                    dbContext.Entry(line).State = EntityState.Added;
                }
                else
                {
                    stored.Position = line.Position;
                    stored.Name = line.Name;
                    stored.NormalizedName = line.NormalizedName;
                    stored.Description = line.Description;
                    stored.UnitPrice = line.UnitPrice;
                    stored.Quantity = line.Quantity;
                    stored.TotalPrice = line.TotalPrice;
                    stored.TaxAmount = line.TaxAmount;
                    stored.TaxRate = line.TaxRate;
                    stored.IsTaxable = line.IsTaxable;
                    stored.SplitRuleVersionId = line.SplitRuleVersionId;
                    stored.SplitRuleVersion = line.SplitRuleVersion;
                }
            }
        }

        var receiptId = existing?.Id ?? draft.Id;
        var unlinkedAttachments = await dbContext.Set<ReceiptAttachment>()
            .Where(attachment => attachment.ExpenseId == expenseId && attachment.ReceiptId == null)
            .ToListAsync(ct);
        foreach (var attachment in unlinkedAttachments)
        {
            attachment.ReceiptId = receiptId;
        }

        if (canRedivide)
        {
            expense.Receipt = existing ?? draft;
            await splitter.WriteSplitsAsync(expense, ct);
        }

        await dbContext.SaveChangesAsync(ct);
        return await ForExpense(expenseId, ct);
    }

    public async Task<Receipt> SetRule(Guid expenseId, Guid itemId, SetReceiptItemRuleRequest request,
        CancellationToken ct = default)
    {
        var expense = await MineToChange(expenseId, ct);
        var receipt = await ForExpense(expenseId, ct);
        var redivide = await ReceiptCurrentlyDrivesLedger(expense, ct);
        var item = receipt.Items.FirstOrDefault(i => i.Id == itemId)
                   ?? throw new NotFoundException(ErrorCodes.ReceiptItemNotFound, "Item not found on this bill.");
        SplitRuleVersion? version = null;
        if (request.SplitRuleVersionId is { } id)
        {
            version = await VersionsIn(expense.GroupId).FirstOrDefaultAsync(v => v.Id == id, ct)
                      ?? throw new ValidationException(ErrorCodes.ReceiptInvalid, "Split rule version not found.");
            ReceiptSplitCalculator.ValidateRule(version, expense.GroupId, await Members(expense, ct), handlers);
        }

        item.SplitRuleVersionId = version?.Id;
        item.SplitRuleVersion = version;

        if (redivide && await CanDivide(receipt, expense, await Members(expense, ct), ct))
        {
            expense.Receipt = receipt;
            await splitter.WriteSplitsAsync(expense, ct);
        }

        await dbContext.SaveChangesAsync(ct);
        return receipt;
    }

    /// <summary>
    /// Applies a correction to one saved line, then validates the complete bill before it is
    /// written. The line id is the address, so the caller does not have to round-trip every
    /// other line -- including the original receipt wording -- just to fix one name.
    /// </summary>
    public async Task<Receipt> PatchItem(Guid expenseId, Guid itemId,
        JsonPatchDocument<ReceiptItemPatch> patch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        await MineToChange(expenseId, ct);
        var receipt = await ForExpense(expenseId, ct);
        var stored = receipt.Items.FirstOrDefault(item => item.Id == itemId)
                     ?? throw new NotFoundException(ErrorCodes.ReceiptItemNotFound, "Item not found on this bill.");

        var model = new ReceiptItemPatch
        {
            Name = stored.Name,
            Description = stored.Description,
            UnitPrice = stored.UnitPrice,
            Quantity = stored.Quantity,
            TotalPrice = stored.TotalPrice,
            TaxAmount = stored.TaxAmount,
            TaxRate = stored.TaxRate,
            IsTaxable = stored.IsTaxable,
            SplitRuleVersionId = stored.SplitRuleVersionId
        };
        patch.ApplyOrRefuse(model);

        var validation = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        if (!System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
                model, new System.ComponentModel.DataAnnotations.ValidationContext(model), validation,
                validateAllProperties: true))
        {
            throw new ValidationException(ErrorCodes.ReceiptInvalid,
                string.Join(" ", validation.Select(result => result.ErrorMessage ?? "The item is invalid.")));
        }

        var request = new SaveReceiptRequest
        {
            Subtotal = receipt.Subtotal,
            Tax = receipt.Tax,
            Charges = receipt.ChargeDtos(),
            Total = receipt.Total,
            MerchantName = receipt.MerchantName,
            PurchaseDate = receipt.PurchaseDate,
            Items = receipt.Items.OrderBy(item => item.Position).ThenBy(item => item.Id)
                .Select(item => item.Id == itemId
                    ? new ReceiptItemInput
                    {
                        Id = item.Id,
                        Name = model.Name,
                        // Null here means the JSON Patch explicitly cleared the field. The
                        // whole-save convention uses null for "preserve", so translate it
                        // to an empty string before handing it to that merge.
                        Description = model.Description ?? string.Empty,
                        UnitPrice = model.UnitPrice,
                        Quantity = model.Quantity,
                        TotalPrice = model.TotalPrice,
                        TaxAmount = model.TaxAmount,
                        TaxRate = model.TaxRate,
                        IsTaxable = model.IsTaxable,
                        SplitRuleVersionId = model.SplitRuleVersionId
                    }
                    : new ReceiptItemInput
                    {
                        Id = item.Id,
                        Name = item.Name,
                        NormalizedName = item.NormalizedName,
                        Description = item.Description,
                        UnitPrice = item.UnitPrice,
                        Quantity = item.Quantity,
                        TotalPrice = item.TotalPrice,
                        TaxAmount = item.TaxAmount,
                        TaxRate = item.TaxRate,
                        IsTaxable = item.IsTaxable,
                        SplitRuleVersionId = item.SplitRuleVersionId
                    }).ToList()
        };

        return await SaveForExpense(expenseId, request, ct);
    }

    public async Task<ReceiptDivisionResponse> Preview(Guid expenseId, CancellationToken ct = default)
    {
        var expense = await VisibleExpense(expenseId, ct);
        return await Calculate(expense, await ForExpense(expenseId, ct), ct);
    }

    private async Task<ReceiptDivisionResponse> Calculate(Expense expense, Receipt receipt, CancellationToken ct)
    {
        if (expense.Amount != receipt.Total)
        {
            throw new UnprocessableException(ErrorCodes.ReceiptDoesNotAddUp,
                    "The bill total must equal the expense amount.")
                .WithExtension("total", receipt.Total)
                .WithExtension("amount", expense.Amount)
                .WithExtension("difference", expense.Amount - receipt.Total);
        }

        var members = await Members(expense, ct);
        var shares = ReceiptSplitCalculator.Divide(receipt, expense.Payer, expense.GroupId, members, handlers);

        // A bill divides among the people still in the group, so a line that was somebody's
        // who has left comes out as nobody's -- which would move what they owed. Refused here,
        // where both the preview and the divide ask, so neither promises what the other
        // cannot do.
        DepartedPositions.RefuseIfSharesMove(await participants.DepartedOn(expense, ct), shares);

        var subtotals = ReceiptSplitCalculator.Divide(receipt, expense.Payer, expense.GroupId, members, handlers, true)
            .ToDictionary(s => s.UserId, s => s.Amount);
        return new ReceiptDivisionResponse(receipt.Id, receipt.Total,
            shares.Select(s => new ReceiptShareResponse(s.UserId, subtotals.GetValueOrDefault(s.UserId), s.Amount))
                .ToList());
    }

    /// <summary>
    /// Stores the division the bill comes to.
    /// </summary>
    /// <remarks>
    /// Two ways to store the same figures, because the expense's own rule decides what they
    /// are. Under an itemized rule the bill *is* the division, so the splitter is left to
    /// divide by it and the expense goes on saying which version it was divided by. Under any
    /// other rule the shares are the bill's answer to a question the rule answers differently,
    /// so they are written as stated amounts -- the same as typing them -- and an ordinary
    /// edit will not quietly re-divide them by the rule.
    /// </remarks>
    public async Task<Expense> Divide(Guid expenseId, CancellationToken ct = default)
    {
        var expense = await MineToChange(expenseId, ct);
        var receipt = await ForExpense(expenseId, ct);
        var preview = await Calculate(expense, receipt, ct);
        expense.Receipt = receipt;
        if (await splitter.DividesByItsBill(expense, ct))
        {
            await splitter.WriteSplitsAsync(expense, ct);
        }
        else
        {
            await splitter.WriteSplitsAsync(expense,
                preview.Shares.Select(s => new SplitInput { UserId = s.UserId, Amount = s.Amount }).ToList(), ct);
        }

        await dbContext.SaveChangesAsync(ct);
        return expense;
    }

    /// <summary>
    /// Takes the bill off the expense. A bill that came from somebody's receipt inbox goes
    /// back there as waiting, with its original file, the way it does when the expense itself
    /// is deleted: any member may take it off a shared expense, and that should not cost the
    /// uploader their copy. A bill typed straight onto the expense has nowhere to go back to.
    /// </summary>
    public async Task DeleteForExpense(Guid expenseId, CancellationToken ct = default)
    {
        await MineToChange(expenseId, ct);
        var receipt = await ForExpense(expenseId, ct);

        if (receipt.OwnerUserId is null)
        {
            dbContext.Remove(receipt);
            await dbContext.SaveChangesAsync(ct);
            return;
        }

        var files = await dbContext.Set<ReceiptAttachment>()
            .Where(attachment => attachment.ExpenseId == expenseId && attachment.ReceiptId == receipt.Id)
            .ToListAsync(ct);
        foreach (var file in files)
        {
            // The owner's own files go back with the bill. Another member's stay on the
            // expense, where the group can still see them, rather than following the bill
            // into a private inbox (#456).
            if (file.UploadedByUserId == receipt.OwnerUserId)
            {
                file.ExpenseId = null;
            }
            else
            {
                file.ReceiptId = null;
            }
        }

        receipt.ExpenseId = null;
        receipt.Expense = null;
        receipt.IsIgnored = false;
        foreach (var item in receipt.Items)
        {
            item.SplitRuleVersionId = null;
            item.SplitRuleVersion = null;
        }

        await dbContext.SaveChangesAsync(ct);
    }

    private async Task<IReadOnlyCollection<Guid>> Members(Expense expense, CancellationToken ct) =>
        await participants.IdsOf(expense.GroupId, ct);

    /// <summary>
    /// Whether the current receipt is the rule-produced source of the expense's stored
    /// shares. A receipt on an expense with hand-stated shares is intentionally not allowed
    /// to take over the ledger just because somebody corrected its wording.
    /// </summary>
    /// <remarks>
    /// Two ways to be the source. The shares are what the bill divides into now; or they are
    /// not, and the expense still records the itemised version as what divided it. The
    /// second is the bill that was the source a moment ago and was made incomplete by an
    /// edit -- a line whose rule was cleared, nothing yet in its place -- which keeps the shares
    /// it last gave. Re-running the division cannot recognise it, because there is no
    /// division to re-run, and without this the call that completed the bill again found it
    /// "not the source" and left the ledger behind the bill for good. A bill already left
    /// behind that way, complete but never re-divided, is caught by the same test and
    /// catches up on its next edit.
    /// <para>
    /// The version is a sound witness here and not a guess: stating shares that differ from
    /// the stored ones is exactly what clears it (see <see cref="IExpenseSplitter"/>), and so
    /// does dividing by the bill under a rule that is not itemised. An expense somebody split
    /// by hand never holds it.
    /// </para>
    /// </remarks>
    private async Task<bool> ReceiptCurrentlyDrivesLedger(Expense expense, CancellationToken ct)
    {
        if (!await splitter.DividesByItsBill(expense, ct))
        {
            return false;
        }

        if (await splitter.DivisionCameFromItsRule(expense, ct))
        {
            return true;
        }

        return expense.SplitRuleVersionId is { } held
               && await dbContext.Set<SplitRuleVersion>().OfType<ItemizedSplitRuleVersion>()
                   .AnyAsync(version => version.Id == held, ct);
    }

    /// <summary>
    /// Checks a draft without changing the tracked expense. An incomplete bill stays a
    /// useful draft; a complete bill is safe to use for the atomic split rewrite below.
    /// </summary>
    /// <remarks>
    /// Also false for a bill that would move what somebody who has left owed: the bill is
    /// saved as written and the ledger keeps the shares it has, which is what an incomplete
    /// bill gets too.
    /// </remarks>
    private async Task<bool> CanDivide(Receipt receipt, Expense expense, IReadOnlyCollection<Guid> members,
        CancellationToken ct)
    {
        try
        {
            var shares = ReceiptSplitCalculator.Divide(receipt, expense.Payer, expense.GroupId, members, handlers);
            DepartedPositions.RefuseIfSharesMove(await participants.DepartedOn(expense, ct), shares);
            return true;
        }
        catch (ValidationException)
        {
            return false;
        }
        catch (UnprocessableException)
        {
            return false;
        }
        catch (ConflictException)
        {
            return false;
        }
    }

    /// <summary>
    /// The rule a line starts on when it arrives without one: the category's default, then
    /// the group's default split, then the group's Even rule -- the first a line can use.
    /// </summary>
    /// <remarks>
    /// Most of a bill divides the way the group always divides that kind of expense, and
    /// only a few lines are exceptions, so the common case should not cost a pick per line.
    /// Filled here, where every bill is written -- the web app, an assistant, a saved
    /// transcription -- so they all get the same answer.
    /// <para>
    /// A rule is passed over when <see cref="ReceiptSplitCalculator.ValidateRule"/> would
    /// refuse it on a line. Nearly always that is the bill rule itself, which "Dinners out"
    /// may well default to; otherwise a rule naming somebody who has left. The version is
    /// the one current now, pinned like a version somebody picked, and it never follows a
    /// later edit to the rule.
    /// </para>
    /// </remarks>
    private async Task<SplitRuleVersion?> LineDefault(Expense expense, IReadOnlyCollection<Guid> members,
        CancellationToken ct)
    {
        // A personal expense has no group to divide with, so its lines have no rules at all.
        if (expense.IsPersonal)
        {
            return null;
        }

        var groupId = expense.GroupId;
        var category = expense.CategoryId is { } categoryId
            ? await dbContext.Set<Category>().Where(c => c.Id == categoryId)
                .Select(c => c.DefaultSplitRuleId).FirstOrDefaultAsync(ct)
            : null;
        var group = await dbContext.Set<Group>().Where(g => g.Id == groupId)
            .Select(g => g.DefaultSplitRuleId).FirstOrDefaultAsync(ct);
        var even = (await evenRule.For(groupId, ct))?.Id;

        foreach (var ruleId in new[] { category, group, even }.OfType<Guid>().Distinct())
        {
            var version = await Versions().FirstOrDefaultAsync(v => v.SplitRuleId == ruleId && v.SupersededAt == null, ct);
            if (version is not null && LineCanUse(version, groupId, members))
            {
                return version;
            }
        }

        return null;
    }

    private bool LineCanUse(SplitRuleVersion version, Guid groupId, IReadOnlyCollection<Guid> members)
    {
        try
        {
            ReceiptSplitCalculator.ValidateRule(version, groupId, members, handlers);
            return true;
        }
        catch (ValidationException)
        {
            return false;
        }
        catch (ConflictException)
        {
            return false;
        }
    }

    private IQueryable<SplitRuleVersion> Versions() => dbContext.Set<SplitRuleVersion>()
        .Include(v => (v as WeightedSplitRuleVersion)!.Participants).Include(v => v.SplitRule)
        .ThenInclude(r => r.Group);

    /// <summary>
    /// The versions of this group's rules. Another group's version is not found, as an id
    /// that does not exist is, so the answer does not confirm that it is real (#607).
    /// </summary>
    private IQueryable<SplitRuleVersion> VersionsIn(Guid groupId) =>
        Versions().Where(v => v.SplitRule.Group.Id == groupId);

    private IQueryable<Receipt> Loaded() => dbContext.Set<Receipt>()
        .Include(r => r.Items).ThenInclude(i => i.SplitRuleVersion)
        .ThenInclude(v => (v as WeightedSplitRuleVersion)!.Participants)
        .Include(r => r.Items).ThenInclude(i => i.SplitRuleVersion).ThenInclude(v => v!.SplitRule)
        .ThenInclude(r => r.Group);

    private static string? Clean(string? value, int maximumLength)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null :
            trimmed.Length <= maximumLength ? trimmed : trimmed[..maximumLength];
    }

    private async Task<Expense> VisibleExpense(Guid expenseId, CancellationToken ct)
    {
        var currentUser = userContext.User;

        var groups = dbContext.Entry(currentUser).Collection(user => user.Groups).Query();

        var expense = await dbContext.Set<Expense>()
            .Include(candidate => candidate.Splits)
            .FirstOrDefaultAsync(candidate =>
                candidate.Id == expenseId &&
                (groups.Any(@group => @group.Id == candidate.GroupId) ||
                 candidate.UserId == currentUser.Id), ct);

        // A transfer reached by id takes this path too, because Set<Expense>() filters it
        // out -- and "there is no expense with that id" is what a repayment is, as far as a
        // bill is concerned.
        return expense ?? throw new NotFoundException(ErrorCodes.TransactionNotFound,
            "Expense not found.");
    }

    /// <summary>
    /// The expense, if the caller may <em>change</em> it -- which is narrower than being able
    /// to read it.
    /// </summary>
    /// <remarks>
    /// Somebody who has left a group keeps seeing the expenses they paid for there, and must
    /// not go on moving that group's balances: attaching a bill, re-claiming its lines and
    /// dividing by it rewrites what everybody still in the group owes. The same refusal
    /// <c>TransactionService</c> raises on an edit, in the same code, because a receipt is
    /// only ever another way of deciding a division.
    /// </remarks>
    private async Task<Expense> MineToChange(Guid expenseId, CancellationToken ct)
    {
        var expense = await VisibleExpense(expenseId, ct);

        if (!await StillInTheGroup(expense, ct))
        {
            throw new ConflictException(ErrorCodes.TransactionGroupLeft,
                "You are no longer in this expense's group, so its bill cannot be changed.");
        }

        return expense;
    }

    /// <summary>
    /// Whether the caller is still in the expense's group -- always true for a personal one,
    /// whose only member they are.
    /// </summary>
    /// <remarks>
    /// Shared by the refusal and by the response that predicts it, so the two cannot drift:
    /// a flag saying a division would work, computed differently from the check that decides
    /// whether it does, is a flag that is eventually wrong.
    /// </remarks>
    private async Task<bool> StillInTheGroup(Expense expense, CancellationToken ct)
    {
        var groupId = expense.GroupId;

        return await dbContext.Entry(userContext.User).Collection(user => user.Groups)
            .Query()
            .AnyAsync(@group => @group.Id == groupId, ct);
    }
}
