namespace GroupSplit.Shared;

// Values are persisted in jobs: append kinds without renumbering existing ones.
public enum PushNotificationKind
{
    ExpenseCreated,
    ExpenseChanged,
    Settlement,
    PaymentRequest,
    InvitationAccepted,
    BankSyncIssue,
    StaffTicketCreated,
    StaffCustomerReplied,
    RecurringChargeNotSeen,
    RecurringPriceChanged,
    RecurringFoundInBank
}

public enum PushNotificationCategory
{
    Expenses,
    Settlements,
    GuestsJoining,
    BankSyncIssues,
    StaffSupport
}

/// <param name="GroupedTemplate">The sentence for several at once -- {0} the group, {1} how
/// many -- for the kinds a device shows as one notification per group (#567). Null for the
/// ones that ask the person to do something, which each stand on their own.</param>
public sealed record PushNotificationDefinition(
    PushNotificationKind Kind, PushNotificationCategory Category, string BodyTemplate, string? GroupedTemplate = null);

public static class PushNotificationKinds
{
    // The server and native clients share this catalog. More events within an existing
    // category need no additional preference column or UI switch.
    public static IReadOnlyList<PushNotificationDefinition> Definitions { get; } = Array.AsReadOnly<PushNotificationDefinition>(
    [
        new(PushNotificationKind.ExpenseCreated, PushNotificationCategory.Expenses, "An expense was added to {0}.",
            "{1} expenses were added to {0}."),
        new(PushNotificationKind.ExpenseChanged, PushNotificationCategory.Expenses, "An expense was changed in {0}.",
            "{1} expenses were changed in {0}."),
        new(PushNotificationKind.Settlement, PushNotificationCategory.Settlements, "A settlement was recorded in {0}.",
            "{1} settlements were recorded in {0}."),
        new(PushNotificationKind.PaymentRequest, PushNotificationCategory.Settlements, "You have a payment request in {0}."),
        new(PushNotificationKind.InvitationAccepted, PushNotificationCategory.GuestsJoining, "A guest joined {0}.",
            "{1} guests joined {0}."),
        new(PushNotificationKind.BankSyncIssue, PushNotificationCategory.BankSyncIssues, "A linked bank needs your attention."),
        new(PushNotificationKind.StaffTicketCreated, PushNotificationCategory.StaffSupport, "A new support ticket is ready to review."),
        new(PushNotificationKind.StaffCustomerReplied, PushNotificationCategory.StaffSupport, "A customer replied to a support ticket."),
        new(PushNotificationKind.RecurringChargeNotSeen, PushNotificationCategory.Expenses, "A repeating expense in {0} has no matching charge in your bank."),
        // The whole sentence ("Peacock went from 12.34 to 14.58.") is composed at delivery,
        // from the repeating expense, and handed in where the group's name usually goes.
        new(PushNotificationKind.RecurringPriceChanged, PushNotificationCategory.Expenses, "{0}"),
        // Likewise ("Netflix comes every month, so ..."), from the repeating expense found.
        new(PushNotificationKind.RecurringFoundInBank, PushNotificationCategory.Expenses, "{0}")
    ]);

    public static IReadOnlyList<PushNotificationKind> Settings { get; } = Array.AsReadOnly(
        Definitions.DistinctBy(d => d.Category).Select(d => d.Kind).ToArray());

    private static PushNotificationDefinition Definition(PushNotificationKind kind) =>
        Definitions.FirstOrDefault(d => d.Kind == kind) ?? throw new ArgumentOutOfRangeException(nameof(kind));

    public static PushNotificationCategory Category(PushNotificationKind kind) => Definition(kind).Category;
    /// <summary>
    /// Whether a device shows this kind as one notification per group, replaced as more
    /// arrive and sent after a short wait so a burst becomes one (#567).
    /// </summary>
    public static bool Grouped(PushNotificationKind kind) => Definition(kind).GroupedTemplate is not null;

    /// <param name="count">How many the notification stands for; more than one only for a <see cref="Grouped"/> kind.</param>
    public static string Body(PushNotificationKind kind, string groupName, int count = 1) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture,
            count > 1 && Definition(kind).GroupedTemplate is { } grouped ? grouped : Definition(kind).BodyTemplate,
            groupName, count);

    /// <summary>
    /// The tag a device replaces by: one per group for a <see cref="Grouped"/> kind, so the
    /// newest takes the place of the one before; null for the rest, which each show.
    /// </summary>
    public static string? Tag(PushNotificationKind kind, Guid groupId) =>
        Grouped(kind) && groupId != Guid.Empty ? $"{kind}:{groupId}" : null;

    public static string Channel(PushNotificationKind kind) => Category(kind) switch
    {
        PushNotificationCategory.Expenses => "group_expenses",
        PushNotificationCategory.Settlements => "settlements",
        PushNotificationCategory.GuestsJoining => "invitations",
        PushNotificationCategory.BankSyncIssues => "bank_sync",
        PushNotificationCategory.StaffSupport => "staff_support",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Label(PushNotificationKind kind) => Category(kind) switch
    {
        PushNotificationCategory.Expenses => "Expenses",
        PushNotificationCategory.Settlements => "Settlements",
        PushNotificationCategory.GuestsJoining => "Guests joining",
        PushNotificationCategory.BankSyncIssues => "Bank sync issues",
        PushNotificationCategory.StaffSupport => "Support tickets",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Preference(PushNotificationKind kind) => Category(kind) switch
    {
        PushNotificationCategory.Expenses => "push.expenses",
        PushNotificationCategory.Settlements => "push.settlements",
        PushNotificationCategory.GuestsJoining => "push.invitations",
        PushNotificationCategory.BankSyncIssues => "push.bank_sync",
        PushNotificationCategory.StaffSupport => "push.staff_support",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <param name="expenseId">The expense an expense notification is about: the route then
    /// opens it, not only its group.</param>
    public static string? Route(PushNotificationKind kind, Guid groupId, string? requestToken = null, Guid? expenseId = null)
    {
        if (!Enum.IsDefined(kind))
        {
            return null;
        }

        if (kind == PushNotificationKind.BankSyncIssue)
        {
            return "/account";
        }

        if (kind is PushNotificationKind.StaffTicketCreated or PushNotificationKind.StaffCustomerReplied)
        {
            return "/staff/tickets?status=";
        }

        if (kind == PushNotificationKind.PaymentRequest)
        {
            return requestToken is { Length: > 0 and <= 128 }
                && requestToken.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                ? "/settlement-requests/" + requestToken : null;
        }

        if (groupId == Guid.Empty)
        {
            return null;
        }

        if (kind is PushNotificationKind.ExpenseCreated or PushNotificationKind.ExpenseChanged
            && expenseId is { } expense && expense != Guid.Empty)
        {
            return $"/groups/{groupId}/activity?expense={expense}";
        }

        // Where it can be changed or stopped.
        return kind == PushNotificationKind.RecurringFoundInBank ? $"/groups/{groupId}/repeating" : $"/groups/{groupId}";
    }
}
