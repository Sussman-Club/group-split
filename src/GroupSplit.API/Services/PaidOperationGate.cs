using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GroupSplit.API.Services;

public sealed class PaidOperationOptions
{
    public const string SectionName = "PaidOperations";

    /// <summary>Calls a UTC day may make, across every user, per operation.</summary>
    public Dictionary<string, int> DailyLimits { get; set; } = new()
    {
        [PaidOperationNames.ReceiptTranscription] = 2000,
        [PaidOperationNames.Decision] = 20000
    };
}

/// <summary>
/// The service-wide stop and daily cap in front of every paid model call (#461). The
/// per-user rate limits bound one account; this bounds the bill when many accounts, each
/// within its own limit, add up.
/// </summary>
/// <remarks>
/// A call is counted when it is let through, before the provider answers, so a call that
/// then fails still counts: the provider may have billed it. A receipt is counted once even
/// when the provider is asked again after a fast failure.
/// <para>
/// Each check reads through a scope of its own, because the decision client is called from
/// several suggestions at once and a request's context cannot be shared between them.
/// </para>
/// </remarks>
public sealed class PaidOperationGate(IServiceScopeFactory scopes, IOptionsMonitor<PaidOperationOptions> options, TimeProvider clock)
{
    /// <summary>Counts one call, or answers false when the operation is stopped or today's cap is used up.</summary>
    public async Task<bool> TryTake(string operation, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var limit = Limit(operation);
        if (limit <= 0 || await db.Set<PaidOperationStop>().AnyAsync(stop => stop.Operation == operation, ct))
        {
            return false;
        }

        var day = Today();
        if (db.Database.IsRelational())
        {
            // Checked and raised in one statement, so calls at once cannot all see room for one more.
            var taken = await db.Database.SqlQuery<int>($"""
                INSERT INTO "PaidUsage" ("Day", "Operation", "Count") VALUES ({day}, {operation}, 1)
                ON CONFLICT ("Day", "Operation") DO UPDATE SET "Count" = "PaidUsage"."Count" + 1
                WHERE "PaidUsage"."Count" < {limit}
                RETURNING "Count" AS "Value"
                """).ToListAsync(ct);
            return taken.Count > 0;
        }

        var usage = await db.Set<PaidUsage>().FindAsync([day, operation], ct);
        if (usage is null)
        {
            db.Add(new PaidUsage { Day = day, Operation = operation, Count = 1 });
        }
        else if (usage.Count >= limit)
        {
            return false;
        }
        else
        {
            usage.Count++;
        }
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<PaidOperationResponse>> List(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var day = Today();
        var used = await db.Set<PaidUsage>().Where(usage => usage.Day == day)
            .ToDictionaryAsync(usage => usage.Operation, usage => usage.Count, ct);
        var stopped = await db.Set<PaidOperationStop>().Select(stop => stop.Operation).ToListAsync(ct);
        return [.. PaidOperationNames.All.Select(operation => new PaidOperationResponse(operation,
            stopped.Contains(operation), used.GetValueOrDefault(operation), Limit(operation)))];
    }

    /// <summary>Stops or resumes new calls to one operation. Calls already running finish.</summary>
    public async Task Set(string operation, bool stopped, Guid staffId, CancellationToken ct)
    {
        if (!PaidOperationNames.All.Contains(operation))
        {
            throw new NotFoundException(ErrorCodes.PaidOperationNotFound, "There is no paid operation by that name.");
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stop = await db.Set<PaidOperationStop>().FindAsync([operation], ct);
        if (stopped && stop is null)
        {
            db.Add(new PaidOperationStop { Operation = operation, StoppedAt = clock.GetUtcNow(), StoppedById = staffId });
        }
        else if (!stopped && stop is not null)
        {
            db.Remove(stop);
        }
        await db.SaveChangesAsync(ct);
    }

    private int Limit(string operation) => options.CurrentValue.DailyLimits.GetValueOrDefault(operation);

    private DateOnly Today() => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
}
