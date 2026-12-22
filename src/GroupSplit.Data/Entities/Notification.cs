using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>
/// One entry in an account's notification list: an event the account would be sent a push
/// about, kept whether or not any device received one (#567). Written in the same save as
/// the change it reports, so a write that fails leaves no entry behind.
/// </summary>
/// <remarks>
/// The recipients are fixed when it is written. Somebody who joins a group later does not
/// see what happened before they joined; somebody who leaves keeps what they were told.
/// </remarks>
public sealed class Notification : Entity
{
    public const int TextLength = 500;

    public Guid UserId { get; set; }
    public PushNotificationKind Kind { get; set; }
    public Guid? GroupId { get; set; }
    public Guid? SubjectId { get; set; }

    /// <summary>The sentence the push carried, as it read when it was sent.</summary>
    public string Text { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}
