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
    /// Stored with the bill rather than in a table of its own: a charge has no identity
    /// anything points at, and kept in the same row it cannot be left behind by a query
    /// that loads the bill without it.
    /// </remarks>
    public List<ReceiptCharge> Charges { get; set; } = [];

    /// <summary>Subtotal, tax and charges -- and the expense's amount, or it will not divide.</summary>
    public required decimal Total { get; set; }
    public virtual ICollection<ReceiptItem> Items { get; } = [];

    /// <summary>Source photos and documents used to transcribe this bill.</summary>
    public virtual ICollection<ReceiptAttachment> Attachments { get; } = [];
}
