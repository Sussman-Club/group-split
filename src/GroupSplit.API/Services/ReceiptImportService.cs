using System.ComponentModel.DataAnnotations;
using GroupSplit.API.Errors;
using GroupSplit.API.Services.ReceiptTranscription;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;

namespace GroupSplit.API.Services;

/// <summary>
/// Turns one receipt file into an inbox receipt in a single request: duplicate checks, the
/// reading, and only then a new receipt.
/// </summary>
/// <remarks>
/// Uploading first and reading after left a blank receipt in the inbox for as long as the
/// reading took, up to two minutes, and when the reading then named a purchase already
/// imported, that receipt was deleted again. Anyone who opened the inbox in that window saw
/// a row that was about to vanish. Here a duplicate is recognised before anything is
/// stored, so it never appears. The file checks run again under the account lock when the
/// receipt is created, which keeps two imports of the same file racing each other to one.
/// </remarks>
public sealed class ReceiptImportService(
    IReceiptAttachmentService attachments,
    ReceiptInboxService inbox,
    IReceiptTranscriptionService transcription,
    ILogger<ReceiptImportService> logger)
{
    /// <param name="details">
    /// A receipt the importer already read itself, from an online order page; the file is
    /// then not read again.
    /// </param>
    public async Task<ReceiptImportResponse> Import(IFormFile file, string? importFingerprint,
        SaveReceiptRequest? details, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (await attachments.FindImported(file, importFingerprint, ct) is { } known)
        {
            return known;
        }

        string? failureCode = null;
        string? failure = null;
        var dateFromPhoto = false;
        if (details is null)
        {
            try
            {
                var draft = await transcription.Transcribe(file, ct);
                (details, dateFromPhoto) = (draft.Receipt, draft.PurchaseDateFromPhoto);
            }
            catch (DomainException error)
            {
                logger.LogInformation("Imported receipt {FileName} could not be read: {Code}.", file.FileName, error.Code);
                (failureCode, failure) = (error.Code, error.Message);
            }
        }

        if (details is not null && await inbox.FindImported(details.ObservedFingerprint, ct) is { } original)
        {
            return original;
        }

        if (details is not null && Invalid(details) is { } reason)
        {
            (failureCode, failure, details) = (ErrorCodes.ReceiptInvalid, reason, null);
        }

        var receiptId = Guid.NewGuid();
        try
        {
            var stored = await attachments.UploadDraft(receiptId, file, ct, importFingerprint);
            if (stored.ReceiptId is { } existing && existing != receiptId)
            {
                return new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInInbox, existing, null);
            }

            if (details is null)
            {
                return new ReceiptImportResponse(ReceiptImportOutcome.AddedUnread, receiptId, null)
                {
                    ReadFailureCode = failureCode,
                    ReadFailure = failure
                };
            }

            await inbox.SaveExtractedIfEmpty(receiptId, details, ct);
            return new ReceiptImportResponse(ReceiptImportOutcome.Added, receiptId, null)
            {
                PurchaseDateFromPhoto = dateFromPhoto
            };
        }
        catch (ConflictException error) when (error.Code == ErrorCodes.ReceiptSourceAlreadyImported)
        {
            // Lost a race with another import of the same purchase; whichever copy is kept,
            // this request added nothing.
            var receipt = error.Extensions.GetValueOrDefault("receiptId") as Guid?;
            var expense = error.Extensions.GetValueOrDefault("expenseId") as Guid?;
            return expense is null
                ? new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInInbox, receipt, null)
                : new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInExpense, null, expense);
        }
    }

    /// <summary>
    /// The rules a receipt saved from the review dialog is held to. A reading that breaks one
    /// is kept as an unread file rather than saved in a shape nobody could save by hand.
    /// </summary>
    private static string? Invalid(SaveReceiptRequest details)
    {
        if (details.Items.Count == 0)
        {
            return "No items could be read from this receipt.";
        }

        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(details, new ValidationContext(details), results, validateAllProperties: true);
        foreach (var item in details.Items)
        {
            valid &= Validator.TryValidateObject(item, new ValidationContext(item), results, validateAllProperties: true);
        }

        return valid ? null : "The receipt was read, but its details did not pass the receipt checks: " +
            string.Join(" ", results.Select(result => result.ErrorMessage));
    }
}
