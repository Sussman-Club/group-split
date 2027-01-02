using System.Security.Cryptography;
using System.Text;
using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Jobs;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>
/// One file from a forwarded email, to be read into its owner's receipt inbox. Only ids: the
/// handler fetches the file from Resend, so nothing a stranger wrote is stored here.
/// <paramref name="Embedded"/> marks a picture the email's body shows, read only if it is
/// large enough to be a photo rather than a logo.
/// </summary>
public sealed record ImportForwardedReceipt(Guid UserId, Guid EmailId, Guid AttachmentId, bool Embedded = false) : IJob
{
    public const string Name = "import-forwarded-receipt";

    /// <summary>
    /// Below this a picture in the body is a logo, an icon or a tracking pixel. A phone's photo
    /// of a receipt, even one the mail app shrank, is several times larger.
    /// </summary>
    public const long SmallestEmbeddedPhoto = 50 * 1024;
    public override string ToString() => Name;

    /// <summary>
    /// The import fingerprint for this file. Resend retries a webhook it thinks failed, and the
    /// queue delivers at least once; the second import finds the first by this and adds nothing.
    /// </summary>
    public string Fingerprint =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"resend:{EmailId:N}:{AttachmentId:N}")));
}

internal sealed class ImportForwardedReceiptHandler(IServiceScopeFactory scopes, IResendInbound resend,
    ILogger<ImportForwardedReceiptHandler> logger) : IJobHandler<ImportForwardedReceipt>
{
    public async ValueTask HandleAsync(ImportForwardedReceipt job, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = await services.GetRequiredService<AppDbContext>().Set<User>()
            .FirstOrDefaultAsync(user => user.Id == job.UserId, cancellationToken);
        if (owner is not { Kind: UserKind.Account })
        {
            return;
        }

        var attachment = await resend.Attachment(job.EmailId, job.AttachmentId, cancellationToken);
        if (attachment?.DownloadUrl is null)
        {
            logger.LogWarning("Resend no longer has forwarded attachment {AttachmentId}.", job.AttachmentId);
            return;
        }

        if (job.Embedded && attachment.Size < ImportForwardedReceipt.SmallestEmbeddedPhoto)
        {
            logger.LogInformation("Skipped forwarded attachment {AttachmentId}: a picture the email shows.", job.AttachmentId);
            return;
        }

        var fileName = Path.GetFileName(attachment.FileName ?? "") is { Length: > 0 } name ? name : "receipt";
        if (attachment.Size > ReceiptAttachmentService.MaximumLength || ReceiptFileTypes.Resolve(fileName, attachment.ContentType) is null)
        {
            logger.LogInformation("Skipped forwarded attachment {AttachmentId}: not a receipt file.", job.AttachmentId);
            return;
        }

        byte[] content;
        try
        {
            content = await resend.Download(attachment, cancellationToken);
        }
        catch (InvalidDataException)
        {
            logger.LogInformation("Skipped forwarded attachment {AttachmentId}: larger than a receipt file.", job.AttachmentId);
            return;
        }

        await ForwardedReceipt.Import(services, owner, content, fileName, attachment.ContentType ?? "application/octet-stream",
            job.Fingerprint, logger, $"forwarded attachment {job.AttachmentId}", cancellationToken);
    }
}

/// <summary>The part of a forwarded import that is the same for an attached file and an email body.</summary>
internal static class ForwardedReceipt
{
    /// <summary>
    /// Reads <paramref name="content"/> into <paramref name="owner"/>'s inbox the way an upload
    /// would. A file the inbox refuses is logged and dropped: trying again would refuse it again.
    /// </summary>
    public static async Task Import(IServiceProvider services, User owner, byte[] content, string fileName,
        string contentType, string fingerprint, ILogger logger, string source, CancellationToken ct)
    {
        services.GetRequiredService<ICurrentUserInitializer>().Initialize(owner);
        using var stream = new MemoryStream(content);
        var file = new FormFile(stream, 0, content.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
        try
        {
            // Before the model sees it: a file that is not what its name says costs nothing.
            ReceiptAttachmentService.Validate(file);
            var result = await services.GetRequiredService<ReceiptImportService>().Import(file, fingerprint, null, ct);
            logger.LogInformation("Imported {Source}: {Outcome}.", source, result.Outcome);
        }
        catch (ValidationException error)
        {
            logger.LogInformation("Skipped {Source}: {Code}.", source, error.Code);
        }
    }
}
