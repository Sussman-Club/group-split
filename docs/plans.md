# Plans

An account is on one of two plans. Free covers groups, expenses, balances, settling up, invitations and the MCP connector. Connected adds bank sync and receipt reading, the two features that cost the most to run (Plaid per linked institution, the model per receipt). Suggestions for filing an expense also call a model, and stay on both plans under their own daily limit. The plan belongs to the account doing the linking or the reading, never to a group, so nobody invited into a group needs a plan to take part.

Payments are not built yet ([#588](https://github.com/Sussman-Club/group-split/issues/588)), so every Connected plan today is complimentary: staff gave it, and nobody pays for it. Limits on linked institutions and receipt readings come later, once the Plaid figures in #587 set them.

## What is checked

The API checks the plan. Hiding a button in a client does not count.

| Action | On Free |
| --- | --- |
| `POST /bank-connections/link-token` for a new bank | `403 CONNECTED_PLAN_REQUIRED` |
| `POST /bank-connections/link-token` naming a connection (signing in to it again) | allowed |
| Reading a receipt: draft, attachment or inbox | `403 CONNECTED_PLAN_REQUIRED`, before anything is sent to the model |
| Importing a receipt file into the inbox | the file is stored unread, with `CONNECTED_PLAN_REQUIRED` as the reason |
| Syncing, unlinking and filing rows from banks already linked | allowed |

An account that goes back to Free keeps everything it already has. Its banks stay linked and keep syncing, and it can still sign in to them again or remove them. What to do with the syncing of an account that stays on Free is still to be decided, together with the limits.

A plan with an end date stops counting at that moment. No job has to run: every check compares `PlanEndsAt` with the current time.

## Where it is stored

Three columns on `User`: `PlanKind` (`Free` or `Connected`), `PlanEndsAt` (null for no end) and `PlanReason`. The `AccountPlans` migration put every account that had signed in before plans existed on a complimentary Connected plan with no end, with the reason "Had an account before plans". Guests and deleted accounts stay on Free.

`GET /users/me` returns the caller's plan as `plan: { kind, complimentary, endsAt }`. The app shows it in Settings, above the linked banks.

## Giving a plan

Staff give and take back a complimentary plan with the `staff_grant_plan` and `staff_revoke_plan` MCP tools, or the routes behind them:

```http
PUT /staff/users/{id}/plan
{ "until": "2027-06-30T00:00:00Z", "reason": "Family" }

DELETE /staff/users/{id}/plan
```

`until` is optional; without it the plan lasts until it is revoked. It is an instant rather than a day: midnight UTC on 30 June is still the evening of the 29th in the Americas. `reason` is required, up to 200 characters. A grant replaces whatever plan the account had. Both actions are recorded in staff activity under `Users`, and `GET /staff/users/{id}` shows the account's current plan and the reason for it. Staff activity is deleted after seven days, and with it who gave the plan; the reason stays with the account until the plan changes or the account is deleted.

## Development and tests

`Plans:NewAccountsConnected` gives every new account a complimentary Connected plan. It is on in the API's `appsettings.Development.json` and in both API test hosts, and off in production, where a new account starts on Free. The seeder puts the demo accounts on Connected too.
