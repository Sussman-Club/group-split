# Keycloak

Keycloak owns every form that takes a credential, so the app never sees a password. This page
covers how sign-in is put together, how a sign-in becomes an account, what deleting an account
removes, how mail and Google sign-in are configured, what keeps a realm that already exists in
step with the repository, and what to check before changing any of it. Running it once
deployed is in [deployment.md](deployment.md).

## How sign-in works

Keycloak hosts the sign-in page, password reset, email verification, the Google link and the
account console. Keeping the forms there keeps SSO, the password policy and brute-force
protection in one place. Web `/login` starts authorization code + PKCE automatically.
There is no remember-me checkbox: password, Google and other configured providers all
receive the same persistent app session, renewed for 15 days on activity, with a 90-day
absolute maximum. Tokens stay on the server; the browser holds only the protected, HttpOnly
session cookie. Native sign-in saves tokens in secure device storage by default,
subject to the same realm limit. Expired local web sessions recover through OIDC without
an extra Continue click. Invitations and account-deletion notices remain explicit.
See [How long a session lasts](deployment.md#how-long-a-session-lasts).

"Manage account" opens the realm's account console with `referrer=web-app`. That client's
managed `name` and `baseUrl` supply the "Back to Group Split" link to the app's `/account`
page. Using the configured base URL avoids trusting a caller-supplied return origin or
broadening the OIDC callback allowlist. The browser tab uses the Group Split mark: the login
theme supplies `img/favicon.ico`, and the account theme uses its existing SVG logo.

By default nobody signs themselves up. The `self-registration-enabled` parameter (default
`false`) is the switch. Off, `registrationAllowed` is `false`, so Keycloak serves no
registration page and its login page has no "no account?" link, even for somebody who kept the
URL. An admin creates accounts in the admin console; locally the seeder creates the demo ones
(see [getting-started.md](getting-started.md)). Google signs in an existing account and never
creates one, whichever way the switch is set.

Turning sign-up on changes three things together, because none of them is safe alone:

- `registrationAllowed` becomes `true`, and the login page links to a registration form.
- `verifyEmail` becomes `true`. An account nobody verified can be opened for anyone's address,
  so a new account has to confirm its address before it can sign in. It needs mail, and
  publishing fails when the switch is on and `smtp-enabled` is not. Existing accounts whose
  address was never verified are asked to verify it at their next sign-in.
- Google's first sign-in stops linking on the address alone. See
  [Which account a first Google sign-in lands in](#which-account-a-first-google-sign-in-lands-in).

The app's join and claim pages only say "sign in". The registration link, when there is one,
is on Keycloak's page.

What the API does with the token it is handed is under
[Sign-ins and accounts](#sign-ins-and-accounts).

Deployed, Keycloak is served under `/idp` on the web app's own origin, and the web app forwards
only the app realm and its static files to it; see
[What the public origin exposes of Keycloak](deployment.md#what-the-public-origin-exposes-of-keycloak).
The admin console is reached through an SSH tunnel; see
[Reaching the deployed admin console](deployment.md#reaching-the-deployed-admin-console).

### The clients

| Client | Used by | What it may do |
| --- | --- | --- |
| `web-app` | The web app's server, which holds the tokens on the browser's behalf | Authorization code with PKCE (`S256`), public. Redirects only to `${WEB_HOSTNAME}/signin-oidc`, and back after sign-out only to `${WEB_HOSTNAME}/signout-callback-oidc`. Its tokens carry `api` in the audience. |
| `account-deletion` | The API, deleting the login of somebody who deleted their account | Client credentials only, confidential. Its service account holds `realm-management`'s `manage-users` and nothing else. See [The Keycloak client it uses](#the-keycloak-client-it-uses). |
| `groupsplit-mcp-exchange` | The MCP server, trading an assistant's token for one the API accepts | Standard token exchange only, confidential, no service account. Exchanged tokens carry `api` in the audience. See [mcp.md](mcp.md). |

Another client, `api`, has every flow switched off. It exists to be the audience: the API
accepts only tokens issued for `api`, which is why both clients people sign in through carry an
audience mapper for it.

The browser holds a cookie and no token. Where the tokens are kept instead is in
[Where the access token lives](deployment.md#where-the-access-token-lives); the key ring that
protects the cookie is [The sign-in key ring](deployment.md#the-sign-in-key-ring), and why a
deploy no longer signs people out is
[Sessions across a deploy](deployment.md#sessions-across-a-deploy).

### The realm file

[`realms.json`](../src/GroupSplit.AppHost/Assets/keycloak/realms.json) defines the
`group-split` realm: its settings, the clients, the Google provider and its first broker
login flow, and which events are recorded. It holds no users apart from the `account-deletion`
service account, because it ships to deployments.

The same file reaches Keycloak by three routes:

- Locally, [`AsDevelopmentKeycloak`](../src/GroupSplit.AppHost/Extensions/KeycloakDevelopmentExtensions.cs)
  mounts it from the checkout for `--import-realm`, and Keycloak resolves its `${...}`
  placeholders from the container's environment.
- Deployed, [`AsDeployedKeycloak`](../src/GroupSplit.AppHost/Extensions/KeycloakDeploymentExtensions.cs)
  ships it as an inline Compose config, because a publish cannot express a bind mount to a
  file on the machine that ran it. Compose resolves the placeholders before Keycloak reads the
  file; see [Why the variable names have to match](#why-the-variable-names-have-to-match).
- [`GroupSplit.Keycloak`](../src/GroupSplit.Keycloak/KeycloakRealmDefinition.cs) embeds it,
  so the realm worker compares an existing realm against the file Keycloak imported.

Import creates a realm that does not exist and leaves one that does alone. Production's realm
and every developer's live on volumes and are never imported again, so a change to
`realms.json` reaches them only if the realm worker manages that setting.

### The realm worker

[`GroupSplit.RealmWorker`](../src/GroupSplit.RealmWorker/Program.cs) runs as the
`realm-settings` resource once Keycloak is ready: locally, and deployed as a one-shot Compose
service. It signs in to the admin API as a master-realm admin (locally Keycloak's bootstrap
admin, deployed the `keycloak-admin-user` parameter), brings the allowlisted settings back to
the file, and exits. The API waits for it to finish successfully, so a failed run keeps the
API from starting against a realm in an unknown state, and the worker's log, which also goes to
the Aspire dashboard, says why. What it manages is under
[Applying this to a realm that already exists](#applying-this-to-a-realm-that-already-exists).

### The theme

The realm names `group-split` as its login, account and email theme. The files are in
[`Assets/keycloak/themes`](../src/GroupSplit.AppHost/Assets/keycloak/themes), mounted from the
checkout locally and shipped as Compose configs when deployed, at
`/opt/keycloak/themes/group-split` either way:

- `login` parents `keycloak.v2` and adds a stylesheet, the logo and message overrides. It
  states `darkMode=true` because its stylesheet keys the dark palette on the class that
  switches on.
- `account` parents `keycloak.v3`, the account console, and adds a stylesheet and the logo.
- `email` parents `keycloak` and overrides message bundle entries only. The branding is in the
  `...BodyHtml` entries of `messages_en.properties`, since the base templates do nothing but
  emit them.

None of them copies a `.ftl` template, so a Keycloak upgrade cannot leave a page rendering
against a stale copy of Keycloak's markup. The colours, type and radii are copies of the app's
tokens; which file carries which, and how to check a change in both light and dark, is in
[design-system.md](design-system.md).

## Sign-ins and accounts

A `User` row is the person: their name, their shares, their place in other people's balances.
A `UserIdentity` row is the sign-in that answers to it, Keycloak's `sub`, opaque here.
[`UserProvisioner`](../src/GroupSplit.API/Services/UserProvisioner.cs) joins the two on every
authenticated request: it finds the row by `sub`, makes one on the first request from a `sub`
it has not seen, and copies the name and email from the token onto it. It never links a new
`sub` to an existing row by address.

`User.Email` is unique. That is where the `sub` and the address can disagree, and both ways
they can are logged as `IDENTITY_EMAIL_IN_USE`.

### A new sign-in with an address another row holds

What happens. Somebody is deleted in Keycloak and an admin creates them again with the same
address. Keycloak gives them a new `sub`. The app has never seen it, so it would make a new
row, and the old row still holds the address. Every request is refused with
`409 IDENTITY_EMAIL_IN_USE` ([errors.md](errors.md)). The web app shows "We could not open your
account" with a reference; the API returns the error to other clients.

Why not link it automatically. Owning an address in Keycloak today is not proof of being the
person whose expenses are on the old row, and linking would hand that row (its balances, its
groups, its bank links) to whoever holds the new sign-in. That is a decision for a person to
make, once, with the facts in front of them.

What support does:

1. Find the log line by the reference (the trace id) the person quotes. It is a warning:
   `IDENTITY_EMAIL_IN_USE: sign-in <new sub> is new, and its email is already on user <holder id>. Refused until support resolves it.`
2. Read the holder's old `sub` from the database
   (`SELECT "IdentityId" FROM "UserIdentity" WHERE "UserId" = '<holder id>'`), look it up in
   the Keycloak admin console
   ([reaching it](deployment.md#reaching-the-deployed-admin-console)), and decide which case
   it is:

   - The same person, recreated. The old `sub` no longer exists in Keycloak, and the person
     confirms, out of band and not on the strength of the address, that the old account was
     theirs. Point the old row at the new sign-in, so they keep their history:

     ```sql
     UPDATE "UserIdentity" SET "IdentityId" = '<new sub>' WHERE "UserId" = '<holder id>';
     ```

     If the holder has no `UserIdentity` row at all, insert one with a new `Id`, that
     `UserId` and the new `sub`. Their next request goes through as the old row.

   - The same person, who wants a fresh start, or the old row belonged to somebody else who
     is gone. Free the address on the old row and leave the row itself alone. Other members'
     balances are made of it, which is also why deleting an account in the app clears the
     email and keeps the row:

     ```sql
     UPDATE "User" SET "Email" = NULL WHERE "Id" = '<holder id>';
     ```

     The next request makes a new, empty row for the new sign-in.

   - Two different people, both still in Keycloak. The old `sub` still exists and has the
     same address (a realm that allows duplicate emails, or an address moved between
     accounts). Nothing changes in the database: correct the address on the wrong Keycloak
     account, and the refusal stops on the next request.

Never delete the `User` row, and never point two identities at one row.

### An address change onto one another row holds

What happens. Somebody changes their email in Keycloak to an address another row holds. They
are already known by their `sub`, so they are not refused: the request goes on, the rest of the
profile still follows Keycloak, and the stored address stays as it was. A warning is logged on
every such request:
`IDENTITY_EMAIL_IN_USE: user <id> (sign-in <sub>) has an email in Keycloak that another user holds. Kept the stored email.`

Why not refuse it. The address is only displayed. Refusing would lock somebody out over it,
for good when two people swap addresses, since each would be waiting on the other.

What support does. Usually nothing: the next request tries again, so it resolves by itself once
the other row lets go of the address. A swap never does. Free one side and let the next
requests settle it:

```sql
UPDATE "User" SET "Email" = NULL WHERE "Id" = '<one of the two>';
```

The other person's next request takes the freed address, and then the first person's takes
theirs.

## Deleting an account

`DELETE /users/me`, which is the "Delete my account" button on the Account page and
`groupsplit users delete`, deletes the account in two places: the app's own database, and
Keycloak, where the login lives. This section records what that means, and how the two halves
are kept from disagreeing.

### The decision: the Keycloak user is deleted

Decided in [#360](https://github.com/Sussman-Club/group-split/issues/360). Deleting an account
deletes its Keycloak user. It is not disabled.

The alternative was to disable the user and remove its Google link, which would have kept a way
back: an operator could re-enable it. It was turned down because a person who deletes their
account is asking for their data to be erased, and the Keycloak user is most of that data:
their name, their email address, their password hash, their Google link, their sessions. A
disabled user still holds all of it, indefinitely, for a restore nobody asked for. Nothing in
the app needs the user afterwards either; the app's own row is what the ledger points at.

Before this, deleting an account left the Keycloak user untouched, and that showed:

- The person could still sign in. Their next request found no account for their subject, and
  the app quietly made them a new, empty one. From their side, deleting the account looked like
  it had not worked.
- Their identity data stayed in Keycloak: name, email, password hash, Google link, sessions.
- Their sessions stayed alive until they expired, up to 30 days for a remembered one.

### What the person loses, and what stays

| Gone | Stays |
| --- | --- |
| Their name and email address on the app's row. | The row itself, marked deleted and anonymised. Every other member's balance is calculated from the expenses and settlements it took part in, so deleting the row would rewrite other people's ledgers. Those records now show a deleted account. |
| Their membership of every shared group. | The expenses and settlements they recorded, in the groups they were recorded in. Their personal group stays with the anonymised row: it has no balance and nobody to leave it to. |
| Their Keycloak user: login, password, profile, Google link. | The Keycloak subject (an opaque id) on the anonymised row, as a tombstone; see [When Keycloak cannot be reached](#when-keycloak-cannot-be-reached). It names nobody once the user it identified is gone. |
| Every Keycloak session: the web app's and any other device's. | |
| The web app's own session in the browser they deleted from. | |
| Linked banks, accounts, imported bank rows and unfiled receipt files. | Filed expenses lose their private bank-row link. Unremovable provider Items are recorded for administrator reconciliation. |
| Personal receipt files. | Shared receipt files and structured ledger/receipt history. File deletion jobs are saved in `BackgroundJob` with metadata removal and retried automatically. |

It cannot be undone. An admin creating a login with the same address, since registration is
closed, makes a new login and a new, empty account; it does not reach the old one.

Deleting is refused with `ACCOUNT_NOT_SETTLED` while any shared group's balance is not zero,
and then nothing changes in either place.

### How it is carried out

Before anonymisation, the app unlinks the account's banks and abandons pending links.
Provider failures leave the account active for retry; already unlinked banks stay removed.
Unreadable tokens or missing connectors leave credential-free provider cleanup records.
Personal receipt removals are queued atomically with anonymisation and performed after saving.
Backups expire according to the operator's configured policy; the application enforces no
fixed backup expiry. See [personal data and operational reconciliation](personal-data.md).

1. The app deletes its half, in one save. The row is anonymised and marked `Deleted`, its
   memberships end, and a `PendingLoginDeletion` row is written, all in the same transaction,
   so the login deletion is never owed without the account having gone, nor the other way
   round.
2. The same request then deletes the login, through Keycloak's admin API: it ends the user's
   sessions (`POST /users/{id}/logout`) and deletes the user (`DELETE /users/{id}`). On success
   the pending row is removed. This attempt waits at most ten seconds.
3. The web app signs the person out locally and shows the sign-in page with a note that the
   account and its sign-in were deleted. Locally only: the Keycloak sessions went with the
   user, and a Keycloak sign-out would only ask Keycloak to end a session it no longer has.

Deleting a Keycloak user removes its sessions and offline sessions, so step 2's sign-out is the
belt to that brace. It is the documented way to end sessions, and it runs first because after
the delete it would only answer 404. Either step finding no user counts as done, so a retry
after an unreported success is harmless.

### When Keycloak cannot be reached

The account is deleted regardless; it was saved before Keycloak was asked. What is left is a
login that should not exist, and two things keep that from becoming a silent mismatch:

- A durable retry. The `PendingLoginDeletion` row stays. `SweepPendingLoginDeletions` runs
  every five minutes and tries every row older than a minute again, until Keycloak confirms.
  Each failure is logged with the subject and the attempt count (a warning at first, an error
  from the third attempt on), and it never gives up, because giving up would leave the login
  standing for somebody who asked for it to go.
- The login is refused in the meantime. The anonymised row keeps its subject, so a sign-in
  with that login finds a deleted account rather than none. `UserProvisioner` refuses it with
  `403 ACCOUNT_DELETED`; it never provisions a fresh account in its place. The same refusal
  covers an access token issued before the deletion, which stays valid until it expires.

The person is not told their login still exists, because to them it does not: nothing will
sign in as it, and it is gone within minutes of Keycloak coming back.

### The Keycloak client it uses

The API never signs in as an administrator of the master realm. It uses `account-deletion`, a
confidential client in the `group-split` realm:

- client credentials only, with standard flow, implicit flow and direct access grants off;
- its service account holds `realm-management`'s `manage-users` and nothing else. That covers
  deleting a user and ending their sessions. `view-users` is not granted: the API never reads
  a user, and both calls it makes are `manage-users` operations;
- `kc-admin-api` is one of its default client scopes. Since Keycloak 26.8.2 the Admin API
  answers 401 to a token without that scope, whatever roles the caller holds;
- its secret is the `keycloak-account-deletion-secret` parameter.

It is defined in [`realms.json`](../src/GroupSplit.AppHost/Assets/keycloak/realms.json), so a
fresh realm imports it. A realm that already exists (production's, and every developer's,
which live on volumes and are never imported again) gets it from the `realm-settings` worker.
The worker creates the client when it is missing, as it is on every realm imported before the
client existed, and on every run holds it to the file: the flows above, the secret it was
given, and exactly the roles the file lists, revoking any added by hand, because the point of a
narrow client is that it stays narrow. So there is no manual step on an existing realm. The
API waits for that worker, so it never starts with a secret Keycloak does not know.

Locally the secret is generated and kept in the AppHost's user secrets. Deployed it is the
`KEYCLOAK_ACCOUNT_DELETION_SECRET` secret on the `production` environment; see
[Deployment parameters](deployment.md#deployment-parameters).

Rotating it is changing that secret and deploying. The worker compares the secret rather than
writing it blind, never logs it, and writes the new value to the client; then the API starts
with it. Between the worker and the API restarting, the old API cannot delete logins; anything
it tried is retried by the sweep.

### Accounts deleted before this

Accounts deleted before this change kept their Keycloak user and lost their subject here, so
nothing in the app records which login was theirs, and some of those people have signed in
since and own a fresh account. Those logins are not deleted automatically. Finding the ones
nobody uses is an operator's job at the admin console.

## Email

Keycloak sends the password reset and email verification mail, so it needs an SMTP relay.

Locally there is nothing to configure. The AppHost runs [Mailpit](https://mailpit.axllent.org/),
every message Keycloak sends lands in its inbox, and nothing leaves the machine. Open the inbox
from the `mailpit` resource in the Aspire dashboard. Mail is on locally, set with literal values
rather than parameters, because run mode mounts `realms.json` and Keycloak substitutes from the
container's own environment.

Deployed, the relay comes from the `production` GitHub environment. `SMTP_PASSWORD` is a
secret; the rest are variables:

| Name | Example | Required | Purpose |
| --- | --- | --- | --- |
| `SMTP_ENABLED` | `true` | no, defaults to `false` | The switch. `true` or `false`; anything else fails the publish rather than reading as off, so a typo cannot quietly switch mail off |
| `SMTP_HOST` | `smtp.resend.com` | when mail is on | Relay hostname |
| `SMTP_PORT` | `587` | no, defaults to `587` | Relay port. 587 is submission over STARTTLS, which is what the realm speaks. 465 wants implicit TLS, which is the realm's `ssl` flag, so it takes a change to `realms.json` as well |
| `SMTP_FROM` | `no-reply@example.com` | when mail is on | Sender address, on a domain the relay has verified. Defaults to `no-reply@group-split.invalid`; see below |
| `SMTP_USER` | `resend` | when mail is on | SMTP username |
| `SMTP_PASSWORD` | | when mail is on | SMTP password or API key |

With mail on, a missing host, sender, user or password fails the publish before anything is
built. The AppHost's `validate-smtp` pipeline step checks once the parameters are resolved, so
a publish from a laptop gets the same check, and the deploy workflow runs a cheaper copy of it
first. Nothing checks that the values describe a relay that works: wrong credentials pass, and
fail at the first send.

`SMTP_ENABLED` sets three values in `realms.json`: the relay's `auth` and `starttls`, and
`resetPasswordAllowed`, which decides whether the sign-in page offers "Forgot your password?".
A reset is a mail, so without a relay the form would accept an address and nothing would ever
arrive. With mail off the link is not shown, and somebody who has forgotten their password
signs in with Google, if it is on, or asks an operator to set a new one in the admin console.
Refusing to deploy password accounts without mail would block a deployment that otherwise
works for the sake of one link, so the link follows the mail instead. The realm worker is given
the same switch and applies `resetPasswordAllowed` to the existing realm on every deploy, so
turning mail on or off shows or hides the link without a realm reset. Locally the link is
there, and the mail lands in Mailpit.

The relay itself is not reconciled. The realm worker does not manage the `smtpServer` block, so
import writes it once, when the realm is created. On a realm that already exists, a new
`SMTP_HOST`, `SMTP_FROM` or credential changes the container's environment and not the realm,
and has to be set in the admin console as well (Realm settings, Email). That includes turning
mail on for a realm that was created with it off: the next deploy shows the reset link, and
the realm still has the empty relay it was imported with.

The realm does not require registrations to verify their address. A sender domain part way
through verification at the provider has every send rejected, and a verification requirement
would then strand users at their next login behind a mail that cannot arrive. Switch
`verifyEmail` on in `realms.json` once mail is flowing, if you want it at all.

Google sign-in follows the same shape. `GOOGLE_SIGN_IN_ENABLED`, a variable defaulting to
`false`, switches the provider on or off, and the secrets `GOOGLE_CLIENT_ID` and
`GOOGLE_CLIENT_SECRET` are required when it is on, checked by the `validate-google-sign-in`
step. Like the relay, the switch, client ID and secret reach the realm through import alone;
on a realm that already exists, change them under Identity providers in the admin console. The
parts of the provider the worker does hold are in
[the Google first sign-in](#which-account-a-first-google-sign-in-lands-in).

### Checking Google and other external sign-ins

The browser tests in `GoogleFirstSignInTest` start at `/login`, click a visible provider
button, authenticate with a temporary OIDC provider and follow the broker callback back to
the app. That provider copies Google's live verified-email and first-login settings. The
tests cover first linking, a returning linked user on a phone, unverified email rejection,
and refusal to link an unrelated address. The temporary provider and realm are removed
after each test. No real Google account or external credentials are used by this suite.

A real Google acceptance check also needs the provider enabled in the existing realm and
the OAuth client configured in Google Cloud. Register the exact broker callback shown by
Keycloak, including scheme, hostname, port and path. In production it is
`https://<app-origin>/idp/realms/group-split/broker/google/endpoint`, not `/signin-oidc`.
Local Keycloak ports are normally dynamic, so register the current callback or use a stable
local endpoint before testing. Google requires an
[exact redirect URI match](https://developers.google.com/identity/protocols/oauth2/web-server).

Use an existing Group Split account whose address Google has verified. Check first sign-in,
returning sign-in, provider cancellation, and app sign-out. The browser should return to the
original local destination. App sign-out ends the Keycloak session; it does not sign out of
the person's Google account.

Other providers are configured in Keycloak, not as app-owned password or OAuth flows. Review
each provider's verified-email guarantee and first broker login flow before allowing account
linking. Disabling realm registration alone does not prevent a provider's default broker flow
from creating users. Only Google is configured in the shipped realm; the OIDC stand-in tests
the shared broker path without claiming every external provider has been configured.

Whichever relay you use, expect to prove you own the sender domain by adding the SPF and DKIM
records it gives you. Mail from an unverified sender is rejected or filed as spam.

### Why the variable names have to match

Publishing does not mount `realms.json` as a file. The Compose publisher inlines its text into
a Compose config's `content`, and Compose interpolates `${...}` inside that text against its
own environment file before Keycloak ever reads it. So every placeholder in `realms.json` has
to spell a name that file defines, which is the screaming-snake form of the Aspire parameter it
comes from: `smtp-from` pairs with `${SMTP_FROM}`, `web-hostname` with `${WEB_HOSTNAME}`,
`keycloak-account-deletion-secret` with `${KEYCLOAK_ACCOUNT_DELETION_SECRET}`. Locally
Keycloak substitutes from the container's environment instead, so a placeholder that names a
container variable rather than a parameter works on a laptop and comes out blank once
deployed.

A name Compose cannot resolve is replaced with a blank string, and nothing complains except a
warning in the deploy log. Keycloak validates the sender address while importing the realm and
refuses to start on one it cannot parse, an empty string included, so the sender has to
resolve to an address even when mail is off. That is why `smtp-from` defaults to
`no-reply@group-split.invalid` rather than to nothing; `.invalid` is reserved and never routes.
Other blanks are quieter. An empty `WEB_HOSTNAME` would have the first import store
`/signin-oidc` as the only redirect URI, and every sign-in would fail.

## Applying this to a realm that already exists

The `realm-settings` worker starts after Keycloak is ready, in development and in a deployment.
It reads `realms.json`, compares the managed settings, and updates only the values that differ,
so a second run with no changes makes no API update. It resolves the placeholders in what it
manages, and only those, in one pass before it writes anything; a variable it was not given
fails the run and is named, with every other missing one. It is given only the switches a
managed setting follows, such as `SMTP_ENABLED`, and never the relay's password. If Keycloak
never becomes ready, the worker fails and the deployment does not silently skip
reconciliation.

### Realm settings

The managed realm-level settings are the realm's display and theme, the registration and login
switches (the password reset link among them), password and brute-force policy, token
lifetimes, and SSO timeouts. They include the flow bindings: which flow runs a browser sign-in,
a registration, a direct grant, a password reset, a client's authentication, and a brokered
first sign-in. `realms.json` names Keycloak's built-in flows for each, so a binding re-pointed
at another flow, by hand or by a mistaken import, is pointed back. Only the binding is
reconciled, not the built-in flows themselves.

They also include the event settings: user and admin events on, kept for 90 days, and admin
events without the representation that was sent, because a representation can carry a client
secret or a user's initial password and the event store keeps it for the whole 90 days. See
[Sign-in and admin events](deployment.md#sign-in-and-admin-events) for where to read them.

### Where web-app may send a browser back to

The `web-app` client's `redirectUris`, `webOrigins` and post-logout redirect URIs are
reconciled, because a realm created while they were wildcards otherwise keeps them as
wildcards. `realms.json` writes them as `${WEB_HOSTNAME}/signin-oidc` and
`${WEB_HOSTNAME}/signout-callback-oidc`, with no web origins. Nothing else about `web-app` is
reconciled.

Deployed, `WEB_HOSTNAME` is the public origin, and Compose fills it into the imported file
itself. Locally, the AppHost sets it on Keycloak and on the worker to the web app's endpoint as
the browser sees it: HTTPS under every launch profile but the AppHost's plain `http` one, and
on `localhost` rather than the address containers use to reach the host, which a first-boot
import would otherwise have stored as a redirect URI no browser sends. The port is not fixed
(the AppHost tests choose their own on every run), so the worker applies it on every start,
not only the first. Keycloak refuses a
sign-in from any other origin, including the web app's plain HTTP endpoint when it also has
HTTPS. If the variable is missing, the worker fails rather than store the placeholder.

A realm with no `web-app` client fails the run and points at the realm reset. The worker does
not create it, because its redirect URIs are the environment's, and creating it would make the
worker a second importer.

### Retired command-line client

The `cli` client went with the command-line client in #536. New realms no longer create it,
and the worker deletes it from a realm that still has it, which ends any session signed in
through it. `retiredClients` in
[`realm-managed.json`](../src/GroupSplit.AppHost/Assets/keycloak/realm-managed.json) lists the
clients it deletes. MCP, which replaced the CLI, signs in through clients of its own; see
[mcp.md](mcp.md).

### Which account a first Google sign-in lands in

The `google` provider's `trustEmail`, its first broker login flow, and its essential-claim
filter are reconciled. The provider names one of two flows, picked by the sign-up switch:
`first broker login sign-up false` or `first broker login sign-up true`. The worker keeps
both in line on every run and only then points the provider at the one in use, so flipping
the switch never points Google at a flow that is not ready. A flow is rebuilt whole if it
differs at all.

With sign-up off, the flow runs two steps: find the account that holds the email Google sent,
then link to it. Before them there is no profile form, because the email field on that form
was what got looked up, and typing somebody else's address there linked your Google account to
theirs. The filter makes Keycloak refuse any Google ID token whose `email_verified` is not
`true`, so an address Google never checked cannot match an account either.

Linking on the address is safe only while nobody can create an account for an address they do
not own. With sign-up on, somebody could register `victim@example.com` with a password of
their own and wait for the victim's first Google sign-in to land in that account. So the
sign-up flow finds the account the same way and then asks for its password. The victim does
not know the squatter's password; they reset it by mail, which ends the squatter's. A
confirmation mail would not stop this, because the victim would accept a mail asking to link
"their" account.

The worker changes the realm and the provider in the order that never pairs open sign-up with
linking on the address: opening sign-up, it moves Google first; closing it, it closes sign-up
first.

A sign-in that arrives mid-rebuild meets a flow that is empty or short of its last step. It
ends with no account chosen and fails; it cannot land in the wrong account.

The provider's switch, client ID and secret stay with the container. A realm without a
`google` provider is not given one: its credentials are the container's, and a realm without
the provider has nobody signing in through it.

### The confidential clients

The worker owns two clients whole: `account-deletion` and `groupsplit-mcp-exchange`. Unlike
`web-app` they are created when the realm lacks them, and on every run they are held to the
file's flows, the deploy secret and at least the file's default client scopes.
`account-deletion` is also held to exactly the file's roles; why is under
[The Keycloak client it uses](#the-keycloak-client-it-uses).
`groupsplit-mcp-exchange` has no service account and so no roles, and is held instead to
standard token exchange being on and to its `api` audience mapper. Its secret is the
`mcp-exchange-client-secret` parameter, generated locally like the other one.

### What MCP needs

[`realm-managed.json`](../src/GroupSplit.AppHost/Assets/keycloak/realm-managed.json) holds
what the worker adds to every realm and the import never sees:

- the `mcp:read` and `mcp:write` client scopes, each with an audience mapper for
  `${MCP_RESOURCE}`, and `mcp:read` with a second one for `groupsplit-mcp-exchange`. Both are
  realm optional scopes, so a client an assistant registers may ask for them.
- the `groupsplit-staff-role` client scope, a realm default scope that maps the
  `groupsplit-staff` role.
- the anonymous Trusted Hosts client registration policy, which lets ChatGPT and Claude
  register themselves.

[mcp.md](mcp.md#keycloak-and-clients) explains why each one is set up the way it is.

They live outside `realms.json` because an import that finds `clientScopes` in a realm file
creates only those, without Keycloak's built-in `profile`, `roles` or `basic`, and one that
finds client registration policies under `components` creates only those, without the
defaults. The worker adds them to whatever the import made, so a fresh realm and an old one
end up the same. It creates a missing scope, holds the description, attributes and named
mappers of an existing one to the file, moves it into the right realm list, and adds the roles
it maps. Of the registration policies it touches only Trusted Hosts, and only the config
entries the file names.

The worker reads `MCP_RESOURCE` from the AppHost: the web app's `/mcp` route locally, and the
`mcp-resource` parameter when deployed.

The same file lists the clients the worker deletes; see
[Retired command-line client](#retired-command-line-client).

### Second factors

A password account can add a second factor in the account console (in the app, Settings, then "Manage
account", then "Signing in"). Keycloak offers three, and once one is set up, every sign-in with
the password asks for it:

- a code from an authenticator app;
- a passkey or security key, which the account console calls "Passkey";
- recovery codes, each good for one sign-in, for when the other two are lost.

Nobody is required to set one up. Keycloak's built-in browser flow asks for a second factor in
a conditional subflow, and only of an account that has configured one. The realm switches on
the code by default but leaves the other two off. The worker switches all three on, using the
list under `secondFactors` in `realm-managed.json`. It changes only the requirement of those
steps and leaves the rest of the built-in flow alone. `webAuthnPolicyRpEntityName` names the
realm "Group Split" in the browser's passkey prompt instead of "keycloak".

A Google sign-in does not reach that subflow, so Google accounts keep whatever Google itself
asks for. An account that has both a password and a linked Google sign-in is asked for its
second factor only when it signs in with the password.

A realm created before Keycloak 26.3 has a subflow named "Browser - Conditional OTP" that holds
only the code form. Keycloak refuses a step added to a built-in flow, so the worker logs a
warning naming the missing steps and carries on, and those realms offer the code alone.

**Losing the second factor.** With recovery codes set up, a person chooses "Try another way" on
the code page, signs in with one, and replaces the lost credential under "Signing in". Without
them, an operator removes the credential in the admin console (Users, the account, Credentials),
reached as described in
[Reaching the deployed admin console](deployment.md#reaching-the-deployed-admin-console).
Confirm the request from the account's own email address first, because removing the
credential leaves the password as the only check. The next sign-in asks for the password alone,
and the person can set up a new factor.

### The admin realm

When it is given `Realm__AdminConsoleUrl`, which only a deployment does, the worker sets the
`master` realm's frontend URL to it, so the admin console signs in through the SSH tunnel. See
[Reaching the deployed admin console](deployment.md#reaching-the-deployed-admin-console).

### What it does not manage

The worker does not manage SMTP settings, the rest of each client and provider, unmanaged
protocol mappers, other client scopes or registration policies, the clients assistants
register, the built-in authentication flows apart from the second-factor steps above, roles, or users.
Those stay with realm import and the seeder. The allowlists in
[`KeycloakRealmDefinition`](../src/GroupSplit.Keycloak/KeycloakRealmDefinition.cs) draw that
line.

### Resetting the local realm

To restore the complete local realm to its checked-in first-boot definition, use "Reset local
Keycloak realm" on the `realm-settings` resource in the Aspire dashboard. It runs the
`realm-reset` worker, which deletes the realm and its users, then restarts Keycloak and lets
`--import-realm` recreate clients, flows and the rest from `realms.json`. If the delete fails,
Keycloak is not restarted and the command says to read the `realm-reset` log. The demo
accounts go with the realm; start the seeder again to get them back. The command exists only
in local run mode. A deployed realm is never reset or imported again, which is what the worker
is for.

## Changing the realm

Before editing `realms.json`, decide how the change will reach the realms that already exist.

- A managed setting reaches every existing realm on its next start or deploy. Anything else
  reaches a fresh import and nothing else: reset the local realm to see it, and in production
  make the same change in the admin console, or add the setting to the allowlist in
  `KeycloakRealmDefinition`. Adding it there is checked: loading the definition fails when
  `realms.json` lacks a managed setting, client property, attribute or mapper.
- A managed authentication flow may hold only top-level authenticators with a requirement, no
  subflows and no authenticator configs. The worker rebuilds such a flow in a handful of calls;
  anything nested would take most of an importer.
- A new `${...}` placeholder has to name an Aspire parameter in screaming-snake form, and the
  parameter needs to be added to the deploy workflow's allowlist; see
  [Deployment parameters](deployment.md#deployment-parameters). If a managed setting uses it,
  set it on Keycloak with `WithRealmVariable` so the worker is handed the same value; Keycloak
  resolves it on a first-boot import and the worker on every start after, and the two must
  never disagree.
- The session timeouts move with the web app's cookie lifetime or not at all; see
  [How long a session lasts](deployment.md#how-long-a-session-lasts).

`RealmDefinitionTests` in `tests/GroupSplit.Seeder.Test/Realm` reads the file and holds it to
the rules above: no client accepts a wildcard redirect, Google links only on an address Google
verified, every flow binding is named and reconciled, the password reset follows the mail
switch. `RealmSettingsReconcilerTests` beside it covers the worker. The tests in
`tests/GroupSplit.AppHost.Test/Web` whose names start with `Realm` run the worker against a
real Keycloak. How to run each is in [testing.md](testing.md).

## Authentication review (November 2026)

- Keep Keycloak-hosted credential forms and authorization code with S256 PKCE. Do not replace
  them with app-owned password collection or Direct Grant; the
  [Keycloak OIDC guide](https://www.keycloak.org/securing-apps/oidc-layers) advises against that grant.
- Use one provider-independent session policy: a persistent app ticket with a 15-day
  sliding inactivity window and a 90-day absolute maximum. Match the realm's idle/max limits
  to those values. Disable Keycloak's optional remember-me checkbox; the realm worker
  reconciles the common settings on existing realms.
- Keep the existing antiforgery-protected POST sign-out, OIDC end-session redirect with an
  ID-token hint, and server-side token cleanup. This follows Keycloak's recommended standard
  logout flow. Logging out of Google itself is a separate provider session.
- Google and other brokered providers receive the same persistent app ticket at the OIDC
  callback, without a custom Keycloak authenticator, theme script, or preference cookie.
- Public sign-up remains disabled, including the existing Google link-only first-login flow.
  If opening registration later, use Keycloak's registration form, enable verified email,
  review abuse controls and explicitly decide whether Google may create users. Do not create
  a competing app registration endpoint.
- Consider a separate confidential web client in production: the BFF can protect a secret,
  while native clients must remain public. This needs secret provisioning and client
  reconciliation changes, so it is a separate deployment change.
- Consider OIDC back-channel logout if admin revocation must immediately remove local app
  tickets. The current API token checks/refresh path eventually detects revoked sessions;
  the local cookie is not a real-time view of Keycloak's session table.
- Build output currently reports existing security advisories for ASP.NET WebAssembly Server
  and Cryptography Pkcs/Xml packages at 10.0.12. Update those through a coordinated dependency
  patch rather than hiding the warnings.

Sources: [Keycloak session settings and Remember Me](https://www.keycloak.org/docs/latest/server_admin/),
[OIDC endpoints and logout](https://www.keycloak.org/securing-apps/oidc-layers),
[OAuth security BCP](https://www.rfc-editor.org/rfc/rfc9700.html), and
[Keycloak theme development](https://www.keycloak.org/docs/latest/server_development/).

### Persistence policy and standards

Default persistence is a deliberate Group Split usability policy, not a requirement of OAuth
or NIST. [RFC 9700](https://www.rfc-editor.org/rfc/rfc9700.html#section-4.14.2) recommends expiring
refresh tokens after inactivity and leaves durations to the authorization server. The realm
uses a 15-day idle limit and a 90-day maximum. Authenticated page visits and user activity
renew the app cookie for 15 days, without passing its original 90-day deadline. Renewal is
not left to the cookie handler's default halfway-through-the-window rule.

For long-lived Blazor circuits, an antiforgery-protected `/auth/session` POST touches token
management and renews the cookie in response to visible-page interaction or focus. Reports
are throttled to one per five minutes; they are not sent on a timer. An abandoned tab or a
SignalR reconnect does not continually renew the cookie. Token-store sliding retention uses
the same 15-day window. At the absolute deadline the app rejects the ticket and removes its
stored tokens. Authority revocation is still detected on token refresh, not instantly via
back-channel logout.

[NIST session guidance](https://pages.nist.gov/800-63-4/sp800-63b/session/) recommends against
persistent bearer session secrets. This convenience policy, including the selected 90-day
maximum, should not be described as strict NIST session-management conformance.

The stock Keycloak image remains in use. Keycloak's browser SSO cookie is separate from the
app cookie and can end when the browser closes. After restoring a browser, Group Split can
still open using its persistent cookie, while **Manage account** may require a new Keycloak
sign-in. This extra authentication was intentionally retained; no cookie-provider extension
or custom image is installed. Sensitive account changes remain subject to Keycloak's own
authentication/required-action controls.

Sign-out clears the local ticket and stored tokens and invokes OIDC logout. Existing tickets
without an explicit maximum inherit one anchored to their original issue time. Their next
authenticated visit adopts the new sliding policy. Disabling Keycloak remember-me can
invalidate sessions previously created with that flag; those users may need to sign in once
after deployment.


## Staff console access

The app's account menu offers **Staff console** at `/staff/tickets` only when the API confirms
that the current access token has the `groupsplit-staff` realm role. All `/staff` data
and mutation routes independently enforce that role. The console maintains the global
merchant directory and triages support tickets, with status history and staff-only notes.
Ordinary accounts keep their existing merchant and report visibility.

The first-boot realm import and the realm reconciliation worker ensure the
`groupsplit-staff` realm role exists, with no automatic user grants. Locally the seeder grants
it to `anabel@test.com`; nothing grants it in a deployment.
Assign it only to staff through **Users → Role mapping → Assign role**. Do not add it to
default roles. Ensure the clients' standard `roles` scope includes realm roles in the
access token (`realm_access.roles`). Sign out and back in to acquire the new grant.
Revocations take effect when the existing access token expires (five minutes by default).
Keycloak administrative roles alone do not grant application staff access.

Authorization lives at the HTTP boundary. `MerchantService` directory methods and
`SupportTicketService` validate and persist operations without inspecting roles.
Ticket edits use `UpdatedAt` as an optimistic concurrency token, so a stale staff edit
returns 409 instead of silently overwriting another operator's work. Internal notes are
never returned by the reporter's `/support-reports` endpoints.


The staff workspace has its own layout and sidebar. Tickets (`/staff/tickets`) and
merchants (`/staff/merchants`) are independent server-paged lists. Search, status,
priority, review filters, and page number are stored in query parameters. Record links
carry a validated return destination, so returning from a ticket or merchant preserves
the list context. Detail pages load by ID rather than searching through the current page.
Draft navigation is guarded; a successful merchant save returns directly to its directory.


Staff can change a merchant's name and image together. The editor previews uploads locally,
allows selecting a bundled logo, and can remove a logo to restore initials. PNG/JPEG source
images up to 5 MB are resized in the browser to at most 512 pixels, then uploaded as PNG
only when the merchant is saved. The API independently checks format, dimensions, and the
1 MB upload limit. Images use immutable random IDs in the configured object store under
`merchant-logos/`; failed merchant saves remove their new object. The object bucket stays
private. A read-only anonymous route serves these shared brand images through the existing
native API forwarder, so browser and native clients can render them without sharing tokens.
All upload and merchant-edit routes remain staff-only. Logos are shared app assets and do
not contain receipts or account data. Replacing a logo creates a new image URL, avoiding
stale cached images. Existing image versions remain immutable.


Staff activity entries older than seven days are hidden immediately and removed by an hourly cleanup in batches. Cleanup can be delayed while the API is unavailable.
Account views are not included. Ticket messages and status history are stored separately
and are not removed by this cleanup.
