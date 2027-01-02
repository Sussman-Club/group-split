using GroupSplit.API.Errors;
using GroupSplit.API.Services.Plans;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;

namespace GroupSplit.API.Services.ReceiptTranscription;

/// <summary>The provider-neutral part of reading a receipt attachment into an editable bill.</summary>
public interface IReceiptTranscriptionService
{
    Task<ReceiptTranscriptionResponse> Transcribe(Guid expenseId, Guid attachmentId, CancellationToken ct = default);
    Task<ReceiptDraftResponse> Transcribe(IFormFile file, CancellationToken ct = default);
}

/// <summary>
/// The boundary around a document-understanding provider. Implementations know their own
/// wire protocol; nothing outside this interface depends on its implementation.
/// </summary>
public interface IReceiptTranscriptionProvider
{
    string Name
    {
        get;
    }
    Task<TranscribedReceipt> Transcribe(ReceiptSourceDocument document, CancellationToken ct = default);
}

/// <summary>The private file passed to a provider, without leaking storage implementation details.</summary>
public sealed record ReceiptSourceDocument(
    Guid AttachmentId,
    string FileName,
    string ContentType,
    byte[] Content);

/// <summary>The normalized output every provider must map its response into.</summary>
public sealed record TranscribedReceipt(
    decimal Subtotal,
    decimal Tax,
    decimal Total,
    IReadOnlyList<TranscribedReceiptItem> Items)
{
    /// <summary>Tips, service, delivery and other amounts that are not items, in printed order.</summary>
    public IReadOnlyList<ReceiptChargeDto> Charges { get; init; } = [];
    public string? MerchantName { get; init; }
    public DateOnly? PurchaseDate { get; init; }
    public string? ObservedFingerprint { get; init; }
}

public sealed record TranscribedReceiptItem(
    string Name,
    decimal UnitPrice,
    decimal Quantity,
    decimal TotalPrice,
    decimal TaxAmount)
{
    public string? NormalizedName { get; init; }
    public string? Description { get; init; }
    public decimal? TaxRate { get; init; }
    public bool? IsTaxable { get; init; }
}

public sealed class ReceiptTranscriptionService(
    IReceiptAttachmentService attachments,
    IReceiptTranscriptionProvider provider,
    PlanService plans) : IReceiptTranscriptionService
{
    private const string Feature = "Reading a receipt";

    public async Task<ReceiptTranscriptionResponse> Transcribe(
        Guid expenseId, Guid attachmentId, CancellationToken ct = default)
    {
        plans.RequireConnected(Feature);
        var source = await attachments.Download(expenseId, attachmentId, ct);
        return await Transcribe(source, attachmentId, ct);
    }

    private async Task<ReceiptTranscriptionResponse> Transcribe(
        ReceiptAttachmentDownload source, Guid attachmentId, CancellationToken ct)
    {
        var transcription = await provider.Transcribe(new ReceiptSourceDocument(
            attachmentId, source.FileName, source.ContentType, source.Content), ct);

        var photographed = PhotographedOn(transcription, source.Content);
        return new ReceiptTranscriptionResponse(attachmentId, provider.Name, ToRequest(transcription, photographed))
        {
            PurchaseDateFromPhoto = photographed is not null
        };
    }

    public async Task<ReceiptDraftResponse> Transcribe(IFormFile file, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        plans.RequireConnected(Feature);

        // The same check an upload gets, so a file is not sent to the model on terms the
        // inbox would have refused.
        var expectedType = ReceiptAttachmentService.Validate(file);

        await using var input = file.OpenReadStream();
        await using var buffer = new MemoryStream(checked((int)file.Length));
        await input.CopyToAsync(buffer, ct);

        var content = buffer.ToArray();
        var transcription = await provider.Transcribe(new ReceiptSourceDocument(
            Guid.NewGuid(), Path.GetFileName(file.FileName), expectedType, content), ct);

        var photographed = PhotographedOn(transcription, content);
        return new ReceiptDraftResponse(provider.Name, ToRequest(transcription, photographed))
        {
            PurchaseDateFromPhoto = photographed is not null
        };
    }

    /// <summary>
    /// The day the receipt was photographed, for one whose own date could not be read: it is
    /// torn off, faded or outside the picture. Null when the receipt said, or the file does not.
    /// </summary>
    private static DateOnly? PhotographedOn(TranscribedReceipt transcription, byte[] content) =>
        transcription.PurchaseDate is null ? PhotoDate.Of(content) : null;

    private static SaveReceiptRequest ToRequest(TranscribedReceipt transcription, DateOnly? photographed)
    {
        var taxes = ReceiptTaxes.Calculate(transcription.Tax,
        [
            .. transcription.Items.Select(item =>
                new ReceiptTaxLine(item.TotalPrice, item.TaxAmount, item.TaxRate, item.IsTaxable)),
            .. transcription.Charges.Select(charge =>
                ReceiptCharges.TaxLine(charge.Amount, charge.TaxAmount, charge.TaxRate))
        ]);
        // Lines that come to the total on their own already include the tax. The rate or the
        // tax block printed below them is information, and adding it again would leave a bill
        // nobody could save. An exchange that comes out even adds no tax either, but there the
        // lines' own taxes cancel out.
        var lines = transcription.Items.Sum(item => item.TotalPrice);
        var charges = transcription.Charges.Sum(charge => charge.Amount);
        var taxIncluded = lines + charges == transcription.Total
            && (transcription.Tax != 0m || taxes.Sum() != 0m);
        var itemCount = transcription.Items.Count;
        return new SaveReceiptRequest
        {
            Subtotal = taxIncluded ? lines : transcription.Subtotal,
            Tax = taxIncluded ? 0m : transcription.Tax,
            // Older clients read a draft's tip and know nothing of its charges.
            Tip = charges,
            Charges = transcription.Charges.Select((charge, index) => charge with
            {
                TaxAmount = taxIncluded ? 0m : taxes[itemCount + index],
                TaxRate = taxIncluded ? null : charge.TaxRate
            }).ToArray(),
            Total = transcription.Total,
            MerchantName = transcription.MerchantName,
            PurchaseDate = transcription.PurchaseDate ?? photographed,
            ObservedFingerprint = transcription.ObservedFingerprint,
            Items = transcription.Items.Select((item, index) => new ReceiptItemInput
            {
                Name = item.Name,
                NormalizedName = item.NormalizedName ?? item.Name.Trim().ToLowerInvariant(),
                Description = item.Description,
                UnitPrice = item.UnitPrice,
                Quantity = item.Quantity,
                TotalPrice = item.TotalPrice,
                TaxAmount = taxIncluded ? 0m : taxes[index],
                TaxRate = taxIncluded ? null : item.TaxRate,
                IsTaxable = item.IsTaxable
            }).ToArray()
        };
    }
}

/// <summary>Lets the API start without OCR credentials while making the missing setup explicit.</summary>
internal sealed class UnavailableReceiptTranscriptionProvider : IReceiptTranscriptionProvider
{
    public string Name => "unconfigured";

    public Task<TranscribedReceipt> Transcribe(ReceiptSourceDocument document, CancellationToken ct = default) =>
        throw new ConflictException(ErrorCodes.ReceiptTranscriptionUnavailable,
            "Receipt transcription is not configured for this deployment.");
}
