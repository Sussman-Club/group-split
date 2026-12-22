namespace GroupSplit.Shared.Errors;

/// <summary>
/// The error codes the API puts in the <c>code</c> member of every problem response, and the
/// only thing a client should branch on: <c>title</c> and <c>detail</c> are free to change.
/// <para>
/// Declared once here so the API and the clients compile against the same list. They are
/// strings rather than an enum, as RFC 9457 practice has it: a code the API adds later then
/// reaches an old client as a string it does not recognise and falls back on, instead of as
/// a value it cannot deserialize. The catalog is documented in <c>docs/errors.md</c>; add a
/// row there when adding a code here.
/// </para>
/// </summary>
public static class ErrorCodes
{
    public const string InvalidMerchant = "INVALID_MERCHANT";
    public const string MerchantNameExists = "MERCHANT_NAME_EXISTS";
    public const string MerchantImageInvalid = "MERCHANT_IMAGE_INVALID";
    public const string MerchantImageNotFound = "MERCHANT_IMAGE_NOT_FOUND";
    public const string InvalidSupportTicket = "INVALID_TICKET";
    public const string SupportTicketNotFound = "TICKET_NOT_FOUND";
    public const string SupportTicketChanged = "TICKET_CHANGED";
    public const string InvalidSupportReport = "INVALID_SUPPORT_REPORT";

    // ---- Generic, chosen from the status code when nothing more specific applies --------

    public const string BadRequest = "BAD_REQUEST";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string Unauthenticated = "UNAUTHENTICATED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string Conflict = "CONFLICT";
    public const string InternalError = "INTERNAL_ERROR";

    // ---- Not found (404) ----------------------------------------------------------------

    public const string GroupNotFound = "GROUP_NOT_FOUND";
    public const string UserNotFound = "USER_NOT_FOUND";
    public const string AccountNotFound = "ACCOUNT_NOT_FOUND";
    public const string TransactionNotFound = "TRANSACTION_NOT_FOUND";
    public const string CategoryNotFound = "CATEGORY_NOT_FOUND";
    public const string SplitRuleNotFound = "SPLIT_RULE_NOT_FOUND";
    public const string RecurringExpenseNotFound = "RECURRING_EXPENSE_NOT_FOUND";
    public const string ContributionAgreementNotFound = "CONTRIBUTION_AGREEMENT_NOT_FOUND";
    public const string GroupInvitationNotFound = "GROUP_INVITATION_NOT_FOUND";

    /// <summary>
    /// The id names nobody who is a current guest of the group: never one, removed, or
    /// claimed by whoever held their link and now a member.
    /// </summary>
    public const string GroupGuestNotFound = "GROUP_GUEST_NOT_FOUND";
    public const string GroupJoinLinkNotFound = "GROUP_JOIN_LINK_NOT_FOUND";
    public const string BankConnectionNotFound = "BANK_CONNECTION_NOT_FOUND";
    public const string BankTransactionNotFound = "BANK_TRANSACTION_NOT_FOUND";
    public const string MerchantNotFound = "MERCHANT_NOT_FOUND";
    public const string SettlementRequestNotFound = "SETTLEMENT_REQUEST_NOT_FOUND";

    /// <summary>
    /// The expense has no itemised bill attached. Says the same thing whether the expense
    /// exists and has no receipt or the caller cannot see the expense at all.
    /// </summary>
    public const string ReceiptNotFound = "RECEIPT_NOT_FOUND";

    /// <summary>
    /// No receipt of the caller's answers to that id in the receipt inbox: it was deleted,
    /// removed as a copy of one already imported, or belongs to somebody else.
    /// </summary>
    public const string InboxReceiptNotFound = "INBOX_RECEIPT_NOT_FOUND";

    public const string ReceiptItemNotFound = "RECEIPT_ITEM_NOT_FOUND";
    public const string ReceiptAttachmentNotFound = "RECEIPT_ATTACHMENT_NOT_FOUND";

    // ---- Forbidden (403) ----------------------------------------------------------------

    public const string GroupCannotRemoveSelf = "GROUP_CANNOT_REMOVE_SELF";

    /// <summary>
    /// A rename, a new logo or a deletion asked for on a merchant. A merchant is shared by
    /// every group that has spent there, so any of the three changes what other people see
    /// on their own expenses, and no account is allowed to do that today.
    /// </summary>
    public const string MerchantEditForbidden = "MERCHANT_EDIT_FORBIDDEN";

    /// <summary>
    /// The token is valid and names an account that has been deleted. Its login is being
    /// deleted at the identity provider, or was a moment ago and this token predates that;
    /// either way nothing is provisioned in its place.
    /// </summary>
    public const string AccountDeleted = "ACCOUNT_DELETED";

    /// <summary>
    /// A write reached the web app's cookie-authenticated <c>/api</c> route without proof
    /// that the app's own pages sent it: no <c>Sec-Fetch-Site: same-origin</c>, and no
    /// custom header in a browser too old to send that. Answered by the web app before the
    /// API ever sees the request, so nothing was written.
    /// </summary>
    public const string CrossSiteRequestRefused = "CROSS_SITE_REQUEST_REFUSED";

    // ---- Conflict (409): the request is well formed but the current state refuses it -----

    public const string GroupMemberNotSettled = "GROUP_MEMBER_NOT_SETTLED";

    /// <summary>
    /// Two members changed the same guest at the same moment -- one removed them while the
    /// other issued, replaced or stopped their link, or somebody claimed it -- and this
    /// request is the one that lost. Nothing it asked for was written. Read the guest again
    /// and decide afresh: they may be gone, or have a different link now.
    /// </summary>
    public const string GroupGuestChanged = "GROUP_GUEST_CHANGED";
    public const string AccountNotSettled = "ACCOUNT_NOT_SETTLED";
    public const string TransactionPayerNotInGroup = "TRANSACTION_PAYER_NOT_IN_GROUP";
    public const string SplitUserNotInGroup = "SPLIT_USER_NOT_IN_GROUP";
    public const string SettlementWithSelf = "SETTLEMENT_WITH_SELF";

    /// <summary>
    /// Retired: a repayment named a guest, back when guests could not be settled with. Never
    /// sent now; kept so a client that still checks for it compiles.
    /// </summary>
    [Obsolete("Guests can be settled with; this is never sent.")]
    public const string SettlementWithPendingInvitee = "SETTLEMENT_WITH_PENDING_INVITEE";

    public const string SettlementNothingToSettle = "SETTLEMENT_NOTHING_TO_SETTLE";

    /// <summary>
    /// The same repayment -- same two people, amount, note and period -- was recorded within
    /// a minute of this one, so it was not written again.
    /// </summary>
    public const string SettlementAlreadyRecorded = "SETTLEMENT_ALREADY_RECORDED";
    public const string SettlementRequestNotOpen = "SETTLEMENT_REQUEST_NOT_OPEN";

    /// <summary>
    /// Retired: removing somebody who had been invited and not joined. Guests are removed
    /// like members now, so this is never sent; kept so a client that still checks for it
    /// compiles.
    /// </summary>
    [Obsolete("Guests are removed like members; this is never sent.")]
    public const string GroupMemberNotJoined = "GROUP_MEMBER_NOT_JOINED";
    public const string GroupCannotLeaveLastMember = "GROUP_CANNOT_LEAVE_LAST_MEMBER";

    /// <summary>
    /// Something that needs a second person was asked of a personal group: a member, a
    /// guest, an invitation, a join link, a split rule, a settlement, leaving it or
    /// archiving it. A personal group is its owner's alone, and always will be.
    /// </summary>
    public const string PersonalGroupNotShared = "PERSONAL_GROUP_NOT_SHARED";
    public const string GroupJoinLinkExpired = "GROUP_JOIN_LINK_EXPIRED";
    public const string GroupJoinLinkRevoked = "GROUP_JOIN_LINK_REVOKED";

    /// <summary>
    /// Somebody who left the group, or was removed from it, tried to come back through a join
    /// link or an invitation that was issued before they went. A way back in is only as good
    /// as its date: they need one somebody in the group issued after they left, which is how
    /// the group says it wants them back.
    /// </summary>
    public const string GroupRejoinNeedsNewInvitation = "GROUP_REJOIN_NEEDS_NEW_INVITATION";

    public const string TransactionGroupLeft = "TRANSACTION_GROUP_LEFT";

    /// <summary>
    /// An edit, a re-division, a move to another group or a delete would change what
    /// somebody who has left the group paid or owed on this transaction. They left with a
    /// zero balance, and the group's balances add up only while their part stands as it was
    /// recorded. Renaming, re-noting, re-dating and re-filing are allowed, as is changing the
    /// other shares while leaving theirs alone.
    /// </summary>
    public const string TransactionMovesDepartedBalance = "TRANSACTION_MOVES_DEPARTED_BALANCE";
    public const string CategoryNameTaken = "CATEGORY_NAME_TAKEN";
    public const string CategoryInUse = "CATEGORY_IN_USE";
    public const string CategoryInContribution = "CATEGORY_IN_CONTRIBUTION";
    public const string SplitRuleNameTaken = "SPLIT_RULE_NAME_TAKEN";
    public const string SplitRuleInUse = "SPLIT_RULE_IN_USE";

    /// <summary>
    /// A rule's history was written in wholesale, and the rule has already been through more
    /// than one version. Writing a history is only defined for a rule that has stood for one
    /// division since it was made: anything else would have to decide what becomes of the
    /// windows already there and of the expenses pointing into them, and that is a different
    /// operation from this one.
    /// </summary>
    public const string SplitRuleAlreadyHasHistory = "SPLIT_RULE_ALREADY_HAS_HISTORY";

    /// <summary>
    /// The last entry of a history is not the division the rule stands for now. It has to be:
    /// that entry becomes the open version, and the open version is the row already-recorded
    /// expenses point at, so it is reused rather than replaced. Correcting what the rule says
    /// today is the ordinary update, and it comes first.
    /// </summary>
    public const string SplitRuleHistoryEndsElsewhere = "SPLIT_RULE_HISTORY_ENDS_ELSEWHERE";

    /// <summary>
    /// An expense was pointed at a version of a rule belonging to some other group. Which
    /// division produced an expense's shares is a fact about its own group's money, and a
    /// version from elsewhere describes one that group's members cannot see. Says the same
    /// thing whether the version exists or not, so nothing is learned about another group's
    /// rules by guessing ids.
    /// </summary>
    public const string SplitRuleVersionNotInGroup = "SPLIT_RULE_VERSION_NOT_IN_GROUP";

    /// <summary>
    /// A rename, a restatement or a deletion was asked for on a rule the group was given
    /// rather than wrote: the one that puts the whole amount on one member. It exists for
    /// every member, it says one thing, and it goes on saying it -- which is what lets an
    /// expense name it without anybody having created it and without anybody being able to
    /// change what it means underneath the expenses that did. A group wanting a division of
    /// its own creates one, and that one is editable like any other.
    /// </summary>
    public const string SplitRuleNotEditable = "SPLIT_RULE_NOT_EDITABLE";

    /// <summary>
    /// An edit gave a rule a division of a different kind -- shares where it stood for
    /// percentages, or "all on whoever paid" where it stood for shares. A rule is a named
    /// division a group refers to, and what shape that division has is part of what the rule
    /// is: the categories pointing at it, and every expense divided by it, were pointed at a
    /// rule that divided that way. Changing the numbers is an edit; changing the shape is a
    /// different rule wearing the name, and is done by making one.
    /// </summary>
    public const string SplitRuleKindFixed = "SPLIT_RULE_KIND_FIXED";

    /// <summary>
    /// Somebody tried to write a second "divide it by the bill" rule. Every group is given
    /// exactly one and it is not written by hand, because it holds no settings for a second
    /// one to differ by: what it divides by lives on the receipt, one line at a time, so two
    /// of them are the same rule under two names. The names were the only thing a second one
    /// ever bought, and they cost more than they were worth -- a client offering "divide it
    /// by the bill" had to pick among indistinguishable rules and got it wrong. The refusal
    /// names the one the group already holds, so a caller can use it instead.
    /// </summary>
    public const string SplitRuleBillIsProvisioned = "SPLIT_RULE_BILL_IS_PROVISIONED";

    /// <summary>
    /// An expense named a rule belonging to some other group, or named one at all while
    /// having no group to divide between. Says the same thing whether the rule exists or
    /// not, so nothing is learned about another group's rules by guessing ids.
    /// </summary>
    public const string SplitRuleNotInGroup = "SPLIT_RULE_NOT_IN_GROUP";
    public const string BankSyncUnavailable = "BANK_SYNC_UNAVAILABLE";
    public const string ReceiptTranscriptionUnavailable = "RECEIPT_TRANSCRIPTION_UNAVAILABLE";
    public const string BankTransactionAlreadyFiled = "BANK_TRANSACTION_ALREADY_FILED";
    public const string BankConnectionNeedsAttention = "BANK_CONNECTION_NEEDS_ATTENTION";
    public const string CurrencyMismatch = "CURRENCY_MISMATCH";
    public const string PossibleDuplicateExpense = "POSSIBLE_DUPLICATE_EXPENSE";
    public const string TransactionAlreadyImported = "TRANSACTION_ALREADY_IMPORTED";

    /// <summary>
    /// Retired; never sent. Adding a place that already exists now hands back the one there
    /// is, and renaming one is <see cref="MerchantEditForbidden"/>.
    /// </summary>
    public const string MerchantNameTaken = "MERCHANT_NAME_TAKEN";

    /// <summary>
    /// Retired; never sent. Deleting a merchant is <see cref="MerchantEditForbidden"/>.
    /// </summary>
    public const string MerchantInUse = "MERCHANT_IN_USE";

    /// <summary>
    /// The sign-in is new here and its email is already on another account -- typically
    /// because the person was deleted and recreated in Keycloak, which gives them a new
    /// subject. Refused rather than linked: an address is not proof of being the person who
    /// owns the old row, and linking would hand that row's money to whoever holds the new
    /// sign-in. Answered on every request until support resolves it; see
    /// <c>docs/keycloak.md</c>, "Sign-ins and accounts".
    /// </summary>
    public const string IdentityEmailInUse = "IDENTITY_EMAIL_IN_USE";

    /// <summary>
    /// A contribution agreement would cover the same expenses as another one in the group:
    /// a category, a currency and a month in common. An expense counted toward two
    /// commitments would be paid for twice.
    /// </summary>
    public const string ContributionAgreementOverlaps = "CONTRIBUTION_AGREEMENT_OVERLAPS";

    /// <summary>
    /// Somebody the agreement names has left the group. They left square, so what it did to
    /// their balance can no longer be changed or taken back.
    /// </summary>
    public const string ContributionAgreementClosed = "CONTRIBUTION_AGREEMENT_CLOSED";

    // ---- Validation (400): the request itself is wrong ----------------------------------

    public const string SplitRuleInvalid = "SPLIT_RULE_INVALID";

    /// <summary>
    /// A merchant's logo named somewhere other than the bank provider's image hosts or the
    /// marks the app ships. See <c>MerchantLogos</c>.
    /// </summary>
    public const string MerchantLogoNotAllowed = "MERCHANT_LOGO_NOT_ALLOWED";

    /// <summary>
    /// A merchant search shorter than two characters. Leave the search out to list the
    /// caller's own places instead.
    /// </summary>
    public const string MerchantSearchTooShort = "MERCHANT_SEARCH_TOO_SHORT";

    /// <summary>
    /// An invitation was asked for with nothing to make it out to. A name is the whole of
    /// what a group knows about somebody who has not joined -- it is what every listing
    /// shows them as -- so there is no sensible row to write without one.
    /// </summary>
    public const string GroupInvitationNoName = "GROUP_INVITATION_NO_NAME";
    public const string SplitsInvalid = "SPLITS_INVALID";
    public const string ReceiptAttachmentInvalid = "RECEIPT_ATTACHMENT_INVALID";

    /// <summary>
    /// A JSON Patch that cannot be applied to what it was sent to: a path the model does not
    /// have, a value of the wrong type for the member it replaces, a <c>test</c> that did not
    /// hold. Nothing was written. Distinct from <see cref="ValidationFailed"/>, which is a
    /// patch that applied cleanly and left a model that does not hold up.
    /// </summary>
    public const string PatchInvalid = "PATCH_INVALID";

    /// <summary>
    /// A settlement's amount was edited to zero or less. A repayment moves money one way, so
    /// a negative one is a debt written in the column for paying them back.
    /// </summary>
    public const string SettlementAmountNotPositive = "SETTLEMENT_AMOUNT_NOT_POSITIVE";

    /// <summary>
    /// An edit set something only a settlement has on an expense: the day it covers through.
    /// </summary>
    public const string NotASettlement = "NOT_A_SETTLEMENT";


    /// <summary>
    /// A receipt was sent that could not describe a bill at all -- no items, a line with no
    /// name or a negative price, or a claim with no share in it. Distinct from
    /// <see cref="ReceiptDoesNotAddUp"/>, which is a well-formed bill whose figures disagree.
    /// </summary>
    public const string ReceiptAlreadyFiled = "RECEIPT_ALREADY_FILED";
    public const string ReceiptAlreadyAttached = "RECEIPT_ALREADY_ATTACHED";
    public const string ReceiptSourceAlreadyImported = "RECEIPT_SOURCE_ALREADY_IMPORTED";
    public const string ReceiptInvalid = "RECEIPT_INVALID";
    public const string SplitOnAPersonalExpense = "SPLIT_ON_A_PERSONAL_EXPENSE";
    public const string RuleUsersNotInGroup = "RULE_USERS_NOT_IN_GROUP";

    /// <summary>
    /// A rule's history does not describe a chain: no entries at all, or dates that do not
    /// strictly increase. Each entry's window runs until the next entry starts, so two
    /// entries sharing a date leave a version that was never what the rule said, and an entry
    /// that goes backwards leaves one that ended before it began.
    /// </summary>
    public const string SplitRuleHistoryInvalid = "SPLIT_RULE_HISTORY_INVALID";

    /// <summary>
    /// A contribution agreement that cannot describe one: a month that is not the first of
    /// one, an end before the start, no category or one from another group, or nobody to
    /// share with besides the contributor.
    /// </summary>
    public const string ContributionAgreementInvalid = "CONTRIBUTION_AGREEMENT_INVALID";

    // ---- Unprocessable (422): the request is understood and coherent, and still cannot --
    // ---- be carried out, because acting on it would break an invariant ------------------

    public const string SplitsDoNotSumToAmount = "SPLITS_DO_NOT_SUM_TO_AMOUNT";

    public const string BankTransactionIsCredit = "BANK_TRANSACTION_IS_CREDIT";

    /// <summary>
    /// A receipt's figures contradict each other: the subtotal, tax and tip do not come to
    /// the total, the items do not come to the subtotal, or the total is not what the expense
    /// says was paid. Carries the figures it compared, so a client can show which half is
    /// wrong rather than making somebody add the column up.
    /// </summary>
    public const string ReceiptDoesNotAddUp = "RECEIPT_DOES_NOT_ADD_UP";


    /// <summary>
    /// Lines on the bill name no split rule, so it cannot be divided yet. Refused rather
    /// than spread over everybody: a line somebody forgot and one genuinely shared by the
    /// table look identical from here, and charging five people for one person's steak is
    /// the kind of wrong nobody checks for afterwards. Carries the ids of those lines.
    /// </summary>
    public const string ReceiptItemsMissingRule = "RECEIPT_ITEMS_MISSING_RULE";

    // ---- Too many requests (429) ----------------------------------------------------------

    /// <summary>
    /// The caller has used up their allowance for this kind of request -- transcribing a
    /// receipt, linking or syncing a bank, inviting somebody -- for now. Counted per
    /// signed-in person, never per address. Carries <c>retryAfter</c>, in seconds, and the
    /// same figure in a <c>Retry-After</c> header. Nothing was done; the identical request
    /// will succeed once the wait is over.
    /// </summary>
    public const string RateLimited = "RATE_LIMITED";

    // ---- Bad gateway (502): somebody else's service is in the path and did not answer ---

    public const string BankProviderUnavailable = "BANK_PROVIDER_UNAVAILABLE";
    public const string ReceiptTranscriptionProviderUnavailable = "RECEIPT_TRANSCRIPTION_PROVIDER_UNAVAILABLE";

    /// <summary>
    /// The access this connection was holding can no longer be read, so nothing can be done
    /// with it -- not synced, not repaired in update mode, not removed at the provider. All
    /// three need the token. Linking the bank again is the only way forward.
    /// </summary>
    public const string BankConnectionUnrecoverable = "BANK_CONNECTION_UNRECOVERABLE";

    // ---- Server error (500) that still has something to say -------------------------
    //
    // Ordinarily a 500 tells a caller a trace id and nothing else, because a bug has no
    // useful description. These are different: the request failed here, but the bank had
    // already granted access by the time it did, and what became of that access is
    // something the person is entitled to know rather than guess at.

    public const string BankLinkNotSaved = "BANK_LINK_NOT_SAVED";

    public const string BankLinkNotSavedAccessRemains = "BANK_LINK_NOT_SAVED_ACCESS_REMAINS";

    /// <summary>
    /// Storing the connection failed, but the item behind it was written down first, so
    /// finishing it later needs nothing from the person and costs no second item.
    /// </summary>
    public const string BankLinkWillBeFinished = "BANK_LINK_WILL_BE_FINISHED";

    /// <summary>
    /// The generic code for a status, used when a response was produced by something that
    /// knows nothing about the domain: routing, authentication, model binding.
    /// </summary>
    public static string ForStatus(int status) => status switch
    {
        400 => BadRequest,
        401 => Unauthenticated,
        403 => Forbidden,
        404 => NotFound,
        409 => Conflict,
        422 => ValidationFailed,
        429 => RateLimited,
        >= 500 => InternalError,
        _ => $"HTTP_{status}"
    };
}
