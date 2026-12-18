using MudBlazor;

namespace GroupSplit.App.Shared.Extensions;

/// <summary>
/// Reading a yes-or-no answer out of a dialog.
/// </summary>
public static class DialogExtensions
{
    /// <summary>
    /// Whether the person said yes. False for every other outcome: they said no, they
    /// cancelled, they pressed escape, or they closed it with the corner button.
    /// </summary>
    /// <remarks>
    /// A cancelled dialog carries no data, so its result is null. Up to MudBlazor 9.9,
    /// <c>GetReturnValueAsync&lt;bool&gt;</c> unboxed that null and threw
    /// <see cref="NullReferenceException"/>, so pressing Cancel on a confirmation showed an
    /// error. Asking for a <c>bool?</c> reads the null as "no" on any version, and every
    /// confirmation goes through here so it is written one way.
    /// </remarks>
    public static async Task<bool> ConfirmedAsync(this IDialogReference dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);

        return await dialog.GetReturnValueAsync<bool?>() is true;
    }
}
