using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services;
using GroupSplit.API.Services.ReceiptTranscription;
using GroupSplit.API.Services.Banking.Suggestions;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;

namespace GroupSplit.API.Endpoints;

/// <summary>
/// The itemised bill behind an expense: transcribing it, saying who had what, and dividing
/// by it.
/// </summary>
/// <remarks>
/// Hung off the transaction rather than given a collection of its own, because a receipt has
/// no life apart from what it belongs to -- it is addressed as "this expense's bill" every
/// time, and never by an id somebody holds.
/// <para>
/// Storing a bill and dividing by it are separate calls on purpose. A receipt is transcribed
/// in one go and then claimed line by line by however many people are at dinner; dividing as
/// a side effect of saving would mean refusing every bill that is not fully claimed the
/// moment it is typed. Once a complete receipt has already been used to produce an
/// itemized ledger, a valid correction updates those dependent shares in the same save so
/// the paper and the ledger cannot drift apart.
/// </para>
/// </remarks>
public static class ReceiptsApi
{
    extension(IEndpointRouteBuilder routes)
    {
        public RouteGroupBuilder MapReceiptDraftsApi()
        {
            var group = routes.MapGroup("/receipts")
                .RequireAuthorization()
                .ProducesStandardProblems()
                .WithTags("Receipts");

            group.MapReceiptInbox();

            // Lines rather than receipts, because the question is about a product: what it
            // cost each time, where, and how often. Scoped like every expense listing --
            // receipts on expenses the caller can open -- plus the caller's own inbox.
            group.MapGet("/items", async (
                    string search,
                    Guid? groupId,
                    Guid? merchantId,
                    DateTimeOffset? from,
                    DateTimeOffset? to,
                    [AsParameters] PageRequest page,
                    ITransactionService transactions,
                    ICurrentUser currentUser,
                    AppDbContext db,
                    CancellationToken ct) =>
                {
                    var needle = search?.Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(needle))
                    {
                        throw new ValidationException(ErrorCodes.ValidationFailed, "Give part of a product name to search for.");
                    }

                    var visible = await transactions.List(ct);
                    var me = currentUser.User.Id;
                    var after = from?.ToUniversalTime();
                    var before = to?.ToUniversalTime();
                    DateOnly? firstDay = after is { } a ? DateOnly.FromDateTime(a.UtcDateTime) : null;
                    DateOnly? lastDay = before is { } b ? DateOnly.FromDateTime(b.UtcDateTime) : null;

                    // The receipts the caller can read, worked out first: the ones on an expense
                    // they can read, and their own inbox's. Starting from every line in the
                    // database and asking of each whether its receipt was visible read all of
                    // them, whoever's they were.
                    var filed = from receipt in db.Set<Receipt>()
                                join expense in visible on receipt.ExpenseId equals (Guid?)expense.Id
                                select receipt.Id;
                    var waiting = db.Set<Receipt>()
                        .Where(receipt => receipt.ExpenseId == null && receipt.OwnerUserId == me && !receipt.IsIgnored)
                        .Select(receipt => receipt.Id);
                    var readable = filed.Concat(waiting);

                    var matches = db.Set<ReceiptItem>().AsNoTracking()
                        .Where(item => readable.Contains(item.ReceiptId))
                        .Where(item => item.NormalizedName.Contains(needle) || item.Name.ToLower().Contains(needle))
                        .Where(item => groupId == null || (item.Receipt.Expense != null && item.Receipt.Expense.GroupId == groupId))
                        .Where(item => merchantId == null || item.Receipt.MerchantId == merchantId ||
                            (item.Receipt.Expense != null && item.Receipt.Expense.MerchantId == merchantId))
                        .Where(item => after == null || (item.Receipt.Expense != null
                            ? item.Receipt.Expense.DateTime >= after
                            : item.Receipt.PurchaseDate >= firstDay))
                        .Where(item => before == null || (item.Receipt.Expense != null
                            ? item.Receipt.Expense.DateTime <= before
                            : item.Receipt.PurchaseDate <= lastDay));

                    var totals = await matches
                        .GroupBy(item => item.Receipt.Currency)
                        .Select(currency => new ReceiptLineTotal(currency.Key, currency.Count(),
                            currency.Sum(item => item.Quantity), currency.Sum(item => item.TotalPrice)))
                        .ToListAsync(ct);

                    var lines = await matches
                        .OrderByDescending(item => item.Receipt.Expense != null ? item.Receipt.Expense.DateTime : (DateTimeOffset?)null)
                        .ThenByDescending(item => item.Receipt.PurchaseDate)
                        .ThenBy(item => item.ReceiptId).ThenBy(item => item.Position)
                        .Select(item => new ReceiptLineMatch(
                            item.ReceiptId,
                            item.Receipt.ExpenseId,
                            item.Receipt.Expense != null ? item.Receipt.Expense.Name : null,
                            item.Receipt.Expense != null ? item.Receipt.Expense.GroupId : null,
                            item.Receipt.Expense != null && item.Receipt.Expense.Group != null ? item.Receipt.Expense.Group.Name : null,
                            item.Receipt.Expense != null ? item.Receipt.Expense.DateTime : (DateTimeOffset?)null,
                            item.Receipt.Merchant != null ? item.Receipt.Merchant.Name
                                : item.Receipt.MerchantName ?? (item.Receipt.Expense != null && item.Receipt.Expense.Merchant != null ? item.Receipt.Expense.Merchant.Name : null),
                            item.Name, item.Quantity, item.UnitPrice, item.TotalPrice, item.Receipt.Currency))
                        .ToPageAsync(page, ct);

                    // An inbox receipt has no expense date; its purchase date stands in, at midnight UTC.
                    var purchaseDays = await db.Set<Receipt>().AsNoTracking()
                        .Where(receipt => receipt.ExpenseId == null && lines.Items.Select(line => line.ReceiptId).Contains(receipt.Id))
                        .Select(receipt => new { receipt.Id, receipt.PurchaseDate })
                        .ToDictionaryAsync(receipt => receipt.Id, receipt => receipt.PurchaseDate, ct);

                    return Results.Ok(new ReceiptLineSearchResponse(
                        [.. lines.Items.Select(line => line.Date is null && purchaseDays.GetValueOrDefault(line.ReceiptId) is { } day
                            ? line with { Date = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) }
                            : line)],
                        lines.Page, lines.PageSize, lines.TotalCount,
                        [.. totals.OrderBy(total => total.Currency, StringComparer.Ordinal)]));
                })
                .WithName("SearchReceiptLines")
                .Produces<ReceiptLineSearchResponse>()
                .ProducesProblem(StatusCodes.Status400BadRequest);

            group.MapPost("/suggest-filing", async (SuggestReceiptFilingRequest request,
                    IFilingSuggester suggester, CancellationToken ct) =>
                    Results.Ok(await suggester.SuggestReceipt(request, ct)))
                .WithName("SuggestReceiptFiling")
                .Produces<FilingDestinationSuggestion>()
                .RateLimitedAs(ApiRateLimitPolicies.Suggestions);

            group.MapPost("/transcribe", async (
                    IFormFile file,
                    [FromServices] IReceiptTranscriptionService transcription,
                    CancellationToken ct) =>
                Results.Ok(await transcription.Transcribe(file, ct)))
                .WithName("TranscribeReceiptDraft")
                .Accepts<IFormFile>("multipart/form-data")
                .Produces<ReceiptDraftResponse>()
                .ProducesProblem(StatusCodes.Status400BadRequest)
                .ProducesProblem(StatusCodes.Status403Forbidden)
                .ProducesProblem(StatusCodes.Status409Conflict)
                .ProducesProblem(StatusCodes.Status502BadGateway)
                .DisableAntiforgery()
                // The same ceiling an attachment upload has: the file is held to 10 MB, and the
                // rest is room for the multipart framing. Without it Kestrel's 30 MB default
                // applied, and the form is buffered in full before anything reads the length.
                .WithMetadata(new RequestSizeLimitAttribute(ReceiptAttachmentsApi.MaximumRequestLength))
                .RateLimitedAs(ApiRateLimitPolicies.Transcription);

            return group;
        }
    }

    extension(IEndpointRouteBuilder routes)
    {
        public RouteGroupBuilder MapReceiptsApi()
        {
            var group = routes.MapGroup("/transactions/{id:guid}/receipt")
                .RequireAuthorization()
                .ProducesStandardProblems();

            group.WithTags("Receipts");

            group.MapGetReceipt();
            group.MapSaveReceipt();
            group.MapPatchReceiptItem();
            group.MapDeleteReceipt();
            group.MapSetRule();
            group.MapPreviewDivision();
            group.MapDivide();

            return group;
        }
    }

    extension(RouteGroupBuilder group)
    {
        private RouteHandlerBuilder MapGetReceipt()
        {
            return group.MapGet(string.Empty, async (
                    Guid id,
                    IReceiptService receipts,
                    CancellationToken ct) =>
                {
                    var receipt = await receipts.ForExpense(id, ct);

                    return Results.Ok(await receipts.ResponseFor(receipt, id, ct));
                })
                .WithName("GetReceipt")
                .Produces<ReceiptResponse>()
                .ProducesProblem(StatusCodes.Status404NotFound);
        }

        /// <summary>
        /// Transcribes the bill, replacing whatever was there.
        /// </summary>
        /// <remarks>
        /// A PUT because it is the whole receipt every time. A bill is read off a piece of
        /// paper in one sitting and its figures only mean anything together -- a PATCH that
        /// moved the tax without the total would leave a row that does not add up, which is
        /// the one state this refuses to store.
        /// </remarks>
        private RouteHandlerBuilder MapSaveReceipt()
        {
            return group.MapPut(string.Empty, async (
                    Guid id,
                    SaveReceiptRequest request,
                    IReceiptService receipts,
                    CancellationToken ct) =>
                {
                    var receipt = await receipts.SaveForExpense(id, request, ct);

                    return Results.Ok(await receipts.ResponseFor(receipt, id, ct));
                })
                .WithName("SaveReceipt")
                .Produces<ReceiptResponse>()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict)
                .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        }

        private RouteHandlerBuilder MapDeleteReceipt()
        {
            return group.MapDelete(string.Empty, async (
                    Guid id,
                    IReceiptService receipts,
                    CancellationToken ct) =>
                {
                    await receipts.DeleteForExpense(id, ct);

                    return Results.NoContent();
                })
                .WithName("DeleteReceipt")
                .Produces(StatusCodes.Status204NoContent)
                .ProducesProblem(StatusCodes.Status404NotFound);
        }

        /// <summary>
        /// Corrects one saved line without requiring the caller to send the whole bill back.
        /// </summary>
        private RouteHandlerBuilder MapPatchReceiptItem()
        {
            return group.MapPatch("/items/{itemId:guid}", async (
                    Guid id,
                    Guid itemId,
                    JsonPatchDocument<ReceiptItemPatch> patch,
                    IReceiptService receipts,
                    CancellationToken ct) =>
                {
                    var receipt = await receipts.PatchItem(id, itemId, patch, ct);

                    return Results.Ok(await receipts.ResponseFor(receipt, id, ct));
                })
                .WithName("PatchReceiptItem")
                .Accepts<JsonPatchDocument<ReceiptItemPatch>>("application/json-patch+json")
                .Produces<ReceiptResponse>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict)
                .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        }

        /// <summary>
        /// Replaces who had one line.
        /// </summary>
        /// <remarks>
        /// The call behind tapping your name on a line, and the reason it replaces rather
        /// than adds: un-claiming is then the same operation as claiming, and a client never
        /// has to work out which of the two it is doing.
        /// </remarks>
        private RouteHandlerBuilder MapSetRule()
        {
            return group.MapPut("/items/{itemId:guid}/rule", async (
                    Guid id,
                    Guid itemId,
                    SetReceiptItemRuleRequest request,
                    IReceiptService receipts,
                    CancellationToken ct) =>
                {
                    var receipt = await receipts.SetRule(id, itemId, request, ct);

                    return Results.Ok(await receipts.ResponseFor(receipt, id, ct));
                })
                .WithName("SetReceiptItemRule")
                .Produces<ReceiptResponse>()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }

        /// <summary>
        /// What dividing by the bill would come to. Stores nothing.
        /// </summary>
        private RouteHandlerBuilder MapPreviewDivision()
        {
            return group.MapGet("/preview", async (
                    Guid id,
                    IReceiptService receipts,
                    CancellationToken ct) =>
                {
                    return Results.Ok(await receipts.Preview(id, ct));
                })
                .WithName("PreviewReceiptDivision")
                .Produces<ReceiptDivisionResponse>()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict)
                .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        }

        /// <summary>
        /// Divides the expense by its bill and stores the shares.
        /// </summary>
        private RouteHandlerBuilder MapDivide()
        {
            return group.MapPost("/divide", async (
                    Guid id,
                    IReceiptService receipts,
                    CancellationToken ct) =>
                {
                    await receipts.Divide(id, ct);

                    return Results.Ok(await receipts.Preview(id, ct));
                })
                .WithName("DivideByReceipt")
                .Produces<ReceiptDivisionResponse>()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict)
                .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        }

    }
}
