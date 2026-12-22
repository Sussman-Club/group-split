using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

/// <summary>
/// Adds an <c>appUrl</c> to the records a tool returns, so an assistant can link the user
/// straight to the expense, group, inbox item or shareable link it just read or changed.
/// The API's responses carry ids and tokens only; the addresses are the web app's, which
/// the MCP server learns from <c>Mcp:AppUrl</c>. Without it, results pass through unchanged.
/// </summary>
public static class AppLinks
{
    private enum Kind
    {
        Expense,
        Group,
        ReceiptInbox,
        BankRow,
        JoinLink,
        GuestLink,
        SettlementRequest,
        StaffTicket,
        StaffUser,
        StaffMerchant,
        Notification
    }

    private static readonly Dictionary<string, Kind> Tools = new()
    {
        ["get_expense"] = Kind.Expense,
        ["create_expense"] = Kind.Expense,
        ["update_transaction"] = Kind.Expense,
        ["set_transaction_division_source"] = Kind.Expense,
        ["file_bank_row"] = Kind.Expense,
        ["link_bank_row"] = Kind.Expense,
        ["list_expenses"] = Kind.Expense,
        ["list_group_expenses"] = Kind.Expense,
        ["expense_shares"] = Kind.Expense,
        ["group_activity"] = Kind.Expense,
        ["list_settlements"] = Kind.Expense,
        ["get_group"] = Kind.Group,
        ["create_group"] = Kind.Group,
        ["rename_group"] = Kind.Group,
        ["list_groups"] = Kind.Group,
        ["set_group_archived"] = Kind.Group,
        ["set_group_default_split"] = Kind.Group,
        ["set_group_default_period"] = Kind.Group,
        ["set_group_default_currency"] = Kind.Group,
        ["join_group_by_link"] = Kind.Group,
        ["get_receipt_inbox_item"] = Kind.ReceiptInbox,
        ["save_receipt_inbox"] = Kind.ReceiptInbox,
        ["set_receipt_inbox_ignored"] = Kind.ReceiptInbox,
        ["file_receipt_inbox"] = Kind.ReceiptInbox,
        ["save_extracted_inbox_receipt"] = Kind.ReceiptInbox,
        ["list_receipt_inbox"] = Kind.ReceiptInbox,
        ["list_added_receipts"] = Kind.ReceiptInbox,
        ["list_ignored_receipts"] = Kind.ReceiptInbox,
        ["get_bank_row"] = Kind.BankRow,
        ["bank_inbox"] = Kind.BankRow,
        ["search_receipt_bank_rows"] = Kind.BankRow,
        ["create_group_join_link"] = Kind.JoinLink,
        ["list_group_join_links"] = Kind.JoinLink,
        ["issue_guest_link"] = Kind.GuestLink,
        ["add_group_guests"] = Kind.GuestLink,
        ["group_guests"] = Kind.GuestLink,
        ["create_settlement_request"] = Kind.SettlementRequest,
        ["get_settlement_request"] = Kind.SettlementRequest,
        ["record_settlement_request_repayment"] = Kind.SettlementRequest,
        ["staff_tickets"] = Kind.StaffTicket,
        ["staff_ticket"] = Kind.StaffTicket,
        ["staff_update_ticket"] = Kind.StaffTicket,
        ["staff_users"] = Kind.StaffUser,
        ["staff_user"] = Kind.StaffUser,
        ["staff_merchants"] = Kind.StaffMerchant,
        ["staff_merchant"] = Kind.StaffMerchant,
        ["staff_create_merchant"] = Kind.StaffMerchant,
        ["staff_update_merchant"] = Kind.StaffMerchant,
        ["list_notifications"] = Kind.Notification,
    };

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, ct) =>
        {
            var result = await next(context, ct);
            var appUrl = context.Services?.GetService<IConfiguration>()?["Mcp:AppUrl"]?.TrimEnd('/');
            if (result.IsError == true || string.IsNullOrEmpty(appUrl) || context.Params?.Name is not { } name || !Tools.TryGetValue(name, out var kind))
            {
                return result;
            }

            var groupArgument = context.Params.Arguments?.TryGetValue("groupId", out var g) == true && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
            foreach (var block in result.Content.OfType<TextContentBlock>())
            {
                JsonNode? json;
                try
                {
                    json = JsonNode.Parse(block.Text);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (Annotate(json, kind, appUrl, groupArgument))
                {
                    block.Text = json!.ToJsonString();
                }
            }

            if (result.StructuredContent is { } structured)
            {
                var node = JsonNode.Parse(structured.GetRawText());
                if (Annotate(node, kind, appUrl, groupArgument))
                {
                    result.StructuredContent = JsonSerializer.SerializeToElement(node);
                }
            }

            return result;
        };

    // Only the records the tool returns: the top-level object, a list's elements, or a
    // page's items. Nested records belong to some other kind and are left alone.
    private static bool Annotate(JsonNode? node, Kind kind, string appUrl, string? groupArgument)
    {
        var records = node switch
        {
            JsonArray array => array.OfType<JsonObject>(),
            JsonObject page when page["items"] is JsonArray items => items.OfType<JsonObject>(),
            JsonObject single => [single],
            _ => []
        };
        var changed = false;
        foreach (var record in records)
        {
            if (PathOf(record, kind, groupArgument) is { } path)
            {
                record["appUrl"] = $"{appUrl}/{path}";
                changed = true;
            }
        }
        return changed;
    }

    private static string? PathOf(JsonObject record, Kind kind, string? groupArgument)
    {
        string? Text(string property) => record[property] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0
            ? Uri.EscapeDataString(text) : null;

        return kind switch
        {
            Kind.Expense when Text("id") is { } id && (Text("groupId") ?? groupArgument) is { } group => $"groups/{group}/activity?expense={id}",
            Kind.Group when (record.ContainsKey("groupId") ? Text("groupId") : Text("id")) is { } id => $"groups/{id}",
            Kind.ReceiptInbox when Text("id") is { } id => $"inbox/receipts/{id}",
            Kind.BankRow when Text("id") is { } id => $"inbox/bank/{id}",
            Kind.JoinLink when Text("token") is { } token => $"join/{token}",
            Kind.GuestLink when Text("token") is { } token => $"claim/{token}",
            Kind.SettlementRequest when Text("token") is { } token => $"settlement-requests/{token}",
            Kind.StaffTicket when Text("id") is { } id => $"staff/tickets/{id}",
            Kind.StaffUser when Text("id") is { } id => $"staff/users/{id}",
            Kind.StaffMerchant when Text("id") is { } id => $"staff/merchants/{id}",
            // The API already says where each one opens; a path of its own, never another site.
            Kind.Notification when record["route"] is JsonValue value && value.TryGetValue<string>(out var route)
                && route.StartsWith('/') && !route.StartsWith("//") => route[1..],
            _ => null
        };
    }
}
