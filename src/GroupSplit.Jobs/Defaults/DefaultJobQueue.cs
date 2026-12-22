using System.Threading.Channels;

namespace GroupSplit.Jobs.Defaults;

/// <summary>
/// Two lanes in one queue: jobs that can wait (<see cref="IDeferrableJob"/>) go in their
/// own, and the receiver takes from the other one first.
/// </summary>
internal class DefaultJobQueue
{
    public Channel<DefaultJobEnvelope> JobsChannel { get; } = Channel.CreateUnbounded<DefaultJobEnvelope>();

    public Channel<DefaultJobEnvelope> DeferredChannel { get; } = Channel.CreateUnbounded<DefaultJobEnvelope>();

    public ValueTask WriteAsync(DefaultJobEnvelope envelope, CancellationToken cancellationToken) =>
        (envelope.Job is IDeferrableJob { Deferred: true } ? DeferredChannel : JobsChannel)
        .Writer.WriteAsync(envelope, cancellationToken);
}
