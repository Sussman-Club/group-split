using System.ComponentModel;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class RecurringExpenseTools
{
    [McpServerTool(Name = "list_recurring_expenses", ReadOnly = true, Destructive = false, Idempotent = true), Description("List a group's repeating expenses that have not been stopped, the next due first. Each says its next day, whether it is paused, and why its next day could not be created when something is in the way (problem). When the payer has a bank linked, lastOccurrence.bankCheck says whether its charge was matched (Confirmed: the expense took the bank's date and amount) and notSeen names the latest occurrence with no charge within seven days of its day; pausedForNoCharge means two in a row had none and the app paused it. previousAmount is set when a fixed price changed at the bank; details.amount is the new one. fromBank means the app found it in the bank: each expense is filed when its charge arrives, none ahead of it, from any member's bank with that member as the payer, and nextOn is when the next charge is expected. One charge of several times the usual amount pays that many months at once. missedOn is the expected day of a charge that did not come; two in a row pause it.")]
    public static Task<ICollection<RecurringExpenseResponse>> ListRecurringExpenses(Recurring_expensesClient client, Guid groupId, CancellationToken ct = default) =>
        client.GetRecurringExpensesAsync(groupId, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "create_recurring_expense", ReadOnly = false, Destructive = false, Idempotent = false), Description("Set up an expense that repeats weekly, monthly or yearly from startsOn. Each occurrence becomes an ordinary expense on its day, with source Schedule. A startsOn in the past only fixes the day; nothing before today is created. A startsOn of today creates today's expense straight away. Fields mean what they mean on create_expense. Confirm the amount, payer and split with the user first.")]
    public static Task<RecurringExpenseResponse> CreateRecurringExpense(Recurring_expensesClient client, RecurringExpenseRequest recurring, CancellationToken ct = default) =>
        client.CreateRecurringExpenseAsync(recurring, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "repeat_expense", ReadOnly = false, Destructive = false, Idempotent = false), Description("Make an existing expense repeat: the same group, payer, category, split and amount, from the occurrence after it. Pass from as the expense's day in the user's time zone when it was entered near midnight.")]
    public static Task<RecurringExpenseResponse> RepeatExpense(Recurring_expensesClient client, Guid expenseId, RepeatFrequency frequency, DateOnly? from = null, CancellationToken ct = default) =>
        client.RepeatExpenseAsync(expenseId, new RepeatExpenseRequest(frequency, from), ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "update_recurring_expense", ReadOnly = false, Destructive = false, Idempotent = true), Description("Change a repeating expense. Send its complete details (start from list_recurring_expenses' details). Only occurrences still to come change; created expenses are edited as expenses. The group cannot change.")]
    public static Task<RecurringExpenseResponse> UpdateRecurringExpense(Recurring_expensesClient client, Guid recurringExpenseId, RecurringExpenseRequest recurring, CancellationToken ct = default) =>
        client.UpdateRecurringExpenseAsync(recurringExpenseId, recurring, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "set_recurring_expense_paused", ReadOnly = false, Destructive = false, Idempotent = true), Description("Pause or resume a repeating expense. Days that pass while it is paused are not created later.")]
    public static Task<RecurringExpenseResponse> SetRecurringExpensePaused(Recurring_expensesClient client, Guid recurringExpenseId, bool paused, CancellationToken ct = default) =>
        paused ? client.PauseRecurringExpenseAsync(recurringExpenseId, ct) : client.ResumeRecurringExpenseAsync(recurringExpenseId, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "stop_recurring_expense", ReadOnly = false, Destructive = true, Idempotent = true), Description("Stop a repeating expense for good, after the user confirms. Expenses it already created stay, and the expenses up to today no longer count when the app looks for repeating charges in the bank.")]
    public static async Task StopRecurringExpense(Recurring_expensesClient client, Guid recurringExpenseId, CancellationToken ct = default) =>
        await client.StopRecurringExpenseAsync(recurringExpenseId, ct);
}
