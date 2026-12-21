using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Jobs;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.Push;

/// <summary>Removes notifications after 90 days, read or not (#567).</summary>
public sealed class NotificationRetention(AppDbContext db, TimeProvider clock)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private const int BatchSize = 1000;

    public async Task<int> PruneAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - Retention;
        var deleted = 0;
        while (true)
        {
            var ids = await db.Set<Notification>().Where(n => n.CreatedAt < cutoff)
                .OrderBy(n => n.CreatedAt).ThenBy(n => n.Id).Select(n => n.Id).Take(BatchSize).ToListAsync(ct);
            if (ids.Count == 0)
            {
                break;
            }

            if (db.Database.IsRelational())
            {
                deleted += await db.Set<Notification>().Where(n => ids.Contains(n.Id)).ExecuteDeleteAsync(ct);
            }
            else
            {
                var rows = await db.Set<Notification>().Where(n => ids.Contains(n.Id)).ToListAsync(ct);
                db.RemoveRange(rows);
                await db.SaveChangesAsync(ct);
                deleted += rows.Count;
            }

            if (ids.Count < BatchSize)
            {
                break;
            }
        }

        return deleted;
    }
}

public sealed record SweepNotifications : IJob;

internal sealed class SweepNotificationsHandler(NotificationRetention retention, ILogger<SweepNotificationsHandler> logger)
    : IJobHandler<SweepNotifications>
{
    internal static readonly JobSchedule.CronSchedule Schedule = JobSchedule.Cron("37 3 * * *", TimeZoneInfo.Utc);

    public async ValueTask HandleAsync(SweepNotifications job, CancellationToken cancellationToken)
    {
        var removed = await retention.PruneAsync(cancellationToken);
        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} notifications older than {Days} days.", removed, Retention.Days);
        }
    }

    private static TimeSpan Retention => NotificationRetention.Retention;
}
