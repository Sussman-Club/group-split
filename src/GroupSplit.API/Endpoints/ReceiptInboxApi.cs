using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services;
using GroupSplit.API.Services.Banking.Suggestions;
using GroupSplit.API.Services.ReceiptForwarding;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Mvc;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GroupSplit.Shared.Errors;
using Microsoft.Extensions.Options;

namespace GroupSplit.API.Endpoints;

public static class ReceiptInboxApi
{
    public static void MapReceiptInbox(this RouteGroupBuilder receipts)
    {
        var group = receipts.MapGroup(string.Empty).ProducesStandardProblems()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapPost("/inbox/{receiptId:guid}/files/{attachmentId:guid}/transcribe", async (Guid receiptId, Guid attachmentId,
            IReceiptAttachmentService attachments, GroupSplit.API.Services.ReceiptTranscription.IReceiptTranscriptionService transcription, CancellationToken ct) =>
        {
            var source = await attachments.DownloadDraft(receiptId, attachmentId, ct);

            using var stream = new MemoryStream(source.Content);
            var form = new FormFile(stream, 0, source.Content.Length, "file", source.FileName) { Headers = new HeaderDictionary(), ContentType = source.ContentType };

            return Results.Ok(await transcription.Transcribe(form, ct));
        }).WithName("TranscribeInboxReceipt").Produces<ReceiptDraftResponse>()
          .ProducesProblem(StatusCodes.Status502BadGateway)
          .RateLimitedAs(ApiRateLimitPolicies.Transcription);

        // One request from file to inbox receipt: the importer and the app's own upload both
        // use it. The older upload, transcribe and extracted routes stay for importers already
        // installed.
        group.MapPost("/inbox/import", async (IFormFile file, HttpRequest request, ReceiptImportService service,
            IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            SaveReceiptRequest? details = null;
            if (form["receipt"].FirstOrDefault() is { Length: > 0 } text)
            {
                try
                {
                    details = JsonSerializer.Deserialize<SaveReceiptRequest>(text, json.Value.SerializerOptions);
                }
                catch (JsonException)
                {
                    throw new ValidationException(ErrorCodes.ReceiptInvalid, "The receipt details sent with the file are not valid JSON.");
                }
            }

            return Results.Ok(await service.Import(file, form["importFingerprint"].FirstOrDefault(), details, ct));
        }).WithName("ImportInboxReceipt").Produces<ReceiptImportResponse>()
          .Accepts<IFormFile>("multipart/form-data").DisableAntiforgery()
          .WithMetadata(new RequestSizeLimitAttribute(ReceiptAttachmentsApi.MaximumRequestLength))
          .RateLimitedAs(ApiRateLimitPolicies.Transcription);

        // A stream that says "changed" whenever the caller's inbox receipts change, and pings
        // in between so proxies keep it open. Hand-read by the app, so not in the contract
        // the clients are generated from.
        group.MapGet("/inbox/changes", (ReceiptInboxEvents events, ICurrentUser user, CancellationToken ct) =>
                TypedResults.ServerSentEvents(Changes(events.Subscribe(user.User.Id), ct)))
            .ExcludeFromDescription();

        // Where to forward a receipt email; made on first ask, null when email is not received.
        group.MapGet("/forwarding-address", async (ReceiptForwardingService service, CancellationToken ct) => Results.Ok(await service.Get(ct)))
            .WithName("GetReceiptForwardingAddress").Produces<ReceiptForwardingResponse>();

        group.MapPost("/forwarding-address", async (ReceiptForwardingService service, CancellationToken ct) => Results.Ok(await service.Rotate(ct)))
            .WithName("RotateReceiptForwardingAddress").Produces<ReceiptForwardingResponse>();

        group.MapGet("/inbox", async (ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.List(ct)))
            .WithName("ListReceiptInbox").Produces<IReadOnlyList<ReceiptInboxResponse>>();

        group.MapGet("/inbox/count", async (ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.CountWaiting(ct)))
            .WithName("CountReceiptInbox").Produces<int>();

        group.MapPost("/inbox/matches", async (ReceiptInboxMatchesRequest request, ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.Matches(request, ct)))
            .WithName("MatchReceiptInboxRows").Produces<IReadOnlyList<ReceiptInboxMatches>>().ProducesValidationProblem();

        // One page, searched and dated here (#593). It replaced the whole added and ignored lists.
        group.MapGet("/inbox/pages", async (ReceiptInboxListStatus status, string? search, DateOnly? from, DateOnly? to,
                [AsParameters] PageRequest page, ReceiptInboxService service, CancellationToken ct) =>
                Results.Ok(await service.Page(status, search, from, to, page, ct)))
            .WithName("PageReceiptInbox").Produces<PagedResponse<ReceiptInboxResponse>>().ProducesValidationProblem();

        group.MapPost("/inbox/suggestions", async (ReceiptInboxSuggestionsRequest request, ReceiptInboxService service, IFilingSuggester suggester, CancellationToken ct) => Results.Ok(await service.Suggest(request, suggester, ct)))
            .WithName("SuggestReceiptInboxFilings").Produces<IReadOnlyList<ReceiptInboxSuggestion>>().ProducesValidationProblem()
            .RateLimitedAs(ApiRateLimitPolicies.Suggestions);

        group.MapPost("/inbox/{receiptId:guid}/ignore", async (Guid receiptId, ReceiptInboxService service, CancellationToken ct) => { await service.SetIgnored(receiptId, true, ct); return Results.NoContent(); })
            .WithName("IgnoreInboxReceipt").Produces(StatusCodes.Status204NoContent);

        group.MapPost("/inbox/{receiptId:guid}/restore", async (Guid receiptId, ReceiptInboxService service, CancellationToken ct) => { await service.SetIgnored(receiptId, false, ct); return Results.NoContent(); })
            .WithName("RestoreInboxReceipt").Produces(StatusCodes.Status204NoContent);

        group.MapGet("/inbox/{receiptId:guid}", async (Guid receiptId, ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.Get(receiptId, ct)))
            .WithName("GetReceiptInbox").Produces<ReceiptInboxResponse>();

        group.MapPut("/inbox/{receiptId:guid}", async (Guid receiptId, SaveReceiptInboxRequest request, ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.Save(receiptId, request, ct)))
            .WithName("SaveReceiptInbox").Produces<ReceiptInboxResponse>();

        group.MapPut("/inbox/{receiptId:guid}/extracted", async (Guid receiptId, SaveReceiptRequest request, ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.SaveExtractedIfEmpty(receiptId, request, ct)))
            .WithName("SaveExtractedInboxReceipt").Produces<ReceiptInboxResponse>();

        group.MapDelete("/inbox/{receiptId:guid}", async (Guid receiptId, ReceiptInboxService service, CancellationToken ct) => { await service.Delete(receiptId, ct); return Results.NoContent(); })
            .WithName("DeleteReceiptInbox").Produces(StatusCodes.Status204NoContent);

        group.MapGet("/inbox/{receiptId:guid}/matches", async (Guid receiptId, ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.Matches(receiptId, ct)))
            .WithName("MatchReceiptInbox").Produces<IReadOnlyList<ReceiptExpenseCandidate>>();

        group.MapPost("/inbox/{receiptId:guid}/matches/{expenseId:guid}/dismiss", async (Guid receiptId, Guid expenseId, ReceiptInboxService service, CancellationToken ct) => { await service.DismissMatch(receiptId, expenseId, ct); return Results.NoContent(); })
            .WithName("DismissReceiptInboxMatch").Produces(StatusCodes.Status204NoContent);

        group.MapPost("/inbox/{receiptId:guid}/file", async (Guid receiptId, FileReceiptInboxRequest request, ReceiptInboxService service, CancellationToken ct) => Results.Ok(await service.File(receiptId, request, ct)))
            .WithName("FileReceiptInbox").Produces<ReceiptInboxResponse>();

        group.MapPost("/inbox/{receiptId:guid}/files", async (Guid receiptId, IFormFile file, HttpRequest request, IReceiptAttachmentService service, CancellationToken ct) => Results.Ok(await service.UploadDraft(receiptId, file, ct, request.Form["importFingerprint"].FirstOrDefault())))
            .WithName("UploadInboxReceiptFile").Produces<ReceiptAttachmentResponse>().Accepts<IFormFile>("multipart/form-data").DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(ReceiptAttachmentsApi.MaximumRequestLength))
            .RateLimitedAs(ApiRateLimitPolicies.ReceiptUploads);

        group.MapGet("/inbox/{receiptId:guid}/files/{attachmentId:guid}", async (Guid receiptId, Guid attachmentId, IReceiptAttachmentService service, CancellationToken ct) =>
        {
            var file = await service.DownloadDraft(receiptId, attachmentId, ct);

            return Results.File(file.Content, file.ContentType);
        }).WithName("DownloadInboxReceiptFile").Produces(StatusCodes.Status200OK, contentType: "application/octet-stream");
    }

    /// <summary>Often enough that no proxy on the way treats the stream as idle.</summary>
    internal static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(20);

    private static async IAsyncEnumerable<SseItem<string>> Changes(ReceiptInboxEvents.Subscription subscription,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using (subscription)
        {
            // Sent at once, so the client knows it is connected and can reload whatever it
            // missed while it was not.
            yield return new SseItem<string>("ready", "ready");
            while (!ct.IsCancellationRequested)
            {
                bool changed;
                try
                {
                    changed = await subscription.WaitAsync(Heartbeat, ct);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                yield return changed ? new SseItem<string>("changed", "changed") : new SseItem<string>("ping", "ping");
            }
        }
    }
}
