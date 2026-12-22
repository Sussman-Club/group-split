using System.Threading.RateLimiting;
using GroupSplit.API.Extensions;
using Microsoft.Extensions.Options;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>
/// Limits how many forwarded receipts are read for one person. Anybody who has the address can
/// send to it, and every reading counts toward the daily total everybody shares.
/// </summary>
public sealed class ForwardedReceiptLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> _limiter;

    public ForwardedReceiptLimiter(IOptions<ApiRateLimits> options)
    {
        var limit = options.Value.ForwardedReceipts;
        _limiter = PartitionedRateLimiter.Create<Guid, Guid>(userId =>
            RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit.PermitLimit,
                Window = limit.Window,
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    }

    public bool TryAcquire(Guid userId)
    {
        using var lease = _limiter.AttemptAcquire(userId);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
