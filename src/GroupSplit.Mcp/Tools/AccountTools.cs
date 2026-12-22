using System.ComponentModel;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class AccountTools
{
    [McpServerTool(Name = "current_user", ReadOnly = true),
     Description("Show the signed-in account.")]
    public static Task<UserInfo> CurrentUser(UsersClient client, CancellationToken ct = default) =>
        client.GetCurrentUserAsync(ct);

    [McpServerTool(Name = "user_position", ReadOnly = true),
     Description("Show your position across groups.")]
    public static Task<UserPositionResponse> UserPosition(UsersClient client, CancellationToken ct = default) =>
        client.GetCurrentUserPositionAsync(ct);

    [McpServerTool(Name = "user_activity", ReadOnly = true), Description("List your recent activity across groups, newest first, 100 per page, optionally within a date range, one group, or one kind (Expense or Transfer).")]
    public static Task<PagedResponseOfUserActivityResponse> UserActivity(UsersClient client, int page = 1, DateTimeOffset? from = null, DateTimeOffset? to = null, Guid? groupId = null, ActivityKind? kind = null, CancellationToken ct = default) =>
        client.GetCurrentUserActivityAsync(Math.Max(1, page), 100, from, to, groupId, (int?)kind, ct);

    [McpServerTool(Name = "list_notifications", ReadOnly = true, Destructive = false, Idempotent = true), Description("List what the user was notified about, newest first, 50 per page: expenses added or changed in their groups by someone else, settlements, payment requests to them, guests joining, a linked bank that needs attention, and repeating expenses found in or missing from their bank. Every one is kept, whether or not a phone or browser showed it. Each has its text, its group, when it happened and readAt (null while unread); unreadCount is how many are unread in all. To answer \"what's new\" pass unreadOnly, summarize, and offer mark_notifications_read. Notifications are kept for 90 days.")]
    public static Task<NotificationListResponse> ListNotifications(UsersClient client, bool unreadOnly = false, int page = 1, CancellationToken ct = default) =>
        client.GetNotificationsAsync(Math.Max(1, page), 50, unreadOnly, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "mark_notifications_read", ReadOnly = false, Destructive = false, Idempotent = true), Description("Mark notifications read once the user has seen them: up to 200 ids from list_notifications, or every unread one when ids is empty.")]
    public static Task MarkNotificationsRead(UsersClient client, Guid[]? ids = null, CancellationToken ct = default) =>
        client.MarkNotificationsReadAsync(new MarkNotificationsReadRequest(ids), ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "set_user_language", ReadOnly = false, Destructive = false, Idempotent = true), Description("Set the signed-in user's language preference.")]
    public static Task SetUserLanguage(UsersClient client, LanguagePreferenceRequest preference, CancellationToken ct = default) => client.SetCurrentUserLanguageAsync(preference, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "dismiss_onboarding", ReadOnly = false, Destructive = false, Idempotent = true), Description("Dismiss one onboarding step for the signed-in user.")]
    public static Task DismissOnboarding(UsersClient client, string part, CancellationToken ct = default) => client.DismissOnboardingAsync(part, ct);
}
