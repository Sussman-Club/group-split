using GroupSplit.App.Shared.Localization;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Services.Errors;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using MudBlazor;

namespace GroupSplit.App.Shared.Services.Commands;

/// <inheritdoc cref="ITransactionCommands"/>
public sealed class TransactionCommands(
    ITransactionsClient transactions,
    ApiErrorPresenter errors,
    ISnackbar snackbar,
    IDialogService dialogs,
    IReceiptAttachmentCommands receiptAttachments,
    IReceiptCommands receipts,
    DataChangeNotifier changes) : ITransactionCommands
{
    public async Task<bool> CreateAsync(CreateTransactionRequest request, CancellationToken ct = default) =>
        await CreateExpenseAsync(request, ct) is not null;

    public async Task<bool> CreateWithReceiptAsync(CreateTransactionRequest request,
        IBrowserFile file, SaveReceiptRequest? receipt, CancellationToken ct = default)
    {
        var created = await CreateExpenseAsync(request, ct, complete: false);
        if (created is null)
        {
            return false;
        }

        // Save the extracted bill first. ReceiptService also links any unassociated source
        // files to the new receipt, so the original document and its itemized data remain
        // one thing in the details view.
        if (request.Receipt is null && receipt is not null && await receipts.SaveAsync(created.Id, receipt, ct) is null)
        {
            snackbar.Add(UiText.Get("The expense was added, but its receipt details could not be saved."),
                Severity.Warning);
        }

        var attachment = await receiptAttachments.UploadAsync(created.Id, file, ct);
        if (attachment is null)
        {
            snackbar.Add(UiText.Get("The expense was added, but its receipt file could not be attached."),
                Severity.Warning);
        }

        await CompleteCreationAsync(created, ct);

        return true;
    }

    private async Task<TransactionResponse?> CreateExpenseAsync(
        CreateTransactionRequest request, CancellationToken ct, bool complete = true)
    {
        TransactionResponse? created = null;
        var succeeded = await errors.TryAsync(async () =>
        {
            created = await transactions.CreateTransactionAsync(request, ct);
            if (complete)
            {
                await CompleteCreationAsync(created, ct);
            }
        }, UiText.Get("Could not save the expense."));

        return succeeded ? created : null;
    }

    private async Task CompleteCreationAsync(TransactionResponse created, CancellationToken ct)
    {
        // Announce only after the original receipt is attached. A success toast invites
        // navigation, which cancels the page's remaining upload work.
        snackbar.Add(
            created.GroupName is { Length: > 0 } group
                ? UiText.Format($"{created.Name} added to {group}.")
                : UiText.Format($"{created.Name} added to your personal expenses."),
            Severity.Success);
        await changes.NotifyTransactionsChangedAsync();
        await OfferBankRowsAsync(created, ct);
    }

    /// <summary>
    /// Asks whether what was just recorded is a charge already waiting in the inbox, and
    /// offers to attach it rather than leave the two to be counted twice.
    /// </summary>
    /// <remarks>
    /// Here rather than in the dialogs that record expenses, because there are several of
    /// those and the question is the same from all of them. It runs after the expense is
    /// saved and after the announcement, so nothing about recording an expense waits on it.
    /// <para>
    /// A failure is swallowed. The expense is saved and said so; the same suggestion is
    /// waiting on the row in the inbox, so the worst a failed read costs is that this
    /// particular prompt did not appear.
    /// </para>
    /// </remarks>
    private async Task OfferBankRowsAsync(TransactionResponse created, CancellationToken ct)
    {
        IReadOnlyList<BankTransactionResponse> rows;

        try
        {
            rows = [.. await transactions.GetTransactionBankMatchesAsync(created.Id, ct)];
        }
        catch (Exception exception) when (ApiErrors.IsCancellation(exception) || ApiErrors.IsApiFailure(exception))
        {
            return;
        }

        if (rows.Count == 0)
        {
            return;
        }

        var parameters = new DialogParameters<AttachBankRowDialog>
        {
            { dialog => dialog.Expense, created },
            { dialog => dialog.Rows, rows }
        };

        var options = new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseButton = true };

        await dialogs.ShowAsync<AttachBankRowDialog>(UiText.Get("Your bank already sent this"), parameters, options);
    }

    public Task<bool> UpdateAsync(Guid transactionId, JsonPatchDocument<UpdateTransactionRequest> patch,
        string name, CancellationToken ct = default) =>
        errors.TryAsync(async () =>
        {
            await transactions.UpdateTransactionAsync(transactionId, patch, ct);
            snackbar.Add(UiText.Format($"{name} updated."), Severity.Success);
            await changes.NotifyTransactionsChangedAsync();
        }, UiText.Get("Could not update the expense."));

    public Task<bool> DeleteAsync(Guid transactionId, string name, string noun = "expense",
        CancellationToken ct = default) =>
        errors.TryAsync(async () =>
        {
            await transactions.DeleteTransactionAsync(transactionId, ct);
            snackbar.Add(UiText.Format($"{name} deleted."), Severity.Success);
            await changes.NotifyTransactionsChangedAsync();
            await changes.NotifyReceiptsChangedAsync();
        }, UiText.Format($"Could not delete the {(noun == "expense" ? UiText.Get("Copy.Lower.expense") : noun)}."));

    /// <summary>
    /// Says out loud anything the dialog cannot say for itself.
    /// </summary>
    /// <remarks>
    /// A preview that comes back null used to read as one thing in both dialogs -- that the
    /// shares did not add up -- when it also covered a dropped connection, a payer who has
    /// since left the group, and a category somebody else deleted. Being told your numbers
    /// are wrong while they visibly sum correctly is worse than being told nothing. The
    /// arithmetic case is the validation one, and the space where the preview would have
    /// been already explains it; the rest have nowhere else to be said.
    /// </remarks>
    private async Task SayWhyAsync(Exception exception)
    {
        if (ApiErrors.IsCancellation(exception))
        {
            return;
        }

        var error = ApiErrors.Read(exception);

        // The arithmetic case arrives two ways: as validation, and as the splitter's own 422
        // when hand-set shares and the total disagree -- which they do for a moment every
        // time somebody changes the total before the shares, mid-edit. Neither is news; the
        // dialog's own total line already says the shares do not add up.
        if (error.Kind is ApiErrorKind.Validation || error.Code == ErrorCodes.SplitsDoNotSumToAmount)
        {
            return;
        }

        await errors.ShowAsync(error, UiText.Get("Could not work out how this divides."));
    }

    public async Task<SplitPreviewResponse?> PreviewAsync(CreateTransactionRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return await transactions.PreviewTransactionSplitsAsync(request, ct);
        }
        catch (Exception exception) when (ApiErrors.IsCancellation(exception) || ApiErrors.IsApiFailure(exception))
        {
            // Null means "no preview to show", and the dialog says so in the space the
            // preview would have taken. A bug still throws: the error boundary is for those.
            await SayWhyAsync(exception);
            return null;
        }
    }

    public async Task<FilingDestinationSuggestion?> SuggestFilingAsync(SuggestExpenseFilingRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return await transactions.SuggestExpenseFilingAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) when (ApiErrors.IsApiFailure(exception)) { return null; }
    }

    public async Task<SplitPreviewResponse?> PreviewUpdateAsync(Guid transactionId,
        UpdateTransactionRequest request, bool redivide = false, CancellationToken ct = default)
    {
        try
        {
            // Absent rather than false when nobody asked for it. The endpoint defaults the
            // flag to false, so the two are the same answer -- but a `bool` flowing into
            // the client's `bool?` put `?redivide=false` on every ordinary preview, and a
            // log full of those reads as the app asking for something it is not asking
            // for. The CLI carries the same `? true : null`.
            return await transactions.PreviewUpdatedTransactionSplitsAsync(
                transactionId, request, redivide ? true : null, ct);
        }
        catch (Exception exception) when (ApiErrors.IsCancellation(exception) || ApiErrors.IsApiFailure(exception))
        {
            await SayWhyAsync(exception);
            return null;
        }
    }

    public Task<bool> DivisionSourceAsync(Guid transactionId, Guid? splitRuleVersionId, string name,
        CancellationToken ct = default) =>
        errors.TryAsync(async () =>
        {
            await transactions.SetTransactionDivisionSourceAsync(
                transactionId, new SetDivisionSourceRequest(splitRuleVersionId), ct);

            // Says the part somebody would otherwise have to test to find out. The figures
            // on screen do not move, so a bare "updated" would read as nothing happening.
            snackbar.Add(
                splitRuleVersionId is null
                    ? UiText.Format($"{name}'s shares are recorded as its own. No amount moved.")
                    : UiText.Format($"Recorded what divided {name}. No amount moved."),
                Severity.Success);

            // Nothing a listing prints has changed, and it is told anyway: an expense's
            // division source decides what its next edit does, and the dialogs that make
            // that edit read it from the listings.
            await changes.NotifyTransactionsChangedAsync();
        }, UiText.Get("Could not record what divided the expense."));
}
