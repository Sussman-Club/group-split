using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using GroupSplit.API.Errors;
using GroupSplit.API.Services.ReceiptTranscription;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// One request from file to inbox receipt, and the stream that tells open inboxes about it.
/// </summary>
public sealed class ReceiptImportEndpointTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Mock<IReceiptTranscriptionService> _transcription = new(MockBehavior.Strict);

    private static SaveReceiptRequest Reading(string merchant, string? fingerprint = null) => new()
    {
        MerchantName = merchant,
        ObservedFingerprint = fingerprint,
        Subtotal = 4,
        Total = 4,
        Items = [new ReceiptItemInput { Name = "Bread", UnitPrice = 4, TotalPrice = 4 }]
    };

    private Task<ApiEndpointHost> Start() =>
        ApiEndpointHost.StartAsync(services => services.AddScoped(_ => _transcription.Object));

    private void ReadsAs(SaveReceiptRequest reading) => _transcription
        .Setup(service => service.Transcribe(It.IsAny<IFormFile>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(new ReceiptDraftResponse("stub", reading));

    private static async Task<ReceiptImportResponse> Import(HttpClient client, byte[] bytes, SaveReceiptRequest? details = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(ReceiptFileBytes.Named("receipt.pdf", bytes));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "receipt.pdf");
        if (details is not null)
        {
            form.Add(new StringContent(JsonSerializer.Serialize(details, Json)), "receipt");
        }

        var response = await client.PostAsync("/receipts/inbox/import", form, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ReceiptImportResponse>(Json, Ct))!;
    }

    private static async Task<IReadOnlyList<ReceiptInboxResponse>> Inbox(HttpClient client) =>
        (await client.GetFromJsonAsync<IReadOnlyList<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!;

    [Fact]
    public async Task A_file_is_read_and_added_as_one_receipt_in_one_request()
    {
        ReadsAs(Reading("Bakery"));
        await using var host = await Start();

        var result = await Import(host.Client, [1, 2, 3]);

        Assert.Equal(ReceiptImportOutcome.Added, result.Outcome);
        var row = Assert.Single(await Inbox(host.Client));
        Assert.Equal(result.ReceiptId, row.Id);
        Assert.Equal("Bakery", row.Receipt.MerchantName);
        Assert.Single(row.Attachments);
    }

    [Fact]
    public async Task A_purchase_already_in_the_inbox_is_recognised_before_anything_is_added()
    {
        var fingerprint = new string('d', 64);
        ReadsAs(Reading("Warehouse", fingerprint));
        await using var host = await Start();
        var original = await Import(host.Client, [1, 2, 3]);

        // A reprint: different bytes, same purchase.
        var reprint = await Import(host.Client, [4, 5, 6]);

        Assert.Equal(ReceiptImportOutcome.AlreadyInInbox, reprint.Outcome);
        Assert.Equal(original.ReceiptId, reprint.ReceiptId);
        Assert.Single(await Inbox(host.Client));
    }

    [Fact]
    public async Task The_same_file_twice_is_not_read_twice()
    {
        ReadsAs(Reading("Bakery"));
        await using var host = await Start();
        var first = await Import(host.Client, [1, 2, 3]);

        var again = await Import(host.Client, [1, 2, 3]);

        Assert.Equal(ReceiptImportOutcome.AlreadyInInbox, again.Outcome);
        Assert.Equal(first.ReceiptId, again.ReceiptId);
        _transcription.Verify(service => service.Transcribe(It.IsAny<IFormFile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_failed_reading_keeps_the_file_as_an_unread_receipt_and_says_why()
    {
        _transcription
            .Setup(service => service.Transcribe(It.IsAny<IFormFile>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BadGatewayException(ErrorCodes.ReceiptTranscriptionProviderUnavailable, "The reader is busy."));
        await using var host = await Start();

        var result = await Import(host.Client, [1, 2, 3]);

        Assert.Equal(ReceiptImportOutcome.AddedUnread, result.Outcome);
        Assert.Equal(ErrorCodes.ReceiptTranscriptionProviderUnavailable, result.ReadFailureCode);
        Assert.Equal("The reader is busy.", result.ReadFailure);
        var row = Assert.Single(await Inbox(host.Client));
        Assert.Empty(row.Receipt.Items);
        Assert.Single(row.Attachments);
    }

    [Fact]
    public async Task A_reading_with_no_items_is_kept_unread_rather_than_saved()
    {
        ReadsAs(new SaveReceiptRequest { MerchantName = "Blurry", Total = 4 });
        await using var host = await Start();

        var result = await Import(host.Client, [1, 2, 3]);

        Assert.Equal(ReceiptImportOutcome.AddedUnread, result.Outcome);
        Assert.Equal(ErrorCodes.ReceiptInvalid, result.ReadFailureCode);
        Assert.Null(Assert.Single(await Inbox(host.Client)).Receipt.MerchantName);
    }

    [Fact]
    public async Task Details_sent_with_the_file_are_saved_without_reading_it()
    {
        await using var host = await Start();

        var result = await Import(host.Client, [1, 2, 3], Reading("Amazon"));

        Assert.Equal(ReceiptImportOutcome.Added, result.Outcome);
        Assert.Equal("Amazon", Assert.Single(await Inbox(host.Client)).Receipt.MerchantName);
        _transcription.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_open_inbox_is_told_as_soon_as_its_receipts_change()
    {
        ReadsAs(Reading("Bakery"));
        await using var host = await Start();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/receipts/inbox/changes");
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        await using var stream = await response.Content.ReadAsStreamAsync(Ct);
        await using var events = SseParser.Create(stream).EnumerateAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.True(await events.MoveNextAsync());
        Assert.Equal("ready", events.Current.EventType);

        await Import(host.Client, [1, 2, 3]);

        Assert.True(await events.MoveNextAsync());
        Assert.Equal("changed", events.Current.EventType);
        var mine = Assert.Single(await Inbox(host.Client));
        Assert.Equal("Bakery", mine.Receipt.MerchantName);
    }
}
