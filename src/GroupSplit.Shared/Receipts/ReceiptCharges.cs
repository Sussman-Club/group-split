using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using GroupSplit.Shared.CustomValidationAttributes;

namespace GroupSplit.Shared;

/// <summary>What a charge on the bill is, for its label and for where an amount edit lands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReceiptChargeKind>))]
public enum ReceiptChargeKind
{
    /// <summary>A tip or gratuity. An edit to the expense's amount moves the bill's tip.</summary>
    Tip,
    /// <summary>Anything else the bill adds that is not an item: service, delivery, a card surcharge.</summary>
    Fee
}

/// <summary>What a charge is spread over when the bill is divided.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReceiptChargeBasis>))]
public enum ReceiptChargeBasis
{
    /// <summary>The lines' prices, as a tip on the food.</summary>
    Items,
    /// <summary>
    /// Everything above it: the lines' prices, their tax and the charges before it, as a 3%
    /// card surcharge on the total.
    /// </summary>
    RunningTotal
}

/// <summary>
/// An amount the bill adds that belongs to no line, spread over the lines when it is divided.
/// </summary>
/// <remarks>
/// The amount is what the bill charged and is never worked out from the rate: the rate is
/// what the paper printed, kept as evidence the same way a line's tax rate is.
/// </remarks>
public sealed record ReceiptChargeDto
{
    /// <summary>The printed label. Null when the paper had none, and the kind names it.</summary>
    [StringLength(128)]
    public string? Name { get; init; }
    public ReceiptChargeKind Kind { get; init; }
    public ReceiptChargeBasis Basis { get; init; }
    [MaxDecimalPlaces(2)]
    public decimal Amount { get; init; }
    /// <summary>Percentage points: 3 means 3%. Null when the paper did not print one.</summary>
    [Range(0, 100), MaxDecimalPlaces(4)]
    public decimal? Rate { get; init; }
    /// <summary>
    /// The tax charged on this charge, counted in the bill's tax like a line's: a taxed
    /// delivery fee. Zero, with no tax rate, is a charge nobody taxes.
    /// </summary>
    [MaxDecimalPlaces(2)]
    public decimal TaxAmount { get; init; }
    /// <summary>The printed tax rate on this charge, in percentage points.</summary>
    [Range(0, 100), MaxDecimalPlaces(4)]
    public decimal? TaxRate { get; init; }
}

public static class ReceiptCharges
{
    /// <summary>
    /// Whether a charge goes the way the money went: added to a bill that was paid, taken
    /// off one that paid money back.
    /// </summary>
    public static bool Fits(decimal amount, decimal total) => total < 0 ? amount <= 0 : amount >= 0;

    /// <summary>
    /// A charge as the tax calculation sees it: one more line, taxable only when it carries
    /// a tax or a tax rate, so the bill's tax is never spread onto a tip nobody taxed.
    /// </summary>
    public static ReceiptTaxLine TaxLine(decimal amount, decimal taxAmount, decimal? taxRate) =>
        new(amount, taxAmount, taxRate, taxAmount != 0m || taxRate is > 0);

    /// <summary>
    /// The charges a request means, or null when its <see cref="SaveReceiptRequest.Tip"/>
    /// contradicts them.
    /// </summary>
    /// <remarks>
    /// A client that predates charges sends only a tip, which is one tip on the item prices.
    /// A newer one may send the tip too, as every charge added up, and then it has to be that.
    /// <para>
    /// A client that predates charges also re-saves a bill it read, and what it read as the
    /// tip was every charge added up. When that is what the stored charges still come to,
    /// they are kept: rewriting them as one untaxed tip on the items would lose the fees'
    /// names, bases and taxes, and a taxed fee would leave the bill not adding up.
    /// </para>
    /// </remarks>
    /// <param name="stored">The charges the bill has now, for a request that corrects it.</param>
    public static IReadOnlyList<ReceiptChargeDto>? Of(SaveReceiptRequest request,
        IReadOnlyList<ReceiptChargeDto>? stored = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var charges = request.Charges;
        if (charges.Count == 0)
        {
            if (request.Tip == 0m)
            {
                return [];
            }
            if (stored is { Count: > 0 } && stored.Sum(charge => charge.Amount) == request.Tip)
            {
                return stored;
            }
            return [new ReceiptChargeDto { Kind = ReceiptChargeKind.Tip, Basis = ReceiptChargeBasis.Items, Amount = request.Tip }];
        }

        return request.Tip == 0m || request.Tip == charges.Sum(charge => charge.Amount) ? charges : null;
    }
}
