using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace GroupSplit.API.Test.Group;

public class McpHttpTests
{
    private static readonly Guid InlineVersion = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private const string TestIssuer = "https://identity.example/realms/group-split";
    private const string TestResource = "https://mcp.example/mcp";

    [Fact]
    public async Task Skills_are_served_over_the_2026_07_28_revision_and_verify_against_their_manifest()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        await using var factory = CreateFactory(key, new FakeTransport());
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(key, TestResource, "mcp:read"));
        var ct = TestContext.Current.CancellationToken;
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(TestResource) }, http, ownsHttpClient: true),
            cancellationToken: ct);

        Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);
#pragma warning disable MCPEXP005 // Skills over MCP is experimental in the SDK.
        Assert.True(client.ServerCapabilities.SupportsSkills());
        var skills = await client.ListSkillsAsync(cancellationToken: ct);
        Assert.Equal(["groupsplit", "groupsplit-inbox", "household-summary", "inbox-review"],
            skills.Select(skill => skill.Name).Order());
        foreach (var skill in skills)
        {
            // Reading through the held entry checks the served bytes against the manifest's size and digest.
            var read = await client.ReadSkillResourceAsync(skill, skill.Uri, cancellationToken: ct);
            Assert.StartsWith("---", Assert.IsType<TextResourceContents>(Assert.Single(read.Contents)).Text);
        }
#pragma warning restore MCPEXP005
    }

    [Fact]
    public async Task Api_calls_outlast_a_two_minute_receipt_reading()
    {
        using var rsa = RSA.Create(2048);
        await using var factory = CreateFactory(new RsaSecurityKey(rsa), new FakeTransport());
        var api = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient("api");
        Assert.Equal(TimeSpan.FromMinutes(3), api.Timeout);
    }

    [Fact]
    public async Task Tools_exchange_the_users_token_and_do_not_bypass_api_refusals()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var transport = new FakeTransport();
        await using var factory = CreateFactory(key, transport);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });
        string Token(string audience, string scope, string user = "alice") => McpHttpTests.Token(key, audience, scope, user);
        async Task<HttpResponseMessage> Call(string? token, string name, string? toolArguments = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            var arguments = toolArguments ?? (name == "create_group" ? "{\"name\":\"Test\"}" : "{}");
            request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + arguments + "}}", Encoding.UTF8, "application/json");
            return await client.SendAsync(request, TestContext.Current.CancellationToken);
        }
        using var anonymous = await Call(null, "list_groups");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var wrongAudience = await Call(Token("https://wrong.example/mcp", "mcp:read"), "list_groups");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongAudience.StatusCode);
        var subjectToken = Token(TestResource, "mcp:read");
        using var deniedWrite = await Call(subjectToken, "create_group");
        var denied = await deniedWrite.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedWrite.StatusCode == HttpStatusCode.Forbidden || denied.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, transport.ExchangeCount);
        using var list = await Call(subjectToken, "list_groups");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain("\"isError\":true", await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(subjectToken, transport.SubjectToken);
        Assert.Equal("api-user-token", transport.ApiBearer);
        var otherUserToken = Token(TestResource, "mcp:read", "bob");
        using var otherUserList = await Call(otherUserToken, "list_groups");
        Assert.DoesNotContain("\"isError\":true", await otherUserList.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(otherUserToken, transport.SubjectToken);
        const string group = "00000000-0000-0000-0000-000000000001";
        using var activity = await Call(subjectToken, "group_activity", "{\"groupId\":\"" + group + "\",\"page\":2}");
        Assert.DoesNotContain("\"isError\":true", await activity.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.StartsWith("/groups/" + group + "/activity?", transport.ApiPath);
        Assert.Contains("Page=2", transport.ApiPath);
        Assert.Contains("PageSize=100", transport.ApiPath);
        transport.ApiCalls.Clear();
        using var household = await Call(subjectToken, "household_summary", "{\"groupId\":\"" + group + "\",\"year\":2026,\"month\":3,\"timeZone\":\"America/New_York\"}");
        Assert.DoesNotContain("\"isError\":true", await household.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Single(transport.ApiCalls);
        Assert.Contains("/groups/" + group + "/household-month", transport.ApiCalls[0]);
        Assert.Contains("America%2FNew_York", transport.ApiCalls[0]);
        Assert.Equal(HttpMethod.Get, transport.ApiMethod);
        transport.RefuseApi = true;
        using var refusedHousehold = await Call(subjectToken, "household_summary", "{\"groupId\":\"" + group + "\",\"year\":2026,\"month\":3,\"timeZone\":\"UTC\"}");
        Assert.Contains("error", await refusedHousehold.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
        transport.RefuseApi = false;
        transport.ApiCalls.Clear();
        using var receiptReview = await Call(subjectToken, "review_receipt_inbox_item", "{\"receiptId\":\"" + group + "\"}");
        Assert.DoesNotContain("\"isError\":true", await receiptReview.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, transport.ApiCalls.Count);
        Assert.EndsWith("/" + group, transport.ApiCalls[0]);
        Assert.EndsWith("/" + group + "/matches", transport.ApiCalls[1]);
        Assert.Equal(HttpMethod.Get, transport.ApiMethod);
        transport.RefuseApi = true;
        using var refusedReview = await Call(subjectToken, "review_receipt_inbox_item", "{\"receiptId\":\"" + group + "\"}");
        Assert.Contains("error", await refusedReview.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
        transport.RefuseApi = false;
        using var invitation = await Call(subjectToken, "get_invitation", "{\"token\":\"https://example.test/invite/example-token\"}");
        Assert.DoesNotContain("\"isError\":true", await invitation.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("example-token", transport.ApiPath);
        using var guests = await Call(subjectToken, "group_guests", "{\"groupId\":\"" + group + "\"}");
        Assert.DoesNotContain("\"isError\":true", await guests.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("/groups/" + group + "/guests", transport.ApiPath);
        using var merchants = await Call(subjectToken, "list_merchants", "{\"search\":\"coffee\"}");
        Assert.DoesNotContain("\"isError\":true", await merchants.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("coffee", transport.ApiPath);
        const string expense = "{\"expense\":{\"name\":\"Dinner\",\"amount\":12.50,\"dateTime\":\"2026-01-01T12:00:00Z\"}}";
        using var preview = await Call(subjectToken, "preview_expense", expense);
        Assert.DoesNotContain("\"isError\":true", await preview.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Post, transport.ApiMethod);
        Assert.Contains("preview", transport.ApiPath);
        var exchangesBeforeWrite = transport.ExchangeCount;
        using var deniedExpense = await Call(subjectToken, "create_expense", expense);
        var deniedExpenseBody = await deniedExpense.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedExpense.StatusCode == HttpStatusCode.Forbidden || deniedExpenseBody.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(exchangesBeforeWrite, transport.ExchangeCount);
        using var deniedDelete = await Call(subjectToken, "delete_transaction", "{\"transactionId\":\"" + group + "\"}");
        var deniedDeleteBody = await deniedDelete.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedDelete.StatusCode == HttpStatusCode.Forbidden || deniedDeleteBody.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(exchangesBeforeWrite, transport.ExchangeCount);
        var writeToken = Token(TestResource, "mcp:read mcp:write");
        using var renamed = await Call(writeToken, "rename_group", "{\"groupId\":\"" + group + "\",\"name\":\"Trip\"}");
        Assert.DoesNotContain("\"isError\":true", await renamed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Patch, transport.ApiMethod);
        Assert.Equal("/groups/" + group, transport.ApiPath);
        Assert.Contains("Trip", transport.ApiBody);
        using var deleted = await Call(writeToken, "delete_transaction", "{\"transactionId\":\"" + group + "\"}");
        Assert.DoesNotContain("\"isError\":true", await deleted.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Delete, transport.ApiMethod);
        Assert.Equal("/transactions/" + group, transport.ApiPath);
        using var edit = await Call(writeToken, "update_transaction", "{\"transactionId\":\"" + group + "\",\"edit\":{\"name\":\"Coffee\"}}");
        Assert.DoesNotContain("\"isError\":true", await edit.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Patch, transport.ApiMethod);
        Assert.Contains("Coffee", transport.ApiBody);
        Assert.DoesNotContain("splits", transport.ApiBody, StringComparison.OrdinalIgnoreCase);
        using var redivide = await Call(writeToken, "update_transaction", "{\"transactionId\":\"" + group + "\",\"edit\":{\"redivide\":true}}");
        Assert.DoesNotContain("\"isError\":true", await redivide.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("splits", transport.ApiBody, StringComparison.OrdinalIgnoreCase);
        var exchangesBeforeContradiction = transport.ExchangeCount;
        using var contradiction = await Call(writeToken, "update_transaction", "{\"transactionId\":\"" + group + "\",\"edit\":{\"groupId\":\"" + group + "\",\"makePersonal\":true}}");
        Assert.Contains("\"isError\":true", await contradiction.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(exchangesBeforeContradiction, transport.ExchangeCount);
        using var deniedSync = await Call(subjectToken, "sync_bank_connection", "{\"connectionId\":\"" + group + "\"}");
        var deniedSyncBody = await deniedSync.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedSync.StatusCode == HttpStatusCode.Forbidden || deniedSyncBody.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(exchangesBeforeWrite + 1, transport.ExchangeCount); // Four writes with one token share one exchange.
        var bankArgs = "{\"bankRowId\":\"" + group + "\",\"request\":{}}";
        using var deniedBankFile = await Call(subjectToken, "file_bank_row", bankArgs);
        var deniedBankBody = await deniedBankFile.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedBankFile.StatusCode == HttpStatusCode.Forbidden || deniedBankBody.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(exchangesBeforeWrite + 1, transport.ExchangeCount);
        using var filed = await Call(Token(TestResource, "mcp:read mcp:write"), "file_bank_row", bankArgs);
        Assert.DoesNotContain("\"isError\":true", await filed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Post, transport.ApiMethod);
        Assert.Equal("/inbox/" + group + "/file", transport.ApiPath);
        Assert.DoesNotContain("\"fileAnyway\":true", transport.ApiBody, StringComparison.OrdinalIgnoreCase);
        var uploadArgs = "{\"expenseId\":\"" + group + "\",\"fileName\":\"receipt.png\",\"contentBase64\":\"aGVsbG8=\"}";
        var exchangesBeforeUpload = transport.ExchangeCount;
        using var deniedUpload = await Call(subjectToken, "upload_expense_receipt", uploadArgs);
        var deniedUploadBody = await deniedUpload.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedUpload.StatusCode == HttpStatusCode.Forbidden || deniedUploadBody.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(exchangesBeforeUpload, transport.ExchangeCount);
        using var uploaded = await Call(writeToken, "upload_expense_receipt", uploadArgs);
        Assert.DoesNotContain("\"isError\":true", await uploaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Post, transport.ApiMethod);
        Assert.Equal("/transactions/" + group + "/receipt-attachments", transport.ApiPath);
        Assert.Contains("receipt.png", transport.ApiBody);
        Assert.Contains("hello", transport.ApiBody);
        using var downloaded = await Call(subjectToken, "download_expense_receipt", "{\"expenseId\":\"" + group + "\",\"attachmentId\":\"" + group + "\"}");
        var downloadedBody = await downloaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("\"isError\":true", downloadedBody);
        Assert.Contains("aGVsbG8=", downloadedBody);
        Assert.Equal(HttpMethod.Get, transport.ApiMethod);
        Assert.Equal("/transactions/" + group + "/receipt-attachments/" + group, transport.ApiPath);
        var exchangesBeforeInvalidUpload = transport.ExchangeCount;
        using var invalidUpload = await Call(writeToken, "upload_expense_receipt", "{\"expenseId\":\"" + group + "\",\"fileName\":\"receipt.exe\",\"contentBase64\":\"aGVsbG8=\"}");
        Assert.Contains("\"isError\":true", await invalidUpload.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(exchangesBeforeInvalidUpload, transport.ExchangeCount);
        var receiptEditArgs = "{\"expenseId\":\"" + group + "\",\"itemId\":\"" + group + "\",\"edit\":{\"name\":\"Coffee\"}}";
        using var deniedReceiptEdit = await Call(subjectToken, "update_receipt_item", receiptEditArgs);
        var deniedReceiptEditBody = await deniedReceiptEdit.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedReceiptEdit.StatusCode == HttpStatusCode.Forbidden || deniedReceiptEditBody.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(exchangesBeforeInvalidUpload, transport.ExchangeCount);
        using var receiptEdit = await Call(writeToken, "update_receipt_item", receiptEditArgs);
        Assert.DoesNotContain("\"isError\":true", await receiptEdit.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Patch, transport.ApiMethod);
        Assert.Contains("/items/" + group, transport.ApiPath);
        Assert.Contains("Coffee", transport.ApiBody);
        Assert.DoesNotContain("taxRate", transport.ApiBody, StringComparison.OrdinalIgnoreCase);
        var reportArgs = "{\"report\":{\"title\":\"Help\",\"description\":\"Issue\"}}";
        var beforeReport = transport.ExchangeCount;
        using var deniedReport = await Call(subjectToken, "create_support_report", reportArgs);
        var deniedReportBody = await deniedReport.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(deniedReport.StatusCode == HttpStatusCode.Forbidden || deniedReportBody.Contains("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(beforeReport, transport.ExchangeCount);
        using var createdReport = await Call(writeToken, "create_support_report", reportArgs);
        Assert.DoesNotContain("\"isError\":true", await createdReport.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Post, transport.ApiMethod);
        Assert.StartsWith("/support-reports", transport.ApiPath);
        Assert.Contains("Help", transport.ApiBody);
        var beforeExcludedTool = transport.ExchangeCount;
        using var excludedAccountDelete = await Call(writeToken, "delete_current_account");
        Assert.Contains("error", await excludedAccountDelete.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeExcludedTool, transport.ExchangeCount);
        var beforeStaffTool = transport.ExchangeCount;
        using var forbiddenStaff = await Call(subjectToken, "staff_team");
        Assert.Contains("error", await forbiddenStaff.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeStaffTool, transport.ExchangeCount);
        transport.RefuseApi = true;
        using var forbiddenReceipt = await Call(subjectToken, "download_expense_receipt", "{\"expenseId\":\"" + group + "\",\"attachmentId\":\"" + group + "\"}");
        Assert.Contains("\"isError\":true", await forbiddenReceipt.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var forbidden = await Call(subjectToken, "list_groups");
        Assert.Contains("\"isError\":true", await forbidden.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Every API call used to exchange the token with Keycloak again, so each tool call
    /// waited for an extra round trip (#596). One exchange now serves a token until the
    /// exchanged one nears its expiry, and another user's token gets its own.
    /// </summary>
    [Fact]
    public async Task One_exchange_serves_a_token_across_tool_calls()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var transport = new FakeTransport();
        await using var factory = CreateFactory(key, transport);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });
        var alice = Token(key, TestResource, "mcp:read");
        var bob = Token(key, TestResource, "mcp:read", "bob");

        for (var call = 0; call < 3; call++)
        {
            using var listed = await CallTool(client, alice, "list_groups");
            Assert.DoesNotContain("\"isError\":true", await listed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        Assert.Equal(1, transport.ExchangeCount);
        Assert.Equal(3, transport.ApiCalls.Count);

        // Another user's token is exchanged for its own API token, and alice's cached one
        // is still hers afterwards: no call goes out with the other person's token.
        using var bobs = await CallTool(client, bob, "list_groups");
        Assert.Equal(2, transport.ExchangeCount);
        Assert.Equal(bob, transport.SubjectToken);
        using var alicesAgain = await CallTool(client, alice, "list_groups");
        Assert.Equal(2, transport.ExchangeCount);
        Assert.Equal(["api-user-token", "api-user-token", "api-user-token", "api-user-token-2", "api-user-token"], transport.ApiBearers);
    }

    /// <summary>
    /// Splitting a line between people takes three calls: the expense for its group, the
    /// group's hidden rule for that division, and the line pointed at it.
    /// </summary>
    [Fact]
    public async Task A_receipt_line_is_split_between_people_through_the_groups_inline_rule()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var transport = new FakeTransport();
        await using var factory = CreateFactory(key, transport);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });
        var expense = Guid.NewGuid();
        var item = Guid.NewGuid();
        var ana = Guid.NewGuid();

        using var split = await CallTool(client, Token(key, TestResource, "mcp:read mcp:write"), "split_receipt_item",
            "{\"expenseId\":\"" + expense + "\",\"itemId\":\"" + item + "\",\"split\":{\"$type\":\"shares\",\"shares\":{\"" + ana + "\":2}}}");

        Assert.DoesNotContain("\"isError\":true", await split.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["/transactions/" + expense, "/split-rules/inline", "/transactions/" + expense + "/receipt/items/" + item + "/rule"], transport.ApiCalls);
        Assert.Equal(HttpMethod.Put, transport.ApiMethod);
        Assert.Contains(InlineVersion.ToString(), transport.ApiBody);
    }

    /// <summary>
    /// A receipt came back as base64 text, which a phone screenshot of 200 KB made too large
    /// for an assistant to read (#596). An image is image content the client can show.
    /// </summary>
    [Fact]
    public async Task A_receipt_image_comes_back_as_image_content()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var transport = new FakeTransport();
        await using var factory = CreateFactory(key, transport);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });
        const string id = "00000000-0000-0000-0000-000000000001";

        using var downloaded = await CallTool(client, Token(key, TestResource, "mcp:read"), "download_expense_receipt",
            "{\"expenseId\":\"" + id + "\",\"attachmentId\":\"" + id + "\"}");
        var body = await downloaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain("\"isError\":true", body);
        Assert.Contains("\"type\":\"image\"", body);
        Assert.Contains("\"mimeType\":\"image/png\"", body);
        Assert.Contains("aGVsbG8=", body);
        Assert.DoesNotContain("contentBase64", body);
    }

    /// <summary>
    /// Reading a receipt spends the paid transcription budget, so a client that asks before
    /// running a tool that is not read-only should ask before these (#596, #461).
    /// </summary>
    [Fact]
    public async Task Transcription_tools_are_not_marked_read_only()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        await using var factory = CreateFactory(key, new FakeTransport());
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(key, TestResource, "mcp:read"));
        request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}", Encoding.UTF8, "application/json");
        using var listed = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await listed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var json = body[body.IndexOf('{')..(body.LastIndexOf('}') + 1)];
        var tools = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("result").GetProperty("tools");

        foreach (var name in new[] { "transcribe_expense_receipt", "transcribe_inbox_receipt", "transcribe_receipt_file" })
        {
            var tool = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == name);
            Assert.False(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), name);
        }
    }

    /// <summary>
    /// Each optional parameter carried <c>"default": null</c> and a "null" type, on every
    /// tools/list (#568). Leaving the parameter out means the same, so neither is listed.
    /// </summary>
    [Fact]
    public async Task Optional_parameters_are_listed_without_a_null_default()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        await using var factory = CreateFactory(key, new FakeTransport());
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(key, TestResource, "mcp:read"));
        request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}", Encoding.UTF8, "application/json");
        using var listed = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await listed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var json = body[body.IndexOf('{')..(body.LastIndexOf('}') + 1)];
        var tools = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("result").GetProperty("tools");

        Assert.DoesNotContain("\"default\":null", json, StringComparison.Ordinal);
        var activity = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "group_activity")
            .GetProperty("inputSchema").GetProperty("properties");
        Assert.Equal("string", activity.GetProperty("from").GetProperty("type").GetString());
        Assert.Equal(["Manual", "Bank", "Receipt", "Mcp", "Schedule", "Agreement"], activity.GetProperty("source").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(1, activity.GetProperty("page").GetProperty("default").GetInt32());
    }

    /// <summary>
    /// A refusal the API declares, such as a 422 from saving a receipt, came back as "refused
    /// the call (HTTP 422):" and nothing else (#586). The generated client reads a declared
    /// status into a problem object and leaves the raw text empty, and only the text was
    /// passed on.
    /// </summary>
    [Fact]
    public async Task A_declared_refusal_reaches_the_assistant_with_its_code_and_figures()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var transport = new FakeTransport();
        await using var factory = CreateFactory(key, transport);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(TestResource) });
        var token = Token(key, TestResource, "mcp:read mcp:write");
        const string id = "00000000-0000-0000-0000-000000000001";
        const string save = "{\"expenseId\":\"" + id + "\",\"receipt\":{\"items\":[]}}";

        transport.Refusal = (HttpStatusCode.UnprocessableEntity,
            "{\"title\":\"Unprocessable Entity\",\"status\":422,\"detail\":\"The bill total must equal the expense amount.\",\"code\":\"" +
            GroupSplit.Shared.Errors.ErrorCodes.ReceiptDoesNotAddUp + "\",\"total\":10.50,\"amount\":12.50,\"difference\":2.00}");
        using var declared = await CallTool(client, token, "save_receipt", save);
        var body = await declared.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Contains("\"isError\":true", body);
        Assert.Contains("HTTP 422", body);
        Assert.Contains(GroupSplit.Shared.Errors.ErrorCodes.ReceiptDoesNotAddUp, body);
        Assert.Contains("The bill total must equal the expense amount.", body);
        Assert.Contains("difference", body);
        Assert.Contains("2.00", body);

        // A status the API does not declare still passes on the body as it came.
        transport.Refusal = (HttpStatusCode.Gone, "{\"code\":\"gone_for_good\"}");
        using var undeclared = await CallTool(client, token, "save_receipt", save);
        var undeclaredBody = await undeclared.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Contains("HTTP 410", undeclaredBody);
        Assert.Contains("gone_for_good", undeclaredBody);
    }

    private static async Task<HttpResponseMessage> CallTool(HttpClient client, string token, string name, string arguments = "{}")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + arguments + "}}", Encoding.UTF8, "application/json");
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A Keycloak access token lives five minutes, and the exchanged one was reused for all
    /// but thirty seconds of it. Revoking somebody took that long to reach their tool calls.
    /// </summary>
    [Theory]
    [InlineData(300, 60)]
    [InlineData(3600, 60)]
    [InlineData(60, 30)]
    [InlineData(30, 0)]
    public void An_api_token_is_reused_for_a_minute_at_most(int expiresIn, int reusedFor) =>
        Assert.Equal(TimeSpan.FromSeconds(reusedFor), ApiTokenExchangeHandler.ReuseFor(expiresIn));

    private static WebApplicationFactory<McpHostMarker> CreateFactory(RsaSecurityKey key, FakeTransport transport) =>
        new WebApplicationFactory<McpHostMarker>().WithWebHostBuilder(web =>
        {
            web.UseSetting("Mcp:Issuer", TestIssuer);
            web.UseSetting("Mcp:Resource", TestResource);
            web.UseSetting("Mcp:ApiBaseAddress", "https://api.example/");
            web.UseSetting("Mcp:ExchangeClientId", "exchange-client");
            web.UseSetting("Mcp:ExchangeClientSecret", "test-secret");
            web.ConfigureServices(services =>
            {
                services.AddHttpClient("exchange").ConfigurePrimaryHttpMessageHandler(() => new FakeTransport.Handler(transport, "exchange"));
                services.AddHttpClient("api").ConfigurePrimaryHttpMessageHandler(() => new FakeTransport.Handler(transport, "api"));
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                {
                    o.Configuration = new OpenIdConnectConfiguration { Issuer = TestIssuer };
                    o.Configuration.SigningKeys.Add(key);
                    o.TokenValidationParameters.ValidIssuer = TestIssuer;
                    o.TokenValidationParameters.IssuerSigningKey = key;
                });
            });
        });

    private static string Token(RsaSecurityKey key, string audience, string scope, string user = "alice") => new JwtSecurityTokenHandler().WriteToken(
        new JwtSecurityToken(TestIssuer, audience, [new Claim("sub", user), new Claim("scope", scope)],
            expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));

    private sealed class FakeTransport
    {
        public int ExchangeCount { get; private set; }
        public string? SubjectToken { get; private set; }
        public string? ApiBearer { get; private set; }
        public string ApiPath { get; private set; } = "";
        public List<string> ApiCalls { get; } = [];
        public List<string?> ApiBearers { get; } = [];
        public HttpMethod? ApiMethod { get; private set; }
        public string ApiBody { get; private set; } = "";
        public bool RefuseApi { get; set; }
        public (HttpStatusCode Status, string Problem)? Refusal { get; set; }
        public sealed class Handler(FakeTransport owner, string name) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (name == "exchange")
                {
                    owner.ExchangeCount++;
                    var form = await request.Content!.ReadAsStringAsync(ct);
                    var pairs = form.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
                    owner.SubjectToken = pairs["subject_token"];
                    Assert.Equal("api", pairs["audience"]);
                    Assert.Equal("exchange-client", pairs["client_id"]);
                    // Each exchange answers with a token of its own, so a call that went out
                    // with somebody else's shows up as the wrong one.
                    var apiToken = owner.ExchangeCount == 1 ? "api-user-token" : $"api-user-token-{owner.ExchangeCount}";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"" + apiToken + "\",\"token_type\":\"Bearer\",\"expires_in\":300}", Encoding.UTF8, "application/json") };
                }
                owner.ApiBearer = request.Headers.Authorization?.Parameter;
                owner.ApiBearers.Add(owner.ApiBearer);
                owner.ApiPath = request.RequestUri!.PathAndQuery;
                owner.ApiCalls.Add(owner.ApiPath);
                owner.ApiMethod = request.Method;
                owner.ApiBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
                var filing = owner.ApiPath.EndsWith("/file", StringComparison.Ordinal);
                if (owner.Refusal is { } refusal)
                {
                    return new HttpResponseMessage(refusal.Status) { Content = new StringContent(refusal.Problem, Encoding.UTF8, "application/problem+json") };
                }
                if (!owner.RefuseApi && owner.ApiPath.StartsWith("/support-reports", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                }
                if (!owner.RefuseApi && owner.ApiPath.Contains("/receipt-attachments", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(request.Method == HttpMethod.Get ? "hello" : "{}", Encoding.UTF8,
                            request.Method == HttpMethod.Get ? "image/png" : "application/json")
                    };
                }
                if (!owner.RefuseApi && owner.ApiPath == "/split-rules/inline")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"versionId\":\"" + InlineVersion + "\"}", Encoding.UTF8, "application/json") };
                }
                if (!owner.RefuseApi && request.Method == HttpMethod.Get && owner.ApiPath.StartsWith("/transactions/", StringComparison.Ordinal)
                    && Guid.TryParse(owner.ApiPath["/transactions/".Length..], out var expense))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"" + expense + "\",\"groupId\":\"" + expense + "\"}", Encoding.UTF8, "application/json") };
                }
                return new HttpResponseMessage(owner.RefuseApi ? HttpStatusCode.Forbidden : filing ? HttpStatusCode.Created : HttpStatusCode.OK)
                { Content = new StringContent(owner.RefuseApi ? "{}" : owner.ApiPath.Contains("/household-month") ? "{\"year\":2026,\"month\":3,\"timeZone\":\"UTC\",\"from\":\"2026-03-01T00:00:00Z\",\"until\":\"2026-04-01T00:00:00Z\",\"spending\":{\"categories\":[]},\"exposure\":[]}" : owner.ApiPath.Contains("/transactions/by-category") ? "{\"categories\":[]}" : owner.ApiPath.Contains("/receipts/inbox/") && !owner.ApiPath.EndsWith("/matches") ? "{\"id\":\"00000000-0000-0000-0000-000000000001\",\"currency\":\"USD\",\"receipt\":{},\"attachments\":[]}" : owner.ApiPath.Contains("/activity") ? "{\"items\":[],\"page\":2,\"pageSize\":100,\"totalCount\":0}" : owner.ApiPath.Contains("preview") ? "{\"splits\":[],\"ruleName\":null}" : owner.ApiPath.Contains("example-token") || filing || request.Method == HttpMethod.Patch || request.Method == HttpMethod.Put ? "{}" : "[]", Encoding.UTF8, "application/json") };
            }
        }
    }
}
