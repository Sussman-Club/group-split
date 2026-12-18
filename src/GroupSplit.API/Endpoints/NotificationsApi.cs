using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Endpoints;

/// <summary>
/// The caller's notification list (#567): what they were sent a push about, or would have
/// been, whether or not a device showed it. Tagged with the user endpoints, so the app and
/// the MCP server reach it through the users client they already have.
/// </summary>
public static class NotificationsApi
{
    public static void MapNotificationsApi(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/users/me/notifications").RequireAuthorization()
            .WithTags("Users").ProducesStandardProblems();

        group.MapGet("", async Task<IResult> ([AsParameters] PageRequest page, bool? unreadOnly,
            ICurrentUser current, AppDbContext db, CancellationToken ct) =>
        {
            var userId = current.User.Id;
            var visible = await Visible(db, userId, ct);
            var unread = await visible.CountAsync(n => n.ReadAt == null, ct);
            var listed = unreadOnly == true ? visible.Where(n => n.ReadAt == null) : visible;

            var rows = await listed
                .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
                .Select(n => new
                {
                    n.Id,
                    n.Kind,
                    n.GroupId,
                    GroupName = db.Set<Group>().Where(g => g.Id == n.GroupId).Select(g => g.Name).FirstOrDefault(),
                    n.SubjectId,
                    n.Text,
                    n.CreatedAt,
                    n.ReadAt
                })
                .ToPageAsync(page, ct);

            // Where each one opens: the expense while it is still in the group, and a payment
            // request by its token, which only its recipient is given.
            var subjects = rows.Items.Where(n => n.SubjectId != null).Select(n => n.SubjectId!.Value).ToList();
            var expenses = await db.Set<Expense>().Where(e => subjects.Contains(e.Id))
                .Select(e => new { e.Id, e.GroupId, e.Name }).ToDictionaryAsync(e => e.Id, ct);
            var tokens = await db.Set<SettlementRequest>()
                .Where(r => subjects.Contains(r.Id) && r.RecipientUserId == userId)
                .Select(r => new { r.Id, r.Token }).ToDictionaryAsync(r => r.Id, r => r.Token, ct);

            // An expense that has since moved to another group, or been deleted, is not opened or named.
            string? ExpenseName(PushNotificationKind kind, Guid? groupId, Guid? subjectId) =>
                kind is PushNotificationKind.ExpenseCreated or PushNotificationKind.ExpenseChanged
                && subjectId is { } id && expenses.TryGetValue(id, out var expense) && expense.GroupId == groupId
                    ? expense.Name
                    : null;

            string? Route(PushNotificationKind kind, Guid? groupId, Guid? subjectId)
            {
                var subject = subjectId ?? Guid.Empty;
                return PushNotificationKinds.Route(kind, groupId ?? Guid.Empty, tokens.GetValueOrDefault(subject),
                    ExpenseName(kind, groupId, subjectId) is not null ? subject : null);
            }

            var items = rows.Items.Select(n => new NotificationResponse(n.Id, n.Kind, n.GroupId, n.GroupName,
                n.SubjectId, ExpenseName(n.Kind, n.GroupId, n.SubjectId), n.Text, Route(n.Kind, n.GroupId, n.SubjectId),
                n.CreatedAt, n.ReadAt)).ToList();
            return Results.Ok(new NotificationListResponse(items, rows.Page, rows.PageSize, rows.TotalCount, unread));
        }).WithName("GetNotifications").Produces<NotificationListResponse>();

        group.MapPost("/read", async Task<IResult> (MarkNotificationsReadRequest request, ICurrentUser current,
            AppDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            if (request.Ids is { Count: > MarkNotificationsReadRequest.MaxIds })
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(request.Ids)] = [$"Mark at most {MarkNotificationsReadRequest.MaxIds} at a time, or none to mark them all."]
                });
            }

            var unread = db.Set<Notification>().Where(n => n.UserId == current.User.Id && n.ReadAt == null);
            if (request.Ids is { Count: > 0 } ids)
            {
                unread = unread.Where(n => ids.Contains(n.Id));
            }

            var now = clock.GetUtcNow();
            foreach (var notification in await unread.ToListAsync(ct))
            {
                notification.ReadAt = now;
            }

            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).WithName("MarkNotificationsRead");
    }

    /// <summary>
    /// The caller's notifications. The support-ticket ones only while they are on the staff:
    /// somebody taken off it stops seeing what they were told as staff.
    /// </summary>
    private static async Task<IQueryable<Notification>> Visible(AppDbContext db, Guid userId, CancellationToken ct)
    {
        var mine = db.Set<Notification>().Where(n => n.UserId == userId);
        return await db.Set<StaffMember>().AnyAsync(m => m.UserId == userId && m.Active, ct)
            ? mine
            : mine.Where(n => n.Kind != PushNotificationKind.StaffTicketCreated
                              && n.Kind != PushNotificationKind.StaffCustomerReplied);
    }
}
