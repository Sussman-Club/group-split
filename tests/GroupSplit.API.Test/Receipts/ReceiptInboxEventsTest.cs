using GroupSplit.API.Services;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Receipts;

public sealed class ReceiptInboxEventsTest
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task A_change_reaches_its_owners_inboxes_and_nobody_elses()
    {
        var events = new ReceiptInboxEvents();
        var owner = Guid.NewGuid();
        using var phone = events.Subscribe(owner);
        using var laptop = events.Subscribe(owner);
        using var stranger = events.Subscribe(Guid.NewGuid());

        events.Publish(owner);

        Assert.True(await phone.WaitAsync(Quiet, Ct));
        Assert.True(await laptop.WaitAsync(Quiet, Ct));
        Assert.False(await stranger.WaitAsync(Quiet, Ct));
    }

    [Fact]
    public async Task A_burst_of_changes_is_one_reload_and_a_closed_inbox_hears_nothing()
    {
        var events = new ReceiptInboxEvents();
        var owner = Guid.NewGuid();
        var inbox = events.Subscribe(owner);

        for (var i = 0; i < 50; i++)
        {
            events.Publish(owner);
        }

        Assert.True(await inbox.WaitAsync(Quiet, Ct));
        Assert.False(await inbox.WaitAsync(Quiet, Ct));

        inbox.Dispose();
        events.Publish(owner);
        Assert.False(await inbox.WaitAsync(Quiet, Ct));
    }

    /// <summary>
    /// Production registers the context pooled, through Aspire, and the interceptor has to
    /// reach it there too: it is added after the context, not with it.
    /// </summary>
    [Fact]
    public async Task Saving_through_a_pooled_context_publishes_for_the_receipt_owner_even_when_it_is_deleted()
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString();
        services.AddDbContextPool<AppDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddReceiptInboxEvents<AppDbContext>();
        await using var provider = services.BuildServiceProvider();
        var events = provider.GetRequiredService<ReceiptInboxEvents>();
        var owner = Guid.NewGuid();
        using var inbox = events.Subscribe(owner);
        var receipt = new Receipt { Id = Guid.NewGuid(), OwnerUserId = owner, Subtotal = 0, Total = 0 };

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(receipt);
            await db.SaveChangesAsync(Ct);
        }

        Assert.True(await inbox.WaitAsync(Quiet, Ct));

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Remove(await db.Set<Receipt>().SingleAsync(Ct));
            await db.SaveChangesAsync(Ct);
        }

        Assert.True(await inbox.WaitAsync(Quiet, Ct));
    }
}
