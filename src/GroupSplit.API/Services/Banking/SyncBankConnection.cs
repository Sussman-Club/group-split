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

internal sealed class SyncBankConnectionHandler(IBankSyncService sync) : IJobHandler<SyncBankConnection>
{
    public async ValueTask HandleAsync(SyncBankConnection job, CancellationToken cancellationToken) =>
        await sync.SyncAsync(job.ConnectionId, cancellationToken);
}
