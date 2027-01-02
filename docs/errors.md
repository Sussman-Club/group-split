# Error contract

Every non-2xx response from the API is an [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457)
problem details document, `application/problem+json`, in every environment. The client
branches on one member of it, `code`, and shows people a message of its own choosing; the
`title` and `detail` the API writes are for developers and may change at any time.

```json
{
  "type": "https://groupsplit.app/errors/group-member-not-settled",
  "title": "Member has an outstanding balance",
  "status": 409,
  "detail": "The member has to settle up before leaving the group.",
  "instance": "/groups/8f1.../members/2ab...",
  "code": "GROUP_MEMBER_NOT_SETTLED",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
  "balance": -50
}
```

| Member | Always present | Meaning |
| --- | --- | --- |
| `type` | yes | `https://groupsplit.app/errors/` + the code in kebab-case. An opaque, stable identifier; it does not resolve to a page. |
| `title` | yes | A short phrase for developers. |
| `status` | yes | The HTTP status, repeated. |
| `detail` | usually | A sentence for developers about this occurrence. Never an exception message, stack trace or SQL. |
| `instance` | yes | The request path. |
| `code` | yes | The stable identifier from the [catalog](#the-code-catalog), and what clients branch on. |
| `traceId` | yes | The W3C trace id of the request. The same id is on the server's log line, so a screenshot of an error is enough to find the log. |
| `errors` | on `VALIDATION_FAILED` | Field name to messages, as the framework's validation problem has it. |
| anything else | per code | Extension members named in the catalog, such as `outstandingBalances`. |

## Which status means what

| Status | Category | Thrown in the API as | Meaning for the caller |
| --- | --- | --- | --- |
| 400 | Validation | `ValidationException`, or the framework's own validation | The request itself is wrong. Fix the input and retry. |
| 401 | Unauthenticated | the bearer handler | Sign in again. |
| 403 | Forbidden | `ForbiddenException` | You are known and may not do this. |
| 404 | Not found | `NotFoundException`, or `Problems.NotFound(...)` from an endpoint | What the URL names, or what the body refers to, does not exist for you. A resource in someone else's group answers this way too: whether it exists is not yours to learn. |
| 409 | Conflict | `ConflictException`, or `Problems.Conflict(...)` from an endpoint | The request is fine, the current state refuses it. Something has to change first. |
| 422 | Unprocessable | `UnprocessableException` | The request holds together, and carrying it out would leave the data saying something untrue. |
| 429 | Too many requests | the rate limiter, never thrown | Wait `retryAfter` seconds and send the same request again. |
| 500 | Bug | anything else | Our fault. The body carries only the trace id, except for the [three bank-link codes](#server-error-500-with-something-to-say), thrown as `LeftBehindException`. |
| 502 | Bad gateway | `BadGatewayException` | A service this one depends on did not answer. Send the same request again later. |

## The code catalog

Declared once in [`ErrorCodes`](../src/GroupSplit.Shared/Errors/ErrorCodes.cs), which both the
API and the clients compile against. Codes are strings, as RFC 9457 practice has it, so a code
the API adds later reaches an old client as a string it does not recognise and can fall back
on, rather than as a value it cannot deserialize.

### Generic

Used when the response was produced by something that knows nothing about the domain:
routing, authentication, model binding, an unhandled exception.

| Code | Status | When |
| --- | --- | --- |
| `BAD_REQUEST` | 400 | The body or a parameter could not be read. |
| `VALIDATION_FAILED` | 400 | A model annotation failed. Carries `errors`. |
| `UNAUTHENTICATED` | 401 | No token, or an expired one. |
| `FORBIDDEN` | 403 | An authorization policy refused. |
| `NOT_FOUND` | 404 | No such route. |
| `CONFLICT` | 409 | Reserved; nothing produces it today. |
| `INTERNAL_ERROR` | 500 | An unhandled exception. Carries only `traceId`. |

### Not found (404)

| Code | When |
| --- | --- |
| `GROUP_NOT_FOUND` | The group does not exist, or the caller is not a member. |
| `USER_NOT_FOUND` | The user named in the request does not exist, or is not someone the caller shares a group with. Removing somebody who is not a member (who has already left, or was never in the group) answers this too. |
| `ACCOUNT_NOT_FOUND` | The account to delete does not exist. |
| `TRANSACTION_NOT_FOUND` | The transaction does not exist, or is in a group the caller is not in. |
| `CATEGORY_NOT_FOUND` | The category does not exist, or is in a group the caller is not in. |
| `SPLIT_RULE_NOT_FOUND` | The split rule does not exist, or is in a group the caller is not in. |
| `GROUP_INVITATION_NOT_FOUND` | No guest's link answers to that token (or no guest to that old invitation id): it was never issued, or has been claimed, replaced, stopped or turned down, or the guest was removed, or it has expired (a guest's link lasts 30 days from being issued, `GroupGuest.LinkLifetime`). Unlike `GROUP_JOIN_LINK_EXPIRED`, expiry is not told apart here. A guest's link works once, so a forwarded copy of a claimed one lands here and gets the same answer a mistyped URL does; anything else would tell whoever holds it that it used to be good. The second of two people claiming one link at the same moment gets this too, and is never let in. |
| `GROUP_GUEST_NOT_FOUND` | A guest route named a user id that is not a current guest of the group: never one, removed, or claimed and now a member. Guest routes take the guest's user id, not the old invitation id. |
| `GROUP_JOIN_LINK_NOT_FOUND` | No join link answers to that token, or the group has never had one. A link that has run out or been withdrawn answers 409 instead, so that the person holding it can be told which. |
| `SETTLEMENT_REQUEST_NOT_FOUND` | No settlement request answers to that token. |
| `BANK_CONNECTION_NOT_FOUND` | The linked bank does not exist, or belongs to somebody else. Bank data is a person's, so another account's connection is never merely forbidden. |
| `BANK_TRANSACTION_NOT_FOUND` | The imported row does not exist, belongs to somebody else, or has been superseded by the posted row that settled it. |
| `MERCHANT_NOT_FOUND` | The merchant does not exist, or is not one of the caller's: they have no expense they can read and no imported bank row at it. Which places other people have spent at is not theirs to learn, so the two answer alike. |
| `RECEIPT_NOT_FOUND` | The expense has no itemised bill on it. Also raised, as a 422, when dividing an expense whose category names an itemised rule and which nobody has attached a bill to: the division says so by name instead of falling back to an even split. |
| `INBOX_RECEIPT_NOT_FOUND` | No receipt of the caller's answers to that id in the receipt inbox: it was deleted, removed as a copy of one already imported, or belongs to somebody else. A page opened from a list loaded earlier can name one that has since gone. |
| `RECEIPT_ATTACHMENT_NOT_FOUND` | The source file does not exist on this expense, or is not visible to the caller. |
| `TRANSACTION_NOT_FOUND` (on a receipt route) | The id names a repayment rather than an expense. A transfer is one member paying another back and has no items to divide, so the receipt routes read it as no expense of that id, with no code of its own. |
| `RECEIPT_ITEM_NOT_FOUND` | The line named is not on this receipt. |
| `CONTRIBUTION_AGREEMENT_NOT_FOUND` | The monthly contribution does not exist, or is in a group the caller is not in. |

### Forbidden (403)

| Code | When |
| --- | --- |
| `GROUP_CANNOT_REMOVE_SELF` | The member being removed is the caller. Leaving is `DELETE /groups/{id}/members/me`. |
| `MERCHANT_EDIT_FORBIDDEN` | A rename, a new logo or a deletion of a merchant, by anybody. A merchant is shared by every group that has spent there, so any of the three changes what other people see on their own expenses, and the app has no role entitled to decide that for them. Answered before the merchant is looked up, so it is the same whether the id exists or not. To change where one expense was spent, point the expense at a different merchant. |
| `ACCOUNT_DELETED` | The token is valid and its subject belongs to an account that has been deleted. Answered by every authenticated route, before the route itself runs. The login is deleted from Keycloak along with the account, so this is only ever seen in the gap: a token issued before the deletion, or a sign-in while Keycloak could not yet be reached to delete the login. Nothing is provisioned in the account's place, and signing in again will not help. See [account deletion](keycloak.md#deleting-an-account). |
| `CROSS_SITE_REQUEST_REFUSED` | Answered by the web app, not the API: a write (anything but `GET`, `HEAD` or `OPTIONS`) reached the cookie-authenticated `/api` route carrying neither `Sec-Fetch-Site: same-origin`, which every current browser sends on the app's own requests, nor the `X-GroupSplit-Request` header the app's own client adds for a browser too old to send that. Nothing reached the API. Token-bearing clients use `/native/api` and never see this. |

### Conflict (409)

| Code | When | Extra members |
| --- | --- | --- |
| `GROUP_GUEST_CHANGED` | Two members changed the same guest at the same moment -- a removal racing a link being issued, replaced or stopped, or the link being claimed -- and this request lost. Nothing it asked for was written. Read the guest again and decide afresh. | |
| `GROUP_MEMBER_NOT_SETTLED` | The member or guest being removed still has a balance in the group. For a guest, a member records the repayment that squares them first. | `balance`: their net balance, negative when they owe. |
| `ACCOUNT_NOT_SETTLED` | The account being deleted still has a balance in one or more groups. Nothing was changed. | `outstandingBalances`: an array of `{ groupId, groupName, balance }`. |
| `CATEGORY_NAME_TAKEN` | The group already has a category with that name. | |
| `CATEGORY_IN_USE` | A delete was asked for on a category that still has expenses filed under it. Archive it instead (`POST /categories/{id}/archive`); see [retiring a category](split-rules-and-membership.md#retiring-a-category). | |
| `CATEGORY_IN_CONTRIBUTION` | A delete was asked for on a category a monthly contribution counts. Take it off the contribution first, or archive the category. | |
| `CONTRIBUTION_AGREEMENT_OVERLAPS` | Another monthly contribution in the group already covers one of the categories in the same currency and months. | |
| `CONTRIBUTION_AGREEMENT_CLOSED` | Somebody in the monthly contribution has left the group, so it can no longer be changed, or deleted once it has counted a month. Make a new one for the people still there. | |
| `SPLIT_RULE_NAME_TAKEN` | The group already has a split rule with that name. | |
| `SPLIT_RULE_IN_USE` | The split rule cannot be deleted. Either a category still defaults to it (point the category elsewhere first), or an expense was divided by one of its versions, which makes it part of that expense's history and undeletable for good. | |
| `SPLIT_RULE_ALREADY_HAS_HISTORY` | `PUT /split-rules/{id}/versions` was sent for a rule that has already been through more than one version. Writing a history wholesale is defined only for a rule that has stood for one division since it was made, which is the state a migration leaves every rule in; anything else would have to decide what becomes of the windows already there and of the expenses pointing into them. | `splitRuleId`, `versionCount`. |
| `SPLIT_RULE_HISTORY_ENDS_ELSEWHERE` | The last entry of a written history is not the division the rule stands for now. It has to be: that entry becomes the open version, and the open version is the row already-recorded expenses point at, so it is reused rather than replaced. Correct the rule with the ordinary `PUT /split-rules/{id}` first. | `splitRuleId`, `currentVersionId`. |
| `SPLIT_RULE_VERSION_NOT_IN_GROUP` | `PUT /transactions/{id}/division-source` named a version of a rule belonging to some other group. The same answer whether the version exists or not, so guessing ids teaches nobody what another group keeps. | `splitRuleVersionId`. |
| `SPLIT_RULE_NOT_EDITABLE` | A rename, a restatement, a written history or a deletion was asked for on a rule the group was given rather than wrote. There are two kinds: the one it holds per member, putting the whole amount on them, and the one it holds for dividing an expense by its own bill. Both exist without anybody creating them, and an expense may name either the same way, so what they say is fixed: changing one would move money on expenses recorded under a division nobody chose. A group wanting its own is one `POST /split-rules` away, and that one is editable. The message says which of the two it was. | `splitRuleId`, `allForUserId` on a member's. |
| `SPLIT_RULE_KIND_FIXED` | `PUT /split-rules/{id}` gave a rule a division of a different kind from the one it stands for. A rule is a named division a group refers to and the shape of that division is part of what the rule is -- the categories pointing at it, and every expense divided by it, were pointed at a rule that divided that way. Changing the numbers is an edit; changing the shape is a different rule wearing the name. Writing a history is exempt: it records a past that really did change shape. | `splitRuleId`. |
| `SPLIT_RULE_BILL_IS_PROVISIONED` | `POST /split-rules` asked for a second "divide it by the bill" rule. Every group is given exactly one and it is not written by hand: the rule holds no settings for a second to differ by, because what it divides by lives on the receipt, one line at a time. Two of them are the same rule under two names, and the names were the only thing a second ever bought -- at the cost of every client having to pick among indistinguishable rules to offer "divide it by the bill". The refusal names the one the group already holds, so use that id. | `splitRuleId` of the one it holds. |
| `SPLIT_RULE_NOT_IN_GROUP` | An expense named a `splitRuleId` belonging to some other group, or named one at all on a personal expense, which has nobody to divide between. The same answer whether the rule exists or not. | `splitRuleId`, on the first. |
| `TRANSACTION_PAYER_NOT_IN_GROUP` | The person named as having paid is neither a member nor a guest of the group. A guest is a participant in the group's money and may be the payer -- see [guests](guests.md). | |
| `SPLIT_USER_NOT_IN_GROUP` | A stated share names somebody who is neither a member nor a guest of the group. A share the expense already holds for somebody who has since left is not refused here: carrying it forward unchanged is allowed, and changing it is `TRANSACTION_MOVES_DEPARTED_BALANCE`. | |
| `SETTLEMENT_WITH_SELF` | The settlement names the caller on both sides. | |
| `SETTLEMENT_WITH_PENDING_INVITEE` | **Retired; never sent.** A repayment used to be refused when it named an invitee. Guests can be settled with -- see [guests](guests.md). | |
| `GROUP_MEMBER_NOT_JOINED` | **Retired; never sent.** Removing an invitee used to be refused. A guest is removed like a member, once square. | |
| `SETTLEMENT_NOTHING_TO_SETTLE` | Squaring up when the caller owes nobody in the group and is owed by nobody. | |
| `SETTLEMENT_ALREADY_RECORDED` | A repayment with a stated amount matches one recorded within a minute of it: the same two people, amount, note and period. That is a double submit, so it is not written twice. A real second payment of the same amount gets a note that tells the two apart. | |
| `SETTLEMENT_REQUEST_NOT_OPEN` | The request was cancelled, resolved, or marked stale after its represented balance changed. | |
| `TRANSACTION_MOVES_DEPARTED_BALANCE` | An edit, a re-division, a move to another group, a bill division or a delete would change what somebody who has left the group paid or owed on this transaction. They left with a zero balance, and the group's balances add up only while their part stands as recorded. Renaming, re-noting, re-dating, re-filing and re-pointing a bill line are allowed, as is setting the other shares by hand while leaving theirs as it is. | `userIds`: the people whose part would move. |
| `TRANSACTION_GROUP_LEFT` | The expense is in a group the caller has left. They can still read it, since it is their own record, but a change would move balances for people whose group they are no longer in. | |
| `GROUP_CANNOT_LEAVE_LAST_MEMBER` | The caller is the only member left, so leaving would leave the group with nobody in it and no way back to its history. Archiving is the thing they want. | |
| `PERSONAL_GROUP_NOT_SHARED` | The group is the caller's personal group (its id is their user id), and what was asked needs a second person: adding or removing a member, a guest, an invitation, a join link, a split rule (or a category that divides by one), a settlement, leaving it or archiving it. A personal group is its owner's alone. | |
| `GROUP_JOIN_LINK_EXPIRED` | The join link is past its expiry. Somebody in the group makes a new one. | |
| `GROUP_JOIN_LINK_REVOKED` | The join link was withdrawn by the group before it expired. Kept apart from expiry because they are different things to have happened to the person holding the link. Removing a member puts out the group's live link, so a link they joined by answers this afterwards. | |
| `GROUP_REJOIN_NEEDS_NEW_INVITATION` | Somebody who left the group, or was removed from it, used a join link or an invitation issued at or before their departure. Answered by the landing page's read as well as by joining or claiming, so the page can say it before the button. A link or invitation issued after they left works. | `leftAt`, `leftReason` (`Left`, `Removed` or `AccountDeleted`), `issuedAt`. |
| `BANK_SYNC_UNAVAILABLE` | This deployment has no bank provider configured, so there is nothing to link through. `GET /bank-connections` says the same thing without failing, through `enabled`. | |
| `RECEIPT_TRANSCRIPTION_UNAVAILABLE` | This deployment has no receipt transcription provider configured, or today's service-wide transcription cap is used up. Uploading and viewing receipt files still works. | |
| `BANK_TRANSACTION_ALREADY_FILED` | The imported row is already an expense. Filing it again would be a second expense for one payment. Deleting the expense undoes the filing: the row goes back to the inbox as waiting, with the receipt files attached to it there, and can be filed, linked or ignored again. A row the bank has withdrawn since it was filed goes with the expense instead. Also answered by uploading a receipt file to a row that is no longer waiting. | |
| `BANK_CONNECTION_NEEDS_ATTENTION` | The bank needs the person before it will share anything -- a new sign-in, a locked account, a password it wants reset, an agreement waiting on its own site, no account shared -- so a sync would only be told so. Link in update mode is the way out, after whatever the bank asks for. | |
| `RECEIPT_ALREADY_FILED` | The private receipt has already been filed; it cannot be edited, deleted, or filed elsewhere. | |
| `RECEIPT_ALREADY_ATTACHED` | The selected expense already has an itemized receipt. Existing evidence is preserved. | |
| `RECEIPT_SOURCE_ALREADY_IMPORTED` | This user has already uploaded the same source file. Review the existing receipt or expense. | |
| `CURRENCY_MISMATCH` | The money is in one currency and the group keeps its balances in another -- recording an expense there with a different `currency`, filing an imported row into it, or moving an expense into it (from personal, or from a group in another currency); an expense keeps the currency it was recorded in. Or, when attaching an imported row to an expense already recorded, the row is in a different one from that expense. Conversion is out of scope, and mixing them would make the balances wrong rather than merely incomplete. A personal expense may be in any currency, so keeping it personal is always open. | `receiptCurrency` and `expenseCurrency` for receipt filing; otherwise `transactionCurrency`, and `groupCurrency` or `expenseCurrency` depending on what it was compared against. |
| `POSSIBLE_DUPLICATE_EXPENSE` | The imported row looks like an expense already recorded: same payer, the same amount, within two days or, when the merchant agrees, a week. Nothing is refused for good: the caller either files it anyway, because they really did pay twice, or points the row at the expense that is already there with `POST /inbox/{id}/link`. Raised before the second expense exists, because a duplicate found afterwards is a wrong balance somebody has to notice. See [duplicate detection](bank-sync.md#duplicate-detection). | `matches`: an array of `{ transactionId, name, amount, currency, dateTime, groupId, groupName, paidByUserName, amountDifference, daysApart, confidence }`, best first; `confidence` is `Confident` or `Possible`. |
| `TRANSACTION_ALREADY_IMPORTED` | The expense an imported row is being attached to already came from one the bank still stands behind. An expense carries at most one bank row, which is what the unique index says. One whose row the bank withdrew, or that a posted row superseded, is not refused: linking moves it onto the new row, which takes over from the old one. | |
| `MERCHANT_NAME_TAKEN` | **Retired; never sent.** Adding a merchant that already exists now hands back the one there is, and renaming one is `MERCHANT_EDIT_FORBIDDEN`. | |
| `MERCHANT_IN_USE` | **Retired; never sent.** Deleting a merchant is `MERCHANT_EDIT_FORBIDDEN`. | |
| `IDENTITY_EMAIL_IN_USE` | The caller signed in with a Keycloak subject this app has never seen, and the email on it is already on another user row -- almost always somebody deleted and recreated in Keycloak, which gives them a new subject and the old address. Refused rather than linked: an address is not proof of being the person the old row belonged to. Answered by every request until support resolves it, from the middleware that provisions the caller, so any route can return it. The web app shows a page saying so with the trace id; MCP returns the API error. What support does is in [Sign-ins and accounts](keycloak.md#sign-ins-and-accounts). An address *change* that collides with another row is not refused: the person is already known by their subject, so the request goes on under the address already stored, and a warning carrying this code is logged. | |

### Validation (400)

Domain rules the model annotations cannot express. Unlike `VALIDATION_FAILED` these carry
no `errors` member; the code is the whole message.

| Code | When |
| --- | --- |
| `SPLIT_RULE_INVALID` | The split rule does not hold together: percentages that do not add up to 100, a share nobody holds, a member named twice. Also raised when recording an expense whose category points at a rule that no longer divides between anybody -- everyone it named has left the group, or was invited and never joined -- since both take the name out of the rule rather than zeroing it. Carries `splitRuleId`, `splitRuleName` and `reason` in that case. |
| `SPLITS_INVALID` | The stated shares name nobody, name somebody twice, include a share that goes the other way from the amount (a negative share on an expense, a positive one on a refund), or arrive alongside a `splitRuleId` -- which is two answers to one question, and not resolved by precedence. Leaving them out entirely is how you ask for the category's division, or for the division of the rule the expense names. On a settlement, more than one share: a repayment has exactly one recipient. |
| `PATCH_INVALID` | A JSON Patch could not be applied to what it was sent to: a path the model does not have, a value of the wrong type for the member it replaces (`"/amount": "abc"`), or a `test` operation that did not hold. Nothing was written. A patch that applies cleanly and leaves a model that does not hold up is `VALIDATION_FAILED` instead. |
| `SETTLEMENT_AMOUNT_NOT_POSITIVE` | A settlement's amount was edited below zero. Zero is refused earlier, as on any transaction, with `VALIDATION_FAILED` and an `errors` member; a negative amount is checked here because the edit model is shared with expenses, whose amount may be negative. |
| `MERCHANT_LOGO_NOT_ALLOWED` | A merchant's `logoUrl` names somewhere other than the bank provider's image hosts (`https://plaid-merchant-logos.plaid.com/...`, `https://plaid-category-icons.plaid.com/...`) one of the marks the app ships (`/_content/GroupSplit.App.Shared/merchants/<name>.svg`), or a validated upload (`/native/api/merchant-images/<id>.png`). Every viewer of every ledger showing the place loads its logo, so an address anybody can type would be a tracking pixel on other people's screens. The list is `MerchantLogos` in the shared project. |
| `MERCHANT_SEARCH_TOO_SHORT` | `GET /merchants?search=` with fewer than two characters once trimmed. Leave `search` out to list the caller's places instead. |
| `NOT_A_SETTLEMENT` | An edit set something only a settlement has on an expense: `coversThrough`, the day a settlement covers through. |
| `RULE_USERS_NOT_IN_GROUP` | A split rule names a user who is neither a member of the group nor invited to it. |
| `SPLIT_RULE_HISTORY_INVALID` | A written history does not describe a chain: no entries at all, dates that do not strictly increase, or a last entry starting after now. Each entry's window runs until the next one starts, so two entries sharing a date leave a version that was never what the rule said. One dated ahead leaves the open version starting in the future, and a new expense is still divided by it while the history says it has not begun. Carries `index` and `from`, plus `previousFrom` when it is the ordering that is wrong. |
| `SPLIT_ON_A_PERSONAL_EXPENSE` | Shares were stated on an expense in the payer's personal group. There is nobody to divide it with. |
| `GROUP_INVITATION_NO_NAME` | An invitation was asked for with nothing to make it out to. A name is the whole of what a group knows about somebody who has not joined (it is what every listing shows them as), so there is no sensible row to write without one. |
| `RECEIPT_INVALID` | The bill could not describe a receipt at all: no lines, a line with no name, an amount with more than two decimals, a tip or fee that goes against the total (negative when the bill was paid, positive when money came back), a tip that is neither 0 nor the charges added up, a line id that is repeated or belongs to another bill, or a line naming a rule that is itemised, unknown, or another group's. Distinct from `RECEIPT_DOES_NOT_ADD_UP`, which is a well-formed bill whose figures disagree. Carries `receiptItemId` where one line is at fault. |
| `RECEIPT_ATTACHMENT_INVALID` | The upload is empty, larger than 10 MB, does not use one of the supported JPG, PNG, WebP, or PDF file types, or its first bytes are not those of the type its name and declared type say. |
| `CONTRIBUTION_AGREEMENT_INVALID` | A monthly contribution was sent without a category or another participant, with a month that is not the first of one, or naming somebody or a category outside the group. |

### Unprocessable (422)

The request is well formed and internally coherent, and carrying it out would leave the
data saying something untrue. Distinct from a 400, which says a field is wrong, and from a
409, which says the stored state refuses it.

| Code | When | Extra members |
| --- | --- | --- |
| `SPLITS_DO_NOT_SUM_TO_AMOUNT` | The shares do not add up to the expense's amount. Raised for shares a caller stated, and also for shares a *rule* produced: the check sits on the one path every division passes, because an itemised rule divides its receipt's total rather than the expense's amount and so is the first kind that can disagree with it. Nothing is adjusted: which person should carry the difference is the caller's to say. | `amount`, `splitTotal`, and `difference` (the amount minus the total), so a dialog can name the shortfall. |
| `BANK_TRANSACTION_IS_CREDIT` | The imported row is money coming in and the expense it was to be linked to is money going out. A credit can be linked to a refund, which is a negative expense, or filed as a new one. | `amount`, which is negative. |
| `RECEIPT_DOES_NOT_ADD_UP` | A bill contradicts itself, or has stopped describing its expense: the subtotal, tax and charges do not come to the total, the lines do not come to the subtotal, or the total is not the expense's amount. The last one drifts apart after the bill is saved (an imported row linked to an expense recorded for a different figure), so it is checked again at division time and names the bill rather than the shares. An edit to the amount of an expense divided by its bill re-totals the bill instead, the difference on its last tip (a tip is added when it has none), and is refused with this code when it would take that tip below nothing (above it, when money came back). Caught before the division rather than after, because a refusal about the shares cannot say which half of the bill was mistyped. | The figures it compared: `subtotal`, `tax`, `charges`, `total`, or `itemTotal` and `subtotal`, or `total` and `amount` (with `tip` and `difference` on an amount edit). |
| `RECEIPT_ITEMS_MISSING_RULE` | Lines on the bill have no split rule on them, so it cannot be divided yet. Refused rather than spread over everybody: a line somebody forgot and one the table really did share look identical from here, and charging five people for one person's steak is the kind of wrong nobody checks for afterwards. The bill is still saved and still readable in that state; it will not divide. | `itemIds`, so a client can say which without holding the whole receipt. |
| `BANK_CONNECTION_UNRECOVERABLE` | The access this connection holds can no longer be read here, so it can be neither synced nor repaired in update mode; both need the token. Removing it and linking the bank again is the way forward; the item is stranded at the provider either way. | |

### Too many requests (429)

The caller has used up an allowance. Counted per signed-in person (the token's `sub`), never per
address, in a fixed window per kind of request; nothing was done, and the identical request
succeeds once the wait is over. The `Retry-After` header carries the same number of seconds.

| Code | When | Extra members |
| --- | --- | --- |
| `RATE_LIMITED` | Too many requests of one kind in the window. The kinds, and their defaults per hour: **transcription** (500): `POST /receipts/transcribe`, both attachment `/transcribe` routes and `POST /receipts/inbox/import`; **suggestions** (1000): `POST /receipts/inbox/suggestions`, `POST /receipts/suggest-filing` and `POST /transactions/suggest-filing`; **receiptUploads** (500): `POST /transactions/{id}/receipt-attachments` and `POST /receipts/inbox/{id}/files`; **supportReports** (20): `POST /support-reports`; **bank** (30): `POST /bank-connections/link-token`, `POST /bank-connections`, and a connection's `/refresh` and `/sync`; **invitations** (60): adding guests, issuing a guest's link, `POST /groups/{id}/invitations`, `POST /groups/{id}/join-links`, and claiming, declining or accepting one. Each is configurable under `RateLimits:<Kind>:PermitLimit` and `RateLimits:<Kind>:Window`. | `retryAfter`: whole seconds to wait. |

### Bad gateway (502)

A service this one depends on refused or could not be reached. The only category that is
nobody's fault at either end, and the only one where retrying the identical request later
is the right thing to do, which a 4xx would tell a caller not to bother with.

| Code | When | Extra members |
| --- | --- | --- |
| `BANK_PROVIDER_UNAVAILABLE` | The bank provider did not answer, or refused. Nothing was changed here. Not answered by an unlink whose item the provider no longer has -- removed at its end, or by an earlier attempt that failed after telling it -- which succeeds. | |
| `RECEIPT_TRANSCRIPTION_PROVIDER_UNAVAILABLE` | The receipt transcription provider did not answer, did not finish within the reading's budget (two minutes, one attempt: the file is never sent twice on the caller's behalf), or could not process the attachment. Nothing was saved; retrying is safe. | |

### Server error (500) with something to say

Every other 500 is a bug, and a bug has nothing to tell a caller but a trace id. These three
failed here *after* somebody's bank had already granted access, and what became of that
access is not an internal detail. It decides whether the person should try again, wait, or
go and withdraw the access themselves, and they cannot find it out anywhere else.

| Code | When | Extra members |
| --- | --- | --- |
| `BANK_LINK_NOT_SAVED` | The bank granted access, storing it failed, and the access was handed straight back. Nothing is linked and nothing is left at the provider. Retrying is safe. | |
| `BANK_LINK_NOT_SAVED_ACCESS_REMAINS` | The same, except handing the access back also failed. Nothing is linked here, and the provider may still hold a connection the person can withdraw themselves. | |
| `BANK_LINK_WILL_BE_FINISHED` | The bank granted access and it was written down before the failure, so the link is finished in the background. Nothing for the person to do, and linking again would only spend a second item at the provider. | |

## Producing an error in the API

Everything lives under [`src/GroupSplit.API/Errors`](../src/GroupSplit.API/Errors).

- **In a service**, throw one of the typed exceptions in `DomainException.cs` (the table above
  names them) with a code and a sentence for `detail`: `throw new ConflictException(ErrorCodes.SplitRuleInUse, "This rule is still the default for a category.")`.
  Attach extension members with `.WithExtension("balance", userBalance)`. Nothing catches these
  in the service layer; the exception handler does.
- **In an endpoint** that already has the answer in hand, return a problem rather than throw:
  `Problems.NotFound(ErrorCodes.GroupNotFound, "Group was not found.")`, or
  `Problems.Conflict(code, detail, extensions)`. Never `Results.NotFound()` on its own: it
  would still become problem details, but with the generic `NOT_FOUND` code.
- **Declare what the endpoint can return**: `.ProducesProblem(StatusCodes.Status404NotFound)`,
  `.ProducesProblem(StatusCodes.Status409Conflict)`, `.ProducesValidationProblem()` for a
  body the framework validates. The 401 and 500 every endpoint shares are declared once per
  route group by `ProducesStandardProblems()`. These declarations are the generated client's
  only knowledge of the contract: a declared status arrives in the client as a typed
  `ApiException<ProblemDetails>`; an undeclared one arrives as a plain `ApiException` with the
  body as a string, which the client still parses, but do not rely on that.
- **Anything else that is thrown is a bug.** `InvalidOperationException` for a broken
  invariant stays as it is; the caller gets a 500 with a trace id and nothing else, and the
  log gets the exception at `Error` with the same trace id.

How it fits together:

| Piece | Job |
| --- | --- |
| `Problems` | The one factory. Builds a problem from a status, code and detail; `Enrich` stamps `code`, `type`, `instance` and `traceId` on every problem the framework produces, whoever produced it. |
| `DomainExceptionHandler` | `IExceptionHandler` that maps the typed exceptions. Logs at `Information` with the code, without a stack trace. |
| `UnhandledExceptionHandler` | The last `IExceptionHandler`. Logs at `Error` with the exception and the trace id, marks the activity as failed, answers `INTERNAL_ERROR`. |
| `AddApiErrorHandling()` / `UseApiErrorHandling()` | The wiring: `AddProblemDetails` with `Enrich` as the customization, the two handlers, `UseExceptionHandler()` and `UseStatusCodePages()` first in the pipeline. `Program.cs` and the endpoint test host both call these, so they cannot drift. |

## Consuming an error in the clients

Everything lives under
[`src/GroupSplit.App/GroupSplit.App.Shared/Services/Errors`](../src/GroupSplit.App/GroupSplit.App.Shared/Services/Errors).

- **`ApiErrors.Read(exception)`** turns anything a call can throw into an `ApiError`: a
  `Kind` to decide what to do, a `Message` a person can read, and the `Code`, `Status`,
  `TraceId` and `Problem` for the few places that branch on them.
- **`ErrorMessages`** is the code-to-message table, and the only place user-facing wording
  for an error lives. A code it does not know falls back to a message for the status, so a
  newer API never produces a blank. A test checks every code in the catalog has an entry.
- **`ApiErrorPresenter`** owns what happens next. `TryAsync(call, "Could not save the expense.")`
  runs the call and, on failure, shows the message as an error snackbar and returns `false`.
  `CaptureAsync(call)` returns the `ApiError` without showing it, for a caller that wants
  the message inline, or none at all: `RuleHistoryDialog` reads the group's members and
  categories only to label what is already on screen, so a failure there leaves the labels
  unknown instead of raising a snackbar. Anything that is not an API failure is rethrown: a
  bug belongs to the `ErrorBoundary` in `MainLayout`, not to a snackbar.
- The page state services run every write through the presenter and return `Task<bool>`;
  the pages need only the answer.

The three failures that are not domain errors each have one defined behaviour:

| What happened | `Kind` | What the person sees |
| --- | --- | --- |
| 401 | `Unauthenticated` | Sent to sign in again, returning to the page they were on. |
| No connection, timeout | `Network` | "We could not reach the server. Check your connection and try again." |
| Any 5xx | `Server` | "Something went wrong on our side. Please try again in a moment. (Reference `traceId`)" |

Branching on a code, as the account page does:

```csharp
catch (Exception exception) when (ApiErrors.IsApiFailure(exception))
{
    var error = ApiErrors.Read(exception);

    if (error.Code == ErrorCodes.AccountNotSettled)
        _blocking = error.Extension<List<OutstandingBalance>>(ProblemDetails.OutstandingBalancesExtension) ?? [];
    else
        _error = error.Message;
}
```

## Adding a code

1. Add the constant to `ErrorCodes`, in the section for its status.
2. Add a title to `Problems.Titles` (the API's short phrase for developers).
3. Add a message to `ErrorMessages` (what people see). The catalog test fails until you do.
4. Throw it from the service, or return it from the endpoint, and declare the status with
   `ProducesProblem` if the endpoint did not already.
5. Add a row to the table above.
6. Cover it in `ProblemResponseTest` if it is a new category or carries an extension member.

## Decisions

- **Exceptions, not `Result<T>`, in the service layer.** The smaller step from where the code
  was; the handler makes the mapping a single place either way.
- **Strings, not an enum, for `code`.** Forward compatibility with clients that have not been
  rebuilt, and the convention the RFC and the framework guidance follow.
- **`type` is opaque.** It is derived from the code and stable, but does not resolve. Making
  it resolve to this document is a later, additive change.
- **`traceId` is the W3C `traceparent` form** (`00-<trace>-<span>-<flags>`), the same value
  the OpenTelemetry pipeline attaches to the log line and the Aspire dashboard searches by.


### Directory maintenance and support tickets

| Code | Status | Meaning |
| --- | --- | --- |
| `MERCHANT_IMAGE_INVALID` | 400 | The upload is not a bounded PNG merchant image. |
| `MERCHANT_IMAGE_NOT_FOUND` | 404 | The uploaded merchant image does not exist. |
| `INVALID_MERCHANT` | 400 | Merchant fields or directory filters are invalid. |
| `MERCHANT_NAME_EXISTS` | 409 | Another merchant already has the normalized name. |
| `INVALID_SUPPORT_REPORT` | 400 | The submitted report is empty, too long, or has an invalid type. |
| `INVALID_TICKET` | 400 | Ticket fields, filters, or internal note content are invalid. |
| `TICKET_NOT_FOUND` | 404 | The ticket does not exist. |
| `TICKET_CHANGED` | 409 | Another update has changed the ticket since it was loaded; refresh before saving. |

Staff authorization failures use the standard 401/403 responses before the domain service
is invoked. Ticket status history and the ticket update are saved together. Internal notes
are only available through staff-authorized routes.
