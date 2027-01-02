using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services.BackgroundJobs;
using GroupSplit.API.Services.ReceiptForwarding;
using GroupSplit.API.Services.ReceiptTranscription;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// Receipt emails forwarded to a per-user address: the address, Resend's signed webhook, and
/// the job that reads each attached file into the owner's receipt inbox.
/// </summary>
public sealed class ReceiptForwardingTest
{
    private const string Domain = "receipts.example.com";
    private static readonly string Secret = "whsec_" + Convert.ToBase64String("a test signing secret, 32 bytes"u8);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeResendInbound _resend = new();
    private readonly Mock<IReceiptTranscriptionService> _transcription = new(MockBehavior.Strict);

    private Task<ApiEndpointHost> Start(bool configured = true, int? dailyLimit = null) => ApiEndpointHost.StartAsync(services =>
    {
        if (configured)
        {
            services.Configure<ReceiptForwardingOptions>(options =>
            {
                options.Domain = Domain;
                options.WebhookSecret = Secret;
                options.ApiKey = "re_test";
            });
        }

        if (dailyLimit is { } limit)
        {
            services.Configure<ApiRateLimits>(limits => limits.ForwardedReceipts.PermitLimit = limit);
        }

        services.AddSingleton<IResendInbound>(_resend);
        services.AddScoped(_ => _transcription.Object);
    });

    private static async Task<string?> Address(HttpClient client) =>
        (await client.GetFromJsonAsync<ReceiptForwardingResponse>("/receipts/forwarding-address", Json, Ct))!.Address;

    private static string Received(string to, params object[] attachments) => JsonSerializer.Serialize(new
    {
        type = "email.received",
        created_at = "2026-12-21T10:00:00.000Z",
        data = new
        {
            email_id = EmailId.ToString(),
            from = "orders@shop.example",
            to = new[] { to },
            cc = Array.Empty<string>(),
            subject = "Your order",
            attachments
        }
    });

    private static readonly Guid EmailId = Guid.NewGuid();

    private static object File(Guid id, string name, string type, string disposition = "attachment", string? contentId = null) =>
        new { id = id.ToString(), filename = name, content_type = type, content_disposition = disposition, content_id = contentId };

    private static HttpRequestMessage Signed(string body, string? secret = null, DateTimeOffset? at = null)
    {
        var id = "msg_" + Guid.NewGuid().ToString("N");
        var timestamp = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/email")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("svix-id", id);
        request.Headers.Add("svix-timestamp", timestamp);
        request.Headers.Add("svix-signature", WebhookSignature.Sign(secret ?? Secret, id, timestamp, body));
        return request;
    }

    private static Task<List<ImportForwardedReceipt>> Queued(ApiEndpointHost host) =>
        Queued<ImportForwardedReceipt>(host, ImportForwardedReceipt.Name);

    private static async Task<List<T>> Queued<T>(ApiEndpointHost host, string name)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<BackgroundJobRegistry>();
        var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<BackgroundJob>()
            .Where(job => job.Type == name).ToListAsync(Ct);
        return rows.Select(row => (T)registry.Deserialize(row.Type, row.Version, row.Payload)).ToList();
    }

    private static async Task Run(ApiEndpointHost host, ImportForwardedEmailBody job)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ImportForwardedEmailBodyHandler>().HandleAsync(job, Ct);
    }

    private static async Task Run(ApiEndpointHost host, ImportForwardedReceipt job)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ImportForwardedReceiptHandler>().HandleAsync(job, Ct);
    }

    [Fact]
    public async Task Without_configuration_there_is_no_address_and_no_webhook()
    {
        await using var host = await Start(configured: false);

        Assert.Null(await Address(host.Client));
        var response = await host.AnonymousClient().SendAsync(Signed(Received($"abc@{Domain}")), Ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Each_user_keeps_one_address_until_they_ask_for_a_new_one()
    {
        await using var host = await Start();

        var first = await Address(host.Client);
        Assert.Matches($"^[a-z2-7]{{16}}@{Domain.Replace(".", "\\.")}$", first);
        Assert.Equal(first, await Address(host.Client));
        Assert.NotEqual(first, await Address(host.ClientForAnotherUser()));

        var rotated = await (await host.Client.PostAsync("/receipts/forwarding-address", null, Ct))
            .Content.ReadFromJsonAsync<ReceiptForwardingResponse>(Json, Ct);
        Assert.NotEqual(first, rotated!.Address);
        Assert.Equal(rotated.Address, await Address(host.Client));
    }

    [Fact]
    public async Task A_webhook_with_a_bad_or_stale_signature_is_refused()
    {
        await using var host = await Start();
        var address = await Address(host.Client);
        var body = Received(address!, File(Guid.NewGuid(), "receipt.pdf", "application/pdf"));
        var anonymous = host.AnonymousClient();

        var forged = await anonymous.SendAsync(Signed(body, secret: "whsec_" + Convert.ToBase64String("somebody else's secret"u8)), Ct);
        var stale = await anonymous.SendAsync(Signed(body, at: DateTimeOffset.UtcNow.AddMinutes(-10)), Ct);
        var tampered = Signed(body);
        tampered.Content = new StringContent(body.Replace("receipt.pdf", "other.pdf"), Encoding.UTF8, "application/json");
        var changed = await anonymous.SendAsync(tampered, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, changed.StatusCode);
        Assert.Empty(await Queued(host));
    }

    [Fact]
    public async Task Attached_receipt_files_are_queued_for_the_address_owner_and_nothing_else()
    {
        await using var host = await Start();
        var address = await Address(host.Client);
        var pdf = Guid.NewGuid();
        var photo = Guid.NewGuid();

        var response = await host.AnonymousClient().SendAsync(Signed(Received($"GroupSplit receipts <{address!.ToUpperInvariant()}>",
            File(pdf, "order.pdf", "application/pdf"),
            File(photo, "IMG_1.JPG", "image/jpeg"),
            File(Guid.NewGuid(), "logo.png", "image/png", disposition: "inline", contentId: "logo"),
            File(Guid.NewGuid(), "terms.txt", "text/plain"))), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var queued = await Queued(host);
        Assert.Equal(new[] { pdf, photo }.Order(), queued.Select(job => job.AttachmentId).Order());
        await using var scope = host.Services.CreateAsyncScope();
        var owner = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReceiptForwardingAddress>().SingleAsync(Ct);
        Assert.All(queued, job => Assert.Equal(owner.UserId, job.UserId));
        Assert.All(queued, job => Assert.Equal(EmailId, job.EmailId));
    }

    /// <summary>Apple Mail marks an attached PDF or photo "inline" as well.</summary>
    [Fact]
    public async Task A_pdf_or_photo_marked_inline_is_still_a_receipt()
    {
        await using var host = await Start();
        var address = await Address(host.Client);
        var pdf = Guid.NewGuid();
        var photo = Guid.NewGuid();

        await host.AnonymousClient().SendAsync(Signed(Received(address!,
            File(pdf, "order.pdf", "application/pdf", disposition: "inline", contentId: "part1"),
            File(photo, "IMG_1.JPG", "image/jpeg", disposition: "inline"))), Ct);

        Assert.Equal(new[] { pdf, photo }.Order(), (await Queued(host)).Select(job => job.AttachmentId).Order());
    }

    /// <summary>
    /// A photo pasted into the message is sent as a picture the body shows, like a logo. Beside
    /// an attached file such pictures are logos; on their own they go to be read.
    /// </summary>
    [Fact]
    public async Task Pictures_in_the_body_are_read_only_when_nothing_is_attached()
    {
        await using var host = await Start();
        var address = await Address(host.Client);
        var pasted = Guid.NewGuid();

        await host.AnonymousClient().SendAsync(Signed(Received(address!,
            File(pasted, "IMG_0042.jpeg", "image/jpeg", disposition: "inline", contentId: "photo"))), Ct);

        var job = Assert.Single(await Queued(host));
        Assert.Equal(pasted, job.AttachmentId);
        Assert.True(job.Embedded);
    }

    [Fact]
    public async Task A_small_picture_from_the_body_is_a_logo_and_a_large_one_a_receipt()
    {
        _transcription.Setup(service => service.Transcribe(It.IsAny<IFormFile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptDraftResponse("stub", new SaveReceiptRequest
            {
                MerchantName = "Cafe",
                Subtotal = 4,
                Total = 4,
                Items = [new ReceiptItemInput { Name = "Coffee", UnitPrice = 4, TotalPrice = 4 }]
            }));
        await using var host = await Start();
        await Address(host.Client);
        var logo = Guid.NewGuid();
        var photo = Guid.NewGuid();
        _resend.Files[logo] = ("logo.png", "image/png", ReceiptFileBytes.Named("logo.png", 1, 2, 3));
        _resend.Files[photo] = ("IMG_0042.jpeg", "image/jpeg",
            [.. ReceiptFileBytes.Named("IMG_0042.jpeg", 1, 2, 3), .. new byte[ImportForwardedReceipt.SmallestEmbeddedPhoto]]);
        Guid userId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            userId = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReceiptForwardingAddress>().SingleAsync(Ct)).UserId;
        }

        await Run(host, new ImportForwardedReceipt(userId, EmailId, logo, Embedded: true));
        Assert.Empty((await host.Client.GetFromJsonAsync<IReadOnlyList<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);

        await Run(host, new ImportForwardedReceipt(userId, EmailId, photo, Embedded: true));
        Assert.Equal("Cafe", Assert.Single((await host.Client.GetFromJsonAsync<IReadOnlyList<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!).Receipt.MerchantName);
    }

    [Fact]
    public async Task An_email_to_two_peoples_addresses_reaches_both()
    {
        await using var host = await Start();
        var mine = await Address(host.Client);
        var theirs = await Address(host.ClientForAnotherUser());

        await host.AnonymousClient().SendAsync(Signed(Received($"{mine}", File(Guid.NewGuid(), "a.pdf", "application/pdf"))
            .Replace($"\"{mine}\"", $"\"{mine}\",\"{theirs}\"")), Ct);

        Assert.Equal(2, (await Queued(host)).Select(job => job.UserId).Distinct().Count());
    }

    [Fact]
    public async Task One_address_can_only_have_so_many_files_read_in_a_day()
    {
        await using var host = await Start(dailyLimit: 2);
        var address = await Address(host.Client);

        var response = await host.AnonymousClient().SendAsync(Signed(Received(address!,
            [.. Enumerable.Range(1, 3).Select(n => File(Guid.NewGuid(), $"{n}.pdf", "application/pdf"))])), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, (await Queued(host)).Count);
    }

    [Theory]
    [InlineData("9999999999999")]
    [InlineData("-9223372036854775808")]
    public void A_timestamp_that_is_no_date_is_refused(string timestamp) =>
        Assert.False(WebhookSignature.Verify(Secret, "msg", timestamp, WebhookSignature.Sign(Secret, "msg", timestamp, "{}"), "{}", DateTimeOffset.UtcNow));

    [Fact]
    public async Task Mail_for_an_unknown_or_replaced_address_is_acknowledged_and_dropped()
    {
        await using var host = await Start();
        var old = await Address(host.Client);
        await host.Client.PostAsync("/receipts/forwarding-address", null, Ct);
        var anonymous = host.AnonymousClient();

        var replaced = await anonymous.SendAsync(Signed(Received(old!, File(Guid.NewGuid(), "a.pdf", "application/pdf"))), Ct);
        var unknown = await anonymous.SendAsync(Signed(Received($"aaaaaaaaaaaaaaaa@{Domain}", File(Guid.NewGuid(), "a.pdf", "application/pdf"))), Ct);
        var elsewhere = await anonymous.SendAsync(Signed(Received(old!.Replace(Domain, "other.example"), File(Guid.NewGuid(), "a.pdf", "application/pdf"))), Ct);

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, elsewhere.StatusCode);
        Assert.Empty(await Queued(host));
    }

    [Fact]
    public async Task A_queued_file_lands_in_the_owners_inbox_once_however_often_it_runs()
    {
        _transcription.Setup(service => service.Transcribe(It.IsAny<IFormFile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiptDraftResponse("stub", new SaveReceiptRequest
            {
                MerchantName = "Shop",
                Subtotal = 12,
                Total = 12,
                Items = [new ReceiptItemInput { Name = "Jacket", UnitPrice = 12, TotalPrice = 12 }]
            }));
        await using var host = await Start();
        var address = await Address(host.Client);
        var attachment = Guid.NewGuid();
        _resend.Files[attachment] = ("order.pdf", "application/pdf", ReceiptFileBytes.Named("order.pdf", 1, 2, 3));
        await host.AnonymousClient().SendAsync(Signed(Received(address!, File(attachment, "order.pdf", "application/pdf"))), Ct);
        var job = Assert.Single(await Queued(host));

        await Run(host, job);
        await Run(host, job);

        var inbox = await host.Client.GetFromJsonAsync<IReadOnlyList<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct);
        var row = Assert.Single(inbox!);
        Assert.Equal("Shop", row.Receipt.MerchantName);
        Assert.Empty((await host.ClientForAnotherUser().GetFromJsonAsync<IReadOnlyList<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
    }

    [Fact]
    public async Task A_file_that_is_not_what_its_name_says_is_skipped_without_retrying()
    {
        await using var host = await Start();
        var address = await Address(host.Client);
        var attachment = Guid.NewGuid();
        _resend.Files[attachment] = ("order.pdf", "application/pdf", [0x4D, 0x5A, 0x90]);
        await host.AnonymousClient().SendAsync(Signed(Received(address!, File(attachment, "order.pdf", "application/pdf"))), Ct);

        await Run(host, Assert.Single(await Queued(host)));

        Assert.Empty((await host.Client.GetFromJsonAsync<IReadOnlyList<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
    }

    [Fact]
    public async Task An_email_with_no_receipt_file_queues_its_body_instead()
    {
        await using var host = await Start();
        var address = await Address(host.Client);
        var anonymous = host.AnonymousClient();

        await anonymous.SendAsync(Signed(Received(address!, File(Guid.NewGuid(), "receipt.pdf", "application/pdf"))), Ct);
        Assert.Empty(await Queued<ImportForwardedEmailBody>(host, ImportForwardedEmailBody.Name));

        await anonymous.SendAsync(Signed(Received(address!, File(Guid.NewGuid(), "logo.png", "image/png", disposition: "inline", contentId: "logo"))), Ct);
        var job = Assert.Single(await Queued<ImportForwardedEmailBody>(host, ImportForwardedEmailBody.Name));
        Assert.Equal(EmailId, job.EmailId);
    }

    [Fact]
    public async Task A_body_reaches_every_recipient_and_counts_toward_the_daily_limit()
    {
        await using var host = await Start(dailyLimit: 1);
        var mine = await Address(host.Client);
        var theirs = await Address(host.ClientForAnotherUser());
        var body = Received($"{mine}").Replace($"\"{mine}\"", $"\"{mine}\",\"{theirs}\"");

        await host.AnonymousClient().SendAsync(Signed(body), Ct);
        await host.AnonymousClient().SendAsync(Signed(body), Ct);

        var queued = await Queued<ImportForwardedEmailBody>(host, ImportForwardedEmailBody.Name);
        Assert.Equal(2, queued.Count);
        Assert.Equal(2, queued.Select(job => job.UserId).Distinct().Count());
    }

    [Fact]
    public async Task An_html_order_email_lands_in_the_inbox_once_as_a_text_pdf()
    {
        IFormFile? read = null;
        byte[]? content = null;
        _transcription.Setup(service => service.Transcribe(It.IsAny<IFormFile>(), It.IsAny<CancellationToken>()))
            .Callback<IFormFile, CancellationToken>((file, _) =>
            {
                read = file;
                using var buffer = new MemoryStream();
                file.CopyTo(buffer);
                content = buffer.ToArray();
            })
            .ReturnsAsync(new ReceiptDraftResponse("stub", new SaveReceiptRequest
            {
                MerchantName = "Marketplace",
                Subtotal = 29.95m,
                Total = 29.95m,
                Items = [new ReceiptItemInput { Name = "Denim jacket", UnitPrice = 29.95m, TotalPrice = 29.95m }]
            }));
        await using var host = await Start();
        var address = await Address(host.Client);
        _resend.Emails[EmailId] = new ReceivedEmail("orders@shop.example", "Your order: denim jacket",
            "<html><head><style>td { color: red }</style></head><body><table><tr><td>Denim jacket</td><td>29,95&nbsp;€</td></tr></table></body></html>",
            null);
        await host.AnonymousClient().SendAsync(Signed(Received(address!)), Ct);
        var job = Assert.Single(await Queued<ImportForwardedEmailBody>(host, ImportForwardedEmailBody.Name));

        await Run(host, job);
        await Run(host, job);

        Assert.Equal("Your order denim jacket.pdf", read!.FileName);
        var text = Encoding.Latin1.GetString(content!);
        Assert.StartsWith("%PDF-", text);
        // The euro sign is 0x80 in WinAnsi, the encoding of the PDF's font.
        Assert.Contains("(Denim jacket   29,95 \u0080) Tj", text);
        Assert.DoesNotContain("color: red", text);
        var row = Assert.Single((await host.Client.GetFromJsonAsync<IReadOnlyList<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
        Assert.Equal("Marketplace", row.Receipt.MerchantName);
        _transcription.Verify(service => service.Transcribe(It.IsAny<IFormFile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class FakeResendInbound : IResendInbound
    {
        public Dictionary<Guid, (string Name, string Type, byte[] Content)> Files { get; } = [];
        public Dictionary<Guid, ReceivedEmail> Emails { get; } = [];

        public Task<ReceivedEmail?> Email(Guid emailId, CancellationToken ct) =>
            Task.FromResult(Emails.GetValueOrDefault(emailId));

        public Task<InboundAttachment?> Attachment(Guid emailId, Guid attachmentId, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(attachmentId, out var file)
                ? new InboundAttachment(attachmentId.ToString(), file.Name, file.Type, file.Content.Length, new Uri($"https://files.example/{attachmentId}"))
                : null);

        public Task<byte[]> Download(InboundAttachment attachment, CancellationToken ct) =>
            Task.FromResult(Files[Guid.Parse(attachment.Id)].Content);
    }
}
