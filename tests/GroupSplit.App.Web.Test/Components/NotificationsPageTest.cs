using Bunit;
using GroupSplit.App.Shared.Pages;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// The notification list (#567): one after another of the same kind in the same group read
/// as one row, which opens to show each by name and counts as seen; anything else is a row
/// of its own, and opening it marks it read and goes where it points.
/// </summary>
public sealed class NotificationsPageTest : ComponentTest
{
    private static readonly Guid Home = Guid.NewGuid();
    private readonly Mock<IUsersClient> _users = new();

    public NotificationsPageTest() => Services.AddSingleton(_users.Object);

    private static NotificationResponse Of(PushNotificationKind kind, int minutesAgo, string? name = null,
        string? route = null, bool read = false) =>
        new(Guid.NewGuid(), kind, Home, "Home", Guid.NewGuid(), name, PushNotificationKinds.Body(kind, "Home"), route,
            DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), read ? DateTimeOffset.UtcNow : null);

    private void Listing(params NotificationResponse[] items) =>
        _users.Setup(u => u.GetNotificationsAsync(1, 25, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NotificationListResponse(items, 1, 25, items.Length, items.Count(n => n.ReadAt is null)));

    [Fact]
    public void A_run_of_expenses_in_one_group_is_one_row_that_opens_to_each_by_name_and_marks_them_read()
    {
        var rent = Of(PushNotificationKind.ExpenseCreated, 1, "Rent");
        var power = Of(PushNotificationKind.ExpenseCreated, 2, "Power");
        var request = Of(PushNotificationKind.PaymentRequest, 3);
        var water = Of(PushNotificationKind.ExpenseCreated, 4, "Water");
        Listing(rent, power, request, water);

        var page = Render<Notifications>();

        // The payment request breaks the run: the expense after it is a row of its own.
        Assert.Equal(["2 expenses were added to Home.", "You have a payment request in Home.", "An expense was added to Home."],
            page.FindAll(".gs-notifications > li > .gs-notification .gs-notification-text").Select(e => e.TextContent));

        page.Find("[aria-expanded]").Click();

        Assert.Equal(["Rent", "Power"],
            page.FindAll(".gs-notification-children .gs-notification-text").Select(e => e.TextContent));
        _users.Verify(u => u.MarkNotificationsReadAsync(
            It.Is<MarkNotificationsReadRequest>(r => r.Ids!.Order().SequenceEqual(new[] { rent.Id, power.Id }.Order())),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Opening_one_marks_it_read_and_goes_where_it_points()
    {
        var settled = Of(PushNotificationKind.Settlement, 1, route: $"/groups/{Home}");
        Listing(settled);

        var page = Render<Notifications>();
        page.Find(".gs-notification").Click();

        _users.Verify(u => u.MarkNotificationsReadAsync(
            It.Is<MarkNotificationsReadRequest>(r => r.Ids!.SequenceEqual(new[] { settled.Id })),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.EndsWith($"/groups/{Home}", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public void Mark_all_as_read_shows_only_while_something_is_unread_and_clears_every_dot()
    {
        Listing(Of(PushNotificationKind.Settlement, 1), Of(PushNotificationKind.InvitationAccepted, 2, read: true));

        var page = Render<Notifications>();
        Assert.Single(page.FindAll(".gs-notification-dot"));

        page.FindAll("button").Single(b => b.TextContent.Contains("Mark all as read")).Click();

        _users.Verify(u => u.MarkNotificationsReadAsync(
            It.Is<MarkNotificationsReadRequest>(r => r.Ids == null), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(page.FindAll(".gs-notification-dot"));
        Assert.DoesNotContain(page.FindAll("button"), b => b.TextContent.Contains("Mark all as read"));
    }

    [Fact]
    public void With_nothing_to_show_it_says_what_will_appear()
    {
        Listing();

        var page = Render<Notifications>();

        Assert.Contains("Nothing yet", page.Markup);
    }
}
