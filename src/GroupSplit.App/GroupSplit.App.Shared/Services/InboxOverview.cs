using GroupSplit.Shared;
using GroupSplit.App.Shared.Services.Banking;
using GroupSplit.App.Shared.Services.Errors;
namespace GroupSplit.App.Shared.Services;

public sealed class InboxOverview(IReceiptsClient receipts, IInboxStateService bank, ApiErrorPresenter errors,
    DataChangeNotifier changes, InboxCountsTracker carried) : IDisposable
{
    public int? ReceiptCount { get; private set; }

    /// <summary>
    /// The bank's count as the prerender read it, until the bank inbox has read its own: it
    /// is not read here when the counts were carried across (#593).
    /// </summary>
    private int? _carriedBank;
    private bool _bankReading;
    public int BankCount => _carriedBank ?? bank.NewCount;
    public int? Total => ReceiptCount is { } count ? count + BankCount : null;
    public event Action? Changed;
    private Task? _load;
    private bool _subscribed;
    public Task EnsureLoaded()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            bank.OnChanged += BankChanged;
            changes.ReceiptsChanged += Refresh;
        }
        if (_load is not null)
        {
            return _load;
        }

        // The prerender read both counts and they came across with the page (#593).
        if (carried is { Receipts: { } receiptCount, Bank: { } bankCount })
        {
            (ReceiptCount, _carriedBank) = (receiptCount, bankCount);
            return _load = Task.CompletedTask;
        }
        return _load = Refresh();
    }
    public async Task Refresh()
    {
        await bank.EnsureLoadedAsync();
        // A count, not the list: the badge sits on every page and only shows how many.
        await errors.TryAsync(async () => ReceiptCount = await receipts.CountReceiptInboxAsync(), "Could not load receipt count.");
        _carriedBank = null;
        (carried.Receipts, carried.Bank) = (ReceiptCount, bank.NewCount);
        Notify();
    }
    public void SetReceiptCount(int count)
    {
        ReceiptCount = count;
        Notify();
    }
    private void Notify() => Changed?.Invoke();

    /// <summary>The carried bank count gives way once the bank inbox has finished a read of its own.</summary>
    private void BankChanged()
    {
        if (bank.IsLoading)
        {
            _bankReading = true;
        }
        else if (_bankReading)
        {
            _carriedBank = null;
        }
        Notify();
    }
    public void Dispose()
    {
        bank.OnChanged -= BankChanged;
        changes.ReceiptsChanged -= Refresh;
    }
}
