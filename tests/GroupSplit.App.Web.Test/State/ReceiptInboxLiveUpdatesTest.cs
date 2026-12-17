using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using GroupSplit.App.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GroupSplit.App.Web.Test.State;

public sealed class ReceiptInboxLiveUpdatesTest
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A stream the test drives: each connection reads from its own channel, and completing
    /// a channel drops that connection.
    /// </summary>
    private sealed class ScriptedChanges() : ReceiptInboxChangesClient(new HttpClient())
    {
        public Channel<Channel<string>> Connections { get; } = Channel.CreateUnbounded<Channel<string>>();
        public int Opened { get; private set; }
        public Exception? Refusal { get; set; }

        public override async IAsyncEnumerable<string> Listen([EnumeratorCancellation] CancellationToken ct)
        {
            Opened++;
            if (Refusal is not null)
            {
                throw Refusal;
            }

            var connection = Channel.CreateUnbounded<string>();
            await Connections.Writer.WriteAsync(connection, ct);
            await foreach (var name in connection.Reader.ReadAllAsync(ct))
            {
                yield return name;
            }
        }
    }

    private static (ReceiptInboxLiveUpdates Live, Func<int> Reloads) Start(ScriptedChanges changes,
        DataChangeNotifier? notifier = null)
    {
        notifier ??= new DataChangeNotifier();
        var reloads = 0;
        notifier.ReceiptsChanged += () => { Interlocked.Increment(ref reloads); return Task.CompletedTask; };
        var live = new ReceiptInboxLiveUpdates(changes, notifier, NullLogger<ReceiptInboxLiveUpdates>.Instance)
        {
            Settle = TimeSpan.FromMilliseconds(50),
            FirstRetry = TimeSpan.FromMilliseconds(20)
        };
        live.Start();
        return (live, () => Volatile.Read(ref reloads));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task Connecting_does_not_reload_but_a_burst_of_changes_reloads_once()
    {
        var changes = new ScriptedChanges();
        var (live, reloads) = Start(changes);
        await using var _ = live;
        var connection = await changes.Connections.Reader.ReadAsync(Ct);

        await connection.Writer.WriteAsync("ready", Ct);
        await connection.Writer.WriteAsync("ping", Ct);
        await Task.Delay(150, Ct);
        Assert.Equal(0, reloads());

        for (var i = 0; i < 5; i++)
        {
            await connection.Writer.WriteAsync("changed", Ct);
        }

        await Eventually(() => reloads() == 1);
        await Task.Delay(150, Ct);
        Assert.Equal(1, reloads());
    }

    [Fact]
    public async Task A_dropped_stream_reconnects_and_reloads_what_it_may_have_missed()
    {
        var changes = new ScriptedChanges();
        var (live, reloads) = Start(changes);
        await using var _ = live;
        var first = await changes.Connections.Reader.ReadAsync(Ct);
        await first.Writer.WriteAsync("ready", Ct);

        first.Writer.Complete(new IOException("connection reset"));
        var second = await changes.Connections.Reader.ReadAsync(Ct);
        await second.Writer.WriteAsync("ready", Ct);

        await Eventually(() => reloads() == 1);
    }

    [Fact]
    public async Task A_signed_out_session_stops_listening()
    {
        var changes = new ScriptedChanges { Refusal = new HttpRequestException("signed out", null, HttpStatusCode.Unauthorized) };
        var (live, _) = Start(changes);
        await using var __ = live;

        await Task.Delay(200, Ct);

        Assert.Equal(1, changes.Opened);
    }

    /// <summary>
    /// A receipt saved here was reloaded twice: once when the page announced it, and again
    /// when the stream echoed it back (#593).
    /// </summary>
    [Fact]
    public async Task A_change_the_app_already_announced_is_not_reloaded_again()
    {
        var changes = new ScriptedChanges();
        var notifier = new DataChangeNotifier();
        var (live, reloads) = Start(changes, notifier);
        await using var _ = live;
        var connection = await changes.Connections.Reader.ReadAsync(Ct);
        await connection.Writer.WriteAsync("ready", Ct);

        await connection.Writer.WriteAsync("changed", Ct);
        await Task.Delay(10, Ct);
        await notifier.NotifyReceiptsChangedAsync();
        await Task.Delay(200, Ct);

        Assert.Equal(1, reloads());
    }

    /// <summary>
    /// A message after the app's own announcement may be somebody else's change, which the
    /// reload before it could not have seen.
    /// </summary>
    [Fact]
    public async Task A_change_heard_after_the_apps_own_announcement_still_reloads()
    {
        var changes = new ScriptedChanges();
        var notifier = new DataChangeNotifier();
        var (live, reloads) = Start(changes, notifier);
        await using var _ = live;
        var connection = await changes.Connections.Reader.ReadAsync(Ct);
        await connection.Writer.WriteAsync("ready", Ct);

        await notifier.NotifyReceiptsChangedAsync();
        await Task.Delay(10, Ct);
        await connection.Writer.WriteAsync("changed", Ct);

        await Eventually(() => reloads() == 2);
    }
}
