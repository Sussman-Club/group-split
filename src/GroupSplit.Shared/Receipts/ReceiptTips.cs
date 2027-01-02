namespace GroupSplit.Shared;

public static class ReceiptTips
{
    /// <summary>
    /// Whether a tip goes the way the money went: added to a purchase, given back on a refund.
    /// </summary>
    public static bool Fits(decimal tip, decimal total) => total < 0 ? tip <= 0 : tip >= 0;
}
