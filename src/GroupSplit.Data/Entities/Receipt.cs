namespace GroupSplit.Data.Entities;

/// <summary>The itemized bill for one expense.</summary>
public class Receipt : Entity
{
    public virtual Expense? Expense { get; set; }
    public Guid? ExpenseId { get; set; }
    public Guid? OwnerUserId { get; set; }
    /// <summary>Hash of a stable retailer receipt identity, scoped to the inbox owner.</summary>
    public string? ImportFingerprint { get; set; }
    /// <summary>Possible retailer identity read from the receipt, used only for review suggestions.</summary>
    public string? ObservedFingerprint { get; set; }
    public bool IsIgnored { get; set; }
    public string Currency { get; set; } = Currencies.Default;
    public required decimal Subtotal { get; set; }

    /// <summary>The vendor wording read from the source document. It is not forced through
    /// merchant matching: a receipt is evidence, so an uncertain reading remains visible.</summary>
    public string? MerchantName { get; set; }

    public Guid? MerchantId { get; set; }
    public virtual Merchant? Merchant { get; set; }

    /// <summary>The calendar day printed on the receipt, when the provider can read one.</summary>
    public DateOnly? PurchaseDate { get; set; }


    /// <summary>
    /// What the bill charged in tax, which is the lines' own tax added up -- tax is carried
    /// per line so that one bill can charge two rates.
    /// </summary>
    public decimal Tax { get; set; }

    /// <summary>
    /// What the bill adds that belongs to no line -- tips, service, delivery, a card
    /// surcharge -- in printed order, spread over the lines when the bill is divided.
    /// </summary>
    /// <remarks>
    /// Loaded with every bill (see <c>AutoInclude</c> in the context), so a query that
    /// forgets them cannot divide the bill as if it had none. A set has no order: read them
    /// through <see cref="ChargesInOrder"/>, as a charge on the running total depends on the
    /// ones printed above it.
    /// </remarks>
    public virtual ICollection<ReceiptCharge> Charges { get; set; } = new List<ReceiptCharge>();

    /// <summary>The charges as printed, top to bottom.</summary>
    public IReadOnlyList<ReceiptCharge> ChargesInOrder() =>
        [.. Charges.OrderBy(charge => charge.Position).ThenBy(charge => charge.Id)];

    /// <summary>Subtotal, tax and charges -- and the expense's amount, or it will not divide.</summary>
    public required decimal Total { get; set; }
    public virtual ICollection<ReceiptItem> Items { get; } = [];

    /// <summary>Source photos and documents used to transcribe this bill.</summary>
    public virtual ICollection<ReceiptAttachment> Attachments { get; } = [];
}
