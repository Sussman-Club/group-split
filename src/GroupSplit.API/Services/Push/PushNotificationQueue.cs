using System.Linq.Expressions;
using GroupSplit.API.Services.BackgroundJobs;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.Push;

public sealed class PushNotificationQueue(AppDbContext db, IBackgroundJobQueue jobs, TimeProvider clock)
{
    /// <summary>
    /// How long a grouped kind waits before it is sent, so a burst -- a bank sync filing a
    /// week of expenses, the day's repeating ones -- reaches a device as one push (#567).
    /// </summary>
    public static readonly TimeSpan GroupingDelay = TimeSpan.FromMinutes(2);

    internal static Expression<Func<PushDevice, bool>> Enabled(PushNotificationKind kind) => PushNotificationKinds.Category(kind) switch
    {
        PushNotificationCategory.Expenses => d => d.ExpensesEnabled,
        PushNotificationCategory.Settlements => d => d.SettlementsEnabled,
        PushNotificationCategory.GuestsJoining => d => d.InvitationsEnabled,
        PushNotificationCategory.BankSyncIssues => d => d.BankSyncIssuesEnabled,
        PushNotificationCategory.StaffSupport => d => d.StaffSupportEnabled,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public async Task ForGroup(PushNotificationKind kind, Guid groupId, Guid actorId, CancellationToken ct,
        Guid? subjectId = null, Guid[]? recipients = null)
    {
        var users = db.Set<User>().Where(u => u.Kind == UserKind.Account && u.Id != actorId
            && u.Groups.Any(g => g.Id == groupId));
        if (recipients is not null)
        {
            users = users.Where(u => recipients.Contains(u.Id));
        }

        await Enqueue(kind, groupId, subjectId, users.Select(u => u.Id), ct);
    }

    public Task ForBankIssue(Guid ownerId, Guid connectionId, CancellationToken ct) =>
        Enqueue(PushNotificationKind.BankSyncIssue, Guid.Empty, connectionId,
            db.Set<User>().Where(u => u.Id == ownerId && u.Kind == UserKind.Account).Select(u => u.Id), ct);

    public Task ForStaff(PushNotificationKind kind, Guid ticketId, Guid actorId, CancellationToken ct)
    {
        if (PushNotificationKinds.Category(kind) != PushNotificationCategory.StaffSupport)
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var users = from member in db.Set<StaffMember>()
                    join user in db.Set<User>() on member.UserId equals user.Id
                    where member.Active && user.Kind == UserKind.Account && user.Id != actorId
                    select user.Id;
        return Enqueue(kind, Guid.Empty, ticketId, users, ct);
    }

    private async Task Enqueue(PushNotificationKind kind, Guid groupId, Guid? subjectId,
        IQueryable<Guid> users, CancellationToken ct)
    {
        var recipients = await users.ToListAsync(ct);
        if (recipients.Count == 0)
        {
            return;
        }

        var now = clock.GetUtcNow();

        // The list keeps every event, whether or not a device would show it (#567). It is
        // staged with the push jobs, so it is saved with the change it reports or not at all.
        var text = await Text(kind, groupId, subjectId, ct);
        foreach (var user in recipients)
        {
            db.Add(new Notification
            {
                UserId = user,
                Kind = kind,
                GroupId = groupId == Guid.Empty ? null : groupId,
                SubjectId = subjectId,
                Text = text,
                CreatedAt = now
            });
        }

        var devices = await db.Set<PushDevice>().Where(Enabled(kind))
            .Where(d => d.UpdatedAt > now.AddDays(-30) && recipients.Contains(d.UserId))
            .Select(d => new { d.Id, d.UserId }).ToListAsync(ct);
        var grouped = PushNotificationKinds.Grouped(kind);
        foreach (var device in devices)
        {
            var job = jobs.Enqueue(new SendPushNotification(device.Id, device.UserId, groupId, Guid.NewGuid(),
                now.AddHours(1), kind, subjectId, grouped ? now : null));
            if (grouped)
            {
                job.AvailableAt = job.CreatedAt + GroupingDelay;
            }
        }
    }

    /// <summary>
    /// The sentence the push carries, composed now from what the change left in this
    /// context: Find reads a repeating expense that is not saved yet.
    /// </summary>
    private async Task<string> Text(PushNotificationKind kind, Guid groupId, Guid? subjectId, CancellationToken ct)
    {
        var groupName = groupId == Guid.Empty ? "" : (await db.Set<Group>().FindAsync([groupId], ct))?.Name ?? "";
        if (subjectId is { } id && kind is PushNotificationKind.RecurringPriceChanged or PushNotificationKind.RecurringFoundInBank
            && await db.Set<RecurringExpense>().FindAsync([id], ct) is { } recurring)
        {
            groupName = PushNotificationText.Recurring(kind, recurring.Template, recurring.PreviousAmount, groupName) ?? groupName;
        }

        var text = PushNotificationKinds.Body(kind, groupName);
        return text.Length <= Notification.TextLength ? text : text[..Notification.TextLength];
    }
}
