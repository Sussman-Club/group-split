using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>One amount on a bill that is not an item and not tax. See <see cref="ReceiptChargeDto"/>.</summary>
public class ReceiptCharge : Entity
{
    public virtual Receipt Receipt { get; set; } = null!;
    public Guid ReceiptId { get; set; }
    /// <summary>Where the charge is printed, among the charges. A charge on the running total is worked out on the ones above it.</summary>
    public int Position { get; set; }
    /// <summary>The printed label, or null when the kind names it.</summary>
    public string? Name { get; set; }
    public ReceiptChargeKind Kind { get; set; }
    public ReceiptChargeBasis Basis { get; set; }
    /// <summary>Signed the way the bill's total is.</summary>
    public decimal Amount { get; set; }
    /// <summary>The printed percentage, as evidence. The amount is never worked out from it.</summary>
    public decimal? Rate { get; set; }
    /// <summary>The tax charged on the charge, part of the bill's tax.</summary>
    public decimal TaxAmount { get; set; }
    public decimal? TaxRate { get; set; }
}
