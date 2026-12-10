---
name: household-summary
description: Summarize a Group Split group's spending, paid amounts and personal shares for a local calendar month.
---

# Household summary

Use the connected Group Split MCP server. Identify the group, month and time zone; use `list_groups` if needed and ask rather than guessing. Call `household_summary` with `groupId`, `year`, `month` and a time-zone ID such as `America/New_York`. To report another member's paid amount and share, add their user id as `memberId`; find it with `group_members`.

State the month and time zone. Show spending, the paid amount and the share (the caller's, or the member's when `memberId` was given) separately for each currency; do not add currencies. Explain that settlements are excluded. Distinguish an empty result from an error. This workflow is read-only.
