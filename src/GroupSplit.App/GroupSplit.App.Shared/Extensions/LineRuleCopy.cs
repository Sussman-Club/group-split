using GroupSplit.Shared;

namespace GroupSplit.App.Shared.Extensions;

/// <summary>What a bill's line says it is divided by.</summary>
public static class LineRuleCopy
{
    /// <summary>
    /// The rule's name, or for a split typed on the line, the people it names without the
    /// characters the server adds after " · " to keep such names apart.
    /// </summary>
    public static string? RuleName(this ReceiptItemResponse line) =>
        line.SplitRuleInline && line.SplitRuleName is { } name && name.LastIndexOf(" · ", StringComparison.Ordinal) is > 0 and var cut
            ? name[..cut]
            : line.SplitRuleName;
}
