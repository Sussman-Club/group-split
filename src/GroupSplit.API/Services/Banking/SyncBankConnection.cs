using GroupSplit.API.Services.RecurringExpenses;
using GroupSplit.Jobs;

namespace GroupSplit.API.Services.Banking;

/// <summary>
/// Pull one connection's changes into staging. What a webhook, "Sync now" and the sweep
/// all ask for.
/// </summary>
/// <remarks>
/// The id and nothing else. A job is a request, not a snapshot: by the time it runs the
/// connection is read afresh, so a status change in between is honoured rather than raced.
/// <para>
/// <see cref="Swept"/> marks the nightly sweep's syncs. They wait behind any other job, so a
/// webhook or a person's "Sync now" is not queued behind every connection there is (#336).
/// </para>
/// </remarks>
public sealed record SyncBankConnection(Guid ConnectionId, bool Swept = false) : IDeferrableJob
{
    bool IDeferrableJob.Deferred => Swept;
}

internal sealed class SyncBankConnectionHandler(
    IBankSyncService sync,
    IRecurringCharges charges,
    ILogger<SyncBankConnectionHandler> logger) : IJobHandler<SyncBankConnection>
{
    public async ValueTask HandleAsync(SyncBankConnection job, CancellationToken cancellationToken)
    {
        if (await sync.SyncAsync(job.ConnectionId, cancellationToken) != SyncOutcome.Completed)
        {
            return;
        }

        // What arrived may be the charge for a repeating expense. A failure here is not the
        // sync's: the rows are in, and the hourly job tries again.
        try
        {
            await charges.MatchForConnection(job.ConnectionId, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Matching bank connection {ConnectionId}'s rows to repeating expenses failed.", job.ConnectionId);
        }
    }
}
