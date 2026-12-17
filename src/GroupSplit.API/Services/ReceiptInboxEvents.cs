using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using GroupSplit.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GroupSplit.API.Services;

/// <summary>
/// Tells a person's open inboxes that their receipts changed, so a list loaded on one
/// device does not go on showing a receipt that another device has deleted, filed or
/// added.
/// </summary>
/// <remarks>
/// In memory, like the rate limiter: the API runs as one instance. A subscriber that
/// reconnects after a deploy reloads anyway, so nothing that changed while it was away is
/// lost. Running several instances would need the publish to cross them (Redis pub/sub
/// is already in the stack).
/// </remarks>
public sealed class ReceiptInboxEvents
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Subscription, byte>> _subscribers = new();

    public Subscription Subscribe(Guid userId)
    {
        var subscription = new Subscription(this, userId);
        _subscribers.GetOrAdd(userId, _ => new()).TryAdd(subscription, 0);
        return subscription;
    }

    public void Publish(Guid userId)
    {
        if (_subscribers.TryGetValue(userId, out var subscriptions))
        {
            foreach (var subscription in subscriptions.Keys)
            {
                subscription.Signal();
            }
        }
    }

    private void Remove(Subscription subscription)
    {
        if (_subscribers.TryGetValue(subscription.UserId, out var subscriptions))
        {
            subscriptions.TryRemove(subscription, out _);
        }
    }

    /// <summary>
    /// One open inbox. Changes that arrive faster than it reads them collapse into one,
    /// since all it does with any of them is reload.
    /// </summary>
    public sealed class Subscription(ReceiptInboxEvents owner, Guid userId) : IDisposable
    {
        private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        public Guid UserId { get; } = userId;

        internal void Signal() => _changes.Writer.TryWrite(true);

        /// <summary>Waits for a change, or for <paramref name="idle"/> to pass without one.</summary>
        /// <returns>Whether something changed.</returns>
        public async Task<bool> WaitAsync(TimeSpan idle, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(idle);
            try
            {
                await _changes.Reader.ReadAsync(timeout.Token);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }

        public void Dispose() => owner.Remove(this);
    }
}

public static class ReceiptInboxEventsExtensions
{
    /// <summary>
    /// Has every save through <typeparamref name="TContext"/> report the inbox receipts it
    /// touched. Called with the context type each host actually registers.
    /// </summary>
    public static IServiceCollection AddReceiptInboxEvents<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.AddSingleton<ReceiptInboxEvents>();
        services.AddSingleton<ReceiptInboxChangeInterceptor>();
        services.ConfigureDbContext<TContext>((provider, options) =>
            options.AddInterceptors(provider.GetRequiredService<ReceiptInboxChangeInterceptor>()));
        return services;
    }
}

/// <summary>
/// Publishes a change for every person whose inbox receipts a save touched, whichever
/// service made it: filing, deleting, reading, deleting the expense a receipt was on.
/// Watching the save rather than each caller means a new way to change a receipt cannot
/// forget to say so.
/// </summary>
public sealed class ReceiptInboxChangeInterceptor(ReceiptInboxEvents events) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, HashSet<Guid>> _pending = new();

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        Flush(eventData.Context);
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Flush(eventData.Context);
        return base.SavedChanges(eventData, result);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Forget(eventData.Context);
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        Forget(eventData.Context);
        base.SaveChangesFailed(eventData);
    }

    private void Collect(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        var owners = new HashSet<Guid>();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            var owner = entry.Entity switch
            {
                // The original value, so a receipt deleted or handed to nobody still names
                // the person whose inbox it left.
                Receipt => entry.Property(nameof(Receipt.OwnerUserId)).OriginalValue as Guid?
                    ?? entry.Property(nameof(Receipt.OwnerUserId)).CurrentValue as Guid?,
                ReceiptAttachment { ReceiptId: not null } file => file.UploadedByUserId,
                _ => null
            };
            if (owner is { } id)
            {
                owners.Add(id);
            }
        }

        if (owners.Count > 0)
        {
            _pending.AddOrUpdate(context, owners);
        }
    }

    private void Flush(DbContext? context)
    {
        if (context is null || !_pending.TryGetValue(context, out var owners))
        {
            return;
        }

        _pending.Remove(context);
        foreach (var owner in owners)
        {
            events.Publish(owner);
        }
    }

    private void Forget(DbContext? context)
    {
        if (context is not null)
        {
            _pending.Remove(context);
        }
    }
}
