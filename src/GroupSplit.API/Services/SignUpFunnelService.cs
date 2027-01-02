using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services;

/// <summary>
/// The numbers a trial is judged by, for the accounts that signed up in a date range (#590):
/// who got a second person in, who linked a bank or sent a receipt, and whether each week's
/// sign-ups were still recording a month, two and three months in.
/// </summary>
/// <remarks>
/// Counts only, from data the service already keeps. Staff accounts are left out. The
/// creator of a group is whoever joined it first; a personal group's id is its owner's, so
/// it never counts as created or shared. Paid-plan figures wait for the plan itself (#454,
/// #588), and the sign-in method lives in Keycloak, so neither is reported.
/// <para>
/// The trial is small, so each step loads the rows it needs and counts them in memory.
/// </para>
/// </remarks>
public sealed class SignUpFunnelService(AppDbContext db, TimeProvider clock)
{
    private static readonly (int First, int Last)[] Windows = [(23, 30), (53, 60), (83, 90)];

    public async Task<SignUpFunnelResponse> Get(DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from)
        {
            throw new ValidationException(ErrorCodes.BadRequest, "The range ends before it starts.");
        }

        var start = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var staff = db.Set<StaffMember>().Select(member => member.UserId);
        var cohort = await db.Set<User>()
            .Where(user => user.Kind != UserKind.StandIn && user.CreatedAt >= start && user.CreatedAt < end
                && !staff.Contains(user.Id))
            .Select(user => new SignUp(user.Id, user.CreatedAt))
            .ToListAsync(ct);
        var ids = cohort.Select(user => user.Id).ToList();
        var inCohort = ids.ToHashSet();

        var joinedGroups = await db.Set<GroupMembershipEvent>()
            .Where(change => change.Kind == MembershipEventKind.Joined && ids.Contains(change.UserId)
                && change.GroupId != change.UserId)
            .Select(change => change.GroupId)
            .Distinct()
            .ToListAsync(ct);
        var joins = await db.Set<GroupMembershipEvent>()
            .Where(change => change.Kind == MembershipEventKind.Joined && joinedGroups.Contains(change.GroupId))
            .Select(change => new { change.GroupId, change.UserId, change.At })
            .ToListAsync(ct);
        var creators = joins.GroupBy(join => join.GroupId)
            .Select(group => group.MinBy(join => join.At)!)
            .Where(first => inCohort.Contains(first.UserId))
            .ToDictionary(first => first.GroupId, first => first.UserId);
        var peopleJoined = joins
            .Where(join => creators.TryGetValue(join.GroupId, out var creator) && join.UserId != creator)
            .Select(join => (join.GroupId, join.UserId))
            .Distinct()
            .Count();

        var guestLinks = await db.Set<GroupGuest>().IgnoreQueryFilters()
            .Where(guest => guest.LinkIssuedByUserId != null && ids.Contains(guest.LinkIssuedByUserId.Value))
            .Select(guest => guest.LinkIssuedByUserId!.Value)
            .ToListAsync(ct);
        var joinLinks = await db.Set<GroupJoinLink>()
            .Where(link => link.CreatedByUserId != null && ids.Contains(link.CreatedByUserId.Value))
            .Select(link => link.CreatedByUserId!.Value)
            .ToListAsync(ct);

        var memberships = await db.Set<GroupMembership>()
            .Where(membership => ids.Contains(membership.UserId) && membership.GroupId != membership.UserId)
            .Select(membership => new { membership.GroupId, membership.UserId })
            .ToListAsync(ct);
        var groupIds = memberships.Select(membership => membership.GroupId).Distinct().ToList();
        var accounts = db.Set<User>().Where(user => user.Kind == UserKind.Account).Select(user => user.Id);
        var signedInMembers = await db.Set<GroupMembership>()
            .Where(membership => groupIds.Contains(membership.GroupId) && accounts.Contains(membership.UserId))
            .Select(membership => membership.GroupId)
            .ToListAsync(ct);
        var shared = signedInMembers.CountBy(groupId => groupId)
            .Where(group => group.Value >= 2)
            .Select(group => group.Key)
            .ToHashSet();

        var connectedBank = await db.Set<BankConnection>()
            .Where(connection => ids.Contains(connection.UserId))
            .Select(connection => connection.UserId)
            .Distinct()
            .CountAsync(ct);
        var uploadedReceipt = await db.Set<ReceiptAttachment>()
            .Where(attachment => ids.Contains(attachment.UploadedByUserId))
            .Select(attachment => attachment.UploadedByUserId)
            .Distinct()
            .CountAsync(ct);

        var earliest = start.AddDays(Windows[0].First);
        var latest = end.AddDays(Windows[^1].Last + 1);
        var entered = await db.Set<Transaction>()
            // A contribution's rows are written by the server, whoever set it up.
            .Where(transaction => ids.Contains(transaction.EnteredById) && transaction.Source != TransactionSource.Agreement
                && transaction.EnteredAt >= earliest && transaction.EnteredAt < latest)
            .Select(transaction => new { transaction.EnteredById, transaction.EnteredAt })
            .ToListAsync(ct);
        var enteredBy = entered.ToLookup(transaction => transaction.EnteredById, transaction => transaction.EnteredAt);
        var now = clock.GetUtcNow();

        RetentionWindow Retention(IEnumerable<SignUp> week, (int First, int Last) days)
        {
            var eligible = week.Where(user => user.At.AddDays(days.Last + 1) <= now).ToList();
            var active = eligible.Count(user => enteredBy[user.Id].Any(at =>
                at >= user.At.AddDays(days.First) && at < user.At.AddDays(days.Last + 1)));
            return new RetentionWindow(eligible.Count, active);
        }

        var weeks = cohort.GroupBy(user => WeekOf(user.At))
            .OrderBy(week => week.Key)
            .Select(week => new SignUpWeek(week.Key, week.Count(),
                Retention(week, Windows[0]), Retention(week, Windows[1]), Retention(week, Windows[2])))
            .ToList();

        return new SignUpFunnelResponse(
            from,
            to,
            cohort.Count,
            creators.Values.Distinct().Count(),
            guestLinks.Concat(joinLinks).Distinct().Count(),
            guestLinks.Count + joinLinks.Count,
            peopleJoined,
            memberships.Where(membership => shared.Contains(membership.GroupId))
                .Select(membership => membership.UserId).Distinct().Count(),
            connectedBank,
            uploadedReceipt,
            weeks);
    }

    private static DateOnly WeekOf(DateTimeOffset at)
    {
        var day = DateOnly.FromDateTime(at.UtcDateTime);
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }

    private sealed record SignUp(Guid Id, DateTimeOffset At);
}
