using System.Text.RegularExpressions;

namespace GroupSplit.API.Services.Banking;

/// <summary>
/// A bank's description, made fit to name an expense the rest of the group reads. A row
/// filed with no name and no merchant used to be named "POS DEBIT LIDL 4412 CARD 1234",
/// card digits and all (#607).
/// </summary>
internal static partial class BankDescriptions
{
    public static string Readable(string description)
    {
        var cleaned = Card().Replace(description, " ");
        cleaned = Prefix().Replace(cleaned, "");
        cleaned = Reference().Replace(cleaned, " ");
        cleaned = Spaces().Replace(cleaned, " ").Trim(' ', '*', '-', '#');
        return cleaned.Length > 0 ? cleaned : description.Trim();
    }

    /// <summary>Card numbers, masked or as their last four: "CARD 1234", "XXXX1234", "*1234".</summary>
    [GeneratedRegex(@"\b(?:CARD|CRD)\s*(?:#|NO\.?)?\s*[X*\d]{4,}\b|\b[X*]{2,}\d{2,}\b|\*\d{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Card();

    /// <summary>How it was paid, at the start: "POS DEBIT", "DEBIT CARD PURCHASE", "CHECKCARD 0912".</summary>
    [GeneratedRegex(@"^\s*(?:(?:POS|DEBIT|CARD|PURCHASE|CHECKCARD)\b\s*(?:\d{4}\b\s*)?)+", RegexOptions.IgnoreCase)]
    private static partial Regex Prefix();

    /// <summary>Store numbers, dates and references: "#1342", "4412", "12/13".</summary>
    [GeneratedRegex(@"#\s*\d+|\b\d{1,2}/\d{1,2}(?:/\d{2,4})?\b|\b\d{3,}\b")]
    private static partial Regex Reference();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
