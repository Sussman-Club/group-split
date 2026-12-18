namespace GroupSplit.Shared;

/// <summary>
/// How the accounts that signed up between <see cref="From"/> and <see cref="To"/> (UTC
/// dates, both included) got on (#590). Counts only: no names, addresses or amounts.
/// </summary>
/// <param name="CreatedGroup">Accounts that created a group other than their personal one.</param>
/// <param name="SentInvitation">Accounts that issued a guest link or a group join link.</param>
/// <param name="InvitationsSent">Guest links and join links those accounts issued.</param>
/// <param name="PeopleJoined">Joins by other signed-in people to the groups they created.</param>
/// <param name="InSharedGroup">Accounts now in a group with two or more signed-in members.</param>
/// <param name="ConnectedBank">Accounts with a bank still linked.</param>
/// <param name="UploadedReceipt">Accounts that uploaded at least one receipt file.</param>
public sealed record SignUpFunnelResponse(
    DateOnly From,
    DateOnly To,
    int SignedUp,
    int CreatedGroup,
    int SentInvitation,
    int InvitationsSent,
    int PeopleJoined,
    int InSharedGroup,
    int ConnectedBank,
    int UploadedReceipt,
    IReadOnlyList<SignUpWeek> Weeks);

/// <summary>One week's sign-ups, Monday to Sunday, and how many kept recording.</summary>
public sealed record SignUpWeek(
    DateOnly WeekOf,
    int SignedUp,
    RetentionWindow Days23To30,
    RetentionWindow Days53To60,
    RetentionWindow Days83To90);

/// <summary>
/// Of the accounts whose window has ended (<see cref="Eligible"/>), how many recorded at least
/// one expense or repayment in it (<see cref="Active"/>).
/// </summary>
public sealed record RetentionWindow(int Eligible, int Active);
