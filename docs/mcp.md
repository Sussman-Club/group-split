# Group Split MCP server

The experimental MCP host exposes group, expense, and account tools over
stateless Streamable HTTP at `/mcp`. Tools that change data require both
`mcp:read` and `mcp:write`. They currently include creating groups, categories,
expenses, merchants, and split rules; archiving groups; and filing, linking,
ignoring, or restoring bank rows. They also add guests, archive categories,
and refresh or sync bank connections. Group names, descriptions, default split rules,
and activity periods can be changed; categories and split rules can be updated or
deleted, and transactions can be deleted. Deletion tools are marked destructive and
should only be called after the user confirms. Other tools inspect groups, expenses, receipts,
accounts, invitations, and join links. Additional tools support transaction editing,
group membership, settlements, bank connections, support reports and staff operations.
Staff tools are listed and callable only when the MCP access token carries the `groupsplit-staff`
realm role, so the MCP client's `roles` scope must put realm roles in the token; the API checks the
role again. MCP clients handle authentication and their own local files.
When the API refuses a call with a 4xx status, the tool result is an error carrying the status and
the API's problem document, so the client sees the same `code` as the web app (see [errors.md](errors.md)).
A 5xx still reaches the client as the SDK's generic error; the detail is in the server log.
Receipt tools can upload and download expense and inbox attachments (JPEG, PNG, WebP, or
PDF, up to 10 MiB), import a file into the receipt inbox as a new item, and transcribe files.
A tool that takes a file accepts either base64-encoded bytes or `file`, an attached file as
ChatGPT passes one: `{download_url, file_id, mime_type?, file_name?}`, named in the tool's
`_meta["openai/fileParams"]`. The server downloads `download_url` over HTTPS only, without
following redirects, and connects only to public addresses, so a link cannot reach the
private network. The MCP server cannot read a path on the agent's device. Saving or dividing a
receipt may change balances, so review and confirm those actions first.
Invitation claim and decline, joining by link, creating group join links, and recording
a settlement with a person are also available to callers with `mcp:write`. Inspect the
invitation or settlement plan and confirm the consequences with the user before acting.
Destructive annotations and tool descriptions request confirmation from compatible
clients; they are not a server-side confirmation protocol. API authorization and
validation still apply to every call.

The server exposes the generated API's user-facing operations, including settlement
requests, support reports, language preferences, receipt-item edits, and filtering of
group and expense summaries. Account deletion and personal-data export are excluded.
Browser-specific theme, identity-provider account management, bank-provider interfaces,
and push-device registration remain in their respective clients. Receipt downloads use
the authenticated API HTTP client directly because the generated download methods discard
the response body. Not every frontend workflow has been tested end to end through MCP.
Invitation and join-link tokens permit access and should be shared deliberately.
Each call exchanges the authenticated user's access token for an API-audience
token and calls the API using the shared generated client. The API resolves the
user and enforces its own role and group authorization.

Every expense and repayment records who entered it and how: `Manual`, `Bank`,
`Receipt`, `Mcp` or `Schedule`. The API marks a transaction `Mcp` when the request's token
has the exchange client as its `azp` claim, which Keycloak sets on every token it
exchanges for the MCP server. This holds even when the agent filed a bank row or
a receipt; the link to the row is still kept. The API reads the client ID from
`Mcp__ExchangeClientId`, which Aspire passes to it from the same parameter. Without
it, nothing is marked `Mcp`. Transactions recorded before this change have their
payer as the person who entered them, and a source taken from a linked bank row or
inbox receipt (otherwise `Manual`). Reads return `enteredByUserId`,
`enteredByUserName` and `source`, and `group_activity` filters on `enteredBy` and
`source`.

Repeating expenses (rent, bills, subscriptions) have their own tools:
`list_recurring_expenses`, `create_recurring_expense`, `repeat_expense`,
`update_recurring_expense`, `set_recurring_expense_paused` and
`stop_recurring_expense`. In the app they are added and changed only in the group's
settings, under Repeating expenses; the expense dialogs do not offer to repeat. Each
occurrence becomes an ordinary expense on its day, with
source `Schedule`, entered by whoever last set the repeating expense up, changed
it or resumed it. The `CreateDueRecurringExpenses` job creates them once a day, at 02:07 UTC,
through the same code as an expense typed in. A day that is refused, because the
payer left or the split no longer applies, is not skipped: the listing shows the
reason in `problem`, and the day is tried again every day, and whenever it is saved, until the cause is fixed,
for example by changing the payer. If the person it is entered by has left, saving
it as somebody still in the group fixes it. Changes apply to occurrences still to
come. Days that pass while one is paused are not created. Adding, changing or resuming
one whose day has already come creates that day at once, without waiting for the job.

When the payer has a bank linked, the bank wins. After every sync, and in the daily run,
an occurrence is linked to a waiting row of the payer's bank without asking when the
row is within seven days of the occurrence's day either way, in the same currency, from
a merchant the series has already been charged by (or, when either side names none,
under a name that reads alike), and for the same amount. The amount may be up to 25%
off when the series' amounts vary or the merchant is one the series knows, and a series
whose charges came under more than one name also takes a row of any name within 1% of
its amount. A tie, or a row two occurrences both want, is left to the inbox's
suggestions. The link goes through the same code as `link_bank_row`, and the expense
then takes the bank's date and amount: a split by rule, category or group is divided
again, and typed shares are scaled in proportion. Later occurrences take the new amount
too; when the two expenses of the series before it (same group, same merchant or name,
whoever paid them and however they were entered) cost exactly the old amount, the payer gets a push
saying the price changed and the listing shows `previousAmount`. An ordinary edit to an
expense's amount alone is still refused.

An occurrence with no row linked seven days after its day, once the payer's bank has
synced since, is marked not seen and the payer gets a push. In
`list_recurring_expenses` it shows as `notSeen`, and on the expense as `bankCheck`
`NotSeen`. From the app the payer can keep it (`POST
/recurring-expenses/occurrences/{expenseId}/keep`), delete the expense, or pause the
repetition. A charge that posts later still links and clears it. Two not seen in a
row pause the repeating expense with `pausedForNoCharge`; resuming clears it.

Series nobody set up are found in the bank. After every sync, and in the daily run, a waiting
row is the next charge of a monthly or yearly series when, filed, it would be the latest of at least
three expenses in one group with the same merchant (or, without one, the same name
ignoring case and punctuation), each 25 to 38 days after the one before, the latest
within 40 days, the last three within 25% of each other, typically costing at least
1.00. A yearly series needs only two, 350 to 380 days apart with nothing else from
the merchant in between, within 25% of each other. Who paid does not matter, so a bill that moved to another member's card is still
one series, unless the row's owner pays that merchant in another group of theirs, which
makes it their own subscription. A merchant the group was charged by twice within 20 days
in the last six months is a shop, not a bill, and is never a series. Bills whose name
changes are caught by category instead, among the payer's own expenses filed from bank
rows only, with amounts within 1% of each other. When the last three before the row (two,
when there are only two) are in one category, the series becomes a repeating expense
with `fromBank` set, built from the latest of them with the row's owner as its payer, and
the row is filed as its first expense, divided the way the latest was. The payer gets one push saying so, which opens the group's repeating
expenses. Occurrences of repeating expenses are never evidence. A running or
paused repeating expense of the group covering the series means it is not found again;
a stopped one only sets aside the expenses dated on or before the day it was stopped,
so a new rent after a move is found once it has come three times.

One with `fromBank` gets no expense ahead of its charge and no occurrence is marked not
seen. Its `nextOn` is the day the next charge is expected around. A waiting row that
qualifies as an occurrence on one of its days, from `nextOn` on, is filed as its next
expense, through the same code as a created occurrence and `link_bank_row`, so it takes
the bank's day and amount. The row can come from any member's bank: its owner becomes
the payer of that expense and of the ones still to come, unless they pay the merchant in
another group. A row of 2 to 12 times the usual amount, within a quarter of one month's
amount, pays that many months at once: it is filed as one expense of its full amount, the
usual amount stays as it was, and `nextOn` moves past the months it covers. When the
expected charge has not come seven days after `nextOn`, once the payer's bank has synced
since, the listing shows `missedOn`, the payer gets a push, and `nextOn` moves to the next
month; a second one in a row pauses it with `pausedForNoCharge`. A charge filed, or
resuming it, clears `missedOn`. A row the
app filed and somebody sent back to the inbox, by deleting its expense, is left for a
person.

## Configuration

Set `Mcp__Issuer` to the exact HTTPS Keycloak realm issuer and `Mcp__Resource`
to the externally accessible HTTPS URL ending in `/mcp`. The resource URL is the
required JWT audience and is advertised in protected resource metadata at
`/.well-known/oauth-protected-resource/mcp`. The web host's YARP forwarder sends
both paths to the MCP service, preserving the public host and bearer token.
The MCP service accepts only the configured resource host. Browser Origin
requests are rejected.

Aspire always includes the MCP resource, and running it locally needs no
configuration. The AppHost derives the issuer from Keycloak's endpoint, the
resource from the web app's, and uses the `groupsplit-mcp-exchange` client, whose
secret it generates and keeps in user secrets. Deployed, the `mcp-issuer`,
`mcp-resource` and `mcp-exchange-client-id` parameters and the
`mcp-exchange-client-secret` secret have no defaults. The resource waits for the
API and realm reconciliation.

`Mcp__AppUrl` is the web app's origin. Tool results that return an expense, settlement,
group, receipt inbox item, bank row, join link, guest claim link, settlement request, or
(for staff) a ticket, user or merchant get an `appUrl` that opens it there. Aspire sets it
to the web resource locally and to `web-hostname` when deployed, so it needs no parameter
of its own. When it is unset, results carry no links.

For production, set GitHub environment variables `MCP_ISSUER`, `MCP_RESOURCE`,
and `MCP_EXCHANGE_CLIENT_ID`, and secret `MCP_EXCHANGE_CLIENT_SECRET` before
deploying. Use the existing web origin for `MCP_RESOURCE`, with `/mcp` appended;
the existing Caddy route to the web host carries both MCP paths. The release
workflow includes and pins the internal MCP image. See [deployment.md](deployment.md)
for the release path.

To obtain the values:

1. Set `MCP_RESOURCE` to the existing `WEB_HOSTNAME` origin plus `/mcp`, for
   example `https://groupsplit.example.com/mcp`.
2. `MCP_ISSUER` is the `issuer` returned by your realm's OpenID Connect
   discovery document. In this deployment it normally has the form
   `https://<web-hostname>/idp/realms/group-split`; verify it against
   `<issuer>/.well-known/openid-configuration`.
3. Set `MCP_EXCHANGE_CLIENT_ID` to `groupsplit-mcp-exchange` and
   `MCP_EXCHANGE_CLIENT_SECRET` to a long random string. The realm worker
   creates that client if it is missing and holds it to the secret, so rotating
   the secret is changing it here and deploying. Do not put the secret in
   source control or chat.
4. In GitHub, open the repository's Settings, Environments, `production`, and
   add the three variables and the one secret above. The existing release
   workflow refuses to start if any is missing.

The realm worker sets up the client scopes, audiences and client registration
below on every deploy; see
[What MCP needs](keycloak.md#what-mcp-needs). Test the exchange before release.

## Keycloak and clients

Keycloak must issue access tokens with the exact `Mcp__Resource` audience and
the `mcp:read` scope. For write tools it must also issue `mcp:write`. The
`mcp:read` and `mcp:write` client scopes each have an audience mapper for that
URL, and both are realm Optional scopes, so that every new client, registered by
hand or by itself, may request them. `mcp:read` also has an audience mapper for
the exchange client below.

A client that registers itself has full scope disabled, so its tokens carry only
the realm roles its client scopes map, and staff tools stay hidden. Do not map
`groupsplit-staff` on `mcp:read`: once a client scope maps a role, Keycloak
applies it only to users who hold one of its roles, and everybody else would
lose `mcp:read`. The `groupsplit-staff-role` client scope maps it instead. It
is a realm Default scope with Display on consent screen, Include in token scope
and Include in OpenID Provider Metadata off. Keycloak adds it to every new client
and applies it only for staff.

Configure authorization code with PKCE and exact redirect URIs for each client;
do not enable password or implicit grants. Consult Keycloak's [MCP integration guide](https://www.keycloak.org/securing-apps/mcp-authz-server)
for resource indicators and other client registration options. The exchange
client, `groupsplit-mcp-exchange`, is confidential with standard token exchange
on. The incoming access token must include that client's ID as an audience as
well as the MCP resource URL, and the client's `api-audience` mapper gives the
exchanged token the `api` audience. Ensure the client's default
scopes include a subject (`sub`) mapper and the realm-role mapper; otherwise the
API cannot identify the user or enforce staff access. Restrict exchange grants
and enforce the MCP scopes so a read-only caller cannot exercise write tools.

The server's sign-in challenge names `mcp:read mcp:write`. A client that is not
configured with scopes of its own asks for those, so it gets the write tools as
well as the read ones.

### Client registration

ChatGPT and Claude, on the web and in their desktop apps, register themselves
with Keycloak's anonymous client registration (RFC 7591), so nobody has to
create a client or write a config file for them. Keycloak refuses anonymous
registration until its Trusted Hosts policy names the hosts a registered client
may redirect to. The realm worker holds that policy (Clients, Client
registration, Anonymous access policies, Trusted Hosts) to:

- Trusted Hosts: `chatgpt.com`, `claude.ai`, `claude.com`, `127.0.0.1` and
  `localhost`. ChatGPT on the web redirects to
  `https://chatgpt.com/connector_platform_oauth_redirect`, and Claude on the
  web, desktop and mobile to `https://claude.ai/api/mcp/auth_callback`.
  Anthropic documents only the `claude.ai` callback; `claude.com` is there
  because some providers list a Claude callback on it too. The ChatGPT desktop
  app registers `http://127.0.0.1/callback` without a port and signs in on a
  port that changes each time; Claude Code redirects to
  `http://localhost:<port>/callback`. Keycloak ignores the port of a loopback
  redirect registered without one, and still matches the host and path.
- Host Sending Client Registration Request Must Match: off. The desktop app
  registers from the person's own address, which no list could hold.
- Client URIs Must Match: on, so that a registration redirecting anywhere else
  is refused.

Leave the other anonymous policies as Keycloak creates them. They make every
registered client ask for consent, disable its full scope, allow it only the
realm's default and optional client scopes, and refuse registration once the
realm holds 200 clients. A registration that asks for the `openid` scope is
refused, because `openid` is not a client scope in Keycloak. Each connector or
desktop app that signs in registers a client of its own, with a generated
client ID and the name the app gave it, and Claude registers a new one on every
fresh connection; deleting the unused ones frees room.

Anybody can register a client this way, but only one that redirects to ChatGPT,
Claude or the computer signing in, and whoever signs in sees its name and
scopes on the consent screen. Keycloak's Client ID Metadata Document
support would remove the open registration, but it is experimental and cannot
read ChatGPT's metadata documents before Keycloak 26.8.4. Enabling it earlier
would break the sign-in, because ChatGPT prefers it to registration once
Keycloak advertises it.

### Connecting a client

In the ChatGPT desktop app, open Connect to a custom MCP, choose Streamable
HTTP, enter the public `/mcp` URL and leave the bearer token and header fields
empty. ChatGPT on the web takes the same URL with OAuth authentication, and
Claude takes it as a custom connector. Each opens the Keycloak sign-in page and
then the consent screen. Validate the complete flow in your environment before
use. Never paste a bearer token into a chat.

## Status

This is experimental. `python tests/mcp_keycloak_exchange.py` tests Keycloak
26.8 with synthetic accounts in an isolated disposable container, including
identity, API audience, staff role, and invalid-exchange rejection. Authenticated
tool calls have also been tested with locally signed tokens and a simulated API.
The production OAuth flow has also been validated for an existing deployment. Confirm
the scopes, permissions and connection flow for each client and deployment; the skills
and reconciliation workflows still need their own end-to-end validation.

## Guided read-only reviews

Starter prompts: “Summarize November for my household” and “Review my inbox”.
These workflows use `mcp:read`; they do not require or invoke write tools.
The API still checks the signed-in user's group membership and ownership on each
request. Tool annotations guide clients but are not authorization controls.

For a household summary, use `list_groups` to identify the group if needed, then
call `household_summary` with its ID, year, month, and time-zone ID (for example,
`America/New_York`). The API converts the local month to an inclusive start and
exclusive next-month boundary, using the zone's offset at each boundary. The
response includes those UTC instants, category spending, and the caller's gross
paid and share amounts separately for every currency. Settlements are excluded.
Do not add unlike currencies. Missing currencies in exposure mean the caller
neither paid nor had a share in that currency; spending may still show them.
An unavailable time zone or an ambiguous or nonexistent month boundary is refused.
Do not silently guess a group or time zone.

For the month still in progress, `group_forecast` takes a group and a time-zone ID
and answers in the group's currency: spending so far by category beside the same
point of a usual month (the average of up to three earlier full months), a
projected month-end total, the occurrences of running repeating expenses still due
this month with how each would divide, and each person's balance now and once
those are recorded. A group with no full month of expenses before this one gets no
usual month or projection. Nothing is stored or recorded from a forecast.

For a custom MCP client or plugin, connect to the authenticated `/mcp` endpoint
as described above and let its tool discovery expose `household_summary` and the
inbox tools. A starter prompt can instruct the assistant to identify the group,
month and time zone, call the summary, and present each currency separately. The
inbox starter can follow the sequence below. These instructions are advisory:
the server and API enforce permissions, and a plugin must not embed user tokens.
Deploy both the API and MCP images from this change before invoking the new tool
contract. Test with a read-only account before enabling it for users.
For inbox review, use `bank_inbox_summary`, `bank_inbox` (page through as needed)
and `list_receipt_inbox`. Review selected items with `get_bank_row` or
`review_receipt_inbox_item`; each returns the source item and expense candidates
without filing, linking, dismissing or changing it. Show dates, amounts, currencies
and candidate details, and treat matches as suggestions, not proof. A duplicate
count is optional and a missing count is not zero. Use the existing suggestion
and preview tools when useful; never assume an empty page covers the whole inbox.
If a user later requests a change, present the intended action and obtain explicit
confirmation before using a write tool. A preview does not reserve data or grant
permission; recheck stale candidates and respect API duplicate refusals. Never set
an override merely to bypass a refusal. The write scope and API authorization
remain mandatory, and clients must not rely on prompt instructions as enforcement.

Bank-and-receipt reconciliation requires a user decision and multiple separate writes; it is not atomic.

## Skills

The server publishes its skills through the
[Skills over MCP extension](https://modelcontextprotocol.io/extensions/skills/overview)
(`io.modelcontextprotocol/skills`), so there is no plugin to install. The current skills are
`groupsplit` and `groupsplit-inbox`, plus focused `household-summary` and read-only
`inbox-review` skills. Each subfolder of [src/GroupSplit.Mcp/Skills](../src/GroupSplit.Mcp/Skills)
with a `SKILL.md` is served at `skill://<name>/SKILL.md`, and the folder name must match the
`name` in its frontmatter. An edit ships with the next MCP deploy. `tests/check-skills.py`
checks that every tool a skill names exists with the right scope.

Clients see skills only when they connect on protocol revision `2026-07-28` or later; the
stateless server already accepts it. Older clients still get every tool. Claude Code v2.1.331
or later names each skill `<server>:<skill>`; with the server added as `groupsplit`, type
`/groupsplit:household-summary` or ask for a household summary. Team and Enterprise
organizations have to turn MCP skills on first. Skills only guide the assistant: scopes and
API authorization still decide what a call may do.

These skills used to ship as a `groupsplit` plugin. Anyone who installed it should run
`claude plugin uninstall groupsplit`; with the server also named `groupsplit`, both would
offer the same `groupsplit:<skill>` names.
