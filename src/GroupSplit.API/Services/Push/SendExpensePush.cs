using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Jobs;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.Push;

// Only identifiers and expiry cross the durable boundary; tokens are read at delivery time.
public sealed record SendExpensePush(Guid DeviceId, Guid UserId, Guid GroupId,
    Guid DeliveryId, DateTimeOffset ExpiresAt) : IJob
{
    public const string Name = "push.send-expense";
}

public sealed class SendExpensePushHandler(SendPushNotificationHandler delivery) : IJobHandler<SendExpensePush>
{
    public ValueTask HandleAsync(SendExpensePush job, CancellationToken ct) => delivery.HandleAsync(
        new SendPushNotification(job.DeviceId, job.UserId, job.GroupId, job.DeliveryId, job.ExpiresAt,
            PushNotificationKind.ExpenseCreated), ct);
}

public sealed record SendPushNotification(Guid DeviceId, Guid UserId, Guid GroupId, Guid DeliveryId,
    DateTimeOffset ExpiresAt, PushNotificationKind Kind, Guid? SubjectId = null) : IJob
{
    public const string Name = "push.send-notification";
}

public sealed class SendPushNotificationHandler(AppDbContext db, IPushSender sender, TimeProvider clock,
    GroupSplit.Keycloak.IKeycloakAdminClient? keycloak = null)
    : IJobHandler<SendPushNotification>
{
    public async ValueTask HandleAsync(SendPushNotification job, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (job.ExpiresAt <= now || !Enum.IsDefined(job.Kind))
        {
            return;
        }

        var device = await db.Set<PushDevice>().Where(PushNotificationQueue.Enabled(job.Kind))
            .SingleOrDefaultAsync(d => d.Id == job.DeviceId && d.UserId == job.UserId
                && d.UpdatedAt > now.AddDays(-30), ct);
        if (device is null)
        {
            return;
        }

        string? groupName = null;
        string? requestToken = null;
        if (job.Kind == PushNotificationKind.BankSyncIssue)
        {
            var relevant = await db.Set<BankConnection>().AnyAsync(b => b.Id == job.SubjectId
                && b.UserId == job.UserId && b.User.Kind == UserKind.Account
                && (b.Status != BankConnectionStatus.Active || b.SignInExpiring || b.AccountsNotShared
                    || b.Accounts.Any(a => a.AccessRevoked)), ct);
            if (!relevant)
            {
                return;
            }
        }
        else if (PushNotificationKinds.Category(job.Kind) == PushNotificationCategory.StaffSupport)
        {
            var eligible = await db.Set<StaffMember>().AnyAsync(m => m.UserId == job.UserId && m.Active, ct)
                && await db.Set<SupportTicket>().AnyAsync(t => t.Id == job.SubjectId, ct);
            if (!eligible)
            {
                return;
            }

            var subject = await db.Set<User>().Where(u => u.Id == job.UserId && u.Kind == UserKind.Account)
                .Select(u => u.Identity.IdentityId).SingleOrDefaultAsync(ct);
            // A cached staff roster is not an authorization source: recheck the actual
            // Keycloak role at delivery so revocation stops notifications immediately.
            if (subject is null || keycloak is null || !await keycloak.HasRealmRoleAsync(subject, StaffAccess.Role, ct))
            {
                return;
            }
        }
        else
        {
            groupName = await db.Set<Group>()
                .Where(g => g.Id == job.GroupId && g.Users.Any(u => u.Id == job.UserId && u.Kind == UserKind.Account))
                .Select(g => g.Name).SingleOrDefaultAsync(ct);
            if (groupName is null)
            {
                return;
            }

            if (job.Kind == PushNotificationKind.RecurringPriceChanged)
            {
                var changed = await db.Set<RecurringExpense>()
                    .Where(r => r.Id == job.SubjectId && r.GroupId == job.GroupId && r.PreviousAmount != null)
                    .Select(r => new { r.Template, r.PreviousAmount })
                    .SingleOrDefaultAsync(ct);
                if (changed is null)
                {
                    return;
                }

                var template = System.Text.Json.JsonSerializer.Deserialize<RecurringExpenseRequest>(changed.Template,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                groupName = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0} went from {1:0.00} to {2:0.00}.", template.Name, changed.PreviousAmount, template.Amount);
            }

            if (job.Kind == PushNotificationKind.RecurringFoundInBank)
            {
                var found = await db.Set<RecurringExpense>()
                    .Where(r => r.Id == job.SubjectId && r.GroupId == job.GroupId && r.FromBank && r.StoppedAt == null)
                    .Select(r => r.Template)
                    .SingleOrDefaultAsync(ct);
                if (found is null)
                {
                    return;
                }

                var template = System.Text.Json.JsonSerializer.Deserialize<RecurringExpenseRequest>(found,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                groupName = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0} comes every {1}, so it is now filed from your bank on its own in {2}.", template.Name,
                    template.Frequency == RepeatFrequency.Yearly ? "year" : "month", groupName);
            }

            if (job.Kind == PushNotificationKind.PaymentRequest)
            {
                requestToken = await db.Set<SettlementRequest>()
                    .Where(r => r.Id == job.SubjectId && r.RecipientUserId == job.UserId
                        && r.CancelledAt == null && r.ResolvedAt == null && r.StaleAt == null
                        && r.Groups.Any(g => g.GroupId == job.GroupId))
                    .Select(r => r.Token).SingleOrDefaultAsync(ct);
                if (requestToken is null)
                {
                    return;
                }
            }
        }
        if (!await sender.SendAsync(device.Token, job.GroupId, groupName ?? "", job.DeliveryId, ct,
            job.Kind, requestToken))
        {
            db.Remove(device);
            await db.SaveChangesAsync(ct);
        }
    }
}
