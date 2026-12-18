using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace GroupSplit.Jobs.Defaults;

internal class DefaultReceiver(DefaultJobQueue jobQueue) : IJobReceiver
{
    public async IAsyncEnumerable<IJobDelivery> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var first = jobQueue.JobsChannel.Reader;
        var deferred = jobQueue.DeferredChannel.Reader;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (first.TryRead(out var envelope) || deferred.TryRead(out envelope))
                {
                    yield return envelope;
                    continue;
                }

                // Nothing in either lane: wait for whichever fills, then cancel the other
                // wait so no waiter is left behind on the quiet lane.
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var arrived = await Task.WhenAny(
                    first.WaitToReadAsync(waiting.Token).AsTask(),
                    deferred.WaitToReadAsync(waiting.Token).AsTask());
                await waiting.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (!arrived.IsCompletedSuccessfully || !arrived.Result)
                {
                    yield break;
                }
            }
        }
        finally
        {
            await Close(jobQueue.JobsChannel);
            await Close(jobQueue.DeferredChannel);
        }
    }

    private static async ValueTask Close(Channel<DefaultJobEnvelope> channel)
    {
        channel.Writer.TryComplete();
        while (channel.Reader.TryRead(out var pending))
        {
            await pending.CancelAsync();
        }
    }
}
