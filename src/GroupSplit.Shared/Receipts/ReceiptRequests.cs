using System.ComponentModel.DataAnnotations;
using GroupSplit.Shared.CustomValidationAttributes;

namespace GroupSplit.Shared;

/// <summary>
/// The bill, whole. A line the request does not carry is a line that has gone, so correcting
/// one price means sending the others back with the ids they were saved under.
/// </summary>
/// <remarks>
/// A bill that paid money back has a negative total, and its lines, their tax, the subtotal
/// and the charges are negative as well.
/// </remarks>
public record SaveReceiptRequest
{
    [MaxDecimalPlaces(2)]
    public decimal Subtotal { get; init; }
    [MaxDecimalPlaces(2)]
    public decimal Tax { get; init; }
    /// <summary>
    /// Every charge added up. Kept for clients that predate <see cref="Charges"/>: without
    /// charges, a tip is saved as one tip spread over the item prices. With them, it is zero
    /// or their sum.
    /// </summary>
    [MaxDecimalPlaces(2)]
    public decimal Tip { get; init; }
    /// <summary>What the bill adds that is not an item and not tax, in printed order.</summary>
    /// <remarks>
    /// <c>"charges": null</c> in JSON is no charges, as a missing list is: the serializer would
    /// otherwise write the null over the empty default and every reader would have to guard.
    /// </remarks>
    public IReadOnlyList<ReceiptChargeDto> Charges { get; init => field = value ?? []; } = [];
    [MaxDecimalPlaces(2)]
    public decimal Total { get; init; }
    [MinLength(1)] public IReadOnlyList<ReceiptItemInput> Items { get; init; } = [];
    [StringLength(128)]
    public string? MerchantName { get; init; }
    public DateOnly? PurchaseDate { get; init; }
    [RegularExpression("^[a-fA-F0-9]{64}$")]
    public string? ObservedFingerprint { get; init; }
}

public record ReceiptItemInput
{
    public const int NameLength = 128;

    /// <summary>
    /// Which stored line this is, for a bill being corrected. Null is a new line, which is
    /// every line of a bill being written down for the first time.
    /// </summary>
    public Guid? Id { get; init; }
    [Required, StringLength(NameLength)] public string Name { get; init; } = null!;
    [StringLength(128)]
    public string? NormalizedName { get; init; }
    /// <summary>
    /// The source wording. On an existing line, null leaves the saved wording unchanged;
    /// an empty string explicitly clears it.
    /// </summary>
    [StringLength(1000)]
    public string? Description { get; init; }
    [MaxDecimalPlaces(2)]
    public decimal UnitPrice { get; init; }
    [MaxDecimalPlaces(3)] public decimal Quantity { get; init; } = 1;
    [MaxDecimalPlaces(2)]
    public decimal TotalPrice { get; init; }
    [MaxDecimalPlaces(2)]
    public decimal TaxAmount { get; init; }
    /// <summary>Percentage points: 7.5 means 7.5%, rather than a ratio of 0.075.</summary>
    [Range(0, 100), MaxDecimalPlaces(4)]
    public decimal? TaxRate { get; init; }
    public bool? IsTaxable { get; init; }
    /// <summary>
    /// The exact saved version to use. Null on a new line starts it on the first rule a line
    /// can use: the category's default, the group's default split, then Even. Null on a
    /// stored line leaves it without a rule.
    /// </summary>
    public Guid? SplitRuleVersionId { get; init; }
}

/// <summary>
/// The mutable line model a JSON Patch is applied to when correcting one saved item.
/// It starts as the stored line, so an operation only needs to carry the fields that changed.
/// </summary>
public sealed class ReceiptItemPatch
{
    [Required, StringLength(128)] public string Name { get; set; } = string.Empty;
    [StringLength(1000)]
    public string? Description { get; set; }
    [MaxDecimalPlaces(2)]
    public decimal UnitPrice { get; set; }
    [MaxDecimalPlaces(3)] public decimal Quantity { get; set; } = 1;
    [MaxDecimalPlaces(2)]
    public decimal TotalPrice { get; set; }
    [MaxDecimalPlaces(2)]
    public decimal TaxAmount { get; set; }
    [Range(0, 100), MaxDecimalPlaces(4)]
    public decimal? TaxRate { get; set; }
    public bool? IsTaxable { get; set; }
    public Guid? SplitRuleVersionId { get; set; }
}

/// <summary>One line's rule. No version clears it, which leaves the bill undividable.</summary>
public record SetReceiptItemRuleRequest
{
    public Guid? SplitRuleVersionId { get; init; }
}
