using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services;
using GroupSplit.API.Services.ReceiptTranscription;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// The private source-file routes for both sides of the receipt flow: an expense and an
/// imported bank row waiting to be filed.
/// </summary>
public class ReceiptAttachmentEndpointTest : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] StoredFile = ReceiptFileBytes.Named("receipt.jpg", 1, 2, 3, 4);

    private readonly Mock<IAmazonS3> _storage = new(MockBehavior.Strict);
    private readonly Mock<IReceiptTranscriptionService> _transcription = new(MockBehavior.Strict);
    private ApiEndpointHost _host = null!;

    private HttpClient Client => _host.Client;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _storage
            .Setup(storage => storage.PutObjectAsync(
                It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PutObjectResponse());
        _storage
            .Setup(storage => storage.GetObjectAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new GetObjectResponse
            {
                ResponseStream = new MemoryStream(StoredFile.ToArray())
            });
        _storage
            .Setup(storage => storage.DeleteObjectAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        _transcription
            .Setup(service => service.Transcribe(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid attachmentId, CancellationToken _) =>
                new ReceiptTranscriptionResponse(attachmentId, "stub", new SaveReceiptRequest
                {
                    Subtotal = 4m,
                    Total = 4m,
                    Items = [new ReceiptItemInput
                    {
                        Name = "Receipt item",
                        UnitPrice = 4m,
                        Quantity = 1m,
                        TotalPrice = 4m
                    }]
                }));
        _host = await ApiEndpointHost.StartAsync(services =>
        {
            services.AddSingleton(_storage.Object);
            services.AddSingleton(_transcription.Object);
            services.Configure<ReceiptStorageOptions>(options => options.BucketName = "receipts-test");
        });
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("receipt.png", "image/png", "image/png")]
    [InlineData("receipt.JPG", "image/jpeg", "image/jpeg")]
    [InlineData("receipt.jpeg", "image/jpeg", "image/jpeg")]
    [InlineData("receipt.jpe", "image/jpeg", "image/jpeg")]
    [InlineData("receipt.jpge", "application/octet-stream", "image/jpeg")]
    [InlineData("blank.jpge", "", "image/jpeg")]
    [InlineData("receipt.jpg", "image/jpg", "image/jpeg")]
    [InlineData("receipt.webp", "image/webp", "image/webp")]
    [InlineData("receipt.pdf", "application/pdf", "application/pdf")]
    [InlineData("scanner.pdf", "application/octet-stream", "application/pdf")]
    public async Task File_variants_are_stored_and_downloaded_with_the_canonical_type(
        string name, string type, string expected)
    {
        var expenseId = await CreateExpense();
        var upload = await Client.PostAsync($"/transactions/{expenseId}/receipt-attachments",
            FileContent(name, type), Ct);
        upload.EnsureSuccessStatusCode();
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        Assert.Equal(name, attachment.FileName);
        Assert.Equal(expected, attachment.ContentType);
        using var download = await Client.GetAsync(
            $"/transactions/{expenseId}/receipt-attachments/{attachment.Id}", Ct);
        Assert.Equal(expected, download.Content.Headers.ContentType?.MediaType);
        Assert.Equal(StoredFile, await download.Content.ReadAsByteArrayAsync(Ct));
    }

    /// <summary>
    /// A program renamed to a receipt's name passes the extension and the declared type. Its
    /// first bytes give it away, and it is refused before anything reaches storage.
    /// </summary>
    [Fact]
    public async Task A_file_that_is_not_what_its_name_says_is_refused_before_storage()
    {
        var expenseId = await CreateExpense();
        using var form = new MultipartFormDataContent();
        var program = new ByteArrayContent([0x4D, 0x5A, 0x90, 0x00, 0x03]);
        program.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(program, "file", "invoice.pdf");

        var upload = await Client.PostAsync($"/transactions/{expenseId}/receipt-attachments", form, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, upload.StatusCode);
        Assert.Contains("RECEIPT_ATTACHMENT_INVALID", await upload.Content.ReadAsStringAsync(Ct));
        _storage.Verify(storage => storage.PutObjectAsync(
            It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_expense_attachment_can_be_uploaded_listed_downloaded_transcribed_and_deleted()
    {
        var expenseId = await CreateExpense();

        var upload = await Client.PostAsync(
            $"/transactions/{expenseId}/receipt-attachments", FileContent("dinner.jpg", "image/jpeg"), Ct);

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        Assert.Equal(expenseId, attachment.ExpenseId);
        Assert.Equal("dinner.jpg", attachment.FileName);
        Assert.Equal("image/jpeg", attachment.ContentType);
        Assert.Equal(StoredFile.Length, attachment.Length);
        Assert.Null(attachment.ReceiptId);

        var listed = await Client.GetFromJsonAsync<List<ReceiptAttachmentResponse>>(
            $"/transactions/{expenseId}/receipt-attachments", Json, Ct);
        Assert.Equal(attachment, Assert.Single(listed!));

        var downloaded = await Client.GetAsync(
            $"/transactions/{expenseId}/receipt-attachments/{attachment.Id}", Ct);
        Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);
        Assert.Equal("image/jpeg", downloaded.Content.Headers.ContentType?.MediaType);
        Assert.Equal(StoredFile, await downloaded.Content.ReadAsByteArrayAsync(Ct));
        Assert.Contains("dinner.jpg", downloaded.Content.Headers.ContentDisposition?.FileNameStar ?? "");

        var preview = await Client.GetAsync(
            $"/transactions/{expenseId}/receipt-attachments/{attachment.Id}?inline=true", Ct);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("image/jpeg", preview.Content.Headers.ContentType?.MediaType);
        Assert.Equal(StoredFile, await preview.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("inline", preview.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("dinner.jpg", preview.Content.Headers.ContentDisposition?.FileNameStar ?? "");

        var transcribed = await Client.PostAsync(
            $"/transactions/{expenseId}/receipt-attachments/{attachment.Id}/transcribe", null, Ct);
        Assert.Equal(HttpStatusCode.OK, transcribed.StatusCode);
        var draft = (await transcribed.Content.ReadFromJsonAsync<ReceiptTranscriptionResponse>(Json, Ct))!;
        Assert.Equal(attachment.Id, draft.AttachmentId);
        Assert.Equal("Receipt item", Assert.Single(draft.Receipt.Items).Name);

        var deleted = await Client.DeleteAsync(
            $"/transactions/{expenseId}/receipt-attachments/{attachment.Id}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var afterDelete = await Client.GetFromJsonAsync<List<ReceiptAttachmentResponse>>(
            $"/transactions/{expenseId}/receipt-attachments", Json, Ct);
        Assert.Empty(afterDelete!);
        _storage.Verify(storage => storage.PutObjectAsync(
            It.Is<PutObjectRequest>(request => request.BucketName == "receipts-test"
                && request.Key.StartsWith($"{expenseId:N}/", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Once);
        _storage.Verify(storage => storage.GetObjectAsync(
            "receipts-test",
            It.Is<string>(key => key.StartsWith($"{expenseId:N}/", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        _storage.Verify(storage => storage.DeleteObjectAsync(
            "receipts-test", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _transcription.Verify(service => service.Transcribe(
            expenseId, attachment.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Every route that serves or changes a receipt file, asked by somebody with no claim
    /// on it. Each is a 404, and none of them touches storage.
    /// </summary>
    /// <remarks>
    /// Transcribing is not asked here: this host mocks the transcription service, and the
    /// real one reads the file through the same download that is refused below.
    /// </remarks>
    [Fact]
    public async Task A_stranger_can_neither_read_nor_change_another_persons_receipt_files()
    {
        var expenseId = await CreateExpense();
        var upload = await Client.PostAsync(
            $"/transactions/{expenseId}/receipt-attachments", FileContent("dinner.jpg", "image/jpeg"), Ct);
        upload.EnsureSuccessStatusCode();
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;

        var draftId = Guid.NewGuid();
        var draftUpload = await Client.PostAsync(
            $"/receipts/inbox/{draftId}/files", FileContent("bill.pdf", "application/pdf"), Ct);
        draftUpload.EnsureSuccessStatusCode();
        var draftFile = (await draftUpload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;

        _storage.Invocations.Clear();
        using var other = _host.ClientForAnotherUser();

        Assert.Equal(HttpStatusCode.NotFound,
            (await other.GetAsync($"/transactions/{expenseId}/receipt-attachments", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.GetAsync($"/transactions/{expenseId}/receipt-attachments/{attachment.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.DeleteAsync($"/transactions/{expenseId}/receipt-attachments/{attachment.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.GetAsync($"/transactions/{expenseId}/receipt", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.GetAsync($"/receipts/inbox/{draftId}/files/{draftFile.Id}", Ct)).StatusCode);

        Assert.Empty(_storage.Invocations);

        // And the owner still has both, so the refusals above were not a broken route.
        Assert.Equal(HttpStatusCode.OK,
            (await Client.GetAsync($"/transactions/{expenseId}/receipt-attachments/{attachment.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await Client.GetAsync($"/receipts/inbox/{draftId}/files/{draftFile.Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Bank_row_receipt_attachment_routes_are_removed()
    {
        var response = await Client.GetAsync($"/inbox/{Guid.NewGuid()}/receipt-attachments", Ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Deleting_an_expense_removes_all_receipt_objects_and_metadata()
    {
        var expenseId = await CreateExpense();

        var upload = await Client.PostAsync(
            $"/transactions/{expenseId}/receipt-attachments", FileContent("dinner.jpg", "image/jpeg"), Ct);
        upload.EnsureSuccessStatusCode();
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;

        var secondUpload = await Client.PostAsync(
            $"/transactions/{expenseId}/receipt-attachments", FileContent("dinner.pdf", "application/pdf"), Ct);
        secondUpload.EnsureSuccessStatusCode();
        var secondAttachment =
            (await secondUpload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;

        var deleted = await Client.DeleteAsync($"/transactions/{expenseId}", Ct);

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Empty(await db.Set<ReceiptAttachment>()
                .Where(candidate => candidate.Id == attachment.Id || candidate.Id == secondAttachment.Id)
                .ToListAsync(Ct));
        }

        _storage.Verify(storage => storage.DeleteObjectAsync(
            "receipts-test",
            It.Is<string>(key => key.StartsWith($"{expenseId:N}/", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Deleting_an_expense_returns_its_inbox_receipt_and_file_to_waiting()
    {
        var receiptId = Guid.NewGuid();
        var upload = await Client.PostAsync($"/receipts/inbox/{receiptId}/files", FileContent("receipt.pdf", "application/pdf"), Ct);
        upload.EnsureSuccessStatusCode();
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        var details = new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Subtotal = 10m,
            Total = 10m,
            Items = [new ReceiptItemInput { Name = "Lunch", UnitPrice = 10m, TotalPrice = 10m }]
        };
        (await Client.PutAsJsonAsync($"/receipts/inbox/{receiptId}", new SaveReceiptInboxRequest { Receipt = details }, Json, Ct)).EnsureSuccessStatusCode();
        var file = new FileReceiptInboxRequest
        {
            NewExpense = new CreateTransactionRequest
            {
                Name = "Lunch",
                Amount = 10m,
                Currency = "USD",
                DateTime = DateTimeOffset.UtcNow
            }
        };
        var filedResponse = await Client.PostAsJsonAsync($"/receipts/inbox/{receiptId}/file", file, Json, Ct);
        filedResponse.EnsureSuccessStatusCode();
        var filed = (await filedResponse.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json, Ct))!;

        (await Client.DeleteAsync($"/transactions/{filed.ExpenseId}", Ct)).EnsureSuccessStatusCode();

        var waiting = Assert.Single((await Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
        Assert.Equal(receiptId, waiting.Id);
        Assert.Null(waiting.ExpenseId);
        Assert.Equal("Shop", waiting.Receipt.MerchantName);
        Assert.Equal("Lunch", Assert.Single(waiting.Receipt.Items).Name);
        Assert.Equal(attachment.Id, Assert.Single(waiting.Attachments).Id);
        var download = await Client.GetAsync($"/receipts/inbox/{receiptId}/files/{attachment.Id}", Ct);
        download.EnsureSuccessStatusCode();
        Assert.Equal(StoredFile, await download.Content.ReadAsByteArrayAsync(Ct));
        _storage.Verify(storage => storage.DeleteObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        using var other = _host.ClientForAnotherUser();
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/receipts/inbox/{receiptId}", Ct)).StatusCode);
        (await Client.PostAsJsonAsync($"/receipts/inbox/{receiptId}/file", file, Json, Ct)).EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Taking the bill off an expense, rather than deleting the expense, still leaves the
    /// uploader their copy: the receipt and its file go back to their inbox as waiting, and
    /// nothing is removed from storage.
    /// </summary>
    [Fact]
    public async Task Deleting_an_expenses_receipt_returns_it_and_its_file_to_the_inbox()
    {
        var receiptId = Guid.NewGuid();
        var upload = await Client.PostAsync($"/receipts/inbox/{receiptId}/files", FileContent("receipt.pdf", "application/pdf"), Ct);
        upload.EnsureSuccessStatusCode();
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        var details = new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Subtotal = 10m,
            Total = 10m,
            Items = [new ReceiptItemInput { Name = "Lunch", UnitPrice = 10m, TotalPrice = 10m }]
        };
        (await Client.PutAsJsonAsync($"/receipts/inbox/{receiptId}", new SaveReceiptInboxRequest { Receipt = details }, Json, Ct)).EnsureSuccessStatusCode();
        var file = new FileReceiptInboxRequest
        {
            NewExpense = new CreateTransactionRequest
            {
                Name = "Lunch",
                Amount = 10m,
                Currency = "USD",
                DateTime = DateTimeOffset.UtcNow
            }
        };
        var filedResponse = await Client.PostAsJsonAsync($"/receipts/inbox/{receiptId}/file", file, Json, Ct);
        filedResponse.EnsureSuccessStatusCode();
        var expenseId = (await filedResponse.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json, Ct))!.ExpenseId;

        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"/transactions/{expenseId}/receipt", Ct)).StatusCode);

        var waiting = Assert.Single((await Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
        Assert.Equal(receiptId, waiting.Id);
        Assert.Null(waiting.ExpenseId);
        Assert.Equal("Lunch", Assert.Single(waiting.Receipt.Items).Name);
        Assert.Equal(attachment.Id, Assert.Single(waiting.Attachments).Id);
        var download = await Client.GetAsync($"/receipts/inbox/{receiptId}/files/{attachment.Id}", Ct);
        download.EnsureSuccessStatusCode();
        Assert.Equal(StoredFile, await download.Content.ReadAsByteArrayAsync(Ct));

        // The expense stays, without the bill or its file.
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync($"/transactions/{expenseId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/transactions/{expenseId}/receipt", Ct)).StatusCode);
        Assert.Empty((await Client.GetFromJsonAsync<List<ReceiptAttachmentResponse>>(
            $"/transactions/{expenseId}/receipt-attachments", Json, Ct))!);
        _storage.Verify(storage => storage.DeleteObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A file another member added to the expense was linked to the owner's bill, and went
    /// back with it to the owner's private inbox -- where the owner could read or delete it,
    /// even after leaving the group (#456). It stays with the group now.
    /// </summary>
    [Fact]
    public async Task Another_members_file_stays_with_the_group_when_the_bill_comes_off()
    {
        var (groupId, member) = await AGroupWithAnotherMember();
        var (receiptId, own, expenseId) = await FileAReceiptInto(groupId);
        var theirs = await UploadTo(member, expenseId);

        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"/transactions/{expenseId}/receipt", Ct)).StatusCode);

        var waiting = Assert.Single((await Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
        Assert.Equal(own, Assert.Single(waiting.Attachments).Id);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Client.GetAsync($"/receipts/inbox/{receiptId}/files/{theirs}", Ct)).StatusCode);
        var onExpense = (await member.GetFromJsonAsync<List<ReceiptAttachmentResponse>>(
            $"/transactions/{expenseId}/receipt-attachments", Json, Ct))!;
        Assert.Equal(theirs, Assert.Single(onExpense).Id);
    }

    [Fact]
    public async Task Another_members_file_does_not_follow_the_bill_when_the_expense_is_deleted()
    {
        var (groupId, member) = await AGroupWithAnotherMember();
        var (receiptId, own, expenseId) = await FileAReceiptInto(groupId);
        var theirs = await UploadTo(member, expenseId);

        (await member.DeleteAsync($"/transactions/{expenseId}", Ct)).EnsureSuccessStatusCode();

        var waiting = Assert.Single((await Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
        Assert.Equal(receiptId, waiting.Id);
        Assert.Equal(own, Assert.Single(waiting.Attachments).Id);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Client.GetAsync($"/receipts/inbox/{receiptId}/files/{theirs}", Ct)).StatusCode);
    }

    /// <summary>
    /// The uploader of a receipt filed onto somebody else's expense kept reading it, with
    /// the group's later edits, after leaving the group (#607).
    /// </summary>
    [Fact]
    public async Task A_filed_receipt_is_hidden_from_its_uploader_once_they_cannot_read_the_expense()
    {
        var (groupId, member) = await AGroupWithAnotherMember();
        var memberId = (await member.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!.Id;
        var meId = (await Client.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!.Id;
        var (receiptId, _, _) = await FileAReceiptInto(groupId, paidBy: memberId);
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync($"/receipts/inbox/{receiptId}", Ct)).StatusCode);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var mine = await db.Set<GroupMembership>().SingleAsync(m => m.GroupId == groupId && m.UserId == meId, Ct);
            mine.LeftAt = DateTimeOffset.UtcNow;
            mine.LeftReason = LeftReason.Left;
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/receipts/inbox/{receiptId}", Ct)).StatusCode);
    }

    private async Task<(Guid GroupId, HttpClient Member)> AGroupWithAnotherMember()
    {
        var created = await Client.PostAsJsonAsync("/groups", new CreateGroupRequest { Name = "Flat" }, Json, Ct);
        created.EnsureSuccessStatusCode();
        var groupId = (await created.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("id").GetGuid();
        var member = _host.ClientForAnotherUser();
        var memberId = (await member.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!.Id;

        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Add(new GroupMembership { GroupId = groupId, UserId = memberId, JoinedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);

        return (groupId, member);
    }

    /// <summary>An inbox receipt with one file of the host user's, filed as a new expense in the group.</summary>
    private async Task<(Guid ReceiptId, Guid AttachmentId, Guid ExpenseId)> FileAReceiptInto(Guid groupId, Guid? paidBy = null)
    {
        var receiptId = Guid.NewGuid();
        var upload = await Client.PostAsync($"/receipts/inbox/{receiptId}/files", FileContent("receipt.pdf", "application/pdf"), Ct);
        upload.EnsureSuccessStatusCode();
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        var details = new SaveReceiptRequest
        {
            MerchantName = "Shop",
            Subtotal = 10m,
            Total = 10m,
            Items = [new ReceiptItemInput { Name = "Lunch", UnitPrice = 10m, TotalPrice = 10m }]
        };
        (await Client.PutAsJsonAsync($"/receipts/inbox/{receiptId}", new SaveReceiptInboxRequest { Receipt = details }, Json, Ct)).EnsureSuccessStatusCode();
        var filed = await Client.PostAsJsonAsync($"/receipts/inbox/{receiptId}/file", new FileReceiptInboxRequest
        {
            NewExpense = new CreateTransactionRequest
            {
                Name = "Lunch",
                Amount = 10m,
                Currency = "USD",
                DateTime = DateTimeOffset.UtcNow,
                GroupId = groupId,
                PaidByUserId = paidBy
            }
        }, Json, Ct);
        filed.EnsureSuccessStatusCode();
        var expenseId = (await filed.Content.ReadFromJsonAsync<ReceiptInboxResponse>(Json, Ct))!.ExpenseId!.Value;
        return (receiptId, attachment.Id, expenseId);
    }

    private async Task<Guid> UploadTo(HttpClient client, Guid expenseId)
    {
        var upload = await client.PostAsync($"/transactions/{expenseId}/receipt-attachments",
            FileContent("photo.png", "image/png"), Ct);
        upload.EnsureSuccessStatusCode();
        return (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!.Id;
    }

    [Fact]
    public async Task Reuploading_a_missing_inbox_file_restores_its_object_without_a_duplicate()
    {
        var id = Guid.NewGuid();
        var first = await Client.PostAsync($"/receipts/inbox/{id}/files", FileContent("receipt.pdf", "application/pdf"), Ct);
        first.EnsureSuccessStatusCode();
        var attachment = (await first.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        _storage.Setup(storage => storage.GetObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/receipts/inbox/{id}/files/{attachment.Id}", Ct)).StatusCode);

        var retry = await Client.PostAsync($"/receipts/inbox/{Guid.NewGuid()}/files", FileContent("receipt.pdf", "application/pdf"), Ct);
        retry.EnsureSuccessStatusCode();
        var restored = (await retry.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        Assert.Equal(attachment.Id, restored.Id);
        Assert.Equal(id, restored.ReceiptId);
        _storage.Verify(storage => storage.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Expense_with_an_original_file_cannot_receive_another_inbox_receipt()
    {
        var expenseId = await CreateExpense();
        (await Client.PostAsync($"/transactions/{expenseId}/receipt-attachments", FileContent("first.pdf", "application/pdf"), Ct)).EnsureSuccessStatusCode();
        var receiptId = Guid.NewGuid();
        var receipt = new SaveReceiptInboxRequest
        {
            Receipt = new SaveReceiptRequest
            {
                MerchantName = "Shop",
                PurchaseDate = DateOnly.FromDateTime(DateTime.UtcNow),
                Subtotal = 10m,
                Total = 10m,
                Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 10m, TotalPrice = 10m }]
            }
        };
        (await Client.PutAsJsonAsync($"/receipts/inbox/{receiptId}", receipt, Json, Ct)).EnsureSuccessStatusCode();

        var matches = await Client.GetFromJsonAsync<List<ReceiptExpenseCandidate>>($"/receipts/inbox/{receiptId}/matches", Json, Ct);
        Assert.True(Assert.Single(matches!, match => match.Id == expenseId).HasReceipt);
        var refused = await Client.PostAsJsonAsync($"/receipts/inbox/{receiptId}/file", new FileReceiptInboxRequest { ExpenseId = expenseId }, Json, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Single((await Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);
    }

    [Fact]
    public async Task Added_inbox_shows_expense_files_and_itemized_receipts_once_and_respects_access()
    {
        var expenseId = await CreateExpense();
        var upload = await Client.PostAsync($"/transactions/{expenseId}/receipt-attachments", FileContent("direct.pdf", "application/pdf"), Ct);
        upload.EnsureSuccessStatusCode();
        var attachment = (await upload.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        var initial = (await Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&pageSize=200", Json, Ct))!.Items;
        var fileOnly = Assert.Single(initial!, row => row.ExpenseId == expenseId);
        Assert.True(fileOnly.ExpenseOnly);
        Assert.Equal(attachment.Id, Assert.Single(fileOnly.Attachments).Id);
        using var other = _host.ClientForAnotherUser();
        Assert.DoesNotContain((await other.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&pageSize=200", Json, Ct))!.Items, row => row.ExpenseId == expenseId);

        var receipt = new SaveReceiptRequest
        {
            MerchantName = "Market",
            Subtotal = 10m,
            Total = 10m,
            Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 10m, TotalPrice = 10m }]
        };
        (await Client.PutAsJsonAsync($"/transactions/{expenseId}/receipt", receipt, Json, Ct)).EnsureSuccessStatusCode();
        var after = (await Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&pageSize=200", Json, Ct))!.Items;
        var combined = Assert.Single(after!, row => row.ExpenseId == expenseId);
        Assert.True(combined.ExpenseOnly);
        Assert.Equal("Market", combined.Receipt.MerchantName);
        Assert.Equal(attachment.Id, Assert.Single(combined.Attachments).Id);
    }

    [Fact]
    public async Task Added_inbox_names_and_dates_an_itemized_bill_after_its_expense()
    {
        var expenseId = await CreateExpense();
        var bill = new SaveReceiptRequest
        {
            Subtotal = 10m,
            Total = 10m,
            Items = [new ReceiptItemInput { Name = "Item", UnitPrice = 10m, TotalPrice = 10m }]
        };
        (await Client.PutAsJsonAsync($"/transactions/{expenseId}/receipt", bill, Json, Ct)).EnsureSuccessStatusCode();

        var added = (await Client.GetFromJsonAsync<PagedResponse<ReceiptInboxResponse>>("/receipts/inbox/pages?status=Added&pageSize=200", Json, Ct))!.Items;
        var row = Assert.Single(added!, row => row.ExpenseId == expenseId);
        Assert.Equal("Dinner", row.Receipt.MerchantName);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), row.Receipt.PurchaseDate);
    }

    [Fact]
    public async Task Retailer_identity_deduplicates_different_files_per_user_and_keeps_filed_receipts()
    {
        var fingerprint = new string('a', 64);
        var firstId = Guid.NewGuid();
        using var first = FileContent("first.pdf", "application/pdf");
        first.Add(new StringContent(fingerprint), "importFingerprint");
        var created = await Client.PostAsync($"/receipts/inbox/{firstId}/files", first, Ct);
        created.EnsureSuccessStatusCode();
        var saved = (await created.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        var nextId = Guid.NewGuid();
        using var retry = new MultipartFormDataContent();
        var changed = new ByteArrayContent(ReceiptFileBytes.Named("different.pdf", 9, 8, 7));
        changed.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        retry.Add(changed, "file", "different.pdf");
        retry.Add(new StringContent(fingerprint.ToUpperInvariant()), "importFingerprint");
        var repeated = await Client.PostAsync($"/receipts/inbox/{nextId}/files", retry, Ct);
        repeated.EnsureSuccessStatusCode();
        var existing = (await repeated.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!;
        Assert.Equal(firstId, existing.ReceiptId);
        Assert.Equal(saved.Id, existing.Id);
        Assert.Single((await Client.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);

        using var other = _host.ClientForAnotherUser();
        using var otherFile = FileContent("other.pdf", "application/pdf");
        otherFile.Add(new StringContent(fingerprint), "importFingerprint");
        var otherId = Guid.NewGuid();
        (await other.PostAsync($"/receipts/inbox/{otherId}/files", otherFile, Ct)).EnsureSuccessStatusCode();
        Assert.Single((await other.GetFromJsonAsync<List<ReceiptInboxResponse>>("/receipts/inbox", Json, Ct))!);

        var fileRequest = new FileReceiptInboxRequest { NewExpense = new CreateTransactionRequest { Name = "Purchase", Amount = 10m, Currency = "USD", DateTime = DateTimeOffset.UtcNow } };
        (await Client.PostAsJsonAsync($"/receipts/inbox/{firstId}/file", fileRequest, Json, Ct)).EnsureSuccessStatusCode();
        using var afterFiling = FileContent("again.pdf", "application/pdf");
        afterFiling.Add(new StringContent(fingerprint), "importFingerprint");
        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsync($"/receipts/inbox/{Guid.NewGuid()}/files", afterFiling, Ct)).StatusCode);
    }

    [Fact]
    public async Task Identical_retry_teaches_an_existing_receipt_its_retailer_identity()
    {
        var receiptId = Guid.NewGuid();
        (await Client.PostAsync($"/receipts/inbox/{receiptId}/files", FileContent("old.pdf", "application/pdf"), Ct)).EnsureSuccessStatusCode();
        var fingerprint = new string('b', 64);
        using var retry = FileContent("retry.pdf", "application/pdf");
        retry.Add(new StringContent(fingerprint), "importFingerprint");
        (await Client.PostAsync($"/receipts/inbox/{Guid.NewGuid()}/files", retry, Ct)).EnsureSuccessStatusCode();
        using var changed = new MultipartFormDataContent();
        var file = new ByteArrayContent(ReceiptFileBytes.Named("changed.pdf", 5, 6, 7));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        changed.Add(file, "file", "changed.pdf");
        changed.Add(new StringContent(fingerprint), "importFingerprint");
        var response = await Client.PostAsync($"/receipts/inbox/{Guid.NewGuid()}/files", changed, Ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal(receiptId, (await response.Content.ReadFromJsonAsync<ReceiptAttachmentResponse>(Json, Ct))!.ReceiptId);
    }

    [Fact]
    public async Task Invalid_retailer_identity_is_refused_before_upload()
    {
        using var form = FileContent("receipt.pdf", "application/pdf");
        form.Add(new StringContent("not-a-hash"), "importFingerprint");
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.PostAsync($"/receipts/inbox/{Guid.NewGuid()}/files", form, Ct)).StatusCode);
        _storage.Verify(storage => storage.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<Guid> CreateExpense(decimal amount = 10m)
    {
        var response = await Client.PostAsJsonAsync("/transactions", new CreateTransactionRequest
        {
            Name = "Dinner",
            Amount = amount,
            DateTime = DateTimeOffset.UtcNow
        }, Json, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Json, Ct))
            .GetProperty("id").GetGuid();
    }

    private async Task<BankTransaction> CreateBankRow()
    {
        // Any authenticated request provisions the host user used by VisibleBank.
        await Client.GetAsync("/bank-connections", Ct);

        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Set<Data.Entities.User>().SingleAsync(Ct);
        var connection = new BankConnection
        {
            User = user,
            Provider = "test",
            ProviderItemId = $"item-{Guid.NewGuid():N}",
            InstitutionName = "Test bank",
            AccessTokenCiphertext = "not-used",
            LinkedAt = DateTimeOffset.UtcNow
        };
        connection.Accounts.Add(new LinkedAccount
        {
            ProviderAccountId = $"account-{Guid.NewGuid():N}",
            Name = "Checking",
            Type = "depository"
        });
        db.Add(connection);
        await db.SaveChangesAsync(Ct);

        var row = new BankTransaction
        {
            Account = connection.Accounts.Single(),
            ProviderTransactionId = $"transaction-{Guid.NewGuid():N}",
            Date = new DateOnly(2026, 9, 15),
            Amount = 10m,
            Description = "TEST PURCHASE",
            RawJson = "{}",
            ImportedAt = DateTimeOffset.UtcNow
        };
        db.Add(row);
        await db.SaveChangesAsync(Ct);
        return row;
    }

    private static MultipartFormDataContent FileContent(string name, string contentType)
    {
        var content = new MultipartFormDataContent();
        // The stored file itself for a JPG, so what was uploaded is what the fake storage hands
        // back; another type gets its own signature, so it is a file of that type.
        var file = new ByteArrayContent(Path.GetExtension(name).ToLowerInvariant() is ".jpg"
            ? StoredFile
            : ReceiptFileBytes.Named(name, 1, 2, 3, 4));
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        content.Add(file, "file", name);
        return content;
    }
}
