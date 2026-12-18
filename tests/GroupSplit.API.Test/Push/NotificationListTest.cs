using System.Text.Json;
using GroupSplit.API.Services;
using GroupSplit.API.Services.Push;
using GroupSplit.API.Test.Base;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Moq;
using UserEntity = GroupSplit.Data.Entities.User;
using GroupEntity = GroupSplit.Data.Entities.Group;

namespace GroupSplit.API.Test.Push;

/// <summary>
/// The notification list (#567) is filled where the pushes are queued: every member who would
/// be told is, whether or not they have a device, and the push itself only goes where it is
/// turned on.
/// </summary>
public sealed class NotificationListTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Creating_an_expense_lists_it_for_every_other_current_member_and_pushes_only_to_enabled_devices()
    {
        var actor = GetService<ICurrentUser>().User;
        var recipient = new UserEntity { FirstName = "Member" };
        var withoutDevice = new UserEntity { FirstName = "No phone" };
        var outsider = new UserEntity { FirstName = "Outsider" };
        var departed = new UserEntity { FirstName = "Departed" };
        var group = new GroupEntity { Name = "Trip" };
        group.Users.Add(actor);
        group.Users.Add(recipient);
        group.Users.Add(withoutDevice);
        group.Users.Add(departed);
        DbContext.AddRange(group, outsider);
        await DbContext.SaveChangesAsync(Ct);
        var membership = await DbContext.Set<GroupMembership>().SingleAsync(m => m.GroupId == group.Id && m.UserId == departed.Id, Ct);
        membership.LeftAt = DateTimeOffset.UtcNow;

        PushDevice Device(UserEntity user, string token, bool enabled = true, bool stale = false) => new()
        {
            UserId = user.Id,
            Token = token,
            ExpensesEnabled = enabled,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(stale ? -31 : 0)
        };
        var first = Device(recipient, "phone");
        var second = Device(recipient, "tablet");
        DbContext.AddRange(first, second, Device(recipient, "disabled", false), Device(recipient, "stale", stale: true),
            Device(actor, "actor"), Device(outsider, "outsider"), Device(departed, "departed"));
        await DbContext.SaveChangesAsync(Ct);

        var expense = await GetService<ITransactionService>().Create(new CreateTransactionRequest
        {
            GroupId = group.Id,
            Name = "Lunch",
            Amount = 12,
            DateTime = DateTimeOffset.UtcNow
        });

        var listed = await DbContext.Set<Notification>().ToListAsync(Ct);
        Assert.Equal(new[] { recipient.Id, withoutDevice.Id }.Order(), listed.Select(n => n.UserId).Order());
        Assert.All(listed, n =>
        {
            Assert.Equal(PushNotificationKind.ExpenseCreated, n.Kind);
            Assert.Equal(group.Id, n.GroupId);
            Assert.Equal(expense.Id, n.SubjectId);
            Assert.Equal("An expense was added to Trip.", n.Text);
            Assert.Null(n.ReadAt);
        });

        var rows = await DbContext.Set<BackgroundJob>().Where(j => j.Type == SendPushNotification.Name).ToListAsync(Ct);
        // Held back a little, so a burst goes out as one push.
        Assert.All(rows, row => Assert.True(row.AvailableAt >= row.CreatedAt + PushNotificationQueue.GroupingDelay));
        var queued = rows.Select(row => JsonSerializer.Deserialize<SendPushNotification>(row.Payload)!).ToList();
        Assert.DoesNotContain(rows, row => row.Payload.Contains("phone") || row.Payload.Contains("tablet"));
        Assert.Equal(new[] { first.Id, second.Id }.Order(), queued.Select(d => d.DeviceId).Order());
        Assert.All(queued, d =>
        {
            Assert.Equal(recipient.Id, d.UserId);
            Assert.Equal(group.Id, d.GroupId);
            Assert.Equal(PushNotificationKind.ExpenseCreated, d.Kind);
            Assert.Equal(expense.Id, d.SubjectId);
        });
    }

    [Fact]
    public async Task Notifications_older_than_ninety_days_are_removed_read_or_not()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 3, 37, 0, TimeSpan.Zero));
        var user = GetService<ICurrentUser>().User;
        Notification At(int daysAgo, bool read = false) => new()
        {
            UserId = user.Id,
            Kind = PushNotificationKind.Settlement,
            Text = "A settlement was recorded in Trip.",
            CreatedAt = clock.GetUtcNow().AddDays(-daysAgo),
            ReadAt = read ? clock.GetUtcNow() : null
        };
        var kept = At(89);
        DbContext.AddRange(At(91), At(120, read: true), kept);
        await DbContext.SaveChangesAsync(Ct);

        var removed = await new NotificationRetention(DbContext, clock).PruneAsync(Ct);

        Assert.Equal(2, removed);
        Assert.Equal(kept.Id, (await DbContext.Set<Notification>().SingleAsync(Ct)).Id);
    }

    /// <summary>
    /// Three expenses added in a row reach the phone as one push: the latest one sends it,
    /// counting all three, the earlier ones send nothing, and none goes once they are read.
    /// </summary>
    [Fact]
    public async Task A_burst_of_one_kind_in_one_group_is_one_push_that_counts_them()
    {
        var now = DateTimeOffset.UtcNow;
        var recipient = new UserEntity { FirstName = "Member" };
        var group = new GroupEntity { Name = "Home", Users = { recipient } };
        var device = new PushDevice { UserId = recipient.Id, Token = "phone", ExpensesEnabled = true, UpdatedAt = now };
        Notification Added(int minutesAgo) => new()
        {
            UserId = recipient.Id,
            Kind = PushNotificationKind.ExpenseCreated,
            GroupId = group.Id,
            Text = "An expense was added to Home.",
            CreatedAt = now.AddMinutes(-minutesAgo)
        };
        var first = Added(3);
        var latest = Added(1);
        DbContext.AddRange(group, device, first, Added(2), latest);
        await DbContext.SaveChangesAsync(Ct);

        SendPushNotification Job(Notification n) => new(device.Id, recipient.Id, group.Id, Guid.NewGuid(),
            now.AddHours(1), PushNotificationKind.ExpenseCreated, Guid.NewGuid(), n.CreatedAt);
        var sender = new Mock<IPushSender>();
        sender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>(), It.IsAny<PushNotificationKind>(), It.IsAny<string?>(), It.IsAny<Guid?>(),
            It.IsAny<int>())).ReturnsAsync(true);
        var handler = new SendPushNotificationHandler(DbContext, sender.Object, TimeProvider.System);

        await handler.HandleAsync(Job(first), Ct);
        sender.VerifyNoOtherCalls();

        await handler.HandleAsync(Job(latest), Ct);
        // Three at once open the group, not one of the expenses.
        sender.Verify(s => s.SendAsync("phone", group.Id, "Home", It.IsAny<Guid>(), It.IsAny<CancellationToken>(),
            PushNotificationKind.ExpenseCreated, null, null, 3), Times.Once);

        sender.Invocations.Clear();
        foreach (var n in await DbContext.Set<Notification>().ToListAsync(Ct))
        {
            n.ReadAt = now;
        }

        await DbContext.SaveChangesAsync(Ct);
        await handler.HandleAsync(Job(latest), Ct);
        sender.VerifyNoOtherCalls();
    }
}
