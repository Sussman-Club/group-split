using System.Runtime.CompilerServices;
using System.Text.Json;
using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GroupSplit.API.Services;

/// <summary>
/// The history of an expense or a settlement (#457): who created, changed or deleted it, and
/// how it stood before and after.
/// </summary>
public interface ITransactionHistory
{
    /// <summary>
    /// Oldest first, from when it was added to its group or moved into it. Readable by the members of the group it is in, or was last in once it
    /// has been deleted; anybody else is told it does not exist. A transaction recorded before
    /// histories were kept has none, and reads as an empty list.
    /// </summary>
    Task<List<TransactionChangeResponse>> For(Guid transactionId, CancellationToken ct = default);
}

internal sealed class TransactionHistory(ICurrentUser currentUser, AppDbContext dbContext) : ITransactionHistory
{
    public async Task<List<TransactionChangeResponse>> For(Guid transactionId, CancellationToken ct = default)
    {
        var rows = await dbContext.Set<TransactionChange>().AsNoTracking()
            .Where(change => change.TransactionId == transactionId)
            .OrderBy(change => change.At)
            .ToListAsync(ct);

        var groupId = await dbContext.Set<Transaction>()
                          .Where(transaction => transaction.Id == transactionId)
                          .Select(transaction => (Guid?)transaction.GroupId)
                          .FirstOrDefaultAsync(ct)
                      ?? rows.LastOrDefault()?.GroupId;

        var callerId = currentUser.User.Id;
        if (groupId is null || !await dbContext.Set<Group>()
                .AnyAsync(group => group.Id == groupId && group.Users.Any(user => user.Id == callerId), ct))
        {
            throw new NotFoundException(ErrorCodes.TransactionNotFound, "Transaction not found.");
        }

        // Only what happened in this group. An expense moved here from another one brings its
        // balances, not who shared it there, and the state it arrived from is that group's too.
        rows = rows.Where(row => row.GroupId == groupId).ToList();
        foreach (var row in rows.Where(row => Read(row.Before)?.GroupId != groupId))
        {
            row.Before = null;
        }

        var states = rows.SelectMany(row => new[] { Read(row.Before), Read(row.After) }).OfType<TransactionState>().ToList();
        var people = rows.Select(row => row.ByUserId).OfType<Guid>()
            .Concat(states.Select(state => state.PaidByUserId))
            .Concat(states.SelectMany(state => state.Shares ?? []).Select(share => share.UserId))
            .Distinct().ToList();
        var groupIds = states.Select(state => state.GroupId).Distinct().ToList();
        var categoryIds = states.Select(state => state.CategoryId).OfType<Guid>().Distinct().ToList();

        var names = await dbContext.Set<User>().AsNoTracking()
            .Where(user => people.Contains(user.Id))
            .Select(user => new { user.Id, user.FirstName, user.LastName, user.Email })
            .ToDictionaryAsync(user => user.Id, user => People.Display(user.FirstName, user.LastName, user.Email), ct);
        var guests = await dbContext.Set<GroupGuest>().AsNoTracking()
            .Where(guest => people.Contains(guest.ParticipantUserId))
            .Select(guest => guest.ParticipantUserId).Distinct().ToListAsync(ct);
        var groups = await dbContext.Set<Group>().AsNoTracking()
            .Where(group => groupIds.Contains(group.Id))
            .ToDictionaryAsync(group => group.Id, group => group.Name, ct);
        var categories = await dbContext.Set<Category>().AsNoTracking()
            .Where(category => categoryIds.Contains(category.Id))
            .ToDictionaryAsync(category => category.Id, category => category.Name, ct);

        TransactionStateResponse? Describe(string? json) => Read(json) is not { } state
            ? null
            : new TransactionStateResponse(state.Name, state.Amount, state.Currency, state.DateTime,
                state.PaidByUserId, names.GetValueOrDefault(state.PaidByUserId, ""),
                state.GroupId, groups.GetValueOrDefault(state.GroupId, ""),
                state.CategoryId, state.CategoryId is { } category ? categories.GetValueOrDefault(category) : null,
                state.Shares?.Select(share => new TransactionSplitResponse(share.UserId,
                    names.GetValueOrDefault(share.UserId, ""), share.Amount, guests.Contains(share.UserId))).ToList());

        return rows.Select(row => new TransactionChangeResponse(row.Id, row.Kind, row.At, row.ByUserId,
                row.ByUserId is { } by ? names.GetValueOrDefault(by) : null,
                row.Kind == TransactionChangeKind.Created ? Read(row.After)?.Source : null,
                row.IsTransfer, Describe(row.Before), Describe(row.After)))
            .ToList();
    }

    private static TransactionState? Read(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<TransactionState>(json, TransactionState.Json);
}

/// <summary>
/// An expense or a settlement as one change left it: only what moves a balance or says what
/// it was. Stored as JSON on <see cref="TransactionChange"/>; people are ids.
/// </summary>
/// <param name="Shares">Null when the save did not have them loaded, so nothing is known about them.</param>
internal sealed record TransactionState(
    string Name,
    decimal Amount,
    string Currency,
    DateTimeOffset DateTime,
    Guid PaidByUserId,
    Guid GroupId,
    Guid? CategoryId,
    TransactionSource Source,
    IReadOnlyList<ShareState>? Shares)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Whether two states differ in anything recorded, which the record's own equality cannot see in the list.</summary>
    public bool SameAs(TransactionState other) =>
        this with { Shares = null, Source = default } == other with { Shares = null, Source = default } &&
        (Shares is null || other.Shares is null ||
         Shares.OrderBy(share => share.UserId).SequenceEqual(other.Shares.OrderBy(share => share.UserId)));
}

internal sealed record ShareState(Guid UserId, decimal Amount);

/// <summary>
/// Writes a <see cref="TransactionChange"/> for every transaction a save creates, deletes, or
/// changes in what <see cref="TransactionState"/> holds, in that same save.
/// </summary>
/// <remarks>
/// Watching the save rather than each caller means a new way to change an expense cannot
/// forget its history. Who made the change is the request's signed-in person; a save with no
/// request behind it -- a repeating expense's day, a bank sync -- is the app's own, and is
/// recorded with nobody. If the save fails, the rows it would have written are taken back
/// out of the context, so a retry on it does not record a change that never happened.
/// </remarks>
public sealed class TransactionHistoryInterceptor(IHttpContextAccessor http) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, List<TransactionChange>> _pending = new();

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Record(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        Done(eventData.Context);
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Done(eventData.Context);
        return base.SavedChanges(eventData, result);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        TakeBack(eventData.Context);
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        TakeBack(eventData.Context);
        base.SaveChangesFailed(eventData);
    }

    // A cancelled save is not a failed one to EF, and its rows would be added a second time
    // when the same context is saved again.
    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        TakeBack(eventData.Context);
        return base.SaveChangesCanceledAsync(eventData, cancellationToken);
    }

    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        TakeBack(eventData.Context);
        base.SaveChangesCanceled(eventData);
    }

    private void Record(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        context.ChangeTracker.DetectChanges();
        var splits = context.ChangeTracker.Entries<TransactionSplit>().ToList();
        var touched = context.ChangeTracker.Entries<Transaction>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(entry => entry.Entity.Id)
            .Concat(splits.Where(split => split.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(split => split.Entity.TransactionId))
            .ToHashSet();
        if (touched.Count == 0)
        {
            return;
        }

        var by = Actor();
        var now = DateTimeOffset.UtcNow;
        var written = new List<TransactionChange>();
        foreach (var entry in context.ChangeTracker.Entries<Transaction>().Where(entry => touched.Contains(entry.Entity.Id)).ToList())
        {
            var own = splits.Where(split => split.Entity.TransactionId == entry.Entity.Id).ToList();
            // One share alone in the context is not the division, so the rest has to be known loaded.
            var known = entry.State == EntityState.Added || entry.Collection(transaction => transaction.Splits).IsLoaded;
            var before = State(entry, original: true,
                known ? own.Where(split => split.State != EntityState.Added).Select(split => Share(split, original: true)).ToList() : null);
            var after = State(entry, original: false,
                known ? own.Where(split => split.State != EntityState.Deleted).Select(split => Share(split, original: false)).ToList() : null);

            TransactionChangeKind? kind = entry.State switch
            {
                EntityState.Added => TransactionChangeKind.Created,
                EntityState.Deleted => TransactionChangeKind.Deleted,
                _ => before.SameAs(after) ? null : TransactionChangeKind.Edited
            };
            if (kind is null)
            {
                continue;
            }

            var from = kind == TransactionChangeKind.Created ? null : before;
            var to = kind == TransactionChangeKind.Deleted ? null : after;

            var change = new TransactionChange
            {
                TransactionId = entry.Entity.Id,
                GroupId = (to ?? from)!.GroupId,
                Kind = kind.Value,
                At = now,
                ByUserId = by,
                IsTransfer = entry.Entity is Transfer,
                Before = from is null ? null : JsonSerializer.Serialize(from, TransactionState.Json),
                After = to is null ? null : JsonSerializer.Serialize(to, TransactionState.Json)
            };
            context.Add(change);
            written.Add(change);
        }

        if (written.Count > 0)
        {
            _pending.AddOrUpdate(context, written);
        }
    }

    private static TransactionState State(EntityEntry<Transaction> entry, bool original, List<ShareState>? shares)
    {
        T Value<T>(string name) => (T)(original ? entry.Property(name).OriginalValue : entry.Property(name).CurrentValue)!;

        return new TransactionState(
            Value<string>(nameof(Transaction.Name)),
            Value<decimal>(nameof(Transaction.Amount)),
            Value<string>(nameof(Transaction.Currency)),
            Value<DateTimeOffset>(nameof(Transaction.DateTime)),
            Value<Guid>(nameof(Transaction.UserId)),
            Value<Guid>(nameof(Transaction.GroupId)),
            entry.Entity is Expense ? Value<Guid?>(nameof(Expense.CategoryId)) : null,
            Value<TransactionSource>(nameof(Transaction.Source)),
            shares);
    }

    private static ShareState Share(EntityEntry<TransactionSplit> split, bool original) => original
        ? new ShareState((Guid)split.Property(nameof(TransactionSplit.UserId)).OriginalValue!,
            (decimal)split.Property(nameof(TransactionSplit.Amount)).OriginalValue!)
        : new ShareState(split.Entity.UserId, split.Entity.Amount);

    /// <summary>The request's signed-in person, or null when no request is behind the save.</summary>
    private Guid? Actor()
    {
        if (http.HttpContext?.RequestServices.GetService<ICurrentUser>() is not { } current)
        {
            return null;
        }

        try
        {
            return current.User.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void Done(DbContext? context)
    {
        if (context is not null)
        {
            _pending.Remove(context);
        }
    }

    private void TakeBack(DbContext? context)
    {
        if (context is null || !_pending.TryGetValue(context, out var written))
        {
            return;
        }

        foreach (var change in written)
        {
            context.Entry(change).State = EntityState.Detached;
        }

        _pending.Remove(context);
    }
}

public static class TransactionHistoryExtensions
{
    /// <summary>
    /// Has every save through <typeparamref name="TContext"/> record the transactions it
    /// changes. Called with the context type each host actually registers.
    /// </summary>
    public static IServiceCollection AddTransactionHistory<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<TransactionHistoryInterceptor>();
        services.AddScoped<ITransactionHistory, TransactionHistory>();
        services.ConfigureDbContext<TContext>((provider, options) =>
            options.AddInterceptors(provider.GetRequiredService<TransactionHistoryInterceptor>()));
        return services;
    }
}
