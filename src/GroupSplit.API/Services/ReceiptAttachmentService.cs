using Amazon.S3;
using Amazon.S3.Model;
using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
// AWSSDK.S3 4.1 adds a NotFoundException of its own; ours is the one meant here.
using NotFoundException = GroupSplit.API.Errors.NotFoundException;

namespace GroupSplit.API.Services;

public interface IReceiptAttachmentService
{
    Task<ReceiptAttachmentResponse> UploadDraft(Guid receiptId, IFormFile file, CancellationToken ct = default, string? importFingerprint = null);

    /// <summary>
    /// The receipt this file, or this retailer receipt, already became, without storing
    /// anything: the checks <see cref="UploadDraft"/> makes, asked before a slow reading.
    /// </summary>
    /// <returns>Null when neither has been imported.</returns>
    Task<ReceiptImportResponse?> FindImported(IFormFile file, string? importFingerprint, CancellationToken ct = default);
    Task<ReceiptAttachmentDownload> DownloadDraft(Guid receiptId, Guid attachmentId, CancellationToken ct = default);
    Task<IReadOnlyList<ReceiptAttachmentResponse>> List(Guid expenseId, CancellationToken ct = default);
    Task<ReceiptAttachmentResponse> Upload(Guid expenseId, IFormFile file, CancellationToken ct = default);
    Task<ReceiptAttachmentDownload> Download(Guid expenseId, Guid attachmentId, CancellationToken ct = default);
    Task Delete(Guid expenseId, Guid attachmentId, CancellationToken ct = default);

    /// <summary>
    /// Stages attachment changes with the expense deletion, returning object keys for
    /// cleanup after the database changes have been saved.
    /// </summary>
    /// <param name="returnReceiptId">The private inbox receipt to preserve, if any.</param>
    Task<IReadOnlyList<string>> PrepareDeleteForExpense(Guid expenseId, Guid? returnReceiptId, CancellationToken ct = default);
}

public sealed record ReceiptAttachmentDownload(byte[] Content, string ContentType, string FileName);

public sealed class ReceiptAttachmentService(
    ICurrentUser currentUser,
    AppDbContext db,
    IAmazonS3 storage,
    IReceiptFiles files,
    IAccountDataGuard accountData,
    IOptions<ReceiptStorageOptions> storageOptions,
    ILogger<ReceiptAttachmentService> logger,
    TimeProvider clock) : IReceiptAttachmentService
{
    internal const long MaximumLength = 10 * 1024 * 1024;

    public async Task<IReadOnlyList<ReceiptAttachmentResponse>> List(Guid expenseId, CancellationToken ct = default)
    {
        await VisibleExpense(expenseId, ct);
        return await db.Set<ReceiptAttachment>()
            .Where(attachment => attachment.ExpenseId == expenseId)
            .OrderByDescending(attachment => attachment.UploadedAt)
            .Select(ToResponse())
            .ToListAsync(ct);
    }

    public async Task<ReceiptAttachmentResponse> Upload(Guid expenseId, IFormFile file, CancellationToken ct = default)
    {
        await using var lease = await accountData.Acquire(currentUser.User.Id, ct: ct);
        ArgumentNullException.ThrowIfNull(file);
        var expense = await MineToChange(expenseId, ct);

        var attachment = NewAttachment(file, expense.Id, expense.Id);
        attachment.ReceiptId = await db.Set<Receipt>()
            .Where(receipt => receipt.ExpenseId == expense.Id)
            .Select(receipt => (Guid?)receipt.Id)
            .FirstOrDefaultAsync(ct);

        await Store(attachment, file, ct);
        return ToResponse(attachment);
    }

    public async Task<ReceiptImportResponse?> FindImported(IFormFile file, string? importFingerprint, CancellationToken ct = default)
    {
        Validate(file);
        if (importFingerprint is { Length: 64 } && importFingerprint.All(Uri.IsHexDigit))
        {
            importFingerprint = importFingerprint.ToUpperInvariant();
            var known = await db.Set<Receipt>().AsNoTracking()
                .Where(r => r.OwnerUserId == currentUser.User.Id && r.ImportFingerprint == importFingerprint)
                .Select(r => new { r.Id, r.ExpenseId }).FirstOrDefaultAsync(ct);
            if (known is not null)
            {
                return Imported(known.Id, known.ExpenseId);
            }
        }

        await using var hashStream = file.OpenReadStream();
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(hashStream, ct));
        var key = $"private/{currentUser.User.Id:N}/{hash}";
        var existing = await db.Set<ReceiptAttachment>().AsNoTracking()
            .Where(a => a.ObjectKey == key)
            .Select(a => new { a.ReceiptId, a.ExpenseId }).FirstOrDefaultAsync(ct);
        return existing is null ? null : Imported(existing.ReceiptId, existing.ExpenseId);
    }

    private static ReceiptImportResponse Imported(Guid? receiptId, Guid? expenseId) => expenseId is null
        ? new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInInbox, receiptId, null)
        : new ReceiptImportResponse(ReceiptImportOutcome.AlreadyInExpense, null, expenseId);

    public async Task<ReceiptAttachmentResponse> UploadDraft(Guid receiptId, IFormFile file, CancellationToken ct = default, string? importFingerprint = null)
    {
        await using var lease = await accountData.Acquire(currentUser.User.Id, ct: ct);
        var contentType = Validate(file);
        if (importFingerprint is not null && (importFingerprint.Length != 64 || !importFingerprint.All(Uri.IsHexDigit)))
        {
            throw new ValidationException(ErrorCodes.ReceiptAttachmentInvalid, "Invalid retailer receipt identity.");
        }
        importFingerprint = importFingerprint?.ToUpperInvariant();
        if (importFingerprint is not null)
        {
            var known = await db.Set<Receipt>().Include(r => r.Attachments)
                .FirstOrDefaultAsync(r => r.OwnerUserId == currentUser.User.Id && r.ImportFingerprint == importFingerprint, ct);
            if (known is not null)
            {
                if (known.ExpenseId is null && known.Attachments.FirstOrDefault() is { } original)
                {
                    return ToResponse(original);
                }
                throw new ConflictException(ErrorCodes.ReceiptSourceAlreadyImported,
                    "This retailer receipt was already imported. Review the existing receipt or expense.")
                    .WithExtension("expenseId", known.ExpenseId);
            }
        }
        await using var hashStream = file.OpenReadStream();
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(hashStream, ct));
        var key = $"private/{currentUser.User.Id:N}/{hash}";
        var existing = await db.Set<ReceiptAttachment>().Include(a => a.Receipt)
            .FirstOrDefaultAsync(a => a.ObjectKey == key, ct);
        if (existing is not null)
        {
            // A retry opens the existing private draft rather than creating another one.
            if (existing.Receipt is { ExpenseId: null } draft && draft.OwnerUserId == currentUser.User.Id)
            {
                // Associate older byte-identical imports with their retailer identity on retry.
                if (importFingerprint is not null && draft.ImportFingerprint is null)
                {
                    draft.ImportFingerprint = importFingerprint;
                    await db.SaveChangesAsync(ct);
                }
                // The content hash identifies the same bytes. Restore the object as well as
                // returning its existing metadata if storage was cleared independently.
                await using var retryStream = file.OpenReadStream();
                await storage.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = storageOptions.Value.BucketName,
                    Key = existing.ObjectKey,
                    InputStream = retryStream,
                    ContentType = existing.ContentType
                }, ct);
                return ToResponse(existing);
            }
            throw new ConflictException(ErrorCodes.ReceiptSourceAlreadyImported,
                "This source file is already attached to an expense. Review the existing expense instead.")
                .WithExtension("expenseId", existing.ExpenseId);
        }
        var receipt = await db.Set<Receipt>().FirstOrDefaultAsync(r => r.Id == receiptId, ct);
        if (receipt is null)
        {
            db.Add(new Receipt { Id = receiptId, OwnerUserId = currentUser.User.Id, ImportFingerprint = importFingerprint, Subtotal = 0, Total = 0 });
        }
        else if (receipt.OwnerUserId != currentUser.User.Id || receipt.ExpenseId != null)
        {
            throw new NotFoundException(ErrorCodes.InboxReceiptNotFound, "Receipt not found.");
        }
        // The new draft and attachment are saved together only after storage succeeds.
        var attachment = NewAttachment(file, null, receiptId);
        attachment.ObjectKey = key;
        attachment.ReceiptId = receiptId;
        await Store(attachment, file, ct);
        return ToResponse(attachment);
    }

    public async Task<ReceiptAttachmentDownload> DownloadDraft(Guid receiptId, Guid attachmentId, CancellationToken ct = default)
    {
        await FindDraft(receiptId, ct);
        var attachment = await db.Set<ReceiptAttachment>().FirstOrDefaultAsync(a => a.Id == attachmentId && a.ReceiptId == receiptId && a.ExpenseId == null, ct)
            ?? throw new NotFoundException(ErrorCodes.ReceiptAttachmentNotFound, "Receipt file not found.");
        GetObjectResponse response;
        try
        {
            response = await storage.GetObjectAsync(storageOptions.Value.BucketName, attachment.ObjectKey, ct);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new NotFoundException(ErrorCodes.ReceiptAttachmentNotFound, "Receipt file is missing. Upload the original again.");
        }
        using (response)
        {
            return new(await ReadAll(response, attachment, ct), attachment.ContentType, attachment.FileName);
        }
    }

    /// <summary>
    /// The stored object's bytes, read once into a buffer sized from the length recorded at
    /// upload. That buffer is handed over as it is when the object is exactly that long.
    /// </summary>
    /// <remarks>
    /// A <see cref="MemoryStream"/> copied out with <c>ToArray</c> held every file twice. The
    /// one with no starting size also grew by doubling, so it copied the file several more
    /// times on the way.
    /// </remarks>
    private static async Task<byte[]> ReadAll(GetObjectResponse response, ReceiptAttachment attachment,
        CancellationToken ct)
    {
        await using var buffer = new MemoryStream(checked((int)attachment.Length));
        await response.ResponseStream.CopyToAsync(buffer, ct);

        return buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();
    }

    private async Task FindDraft(Guid id, CancellationToken ct)
    {
        if (!await db.Set<Receipt>().AnyAsync(r => r.Id == id && r.OwnerUserId == currentUser.User.Id && r.ExpenseId == null, ct))
        {
            throw new NotFoundException(ErrorCodes.InboxReceiptNotFound, "Receipt not found.");
        }
    }
    private ReceiptAttachment NewAttachment(IFormFile file, Guid? expenseId, Guid ownerId)
    {
        var contentType = Validate(file);
        return new ReceiptAttachment
        {
            ExpenseId = expenseId,
            ObjectKey = $"{ownerId:N}/{Guid.NewGuid():N}",
            FileName = Path.GetFileName(file.FileName),
            ContentType = contentType,
            Length = file.Length,
            UploadedByUserId = currentUser.User.Id,
            UploadedAt = clock.GetUtcNow()
        };
    }

    private async Task Store(ReceiptAttachment attachment, IFormFile file, CancellationToken ct)
    {
        await using var stream = file.OpenReadStream();
        await storage.PutObjectAsync(new PutObjectRequest
        {
            BucketName = storageOptions.Value.BucketName,
            Key = attachment.ObjectKey,
            InputStream = stream,
            ContentType = attachment.ContentType
        }, ct);

        try
        {
            db.Add(attachment);
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            // The object and row cannot share a transaction. If the row write fails, remove
            // the object so the failed upload does not leave an unaddressable file behind.
            try
            {
                await storage.DeleteObjectAsync(storageOptions.Value.BucketName, attachment.ObjectKey, CancellationToken.None);
            }
            catch (Exception cleanupError)
            {
                logger.LogError(cleanupError, "Could not remove receipt object {ObjectKey} after its metadata write failed.", attachment.ObjectKey);
            }

            throw;
        }
    }

    public async Task<ReceiptAttachmentDownload> Download(Guid expenseId, Guid attachmentId, CancellationToken ct = default)
    {
        await VisibleExpense(expenseId, ct);
        var attachment = await FindAttachment(expenseId, attachmentId, ct);
        using var response = await storage.GetObjectAsync(storageOptions.Value.BucketName, attachment.ObjectKey, ct);
        return new ReceiptAttachmentDownload(await ReadAll(response, attachment, ct), attachment.ContentType,
            attachment.FileName);
    }

    public async Task Delete(Guid expenseId, Guid attachmentId, CancellationToken ct = default)
    {
        await MineToChange(expenseId, ct);
        var attachment = await FindAttachment(expenseId, attachmentId, ct);
        db.Remove(attachment);
        files.Enqueue([attachment.ObjectKey]);
        await db.SaveChangesAsync(ct);

        // The database is authoritative for which files a caller can address. If storage
        // is temporarily unavailable, keep the expense usable and log the orphan for cleanup.
        await files.DeleteAsync([attachment.ObjectKey], "Could not remove deleted receipt object.", ct);
    }

    public async Task<IReadOnlyList<string>> PrepareDeleteForExpense(Guid expenseId, Guid? returnReceiptId, CancellationToken ct = default)
    {
        await MineToChange(expenseId, ct);
        var attachments = await db.Set<ReceiptAttachment>()
            .Where(attachment => attachment.ExpenseId == expenseId)
            .ToListAsync(ct);

        if (attachments.Count == 0)
        {
            return [];
        }

        // Only what the receipt's owner uploaded goes back to their inbox with it. A file
        // another member added to the expense was theirs to share with the group, not the
        // owner's to keep: following the receipt, it landed in a private inbox where the
        // owner could read or delete it even after leaving the group (#456).
        var owner = returnReceiptId is null
            ? null
            : await db.Set<Receipt>().Where(receipt => receipt.Id == returnReceiptId)
                .Select(receipt => receipt.OwnerUserId).FirstOrDefaultAsync(ct);
        var returning = attachments
            .Where(attachment => returnReceiptId is not null && attachment.ReceiptId == returnReceiptId
                                 && attachment.UploadedByUserId == owner)
            .ToList();

        foreach (var attachment in returning)
        {
            attachment.ExpenseId = null;
        }

        var deleted = attachments.Except(returning).ToList();

        db.RemoveRange(deleted);
        files.Enqueue(deleted.Select(attachment => attachment.ObjectKey));
        return deleted.Select(attachment => attachment.ObjectKey).ToArray();
    }

    private static System.Linq.Expressions.Expression<Func<ReceiptAttachment, ReceiptAttachmentResponse>> ToResponse() =>
        attachment => new ReceiptAttachmentResponse(attachment.Id, attachment.ExpenseId, null, attachment.ReceiptId, attachment.FileName,
            attachment.ContentType, attachment.Length, attachment.UploadedAt);

    private static ReceiptAttachmentResponse ToResponse(ReceiptAttachment attachment) =>
        new(attachment.Id, attachment.ExpenseId, null, attachment.ReceiptId, attachment.FileName,
            attachment.ContentType, attachment.Length, attachment.UploadedAt);

    /// <summary>
    /// The receipt file's type, or a refusal when it is too big, badly named, or not what
    /// its name says. Checked before anything is stored or sent to be transcribed.
    /// </summary>
    internal static string Validate(IFormFile file)
    {
        var contentType = ReceiptFileTypes.Resolve(file.FileName, file.ContentType);
        if (file.Length is <= 0 or > MaximumLength
            || file.FileName.Length > 256
            || contentType is null
            || !StartsAs(file, contentType))
        {
            throw new ValidationException(ErrorCodes.ReceiptAttachmentInvalid,
                "Choose a JPG, PNG, WebP, or PDF file no larger than 10 MB.");
        }
        return contentType;
    }

    /// <remarks>
    /// The extension and the declared type are only what the sender says. A program renamed
    /// to <c>.pdf</c> passed both, and was kept in storage and sent to the model.
    /// <para>
    /// Read synchronously because the form is already buffered in full by the time a file
    /// reaches an endpoint, so this reads memory or the server's own temporary file.
    /// </para>
    /// </remarks>
    private static bool StartsAs(IFormFile file, string contentType)
    {
        using var stream = file.OpenReadStream();
        Span<byte> head = stackalloc byte[ReceiptFileTypes.SignatureLength];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);

        return ReceiptFileTypes.Matches(contentType, head[..read]);
    }

    private async Task<ReceiptAttachment> FindAttachment(Guid expenseId, Guid attachmentId, CancellationToken ct) =>
        await db.Set<ReceiptAttachment>().FirstOrDefaultAsync(
            attachment => attachment.Id == attachmentId && attachment.ExpenseId == expenseId, ct)
        ?? throw new NotFoundException(ErrorCodes.ReceiptAttachmentNotFound, "Receipt file not found.");

    private async Task<Expense> VisibleExpense(Guid expenseId, CancellationToken ct)
    {
        var user = currentUser.User;
        var groups = db.Entry(user).Collection(candidate => candidate.Groups).Query();
        return await db.Set<Expense>().FirstOrDefaultAsync(expense => expense.Id == expenseId &&
                   (groups.Any(group => group.Id == expense.GroupId) || expense.UserId == user.Id), ct)
               ?? throw new NotFoundException(ErrorCodes.TransactionNotFound, "Expense not found.");
    }

    private async Task<Expense> MineToChange(Guid expenseId, CancellationToken ct)
    {
        var expense = await VisibleExpense(expenseId, ct);
        if (!await db.Entry(currentUser.User).Collection(user => user.Groups)
                .Query().AnyAsync(group => group.Id == expense.GroupId, ct))
        {
            throw new ConflictException(ErrorCodes.TransactionGroupLeft,
                "You are no longer in this expense's group, so its receipt files cannot be changed.");
        }

        return expense;
    }


}
