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

public sealed record PushNotificationDefinition(
    PushNotificationKind Kind, PushNotificationCategory Category, string BodyTemplate);

public static class PushNotificationKinds
{
    // The server and native clients share this catalog. More events within an existing
    // category need no additional preference column or UI switch.
    public static IReadOnlyList<PushNotificationDefinition> Definitions { get; } = Array.AsReadOnly<PushNotificationDefinition>(
    [
        new(PushNotificationKind.ExpenseCreated, PushNotificationCategory.Expenses, "An expense was added to {0}."),
        new(PushNotificationKind.ExpenseChanged, PushNotificationCategory.Expenses, "An expense was changed in {0}."),
        new(PushNotificationKind.Settlement, PushNotificationCategory.Settlements, "A settlement was recorded in {0}."),
        new(PushNotificationKind.PaymentRequest, PushNotificationCategory.Settlements, "You have a payment request in {0}."),
        new(PushNotificationKind.InvitationAccepted, PushNotificationCategory.GuestsJoining, "A guest joined {0}."),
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
    public static string Body(PushNotificationKind kind, string groupName) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, Definition(kind).BodyTemplate, groupName);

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

    public static string? Route(PushNotificationKind kind, Guid groupId, string? requestToken = null)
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

        // Where it can be changed or stopped.
        return kind == PushNotificationKind.RecurringFoundInBank ? $"/groups/{groupId}/repeating" : $"/groups/{groupId}";
    }
}
