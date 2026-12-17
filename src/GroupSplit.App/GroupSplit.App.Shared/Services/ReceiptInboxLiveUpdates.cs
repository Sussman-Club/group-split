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

    /// <summary>Starts listening. Later calls do nothing.</summary>
    public void Start() => _running ??= Run(_stop.Token);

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

    private void Changed(CancellationToken ct) => _pending ??= NotifySoon(ct);

    private async Task NotifySoon(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Settle, ct);
            _pending = null;
            await changes.NotifyReceiptsChangedAsync();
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

    public void Dispose() => _stop.Cancel();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_running is not null)
        {
            await _running;
        }

    }
}
