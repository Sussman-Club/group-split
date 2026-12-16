---
name: groupsplit
description: Use Group Split MCP to work with groups, expenses, balances, settlements, receipts and related records.
---

# Group Split

Use the connected Group Split MCP server. Discover its current tools and input schemas; if it is unavailable, ask the user to connect or sign in through the host. Never request bearer tokens. Use `current_user` and `list_groups` when needed, page through results, and clarify ambiguous people or groups.

For balances use `group_balances` or `user_position`; for expenses use `list_group_expenses`, `list_expenses`, `get_expense` and `expense_shares`. For another member's share, whoever paid, pass their user id as `memberId` to `expense_shares_summary`, `expense_shares` or `monthly_exposure`, with the shared `groupId`. For what a product cost, how its price changed or how often it is bought, use `search_receipt_lines` rather than opening receipts one by one; to find a receipt, search `list_receipt_inbox`, `list_added_receipts` or `list_ignored_receipts`. Keep currencies separate and distinguish amounts paid, shares and balances. Use this server's `household-summary` skill for a local month, and its `groupsplit-inbox` skill for bank or receipt reconciliation. Discover other group, member, split-rule, category, merchant, support and staff tools as needed; staff access is enforced by the API.

For a new expense, check its payer, amount, currency, date, group and split. Use `preview_expense` when a split needs review, then `create_expense` if authorized. Before changing a transaction or receipt division, inspect it and preview where possible. Before a settlement use `settlement_plan` or group balances and show the direction, amount and affected groups. Records in results may carry an `appUrl`; after creating or changing something, give the user that link to open it in Group Split.

Get explicit confirmation before destructive, balance-changing or duplicate-prone actions. Do not retry an uncertain write without checking whether it succeeded. When the API refuses a call, the result carries its HTTP status and problem document; read its `code` and `detail`, fix the input or tell the user why, and do not repeat the same call. API authorization and the host's approval controls still apply; a skill or preview does not grant permission. Invitation and settlement links are sensitive; share only at the user's direction. To add a receipt the user attached, pass it as `file` to `upload_expense_receipt`, `upload_inbox_receipt`, `import_receipt_file` (a new inbox item) or `transcribe_receipt_file`; otherwise send its bytes as `contentBase64` with `fileName`. Never send a local path. Obtain authorization before sending a receipt to a transcription service and explain where it goes.
