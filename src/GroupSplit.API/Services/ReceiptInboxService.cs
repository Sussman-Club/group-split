using GroupSplit.API.Extensions;
using GroupSplit.API.Errors;
using GroupSplit.API.Services.Banking;
using GroupSplit.API.Services.Banking.Suggestions;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services;

public sealed class ReceiptInboxService(AppDbContext db, ICurrentUser user, IAccountDataGuard guard,
    ITransactionService transactions, IReceiptFiles files, IMerchantService merchants, IReceiptDuplicateDiscriminator duplicateDiscriminator)
{
    private IQueryable<Receipt> Owned() => db.Set<Receipt>().Where(r => r.OwnerUserId == user.User.Id);
    /// <remarks>
    /// A filed receipt is part of its expense, so its uploader reads it only while they can
    /// read the expense: they paid it, or they are still in its group. After leaving, it
    /// used to stay readable here with every later edit the group made to it (#607).
    /// </remarks>
    private async Task<Receipt> Find(Guid id, CancellationToken ct)
    {
        var receipt = await Owned().Include(r => r.Items).Include(r => r.Attachments).Include(r => r.Merchant).Include(r => r.Expense).FirstOrDefaultAsync(r => r.Id == id, ct);
        if (receipt?.Expense is { } expense && expense.UserId != user.User.Id &&
            !await db.Set<GroupMembership>().AnyAsync(m => m.GroupId == expense.GroupId && m.UserId == user.User.Id, ct))
        {
            receipt = null;
        }
        return receipt ?? throw new NotFoundException(ErrorCodes.InboxReceiptNotFound, "Receipt not found.");
    }
    private static void Unfiled(Receipt r)
    {
        if (r.ExpenseId != null)
        {
            throw new ConflictException(ErrorCodes.ReceiptAlreadyFiled, "This receipt is already filed.");
        }
    }
    public async Task<IReadOnlyList<ReceiptInboxResponse>> List(CancellationToken ct) =>
        await WithDuplicates((await Owned().Where(r => r.ExpenseId == null && !r.IsIgnored).Include(r => r.Items).Include(r => r.Attachments).Include(r => r.Merchant)
            .OrderByDescending(r => r.PurchaseDate).ThenBy(r => r.Id).ToListAsync(ct)), ct, classify: true);
    /// <summary>
    /// One page of the waiting, added or ignored receipts, searched and dated on the server
    /// (#593). The added and ignored lists used to come back whole for the app and the
    /// assistant to cut down, and the added one grows with every expense that has a receipt.
    /// </summary>
    /// <remarks>
    /// The search matches the merchant, the expense's name and the receipt's lines, as the
    /// app's own filter did. Added receipts are ordered by the expense's date, which is the
    /// receipt's day unless the two were entered apart.
    /// </remarks>
    public async Task<PagedResponse<ReceiptInboxResponse>> Page(ReceiptInboxListStatus status, string? search, DateOnly? from, DateOnly? to,
        PageRequest page, CancellationToken ct)
    {
        var applied = page.Normalized();
        var skip = (applied.Page - 1) * applied.PageSize;
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToLower();
        if (status == ReceiptInboxListStatus.Added)
        {
            var expenses = await AddedExpenses(ct);
            if (term is not null)
            {
                expenses = expenses.Where(e => e.Name.ToLower().Contains(term) ||
                    (e.Merchant != null && e.Merchant.Name.ToLower().Contains(term)) ||
                    (e.Receipt != null && ((e.Receipt.MerchantName != null && e.Receipt.MerchantName.ToLower().Contains(term)) ||
                        (e.Receipt.Merchant != null && e.Receipt.Merchant.Name.ToLower().Contains(term)) ||
                        e.Receipt.Items.Any(i => i.Name.ToLower().Contains(term)))));
            }

            // The day shown is the receipt's when it has one and the expense's otherwise.
            if (from is { } start)
            {
                var since = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                expenses = expenses.Where(e => e.Receipt != null && e.Receipt.PurchaseDate != null
                    ? e.Receipt.PurchaseDate >= start
                    : e.DateTime >= since);
            }
            if (to is { } end)
            {
                var before = new DateTimeOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                expenses = expenses.Where(e => e.Receipt != null && e.Receipt.PurchaseDate != null
                    ? e.Receipt.PurchaseDate <= end
                    : e.DateTime < before);
            }

            var total = await expenses.CountAsync(ct);
            var rows = await WithReceiptDetails(expenses.OrderByDescending(e => e.DateTime).ThenBy(e => e.Id).Skip(skip).Take(applied.PageSize)).ToListAsync(ct);
            return new PagedResponse<ReceiptInboxResponse>([.. rows.Select(AddedResponse)], applied.Page, applied.PageSize, total);
        }

        var ignored = status == ReceiptInboxListStatus.Ignored;
        var receipts = Owned().Where(r => r.ExpenseId == null && r.IsIgnored == ignored);
        if (term is not null)
        {
            receipts = receipts.Where(r => (r.MerchantName != null && r.MerchantName.ToLower().Contains(term)) ||
                (r.Merchant != null && r.Merchant.Name.ToLower().Contains(term)) ||
                r.Items.Any(i => i.Name.ToLower().Contains(term)));
        }
        if (from is { } first)
        {
            receipts = receipts.Where(r => r.PurchaseDate != null && r.PurchaseDate >= first);
        }
        if (to is { } last)
        {
            receipts = receipts.Where(r => r.PurchaseDate != null && r.PurchaseDate <= last);
        }

        var count = await receipts.CountAsync(ct);
        var found = await receipts.Include(r => r.Items).Include(r => r.Attachments).Include(r => r.Merchant)
            .OrderByDescending(r => r.PurchaseDate).ThenBy(r => r.Id).Skip(skip).Take(applied.PageSize).AsSplitQuery().ToListAsync(ct);
        return new PagedResponse<ReceiptInboxResponse>(await WithDuplicates(found, ct, classify: !ignored), applied.Page, applied.PageSize, count);
    }

    /// <remarks>
    /// The group ids are read first, for the reason <see cref="TransactionService.List"/>
    /// gives.
    /// </remarks>
    private async Task<IQueryable<Expense>> AddedExpenses(CancellationToken ct)
    {
        var groupIds = await db.Entry(user.User).Collection(u => u.Groups).Query()
            .Select(g => g.Id)
            .ToListAsync(ct);
        var me = user.User.Id;
        return db.Set<Expense>().AsNoTracking()
            .Where(e => (e.UserId == me || groupIds.Contains(e.GroupId)) &&
                (e.Receipt != null || e.ReceiptAttachments.Any()));
    }

    private static IQueryable<Expense> WithReceiptDetails(IQueryable<Expense> expenses) => expenses
        .Include(e => e.Merchant)
        .Include(e => e.Receipt)!.ThenInclude(r => r!.Items)
        .Include(e => e.Receipt)!.ThenInclude(r => r!.Merchant)
        .Include(e => e.ReceiptAttachments)
        .AsSplitQuery();

    private ReceiptInboxResponse AddedResponse(Expense e)
    {
        var receipt = e.Receipt;
        var merchant = e.Merchant?.Name ?? e.Name;
        var day = DateOnly.FromDateTime(e.DateTime.UtcDateTime);
        var source = receipt is null
            ? new ReceiptInboxResponse(e.Id, e.Id, e.Currency,
                new SaveReceiptRequest { MerchantName = merchant, PurchaseDate = day, Total = e.Amount }, [])
            : Response(receipt) with { Currency = e.Currency };
        return source with
        {
            // An itemized bill entered in the app carries no merchant or date of its own;
            // the expense it belongs to has both.
            Receipt = source.Receipt with
            {
                MerchantName = string.IsNullOrWhiteSpace(source.Receipt.MerchantName) ? merchant : source.Receipt.MerchantName,
                PurchaseDate = source.Receipt.PurchaseDate ?? day
            },
            ExpenseId = e.Id,
            ExpenseName = e.Name,
            ExpenseOnly = receipt?.OwnerUserId != user.User.Id,
            MerchantId = receipt?.MerchantId ?? e.MerchantId,
            MerchantDisplayName = receipt?.Merchant?.Name ?? e.Merchant?.Name,
            MerchantLogoUrl = receipt?.Merchant?.LogoUrl ?? e.Merchant?.LogoUrl,
            Attachments = e.ReceiptAttachments.OrderByDescending(a => a.UploadedAt)
                .Select(a => new ReceiptAttachmentResponse(a.Id, a.ExpenseId, null, a.ReceiptId, a.FileName, a.ContentType, a.Length, a.UploadedAt)).ToArray()
        };
    }
    public async Task<IReadOnlyList<ReceiptInboxSuggestion>> Suggest(ReceiptInboxSuggestionsRequest request, IFilingSuggester suggester, CancellationToken ct)
    {
        if (request.ReceiptIds is null || request.ReceiptIds.Count is 0 or > ReceiptInboxSuggestionsRequest.MaxRows)
        {
            throw new ValidationException(ErrorCodes.ReceiptInvalid, "Choose between 1 and 50 receipts.");
        }

        var ids = request.ReceiptIds.Distinct().ToArray();
        var receipts = await Owned().Where(r => ids.Contains(r.Id) && r.ExpenseId == null && !r.IsIgnored)
            .Include(r => r.Items).ToListAsync(ct);
        var rows = receipts.Where(r => r.Items.Count > 0).Select(r =>
            (new FilingInput(r.Id, r.PurchaseDate, r.Total, r.Currency, r.MerchantName ?? "Receipt", r.MerchantName, r.MerchantId),
             (FilingReceipt?)new FilingReceipt { MerchantName = r.MerchantName, Items = r.Items.OrderBy(i => i.Position).Select(i => i.Name).Take(FilingReceipt.MaxItems).ToArray() })).ToList();
        var suggestions = await suggester.Suggest(rows, ct);
        return suggestions.Select(s => new ReceiptInboxSuggestion(s.SourceId, s.Destination)).ToList();
    }
    public async Task SetIgnored(Guid id, bool ignored, CancellationToken ct)
    {
        await using var lease = await guard.Acquire(user.User.Id, ct: ct);
        var receipt = await Find(id, ct);
        Unfiled(receipt);
        receipt.IsIgnored = ignored;
        await db.SaveChangesAsync(ct);
    }
    public async Task<ReceiptInboxResponse> Get(Guid id, CancellationToken ct) => (await WithDuplicates([await Find(id, ct)], ct))[0];

    private async Task<IReadOnlyList<ReceiptInboxResponse>> WithDuplicates(IReadOnlyList<Receipt> receipts, CancellationToken ct, bool classify = false)
    {
        var dates = receipts.Where(r => r.PurchaseDate != null && r.Total != 0 && !string.IsNullOrWhiteSpace(r.MerchantName))
            .Select(r => r.PurchaseDate!.Value).Distinct().ToArray();
        var fingerprints = receipts.SelectMany(r => new[] { r.ImportFingerprint, r.ObservedFingerprint })
            .Where(value => value is not null).Distinct().ToArray();
        if (dates.Length == 0 && fingerprints.Length == 0)
        {
            return receipts.Select(Response).ToArray();
        }

        var candidates = await Owned().Where(r => (r.PurchaseDate != null && dates.Contains(r.PurchaseDate.Value) && r.Total != 0) ||
                (r.ImportFingerprint != null && fingerprints.Contains(r.ImportFingerprint)) ||
                (r.ObservedFingerprint != null && fingerprints.Contains(r.ObservedFingerprint)))
            .Select(r => new { r.Id, r.ExpenseId, r.IsIgnored, r.PurchaseDate, r.Total, r.Currency, r.MerchantName, r.ImportFingerprint, r.ObservedFingerprint }).ToListAsync(ct);
        var responses = receipts.Select(r => Response(r) with
        {
            PossibleDuplicates = candidates
            .Where(c => c.Id != r.Id && ((r.ObservedFingerprint != null && (r.ObservedFingerprint == c.ObservedFingerprint || r.ObservedFingerprint == c.ImportFingerprint)) ||
                (r.ImportFingerprint != null && r.ImportFingerprint == c.ObservedFingerprint) ||
                (c.PurchaseDate == r.PurchaseDate && c.Total == r.Total &&
                !string.IsNullOrWhiteSpace(r.MerchantName) && !string.IsNullOrWhiteSpace(c.MerchantName) &&
                string.Equals(c.Currency, r.Currency, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.MerchantName.Trim(), r.MerchantName.Trim(), StringComparison.OrdinalIgnoreCase))))
            .Select(c => new ReceiptDuplicateCandidate(c.Id, c.ExpenseId)).ToArray()
        }).ToArray();
        if (!classify)
        {
            return responses;
        }

        // Never suggest deleting both sides. Prefer a filed receipt as the copy to keep;
        // otherwise use a stable ordering without claiming either copy is newer or better.
        var pairs = responses.Select((response, index) => new
        {
            Index = index,
            Other = response.PossibleDuplicates
                .Where(c => candidates.Any(candidate => candidate.Id == c.Id && !candidate.IsIgnored) &&
                            (c.ExpenseId != null || c.Id.CompareTo(response.Id) < 0))
                .OrderByDescending(c => c.ExpenseId != null).ThenBy(c => c.Id).FirstOrDefault()
        }).Where(pair => pair.Other is not null && receipts[pair.Index].Items.Count > 0).Take(10).ToArray();
        if (pairs.Length == 0)
        {
            return responses;
        }

        var ids = pairs.Select(pair => pair.Other!.Id).Distinct().ToArray();
        var others = await Owned().AsNoTracking().Include(r => r.Items)
            .Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var userId = user.User.Id;
        await Parallel.ForEachAsync(pairs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (pair, token) =>
        {
            if (others.TryGetValue(pair.Other!.Id, out var other) &&
                await duplicateDiscriminator.IsDuplicate(receipts[pair.Index], other, userId, token))
            {
                responses[pair.Index] = responses[pair.Index] with
                {
                    SuggestedDuplicateOfId = other.Id
                };
            }
        });
        return responses;
    }
    public async Task<ReceiptInboxResponse> Save(Guid id, SaveReceiptInboxRequest request, CancellationToken ct)
    {
        await using var lease = await guard.Acquire(user.User.Id, ct: ct);
        return await SaveCore(id, request, ct);
    }
    /// <summary>
    /// The receipt that a reading's content identity (an order number, a warehouse visit)
    /// already names, preferring one on an expense.
    /// </summary>
    /// <returns>Null when there is no identity or nothing carries it.</returns>
    public async Task<ReceiptImportResponse?> FindImported(string? observedFingerprint, CancellationToken ct)
    {
        if (observedFingerprint is not { Length: 64 } observed || !observed.All(Uri.IsHexDigit))
        {
            return null;
        }

        observed = observed.ToUpperInvariant();
        var original = await Owned()
            .Where(r => r.ImportFingerprint == observed || r.ObservedFingerprint == observed)
            .OrderBy(r => r.ExpenseId == null).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.ExpenseId }).FirstOrDefaultAsync(ct);
        return original switch
        {
            null => null,
            { ExpenseId: null } => new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInInbox, original.Id, null),
            _ => new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInExpense, null, original.ExpenseId)
        };
    }
    public async Task<ReceiptInboxResponse> SaveExtractedIfEmpty(Guid id, SaveReceiptRequest details, CancellationToken ct)
    {
        await using var lease = await guard.Acquire(user.User.Id, ct: ct);
        var existing = await Find(id, ct);
        Unfiled(existing);
        if (existing.Items.Count != 0 || !string.IsNullOrWhiteSpace(existing.MerchantName) ||
            existing.PurchaseDate is not null || existing.Total != 0 || existing.Subtotal != 0 ||
            existing.Tax != 0 || existing.Charges.Count != 0)
        {
            throw new ConflictException(ErrorCodes.ReceiptInvalid, "Receipt details have already been added. Review the receipt before changing them.");
        }

        // Printed PDFs differ byte for byte, and importers older than the retailer identity
        // send none, so the identity read from the receipt is the last chance to catch a
        // re-import. The new copy holds nothing yet, so remove it and point at the original.
        if (details.ObservedFingerprint is { Length: 64 } observed && observed.All(Uri.IsHexDigit))
        {
            observed = observed.ToUpperInvariant();
            var original = await Owned()
                .Where(r => r.Id != id && (r.ImportFingerprint == observed || r.ObservedFingerprint == observed))
                .OrderBy(r => r.ExpenseId == null).ThenBy(r => r.Id)
                .Select(r => new { r.Id, r.ExpenseId }).FirstOrDefaultAsync(ct);
            if (original is not null)
            {
                var keys = existing.Attachments.Select(a => a.ObjectKey).ToArray();
                files.Enqueue(keys);
                db.RemoveRange(existing.Attachments);
                db.Remove(existing);
                await db.SaveChangesAsync(ct);
                await files.DeleteAsync(keys, "Could not delete a re-imported receipt source.", ct);
                // Importers show this detail as is, so it says what happened in a few words.
                throw new ConflictException(ErrorCodes.ReceiptSourceAlreadyImported,
                        original.ExpenseId is null ? "Already in your inbox, skipped." : "Already in an expense, skipped.")
                    .WithExtension("receiptId", original.ExpenseId is null ? original.Id : null)
                    .WithExtension("expenseId", original.ExpenseId);
            }
        }

        return await SaveCore(id, new SaveReceiptInboxRequest { Currency = existing.Currency, Receipt = details }, ct);
    }
    private async Task<ReceiptInboxResponse> SaveCore(Guid id, SaveReceiptInboxRequest request, CancellationToken ct)
    {
        var r = await Owned().Include(r => r.Items).Include(r => r.Attachments).Include(r => r.Merchant).FirstOrDefaultAsync(r => r.Id == id, ct);
        var importingDetails = r is null || r.Items.Count == 0 && string.IsNullOrWhiteSpace(r.MerchantName)
            && r.PurchaseDate is null && r.Total == 0 && r.Subtotal == 0 && r.Tax == 0 && r.Charges.Count == 0;
        var details = request.Receipt;
        var hasDetails = details is not null && (details.Items.Count > 0 ||
            !string.IsNullOrWhiteSpace(details.MerchantName) || details.PurchaseDate is not null ||
            details.Total != 0 || details.Subtotal != 0 || details.Tax != 0 || details.Tip != 0 || details.Charges.Count != 0);
        if (!hasDetails && (r is null || r.Attachments.Count == 0 &&
            (details is not null || r.Items.Count == 0 && string.IsNullOrWhiteSpace(r.MerchantName) &&
             r.PurchaseDate is null && r.Total == 0 && r.Subtotal == 0 && r.Tax == 0 && r.Charges.Count == 0)))
        {
            throw new ValidationException(ErrorCodes.ReceiptInvalid, "Upload a receipt file or enter receipt details before saving.");
        }

        if (r == null)
        {
            if (await db.Set<Receipt>().AnyAsync(r => r.Id == id, ct))
            {
                throw new NotFoundException(ErrorCodes.InboxReceiptNotFound, "Receipt not found.");
            }

            r = new Receipt { Id = id, OwnerUserId = user.User.Id, Subtotal = 0, Total = 0 };
            db.Add(r);
        }
        Unfiled(r);
        r.Currency = request.Currency.ToUpperInvariant();
        if (request.UpdateMerchant)
        {
            r.Merchant = request.MerchantId is { } merchantId
                ? await db.Set<Merchant>().FirstOrDefaultAsync(m => m.Id == merchantId, ct)
                    ?? throw new NotFoundException(ErrorCodes.MerchantNotFound, "Merchant not found.")
                : null;
            r.MerchantId = r.Merchant?.Id;
        }
        if (request.Receipt is { } input)
        {
            if (input.Items.Any(i => i.SplitRuleVersionId != null))
            {
                throw new ValidationException(ErrorCodes.ReceiptInvalid, "Choose split rules after filing into a group.");
            }

            if (importingDetails && input.ObservedFingerprint is { Length: 64 } fingerprint && fingerprint.All(Uri.IsHexDigit))
            {
                r.ObservedFingerprint = fingerprint.ToUpperInvariant();
            }
            r.MerchantName = input.MerchantName?.Trim();
            r.PurchaseDate = input.PurchaseDate;
            r.Subtotal = input.Subtotal;
            r.Tax = input.Tax;
            // Read before the stored charges go: a tip-only request from an older client keeps them.
            var savedCharges = input.ChargesToSave(r);
            db.RemoveRange(r.Charges);
            r.Charges.Clear();
            foreach (var charge in savedCharges)
            {
                r.Charges.Add(charge);
                db.Entry(charge).State = EntityState.Added;
            }
            r.Total = input.Total;
            db.RemoveRange(r.Items);
            r.Items.Clear();
            foreach (var line in input.Items)
            {
                r.Items.Add(new ReceiptItem
                {
                    Position = r.Items.Count,
                    Name = line.Name,
                    NormalizedName = line.NormalizedName ?? line.Name.ToLowerInvariant(),
                    Description = line.Description,
                    UnitPrice = line.UnitPrice,
                    Quantity = line.Quantity,
                    TotalPrice = line.TotalPrice,
                    TaxAmount = line.TaxAmount,
                    TaxRate = line.TaxRate,
                    IsTaxable = line.IsTaxable
                });
            }

            if (importingDetails && r.Subtotal + r.Tax + r.ChargeTotal() == r.Total && r.Items.Sum(item => item.TotalPrice) == r.Subtotal)
            {
                var lines = r.Items.OrderBy(item => item.Position).ToArray();
                var charges = r.ChargesInOrder();
                var taxes = ReceiptTaxes.DistributeUnassigned(r.Tax,
                [
                    .. lines.Select(item => new ReceiptTaxLine(item.TotalPrice, item.TaxAmount, item.TaxRate, item.IsTaxable)),
                    .. charges.Select(charge => ReceiptCharges.TaxLine(charge.Amount, charge.TaxAmount, charge.TaxRate))
                ]);
                if (taxes is not null)
                {
                    for (var index = 0; index < lines.Length; index++)
                    {
                        lines[index].TaxAmount = taxes[index];
                    }

                    for (var index = 0; index < charges.Count; index++)
                    {
                        charges[index].TaxAmount = taxes[lines.Length + index];
                    }
                }
            }
            db.AddRange(r.Items);
        }
        if (!request.UpdateMerchant && r.MerchantId is null && !string.IsNullOrWhiteSpace(r.MerchantName) && r.MerchantName.Trim().Length >= 2)
        {
            var name = r.MerchantName.Trim();
            var candidates = await merchants.List(name, ct);
            var match = (await candidates.ToListAsync(ct)).FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                r.MerchantId = match.Id;
                r.Merchant = await db.Set<Merchant>().FirstAsync(m => m.Id == match.Id, ct);
            }
        }
        await db.SaveChangesAsync(ct);
        return Response(r);
    }
    public async Task Delete(Guid id, CancellationToken ct)
    {
        await using var lease = await guard.Acquire(user.User.Id, ct: ct);
        var r = await Find(id, ct);
        Unfiled(r);
        var keys = r.Attachments.Select(a => a.ObjectKey).ToArray();
        files.Enqueue(keys);
        db.RemoveRange(r.Attachments);
        db.Remove(r);
        await db.SaveChangesAsync(ct);
        await files.DeleteAsync(keys, "Could not delete private receipt source.", ct);
    }
    /// <summary>How many receipts wait in the inbox: the navigation badge, without the receipts.</summary>
    public Task<int> CountWaiting(CancellationToken ct) => Owned().CountAsync(r => r.ExpenseId == null && !r.IsIgnored, ct);

    public async Task<IReadOnlyList<ReceiptExpenseCandidate>> Matches(Guid id, CancellationToken ct) => await Candidates(await Find(id, ct), ct);

    /// <summary>
    /// The possible expenses of several receipts in one request, so the inbox list asks once
    /// instead of once per row. Receipts that are not the caller's are left out.
    /// </summary>
    public async Task<IReadOnlyList<ReceiptInboxMatches>> Matches(ReceiptInboxMatchesRequest request, CancellationToken ct)
    {
        if (request.ReceiptIds is null || request.ReceiptIds.Count is 0 or > ReceiptInboxMatchesRequest.MaxRows)
        {
            throw new ValidationException(ErrorCodes.ReceiptInvalid, "Choose between 1 and 50 receipts.");
        }

        var ids = request.ReceiptIds.Distinct().ToArray();
        var receipts = await Owned().AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync(ct);
        var matches = new List<ReceiptInboxMatches>(receipts.Count);
        foreach (var receipt in receipts)
        {
            matches.Add(new ReceiptInboxMatches(receipt.Id, await Candidates(receipt, ct)));
        }

        return matches;
    }

    private async Task<IReadOnlyList<ReceiptExpenseCandidate>> Candidates(Receipt r, CancellationToken ct)
    {
        var id = r.Id;
        if (r.PurchaseDate is not { } day || r.Total == 0)
        {
            return [];
        }

        // The receipt is dated the day of the purchase, and an expense filed from the bank the
        // day the charge posted, which around a holiday can be most of a week later. Within
        // NearDays the same total is enough; out to FarDays the merchant must not disagree.
        var start = new DateTimeOffset(day.AddDays(-NearDays).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(day.AddDays(FarDays + 1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var nearEnd = new DateTimeOffset(day.AddDays(NearDays + 1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var place = r.MerchantId;
        var groups = db.Entry(user.User).Collection(u => u.Groups).Query();
        var found = await db.Set<Expense>().Where(e => (e.UserId == user.User.Id || groups.Any(g => g.Id == e.GroupId))
                && e.Currency == r.Currency && e.Amount == r.Total && e.DateTime >= start && e.DateTime < end
                && (e.DateTime < nearEnd || place == null || e.MerchantId == null || e.MerchantId == place)
                && !db.Set<ReceiptMatchDismissal>().Any(d => d.ReceiptId == id && d.ExpenseId == e.Id))
            .Select(e => new
            {
                SamePlace = place != null && e.MerchantId == place,
                Candidate = new ReceiptExpenseCandidate(e.Id, e.Name, e.Amount, e.Currency, e.DateTime,
                    db.Set<Receipt>().Any(existing => existing.ExpenseId == e.Id) ||
                    db.Set<ReceiptAttachment>().Any(existing => existing.ExpenseId == e.Id))
                {
                    GroupName = e.GroupId == e.UserId ? null : e.Group.Name,
                    PaidByUserName = e.User.FirstName == null && e.User.LastName == null
                        ? e.User.Email : e.User.FirstName + (e.User.LastName != null ? " " + e.User.LastName : "")
                }
            }).ToListAsync(ct);

        return [.. found
            .OrderByDescending(match => match.SamePlace)
            .ThenBy(match => DaysFrom(day, match.Candidate.DateTime))
            .Take(20)
            .Select(match => match.Candidate)];
    }

    /// <summary>Days either side of a receipt's purchase date the same total alone is enough.</summary>
    private const int NearDays = 2;

    /// <summary>
    /// How long after the purchase an expense can still be its match, when the merchant does
    /// not say otherwise. The bank-row matcher uses the same week.
    /// </summary>
    private const int FarDays = 7;

    private static int DaysFrom(DateOnly day, DateTimeOffset when) =>
        Math.Abs(DateOnly.FromDateTime(when.UtcDateTime).DayNumber - day.DayNumber);
    public async Task DismissMatch(Guid id, Guid expenseId, CancellationToken ct)
    {
        var receipt = await Find(id, ct);
        Unfiled(receipt);
        if (await db.Set<ReceiptMatchDismissal>().AnyAsync(d => d.ReceiptId == id && d.ExpenseId == expenseId, ct))
        {
            return;
        }

        if (!(await Matches(id, ct)).Any(match => match.Id == expenseId))
        {
            throw new NotFoundException(ErrorCodes.ReceiptNotFound, "Receipt match not found.");
        }

        db.Add(new ReceiptMatchDismissal { ReceiptId = id, ExpenseId = expenseId });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            foreach (var entry in db.ChangeTracker.Entries<ReceiptMatchDismissal>().Where(entry => entry.State == EntityState.Added))
            {
                entry.State = EntityState.Detached;
            }
        }
    }
    public async Task<ReceiptInboxResponse> File(Guid id, FileReceiptInboxRequest request, CancellationToken ct)
    {
        await using var lease = await guard.Acquire(user.User.Id, ct: ct);
        var retrying = false;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (retrying)
            {
                db.StartOver(user.User);
            }

            retrying = true;
            return await FileAttempt(id, request, ct);
        });
    }
    private async Task<ReceiptInboxResponse> FileAttempt(Guid id, FileReceiptInboxRequest request, CancellationToken ct)
    {
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var r = await Find(id, ct);
        if (r.ExpenseId != null)
        {
            if (request.ExpenseId != null && request.ExpenseId != r.ExpenseId)
            {
                throw new ConflictException(ErrorCodes.ReceiptAlreadyFiled, "This receipt was filed elsewhere.");
            }

            return Response(r);
        }
        if (new[] { request.ExpenseId != null, request.NewExpense != null }.Count(x => x) != 1)
        {
            throw new ValidationException(ErrorCodes.ReceiptInvalid, "Choose one filing destination.");
        }
        // A new expense may carry a reviewed allocation of previously unassigned tax.
        // Validate that draft below before applying its line taxes to the inbox receipt.
        if (r.Items.Count > 0 && (request.NewExpense is null || request.NewExpense.Receipt is null))
        {
            ReceiptSplitCalculator.CalculateLineTaxes(r);
            ReceiptSplitCalculator.RefuseIfFiguresDisagree(r);
        }
        Expense expense;
        if (request.ExpenseId is { } expenseId)
        {
            var groups = db.Entry(user.User).Collection(u => u.Groups).Query();
            expense = await db.Set<Expense>().FirstOrDefaultAsync(e => e.Id == expenseId && groups.Any(g => g.Id == e.GroupId), ct)
                ?? throw new NotFoundException(ErrorCodes.TransactionNotFound, "Expense not found.");
        }
        else
        {
            if (!request.CreateAnyway)
            {
                var candidates = await Matches(id, ct);
                if (candidates.Count > 0)
                {
                    var ids = candidates.Select(c => c.Id).ToArray();
                    var expenses = await db.Set<Expense>().Include(e => e.Group).Include(e => e.User)
                        .Where(e => ids.Contains(e.Id)).ToListAsync(ct);
                    // Confident close to the purchase or at the same merchant; otherwise only possible.
                    var matches = expenses.Select(e => new DuplicateMatch(e, 0, DaysFrom(r.PurchaseDate!.Value, e.DateTime),
                        DaysFrom(r.PurchaseDate!.Value, e.DateTime) <= NearDays || (r.MerchantId != null && e.MerchantId == r.MerchantId)
                            ? MatchConfidence.Confident : MatchConfidence.Possible));
                    throw new ConflictException(ErrorCodes.PossibleDuplicateExpense,
                        "Review matching expenses before recording another purchase.")
                        .WithExtension(ProblemDetails.MatchesExtension, matches.ToResponses());
                }
            }
            var input = request.NewExpense!;
            if (!string.Equals(input.Currency ?? r.Currency, r.Currency, StringComparison.OrdinalIgnoreCase))
            {
                throw new ConflictException(ErrorCodes.CurrencyMismatch, "Receipt and expense currencies differ.")
                .WithExtension("receiptCurrency", r.Currency).WithExtension("expenseCurrency", input.Currency);
            }

            input.Currency = r.Currency;
            if (input.Receipt is { } submitted && r.Items.Count > 0)
            {
                var saved = Response(r).Receipt;
                if (submitted.Items.Count != saved.Items.Count)
                {
                    throw new ValidationException(ErrorCodes.ReceiptInvalid, "The receipt items changed. Review the receipt and try again.");
                }

                input.Receipt = saved with
                {
                    Items = saved.Items.Select((item, index) => item with
                    {
                        SplitRuleVersionId = submitted.Items[index].SplitRuleVersionId,
                        TaxAmount = submitted.Items[index].TaxAmount
                    }).ToArray()
                };
            }
            else
            {
                input.Receipt = null;
            }

            expense = await transactions.Create(input, TransactionSource.Receipt, ct);
            if (expense.Receipt is { } prepared)
            {
                var sourceItems = r.Items.OrderBy(item => item.Position).ToArray();
                var preparedItems = prepared.Items.OrderBy(item => item.Position).ToArray();
                for (var index = 0; index < sourceItems.Length; index++)
                {
                    sourceItems[index].SplitRuleVersionId = preparedItems[index].SplitRuleVersionId;
                    sourceItems[index].TaxAmount = preparedItems[index].TaxAmount;
                }
                ReceiptSplitCalculator.RefuseIfFiguresDisagree(r);
                db.Remove(prepared);
                expense.Receipt = null;
                await db.SaveChangesAsync(ct);
            }
        }
        if (expense.Currency != r.Currency)
        {
            throw new ConflictException(ErrorCodes.CurrencyMismatch, "Receipt and expense currencies differ.")
                .WithExtension("receiptCurrency", r.Currency).WithExtension("expenseCurrency", expense.Currency);
        }

        if (await db.Set<Receipt>().AnyAsync(other => other.ExpenseId == expense.Id, ct))
        {
            throw new ConflictException(ErrorCodes.ReceiptAlreadyAttached, "This expense already has an itemized receipt.");
        }

        if (request.ExpenseId is not null && await db.Set<ReceiptAttachment>().AnyAsync(existing => existing.ExpenseId == expense.Id, ct))
        {
            throw new ConflictException(ErrorCodes.ReceiptAlreadyAttached, "This expense already has a receipt file.");
        }
        // Linking only changes evidence. Existing allocations are never recalculated here.
        r.ExpenseId = expense.Id;
        r.IsIgnored = false;

        foreach (var a in r.Attachments)
        {
            a.ExpenseId = expense.Id;
        }

        await db.SaveChangesAsync(ct);
        if (transaction != null)
        {
            await transaction.CommitAsync(ct);
        }

        return Response(r);
    }
    private static ReceiptInboxResponse Response(Receipt r) => new(r.Id, r.ExpenseId, r.Currency,
        new SaveReceiptRequest
        {
            MerchantName = r.MerchantName,
            PurchaseDate = r.PurchaseDate,
            ObservedFingerprint = r.ObservedFingerprint,
            Subtotal = r.Subtotal,
            Tax = r.Tax,
            Tip = r.ChargeTotal(),
            Charges = r.ChargeDtos(),
            Total = r.Total,
            Items = r.Items.OrderBy(i => i.Position).Select(i => new ReceiptItemInput
            {
                Name = i.Name,
                NormalizedName = i.NormalizedName,
                Description = i.Description,
                UnitPrice = i.UnitPrice,
                Quantity = i.Quantity,
                TotalPrice = i.TotalPrice,
                TaxAmount = i.TaxAmount,
                TaxRate = i.TaxRate,
                IsTaxable = i.IsTaxable
            }).ToList()
        },
        r.Attachments.Select(a => new ReceiptAttachmentResponse(a.Id, a.ExpenseId, null, a.ReceiptId, a.FileName, a.ContentType, a.Length, a.UploadedAt)).ToList())
    {
        ExpenseName = r.Expense?.Name,
        IsIgnored = r.IsIgnored,
        MerchantId = r.MerchantId,
        MerchantLogoUrl = r.Merchant?.LogoUrl,
        MerchantDisplayName = r.Merchant?.Name
    };
}
