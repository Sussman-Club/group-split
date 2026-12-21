using System.Security.Cryptography;
using System.Text;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Jobs;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>
/// A forwarded email with no receipt file attached, whose body may be the receipt itself:
/// many shops and marketplaces send the order only as HTML. Only ids, as with an attachment.
/// </summary>
public sealed record ImportForwardedEmailBody(Guid UserId, Guid EmailId) : IJob
{
    public const string Name = "import-forwarded-email-body";
    public override string ToString() => Name;

    /// <summary>The import fingerprint, so a retried webhook or job adds the body once.</summary>
    public string Fingerprint =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"resend:{EmailId:N}:body")));
}

internal sealed class ImportForwardedEmailBodyHandler(IServiceScopeFactory scopes, IResendInbound resend,
    ILogger<ImportForwardedEmailBodyHandler> logger) : IJobHandler<ImportForwardedEmailBody>
{
    public async ValueTask HandleAsync(ImportForwardedEmailBody job, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = await services.GetRequiredService<AppDbContext>().Set<User>()
            .FirstOrDefaultAsync(user => user.Id == job.UserId, cancellationToken);
        if (owner is not { Kind: UserKind.Account })
        {
            return;
        }

        if (await resend.Email(job.EmailId, cancellationToken) is not { } email)
        {
            logger.LogWarning("Resend no longer has forwarded email {EmailId}.", job.EmailId);
            return;
        }

        var lines = EmailBodyDocument.Lines(email);
        if (lines.Count == 0)
        {
            logger.LogInformation("Skipped forwarded email {EmailId}: no text in its body.", job.EmailId);
            return;
        }

        await ForwardedReceipt.Import(services, owner, TextReceiptDocument.Pdf(lines), EmailBodyDocument.FileName(email),
            "application/pdf", job.Fingerprint, logger, $"forwarded email {job.EmailId}", cancellationToken);
    }
}
