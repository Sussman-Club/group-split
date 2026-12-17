using System.ComponentModel;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class ReceiptTools
{
    [McpServerTool(Name = "get_receipt", ReadOnly = true, Destructive = false, Idempotent = true), Description("Get an expense's saved itemized receipt.")]
    public static Task<ReceiptResponse> GetReceipt(ReceiptsClient client, Guid expenseId, CancellationToken ct = default) =>
        client.GetReceiptAsync(expenseId, ct);

    [McpServerTool(Name = "list_receipt_inbox", ReadOnly = true, Destructive = false, Idempotent = true), Description("List your pending receipt inbox items, newest first, 25 per page. search matches the merchant, expense or a line name; from and to bound the purchase date.")]
    public static async Task<ReceiptInboxPage> ListReceiptInbox(ReceiptsClient client, string? search = null, DateOnly? from = null, DateOnly? to = null, int page = 1, CancellationToken ct = default) =>
        ReceiptInboxPage.Of(await client.ListReceiptInboxAsync(ct), search, from, to, page);

    [McpServerTool(Name = "search_receipt_lines", ReadOnly = true, Destructive = false, Idempotent = true), Description("Find receipt lines by product name across the itemized receipts on expenses you can open and in your receipt inbox, newest first, 100 per page. Each match has its quantity, unit price, total, date, merchant and expense; totals per currency cover every match. Use it for what something cost, how the price changed, where it is cheaper and how often it is bought.")]
    public static Task<ReceiptLineSearchResponse> SearchReceiptLines(ReceiptsClient client, string search, Guid? groupId = null, Guid? merchantId = null, DateTimeOffset? from = null, DateTimeOffset? to = null, int page = 1, CancellationToken ct = default) =>
        client.SearchReceiptLinesAsync(search, groupId, merchantId, from, to, Math.Max(1, page), 100, ct);

    [McpServerTool(Name = "get_receipt_inbox_item", ReadOnly = true, Destructive = false, Idempotent = true), Description("Inspect one of your receipt inbox items.")]
    public static Task<ReceiptInboxResponse> GetReceiptInboxItem(ReceiptsClient client, Guid receiptId, CancellationToken ct = default) =>
        client.GetReceiptInboxAsync(receiptId, ct);

    [McpServerTool(Name = "receipt_inbox_matches", ReadOnly = true, Destructive = false, Idempotent = true), Description("Find possible expenses matching a receipt inbox item.")]
    public static Task<ICollection<ReceiptExpenseCandidate>> ReceiptInboxMatches(ReceiptsClient client, Guid receiptId, CancellationToken ct = default) =>
        client.MatchReceiptInboxAsync(receiptId, ct);

    [McpServerTool(Name = "preview_receipt_division", ReadOnly = true, Destructive = false, Idempotent = true), Description("Preview the division of an expense by its itemized receipt without saving changes.")]
    public static Task<ReceiptDivisionResponse> PreviewReceiptDivision(ReceiptsClient client, Guid expenseId, CancellationToken ct = default) =>
        client.PreviewReceiptDivisionAsync(expenseId, ct);

    [McpServerTool(Name = "expense_receipts", ReadOnly = true, Destructive = false, Idempotent = true), Description("List receipt attachments for an expense you can access.")]
    public static Task<ICollection<ReceiptAttachmentResponse>> ExpenseReceipts(ReceiptsClient client, Guid expenseId, CancellationToken ct = default) =>
        client.GetReceiptAttachmentsAsync(expenseId, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "upload_expense_receipt", ReadOnly = false, Destructive = false, Idempotent = false), Description("Attach a JPEG, PNG, WebP or PDF receipt to an expense. Supply the file the user attached as file, or its bytes as base64 in contentBase64 with fileName; never a local path. Maximum file size is 10 MiB.")]
    [McpMeta("openai/fileParams", JsonValue = """["file"]""")]
    public static async Task<ReceiptAttachmentResponse> UploadExpenseReceipt(ReceiptsClient client, IHttpClientFactory clients, Guid expenseId, AttachedFile? file = null, string? fileName = null, string? contentBase64 = null, CancellationToken ct = default)
    {
        var content = await ReceiptFiles.Read(clients, fileName, contentBase64, file, ct);
        await using var stream = new MemoryStream(content.Bytes, writable: false);
        return await client.UploadReceiptAttachmentAsync(expenseId, new FileParameter(stream, content.FileName, content.ContentType), ct);
    }

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "upload_inbox_receipt", ReadOnly = false, Destructive = false, Idempotent = false), Description("Attach a JPEG, PNG, WebP or PDF file to an existing receipt inbox item. Supply the file the user attached as file, or its bytes as base64 in contentBase64 with fileName; never a local path. Maximum file size is 10 MiB.")]
    [McpMeta("openai/fileParams", JsonValue = """["file"]""")]
    public static async Task<ReceiptAttachmentResponse> UploadInboxReceipt(ReceiptsClient client, IHttpClientFactory clients, Guid receiptId, AttachedFile? file = null, string? fileName = null, string? contentBase64 = null, CancellationToken ct = default)
    {
        var content = await ReceiptFiles.Read(clients, fileName, contentBase64, file, ct);
        await using var stream = new MemoryStream(content.Bytes, writable: false);
        return await client.UploadInboxReceiptFileAsync(receiptId, new FileParameter(stream, content.FileName, content.ContentType), ct);
    }

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "import_receipt_file", ReadOnly = false, Destructive = false, Idempotent = false), Description("Put a JPEG, PNG, WebP or PDF receipt into the receipt inbox as a new item, read and checked for duplicates the same way the browser importer's are. Supply the file the user attached as file, or its bytes as base64 in contentBase64 with fileName; never a local path. Maximum file size is 10 MiB.")]
    [McpMeta("openai/fileParams", JsonValue = """["file"]""")]
    public static async Task<ReceiptImportResponse> ImportReceiptFile(ReceiptsClient client, IHttpClientFactory clients, AttachedFile? file = null, string? fileName = null, string? contentBase64 = null, CancellationToken ct = default)
    {
        var content = await ReceiptFiles.Read(clients, fileName, contentBase64, file, ct);
        await using var stream = new MemoryStream(content.Bytes, writable: false);
        return await client.ImportInboxReceiptAsync(new FileParameter(stream, content.FileName, content.ContentType), ct);
    }

    [McpServerTool(Name = "download_expense_receipt", ReadOnly = true, Destructive = false, Idempotent = true), Description("Open an accessible expense receipt attachment. An image comes back as image content and any other file as an embedded resource. Maximum file size is 10 MiB.")]
    public static Task<ContentBlock> DownloadExpenseReceipt(IHttpClientFactory clients, Guid expenseId, Guid attachmentId, CancellationToken ct = default) =>
        DownloadReceipt(clients, $"transactions/{expenseId:D}/receipt-attachments/{attachmentId:D}", ct);

    [McpServerTool(Name = "download_inbox_receipt", ReadOnly = true, Destructive = false, Idempotent = true), Description("Open one of your receipt inbox attachments. An image comes back as image content and any other file as an embedded resource. Maximum file size is 10 MiB.")]
    public static Task<ContentBlock> DownloadInboxReceipt(IHttpClientFactory clients, Guid receiptId, Guid attachmentId, CancellationToken ct = default) =>
        DownloadReceipt(clients, $"receipts/inbox/{receiptId:D}/files/{attachmentId:D}", ct);

    [McpServerTool(Name = "transcribe_expense_receipt", ReadOnly = false, Destructive = false, Idempotent = true), Description("Extract draft receipt details from an existing expense attachment without saving the draft.")]
    public static Task<ReceiptTranscriptionResponse> TranscribeExpenseReceipt(ReceiptsClient client, Guid expenseId, Guid attachmentId, CancellationToken ct = default) =>
        client.TranscribeReceiptAttachmentAsync(expenseId, attachmentId, ct);

    [McpServerTool(Name = "transcribe_inbox_receipt", ReadOnly = false, Destructive = false, Idempotent = true), Description("Extract draft receipt details from an inbox attachment without saving the draft.")]
    public static Task<ReceiptDraftResponse> TranscribeInboxReceipt(ReceiptsClient client, Guid receiptId, Guid attachmentId, CancellationToken ct = default) =>
        client.TranscribeInboxReceiptAsync(receiptId, attachmentId, ct);

    [McpServerTool(Name = "transcribe_receipt_file", ReadOnly = false, Destructive = false, Idempotent = false), Description("Extract a draft receipt from a JPEG, PNG, WebP or PDF without saving it. The file is sent to the configured transcription service. Supply the file the user attached as file, or its bytes as base64 in contentBase64 with fileName; never a local path. Maximum file size is 10 MiB.")]
    [McpMeta("openai/fileParams", JsonValue = """["file"]""")]
    public static async Task<ReceiptDraftResponse> TranscribeReceiptFile(ReceiptsClient client, IHttpClientFactory clients, AttachedFile? file = null, string? fileName = null, string? contentBase64 = null, CancellationToken ct = default)
    {
        var content = await ReceiptFiles.Read(clients, fileName, contentBase64, file, ct);
        await using var stream = new MemoryStream(content.Bytes, writable: false);
        return await client.TranscribeReceiptDraftAsync(new FileParameter(stream, content.FileName, content.ContentType), ct);
    }

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "save_receipt", ReadOnly = false, Destructive = true, Idempotent = false), Description("Replace an expense's complete itemized receipt after user confirmation. This may recalculate shares and change group balances.")]
    public static Task<ReceiptResponse> SaveReceipt(ReceiptsClient client, Guid expenseId, SaveReceiptRequest receipt, CancellationToken ct = default) =>
        client.SaveReceiptAsync(expenseId, receipt, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "set_receipt_item_rule", ReadOnly = false, Destructive = true, Idempotent = false), Description("Set or clear an itemized receipt line's split rule after user confirmation. This may recalculate shares and change group balances.")]
    public static Task<ReceiptResponse> SetReceiptItemRule(ReceiptsClient client, Guid expenseId, Guid itemId, Guid? splitRuleVersionId = null, CancellationToken ct = default) =>
        client.SetReceiptItemRuleAsync(expenseId, itemId, new SetReceiptItemRuleRequest { SplitRuleVersionId = splitRuleVersionId }, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "update_receipt_item", ReadOnly = false, Destructive = true, Idempotent = false), Description("Change only specified fields of a receipt item after user confirmation. Changes may recalculate expense shares and group balances. Use clear flags to remove optional fields.")]
    public static Task<ReceiptResponse> UpdateReceiptItem(ReceiptsClient client, Guid expenseId, Guid itemId, ReceiptItemEdit edit, CancellationToken ct = default)
    {
        if ((edit.Description is not null && edit.ClearDescription) || (edit.TaxRate is not null && edit.ClearTaxRate) || (edit.IsTaxable is not null && edit.ClearIsTaxable) || (edit.SplitRuleVersionId is not null && edit.ClearSplitRule))
        {
            throw new ArgumentException("Contradictory receipt item edit options.", nameof(edit));
        }

        var patch = new JsonPatchDocument<ReceiptItemPatch>();
        if (edit.Name is not null)
        {
            patch.Replace(x => x.Name, edit.Name);
        }

        if (edit.Description is not null || edit.ClearDescription)
        {
            patch.Replace(x => x.Description, edit.ClearDescription ? null : edit.Description);
        }

        if (edit.UnitPrice is not null)
        {
            patch.Replace(x => x.UnitPrice, edit.UnitPrice.Value);
        }

        if (edit.Quantity is not null)
        {
            patch.Replace(x => x.Quantity, edit.Quantity.Value);
        }

        if (edit.TotalPrice is not null)
        {
            patch.Replace(x => x.TotalPrice, edit.TotalPrice.Value);
        }

        if (edit.TaxAmount is not null)
        {
            patch.Replace(x => x.TaxAmount, edit.TaxAmount.Value);
        }

        if (edit.TaxRate is not null || edit.ClearTaxRate)
        {
            patch.Replace(x => x.TaxRate, edit.ClearTaxRate ? null : edit.TaxRate);
        }

        if (edit.IsTaxable is not null || edit.ClearIsTaxable)
        {
            patch.Replace(x => x.IsTaxable, edit.ClearIsTaxable ? null : edit.IsTaxable);
        }

        if (edit.SplitRuleVersionId is not null || edit.ClearSplitRule)
        {
            patch.Replace(x => x.SplitRuleVersionId, edit.ClearSplitRule ? null : edit.SplitRuleVersionId);
        }

        if (patch.Operations.Count == 0)
        {
            throw new ArgumentException("Specify at least one change.", nameof(edit));
        }

        return client.PatchReceiptItemAsync(expenseId, itemId, patch, ct);
    }

    [McpServerTool(Name = "suggest_receipt_filing", ReadOnly = true, Destructive = false, Idempotent = true), Description("Suggest a destination for receipt details without filing them.")]
    public static Task<FilingDestinationSuggestion> SuggestReceiptFiling(ReceiptsClient client, SuggestReceiptFilingRequest request, CancellationToken ct = default) => client.SuggestReceiptFilingAsync(request, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "divide_by_receipt", ReadOnly = false, Destructive = true, Idempotent = false), Description("Replace an expense's shares with its itemized receipt division. Preview and obtain user confirmation first; group balances will change.")]
    public static Task<ReceiptDivisionResponse> DivideByReceipt(ReceiptsClient client, Guid expenseId, CancellationToken ct = default) =>
        client.DivideByReceiptAsync(expenseId, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "delete_receipt", ReadOnly = false, Destructive = true, Idempotent = false), Description("Delete the itemized receipt after user confirmation. The expense shares remain.")]
    public static async Task DeleteReceipt(ReceiptsClient client, Guid expenseId, CancellationToken ct = default) =>
        await client.DeleteReceiptAsync(expenseId, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "delete_receipt_attachment", ReadOnly = false, Destructive = true, Idempotent = false), Description("Permanently delete an expense's receipt file after user confirmation.")]
    public static Task DeleteReceiptAttachment(ReceiptsClient client, Guid expenseId, Guid attachmentId, CancellationToken ct = default) => client.DeleteReceiptAttachmentAsync(expenseId, attachmentId, ct);

    [McpServerTool(Name = "list_added_receipts", ReadOnly = true, Destructive = false, Idempotent = true), Description("List receipts already added to expenses, newest first, 25 per page. search matches the merchant, expense or a line name; from and to bound the purchase date.")]
    public static async Task<ReceiptInboxPage> ListAddedReceipts(ReceiptsClient client, string? search = null, DateOnly? from = null, DateOnly? to = null, int page = 1, CancellationToken ct = default) =>
        ReceiptInboxPage.Of(await client.ListAddedReceiptInboxAsync(ct), search, from, to, page);

    [McpServerTool(Name = "list_ignored_receipts", ReadOnly = true, Destructive = false, Idempotent = true), Description("List ignored receipt inbox items, newest first, 25 per page. search matches the merchant, expense or a line name; from and to bound the purchase date.")]
    public static async Task<ReceiptInboxPage> ListIgnoredReceipts(ReceiptsClient client, string? search = null, DateOnly? from = null, DateOnly? to = null, int page = 1, CancellationToken ct = default) =>
        ReceiptInboxPage.Of(await client.ListIgnoredReceiptInboxAsync(ct), search, from, to, page);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "set_receipt_inbox_ignored", ReadOnly = false, Destructive = false, Idempotent = true), Description("Ignore or restore one of your receipt inbox items.")]
    public static Task SetReceiptInboxIgnored(ReceiptsClient client, Guid receiptId, bool ignored, CancellationToken ct = default) => ignored ? client.IgnoreInboxReceiptAsync(receiptId, ct) : client.RestoreInboxReceiptAsync(receiptId, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "save_receipt_inbox", ReadOnly = false, Destructive = false, Idempotent = true), Description("Update a receipt inbox item's draft details.")]
    public static Task<ReceiptInboxResponse> SaveReceiptInbox(ReceiptsClient client, Guid receiptId, SaveReceiptInboxRequest receipt, CancellationToken ct = default) => client.SaveReceiptInboxAsync(receiptId, receipt, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "file_receipt_inbox", ReadOnly = false, Destructive = false, Idempotent = false), Description("File a receipt inbox item as an expense using the requested details after reviewing possible matches to avoid duplicates.")]
    public static Task<ReceiptInboxResponse> FileReceiptInbox(ReceiptsClient client, Guid receiptId, FileReceiptInboxRequest request, CancellationToken ct = default) => client.FileReceiptInboxAsync(receiptId, request, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "delete_receipt_inbox", ReadOnly = false, Destructive = true, Idempotent = false), Description("Permanently delete a receipt inbox item after user confirmation.")]
    public static Task DeleteReceiptInbox(ReceiptsClient client, Guid receiptId, CancellationToken ct = default) => client.DeleteReceiptInboxAsync(receiptId, ct);

    [McpServerTool(Name = "suggest_receipt_inbox_filings", ReadOnly = true, Destructive = false, Idempotent = true), Description("Suggest filing destinations for receipt inbox items without saving changes.")]
    public static Task<ICollection<ReceiptInboxSuggestion>> SuggestReceiptInboxFilings(ReceiptsClient client, ReceiptInboxSuggestionsRequest request, CancellationToken ct = default) => client.SuggestReceiptInboxFilingsAsync(request, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "save_extracted_inbox_receipt", ReadOnly = false, Destructive = true, Idempotent = false), Description("Replace a receipt inbox item's extracted itemized receipt after reviewing it with the user.")]
    public static Task<ReceiptInboxResponse> SaveExtractedInboxReceipt(ReceiptsClient client, Guid receiptId, SaveReceiptRequest receipt, CancellationToken ct = default) => client.SaveExtractedInboxReceiptAsync(receiptId, receipt, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "dismiss_receipt_match", ReadOnly = false, Destructive = false, Idempotent = true), Description("Dismiss a suggested match between a receipt inbox item and an expense.")]
    public static Task DismissReceiptMatch(ReceiptsClient client, Guid receiptId, Guid expenseId, CancellationToken ct = default) => client.DismissReceiptInboxMatchAsync(receiptId, expenseId, ct);

    // The generated download methods discard response bodies; use the same configured API
    // client and token exchange handler to return the bytes to the MCP caller. As image or
    // resource content the client shows the file instead of pasting base64 into the chat.
    private static async Task<ContentBlock> DownloadReceipt(IHttpClientFactory clients, string path, CancellationToken ct)
    {
        const int maxBytes = 10 * 1024 * 1024;
        using var client = clients.CreateClient("api");
        using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        await ApiRefusals.EnsureSuccessAsync(response, ct);
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new InvalidOperationException("Receipt exceeds the 10 MiB size limit.");
        }
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + count > maxBytes)
            {
                throw new InvalidOperationException("Receipt exceeds the 10 MiB size limit.");
            }
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var bytes = new ReadOnlyMemory<byte>(output.GetBuffer(), 0, (int)output.Length);
        return mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? ImageContentBlock.FromBytes(bytes, mediaType)
            : new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(bytes, new Uri(client.BaseAddress!, path).ToString(), mediaType) };
    }
}

public sealed record ReceiptItemEdit
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public bool ClearDescription { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal? Quantity { get; init; }
    public decimal? TotalPrice { get; init; }
    public decimal? TaxAmount { get; init; }
    public decimal? TaxRate { get; init; }
    public bool ClearTaxRate { get; init; }
    public bool? IsTaxable { get; init; }
    public bool ClearIsTaxable { get; init; }
    public Guid? SplitRuleVersionId { get; init; }
    public bool ClearSplitRule { get; init; }
}

/// <summary>
/// One page of a receipt inbox list, narrowed here rather than in the API: the app reads the
/// whole list, and an assistant only needs the receipts a question is about, not every line
/// of every receipt ever filed in its context.
/// </summary>
public sealed record ReceiptInboxPage(IReadOnlyList<ReceiptInboxResponse> Items, int Page, int PageSize, int TotalCount)
{
    private const int Size = 25;

    public static ReceiptInboxPage Of(IEnumerable<ReceiptInboxResponse> receipts, string? search, DateOnly? from, DateOnly? to, int page)
    {
        var needle = search?.Trim();
        var matches = receipts
            .Where(r => string.IsNullOrEmpty(needle) ||
                Contains(r.Receipt.MerchantName) || Contains(r.MerchantDisplayName) || Contains(r.ExpenseName) ||
                r.Receipt.Items.Any(item => Contains(item.Name)))
            .Where(r => from is null || r.Receipt.PurchaseDate >= from)
            .Where(r => to is null || r.Receipt.PurchaseDate <= to)
            .ToList();
        page = Math.Max(1, page);
        return new ReceiptInboxPage([.. matches.Skip((page - 1) * Size).Take(Size)], page, Size, matches.Count);

        bool Contains(string? text) => text?.Contains(needle!, StringComparison.OrdinalIgnoreCase) == true;
    }
}
