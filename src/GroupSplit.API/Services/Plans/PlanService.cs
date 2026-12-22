using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.Plans;

public sealed class PlanOptions
{
    public const string SectionName = "Plans";

    /// <summary>
    /// Gives every new account a complimentary Connected plan. On in development and in
    /// tests, so linking a bank or reading a receipt there needs no staff step first.
    /// </summary>
    public bool NewAccountsConnected { get; set; }
}

/// <summary>
/// The Free and Connected plans (#454). Bank sync and receipt reading are what cost the most
/// to run, so they need Connected; everything else is free.
/// </summary>
/// <remarks>
/// The plan belongs to the account that links the bank or reads the receipt, never to a
/// group: members invited into a group get nothing charged and need nothing to take part.
/// </remarks>
public sealed class PlanService(AppDbContext db, ICurrentUser current, TimeProvider clock)
{
    public static PlanInfo Describe(AccountPlan plan, DateTimeOffset now) =>
        plan.IsConnected(now) ? new PlanInfo(PlanKind.Connected, Complimentary: true, plan.EndsAt) : new PlanInfo(PlanKind.Free);

    /// <summary>Refuses the caller unless they are on Connected.</summary>
    /// <param name="feature">What is being refused, as the end of "... needs the Connected plan".</param>
    public void RequireConnected(string feature)
    {
        if (!current.User.Plan.IsConnected(clock.GetUtcNow()))
        {
            throw new ForbiddenException(ErrorCodes.ConnectedPlanRequired, $"{feature} needs the Connected plan.");
        }
    }

    /// <summary>Gives an account a complimentary Connected plan, replacing any it had.</summary>
    public async Task<PlanInfo> Grant(Guid userId, GrantPlanRequest request, Guid staffId, CancellationToken ct)
    {
        var reason = request.Reason?.Trim() ?? "";
        if (reason.Length is 0 or > 200)
        {
            throw new ValidationException(ErrorCodes.BadRequest, "Give a reason of up to two hundred characters.");
        }

        var now = clock.GetUtcNow();
        if (request.Until is { } until && until <= now)
        {
            throw new ValidationException(ErrorCodes.BadRequest, "Choose an end date in the future, or none.");
        }

        var user = await Account(userId, ct);
        var before = Describe(user.Plan, now);
        user.Plan = new AccountPlan { Kind = PlanKind.Connected, EndsAt = request.Until?.ToUniversalTime(), Reason = reason };
        var after = Describe(user.Plan, now);
        StaffActivityService.Record(db, staffId, "Users", userId, "Plan granted", now,
            new ActivityChange("Plan", Label(before), Label(after)), new ActivityChange("Reason", null, reason));
        await db.SaveChangesAsync(ct);
        return after;
    }

    /// <summary>Puts an account back on Free. Its linked banks stay, and can still be removed.</summary>
    public async Task<PlanInfo> Revoke(Guid userId, Guid staffId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var user = await Account(userId, ct);
        var before = Describe(user.Plan, now);
        user.Plan = new AccountPlan();
        StaffActivityService.Record(db, staffId, "Users", userId, "Plan revoked", now,
            new ActivityChange("Plan", Label(before), Label(new PlanInfo(PlanKind.Free))));
        await db.SaveChangesAsync(ct);
        return new PlanInfo(PlanKind.Free);
    }

    private async Task<User> Account(Guid userId, CancellationToken ct) =>
        await db.Set<User>().SingleOrDefaultAsync(u => u.Id == userId && u.Kind == UserKind.Account, ct)
        ?? throw new NotFoundException(ErrorCodes.UserNotFound, "Account not found.");

    private static string Label(PlanInfo plan) => plan.EndsAt is { } ends
        ? $"{plan.Kind} until {ends:yyyy-MM-dd}"
        : plan.Kind.ToString();
}
