using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using GroupSplit.API.Extensions;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.Options;
using GroupSplit.Seeder.Seeders.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GroupSplit.Seeder.Seeders;

/// <summary>
/// Uploads the photos of seeded receipts to the receipts bucket and attaches them.
/// </summary>
/// <remarks>
/// The photos are generated pictures of printed receipts, under <c>SeedData/receipt-photos</c>,
/// named by the expenses and inbox receipts that carry them. Their object keys follow the
/// API's: an expense's under its id, an inbox receipt's under <c>private/</c>, its owner and
/// the hash of its bytes.
/// <para>
/// Needs the storage the API uses. A run without it seeds everything else and says so, the
/// same way <see cref="KeycloakUserSeeder"/> treats a run without Keycloak.
/// </para>
/// </remarks>
[DependsOn(typeof(TransactionSeeder))]
[DependsOn(typeof(ReceiptInboxSeeder))]
public sealed class ReceiptPhotoSeeder(
    AppDbContext db,
    IServiceProvider services,
    IConfiguration configuration,
    IOptions<ReceiptStorageOptions> storageOptions,
    IOptions<SeederOptions> seederOptions,
    TimeProvider clock,
    ISeedDataSource<TransactionSeedDto> expenses,
    ISeedDataSource<InboxReceiptSeedDto> receipts,
    ILogger<ReceiptPhotoSeeder> logger) : ISeeder
{
    private const string ContentType = "image/jpeg";

    public async Task SeedAsync(CancellationToken ct = default)
    {
        // The name the API reads the bucket's connection by, which AppHost gives both.
        if (configuration.GetConnectionString("storage-receipts") is null)
        {
            logger.LogInformation("No receipt storage configured; skipping the seeded receipt photos.");
            return;
        }

        // Resolved only now: without a connection string the client cannot find credentials,
        // and building it would fail the run instead of skipping the photos.
        var storage = services.GetRequiredService<IAmazonS3>();
        var count = 0;

        await foreach (var dto in expenses.ReadAsync(ct))
        {
            if (dto.Photo is not { } photo
                || await db.Set<ReceiptAttachment>().AnyAsync(a => a.ExpenseId == dto.Id, ct))
            {
                continue;
            }

            // Missing when its date, moved to this month, has not happened yet.
            var expense = await db.Set<Expense>().Include(e => e.Receipt)
                .FirstOrDefaultAsync(e => e.Id == dto.Id, ct);

            if (expense is null)
            {
                continue;
            }

            var attachment = await Upload(storage, $"{expense.Id:N}/{Guid.NewGuid():N}", photo, expense.UserId,
                expense.DateTime, ct);
            attachment.ExpenseId = expense.Id;
            attachment.ReceiptId = expense.Receipt?.Id;
            db.Add(attachment);
            count++;
        }

        await foreach (var dto in receipts.ReadAsync(ct))
        {
            if (dto.Photo is not { } photo
                || await db.Set<ReceiptAttachment>().AnyAsync(a => a.ReceiptId == dto.Id, ct)
                || await db.Set<Receipt>().FindAsync([dto.Id], ct) is not { } receipt)
            {
                continue;
            }

            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(PathOf(photo), ct)));
            var uploadedAt = receipt.PurchaseDate is { } bought
                ? new DateTimeOffset(bought.ToDateTime(new TimeOnly(19, 0)), TimeSpan.Zero)
                : clock.GetUtcNow();

            var attachment = await Upload(storage, $"private/{dto.OwnerUserId:N}/{hash}", photo, dto.OwnerUserId,
                uploadedAt, ct);
            attachment.ReceiptId = receipt.Id;
            db.Add(attachment);
            count++;
        }

        await db.SaveChangesAsync(ct);

        logger.LogInformation("Seeded {Count} {Entity}", count, nameof(ReceiptAttachment));
    }

    private string PathOf(string photo) => Path.Combine(seederOptions.Value.Paths.ReceiptPhotos, photo);

    private async Task<ReceiptAttachment> Upload(IAmazonS3 storage, string key, string photo, Guid uploadedBy,
        DateTimeOffset uploadedAt, CancellationToken ct)
    {
        var path = PathOf(photo);

        await storage.PutObjectAsync(new PutObjectRequest
        {
            BucketName = storageOptions.Value.BucketName,
            Key = key,
            FilePath = path,
            ContentType = ContentType
        }, ct);

        return new ReceiptAttachment
        {
            ObjectKey = key,
            FileName = photo,
            ContentType = ContentType,
            Length = new FileInfo(path).Length,
            UploadedByUserId = uploadedBy,
            UploadedAt = uploadedAt
        };
    }
}
