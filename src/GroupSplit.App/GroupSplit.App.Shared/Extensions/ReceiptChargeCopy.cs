using GroupSplit.App.Shared.Localization;
using GroupSplit.Shared;

namespace GroupSplit.App.Shared.Extensions;

/// <summary>What a charge on a bill is called on screen.</summary>
public static class ReceiptChargeCopy
{
    /// <summary>The printed label, or the kind's name when the paper had none.</summary>
    public static string Label(ReceiptChargeDto charge) =>
        charge.Name is { Length: > 0 } name ? name : Kind(charge.Kind);

    public static string Kind(ReceiptChargeKind kind) =>
        kind == ReceiptChargeKind.Tip ? UiText.Get("Tip") : UiText.Get("Fee");
}
