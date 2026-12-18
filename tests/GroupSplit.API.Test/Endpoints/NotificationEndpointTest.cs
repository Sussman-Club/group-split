using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using GroupEntity = GroupSplit.Data.Entities.Group;
using UserEntity = GroupSplit.Data.Entities.User;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// The notification list over the wire (#567): each account reads and marks only its own,
/// newest first, the support-ticket ones only while it is on the staff, and each says
/// where it opens.
/// </summary>
public class NotificationEndpointTest(SharedApiEndpointHost shared) : IClassFixture<SharedApiEndpointHost>, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ApiEndpointHost _host = shared.AsNewUser();
    private HttpClient Client => _host.Client;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<Guid> Me() => (await Client.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!.Id;

    private async Task<T> InDatabase<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var result = await work(db);
        await db.SaveChangesAsync(Ct);
        return result;
    }

    private static Notification Of(Guid user, PushNotificationKind kind, DateTimeOffset at, Guid? group = null, Guid? subject = null) => new()
    {
        UserId = user,
        Kind = kind,
        GroupId = group,
        SubjectId = subject,
        Text = PushNotificationKinds.Body(kind, "Flat"),
        CreatedAt = at
    };

    private Task<NotificationListResponse?> List(string query = "") =>
        Client.GetFromJsonAsync<NotificationListResponse>("/users/me/notifications" + query, Json, Ct);

    [Fact]
    public async Task The_list_is_newest_first_counts_the_unread_and_opens_the_expense()
    {
        var me = await Me();
        var now = DateTimeOffset.UtcNow;
        var (groupId, expenseId) = await InDatabase<(Guid, Guid)>(async db =>
        {
            var user = await db.Set<UserEntity>().SingleAsync(u => u.Id == me, Ct);
            var group = new GroupEntity { Name = "Flat", Users = { user } };
            var expense = new Expense { Name = "Rent", Amount = 10, DateTime = now, Group = group, UserId = me, EnteredById = me, Source = TransactionSource.Manual };
            var read = Of(me, PushNotificationKind.BankSyncIssue, now.AddMinutes(-9));
            read.ReadAt = now;
            db.AddRange(group, expense, read,
                Of(me, PushNotificationKind.ExpenseCreated, now.AddMinutes(-1), group.Id, expense.Id),
                Of(me, PushNotificationKind.Settlement, now.AddMinutes(-5), group.Id));
            return (group.Id, expense.Id);
        });

        var page = (await List())!;

        Assert.Equal(3, page.TotalCount);
        Assert.Equal(2, page.UnreadCount);
        Assert.Equal([PushNotificationKind.ExpenseCreated, PushNotificationKind.Settlement, PushNotificationKind.BankSyncIssue],
            page.Items.Select(n => n.Kind));
        Assert.Equal($"/groups/{groupId}/activity?expense={expenseId}", page.Items[0].Route);
        Assert.Equal("Flat", page.Items[0].GroupName);
        Assert.Equal("Rent", page.Items[0].SubjectName);
        Assert.Null(page.Items[1].SubjectName);
        Assert.Equal($"/groups/{groupId}", page.Items[1].Route);
        Assert.Equal("/account", page.Items[2].Route);

        var unread = (await List("?unreadOnly=true"))!;
        Assert.Equal(2, unread.TotalCount);
        Assert.All(unread.Items, n => Assert.Null(n.ReadAt));
    }

    [Fact]
    public async Task Marking_read_touches_only_the_callers_own_notifications()
    {
        var me = await Me();
        using var other = _host.ClientForAnotherUser();
        var them = (await other.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!.Id;
        var now = DateTimeOffset.UtcNow;
        var (first, second, theirs) = await InDatabase(db =>
        {
            var a = Of(me, PushNotificationKind.Settlement, now.AddMinutes(-1));
            var b = Of(me, PushNotificationKind.InvitationAccepted, now.AddMinutes(-2));
            var c = Of(them, PushNotificationKind.Settlement, now.AddMinutes(-3));
            db.AddRange(a, b, c);
            return Task.FromResult((a.Id, b.Id, c.Id));
        });

        // Somebody else's id among the caller's is passed over, not marked.
        var marked = await Client.PostAsJsonAsync("/users/me/notifications/read",
            new MarkNotificationsReadRequest([first, theirs]), Json, Ct);
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        Assert.Equal([second], (await List("?unreadOnly=true"))!.Items.Select(n => n.Id));

        var all = await Client.PostAsJsonAsync("/users/me/notifications/read", new MarkNotificationsReadRequest(), Json, Ct);
        Assert.Equal(HttpStatusCode.NoContent, all.StatusCode);
        Assert.Equal(0, (await List())!.UnreadCount);

        var theirList = (await other.GetFromJsonAsync<NotificationListResponse>("/users/me/notifications", Json, Ct))!;
        Assert.Equal(1, theirList.UnreadCount);
        Assert.Equal(theirs, Assert.Single(theirList.Items).Id);
    }

    [Fact]
    public async Task Marking_more_than_two_hundred_at_once_is_refused()
    {
        var ids = Enumerable.Range(0, MarkNotificationsReadRequest.MaxIds + 1).Select(_ => Guid.NewGuid()).ToList();

        var response = await Client.PostAsJsonAsync("/users/me/notifications/read", new MarkNotificationsReadRequest(ids), Json, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Support_ticket_notifications_show_only_while_the_account_is_on_the_staff()
    {
        var me = await Me();
        var now = DateTimeOffset.UtcNow;
        await InDatabase(db =>
        {
            db.AddRange(
                Of(me, PushNotificationKind.StaffTicketCreated, now.AddMinutes(-1)),
                Of(me, PushNotificationKind.Settlement, now.AddMinutes(-2)));
            return Task.FromResult(0);
        });

        Assert.Equal([PushNotificationKind.Settlement], (await List())!.Items.Select(n => n.Kind));

        await InDatabase(db =>
        {
            db.Add(new StaffMember { UserId = me, Active = true, LastVerifiedAt = now });
            return Task.FromResult(0);
        });

        Assert.Equal([PushNotificationKind.StaffTicketCreated, PushNotificationKind.Settlement],
            (await List())!.Items.Select(n => n.Kind));
    }
}
