namespace GroupSplit.Shared;

/// <summary>
/// One entry in the caller's notification list: something they were sent a push about, or
/// would have been with push turned on (#567).
/// </summary>
/// <param name="GroupName">The group's name now, or null for a notification about no group.</param>
/// <param name="SubjectId">The expense, settlement request, guest, bank connection, repeating
/// expense or support ticket it is about, when there is one.</param>
/// <param name="SubjectName">The expense's name, for an expense still in the group, so
/// several in a row can be told apart.</param>
/// <param name="Text">The sentence the push carried, in English.</param>
/// <param name="Route">Where it opens in the app, or null when there is nowhere to go.</param>
/// <param name="ReadAt">When it was marked read; null while it is unread.</param>
public sealed record NotificationResponse(
    Guid Id,
    PushNotificationKind Kind,
    Guid? GroupId,
    string? GroupName,
    Guid? SubjectId,
    string? SubjectName,
    string Text,
    string? Route,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt);

/// <summary>A page of the caller's notifications, newest first, and how many are unread in all.</summary>
public sealed record NotificationListResponse(
    IReadOnlyList<NotificationResponse> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int UnreadCount);

/// <summary>The notifications to mark read; none, or an empty list, marks every unread one.</summary>
public sealed record MarkNotificationsReadRequest(IReadOnlyList<Guid>? Ids = null)
{
    /// <summary>The most ids one request may name.</summary>
    public const int MaxIds = 200;
}
