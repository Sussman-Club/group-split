using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace GroupSplit.App.Shared.Services;

/// <summary>
/// Reads the API's stream of receipt inbox changes. Not a generated client: the stream is
/// left out of the API description, since a generator has nothing useful to make of one.
/// </summary>
public class ReceiptInboxChangesClient(HttpClient http)
{
    /// <summary>The event names as they arrive: <c>ready</c>, then <c>changed</c> or <c>ping</c>.</summary>
    public virtual async IAsyncEnumerable<string> Listen([EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "receipts/inbox/changes");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        // In the browser, hand over the body as it arrives rather than once it ends, which a
        // stream never does. The key SetBrowserResponseStreamingEnabled sets; ignored elsewhere.
        request.Options.Set(new HttpRequestOptionsKey<bool>("WebAssemblyEnableStreamingResponse"), true);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
        {
            yield return item.EventType;
        }
    }
}

/// <summary>
/// Keeps the inbox list and its badge in step with changes made anywhere else: another
/// device, another tab, the browser importer, or the API removing a copy it recognised.
/// Each change raises <see cref="DataChangeNotifier.ReceiptsChanged"/>, which the badge and
/// the list already reload on.
/// </summary>
/// <remarks>
/// Server-sent events rather than SignalR: the stream only ever goes one way and carries
/// nothing but "look again", and it reaches the API through the same forwarder, the same
/// session and the same HTTP client as every other call, in every render mode and in the
/// native app. A dropped stream is opened again with growing pauses, and the first message
/// after it reconnects counts as a change, since anything may have happened in the gap.
/// <para>
/// A write made here reaches this stream too, as an echo of a change everything listening
/// has already reloaded for. When the app announced a change of its own after the last
/// message arrived, that reload read whatever the message was about, so the message
/// reloads nothing more (#593). One that arrives after the app's own announcement still
/// reloads: nothing here can tell it from a change made somewhere else at the same time.
/// </para>
/// </remarks>
public sealed class ReceiptInboxLiveUpdates(ReceiptInboxChangesClient client, DataChangeNotifier changes,
    ILogger<ReceiptInboxLiveUpdates> logger) : IAsyncDisposable, IDisposable
{
    /// <summary>How long to let a burst of changes, an import of many receipts, settle into one reload.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(750);

    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource _stop = new();
    private Task? _running;
    private Task? _pending;

    /// <summary>When the last message saying something changed arrived.</summary>
    private long _heard;

    /// <summary>When the app last announced a change of its own.</summary>
    private long _announced;

    private bool _raising;

    /// <summary>Starts listening. Later calls do nothing.</summary>
    public void Start()
    {
        if (_running is not null)
        {
            return;
        }

        changes.ReceiptsChanged += Announced;
        _running = Run(_stop.Token);
    }

    private Task Announced()
    {
        if (!_raising)
        {
            Volatile.Write(ref _announced, Stopwatch.GetTimestamp());
        }

        return Task.CompletedTask;
    }

    private async Task Run(CancellationToken ct)
    {
        await Task.Yield();
        var retry = FirstRetry;
        var missed = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var name in client.Listen(ct))
                {
                    retry = FirstRetry;
                    if (name == "changed" || name == "ready" && missed)
                    {
                        Changed(ct);
                    }

                    missed = false;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // Signed out. The next session starts its own.
                return;
            }
            catch (Exception error)
            {
                logger.LogDebug(error, "The receipt inbox change stream dropped; reconnecting in {Delay}.", retry);
            }

            missed = true;
            try
            {
                await Task.Delay(retry, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, LongestRetry.Ticks));
        }
    }

    private void Changed(CancellationToken ct)
    {
        Volatile.Write(ref _heard, Stopwatch.GetTimestamp());
        _pending ??= NotifySoon(ct);
    }

    private async Task NotifySoon(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Settle, ct);
            _pending = null;
            if (Volatile.Read(ref _announced) > Volatile.Read(ref _heard))
            {
                return;
            }

            _raising = true;
            try
            {
                await changes.NotifyReceiptsChangedAsync();
            }
            finally
            {
                _raising = false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _pending = null;
            logger.LogWarning(error, "Reloading receipts after a change failed.");
        }
    }

    public void Dispose()
    {
        changes.ReceiptsChanged -= Announced;
        _stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        changes.ReceiptsChanged -= Announced;
        await _stop.CancelAsync();
        if (_running is not null)
        {
            await _running;
        }

    }
}
