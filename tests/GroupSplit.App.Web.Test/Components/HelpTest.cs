using Bunit;
using GroupSplit.App.Shared.Pages;
using GroupSplit.App.Shared.Services;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GroupSplit.App.Web.Test.Components;

public class HelpTest : ComponentTest
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly Mock<ISupportReportsClient> _reports = new();

    public HelpTest()
    {
        Services.AddSingleton(_reports.Object);
        Services.AddSingleton(Mock.Of<IStaffClient>());
        _reports.Setup(r => r.MessagesAsync(It.IsAny<Guid>())).ReturnsAsync([]);
    }

    [Fact]
    public void A_conversation_waiting_for_a_reply_comes_first_and_open()
    {
        var older = Report("Old question", "InProgress", Now.AddDays(-1));
        var waiting = Report("Which card?", "WaitingForCustomer", Now.AddDays(-3));
        _reports.Setup(r => r.ListAsync()).ReturnsAsync([older, waiting]);

        var page = Render<Help>();

        Assert.Contains("1 conversation needs your reply.", page.Find(".support-waiting").TextContent);
        var items = page.FindAll(".support-report");
        Assert.Contains("Which card?", items[0].TextContent);
        Assert.True(items[0].HasAttribute("open"));
        Assert.Contains("needs-reply", items[0].ClassName);
        Assert.Single(page.FindAll(".staff-conversation"));
        Assert.Contains("Open conversation", items[1].TextContent);
    }

    [Fact]
    public async Task Closed_conversations_sit_behind_a_filter()
    {
        _reports.Setup(r => r.ListAsync()).ReturnsAsync([Report("Still open", "New", Now), Report("All done", "Resolved", Now)]);

        var page = Render<Help>();

        Assert.DoesNotContain("All done", page.Find(".support-list").TextContent);
        var buttons = page.FindAll(".support-filter button");
        Assert.Equal(["Open (1)", "Closed (1)"], buttons.Select(b => b.TextContent));
        await buttons[1].ClickAsync();
        Assert.Contains("All done", page.Find(".support-list").TextContent);
        Assert.DoesNotContain("Still open", page.Find(".support-list").TextContent);
    }

    [Fact]
    public async Task An_empty_message_is_flagged_on_the_field()
    {
        _reports.Setup(r => r.ListAsync()).ReturnsAsync([]);
        var page = Render<Help>();

        await page.Find(".support-form .mud-button-root").ClickAsync();

        var field = page.Find("#report-description");
        Assert.Equal("true", field.GetAttribute("aria-invalid"));
        Assert.Contains("report-error", field.GetAttribute("aria-describedby"));
        Assert.Equal("Write a message before sending.", page.Find("#report-error").TextContent);
        _reports.Verify(r => r.CreateAsync(It.IsAny<CreateSupportReportRequest>()), Times.Never);
    }

    [Fact]
    public async Task The_count_shows_near_the_limit()
    {
        _reports.Setup(r => r.ListAsync()).ReturnsAsync([]);
        var page = Render<Help>();

        await page.Find("#report-description").InputAsync(new() { Value = new string('a', 100) });
        Assert.Empty(page.FindAll("#report-count"));
        await page.Find("#report-description").InputAsync(new() { Value = new string('a', 9500) });
        Assert.Equal("9,500 of 10,000 characters", page.Find("#report-count").TextContent);
        Assert.Contains("report-count", page.Find("#report-description").GetAttribute("aria-describedby"));
    }

    [Fact]
    public async Task A_sent_message_links_to_its_conversation()
    {
        var created = Report("Can I export?", "New", Now);
        _reports.SetupSequence(r => r.ListAsync()).ReturnsAsync([]).ReturnsAsync([created]);
        _reports.Setup(r => r.CreateAsync(It.Is<CreateSupportReportRequest>(c => c.Description == "Can I export?"))).ReturnsAsync(created);
        var page = Render<Help>();

        await page.Find("#report-description").InputAsync(new() { Value = "Can I export?" });
        await page.Find(".support-form .mud-button-root").ClickAsync();

        Assert.Equal("", page.Find("#report-description").GetAttribute("value") ?? "");
        Assert.Empty(page.FindAll(".staff-conversation"));
        await page.Find(".support-success button").ClickAsync();
        Assert.True(page.Find(".support-report").HasAttribute("open"));
        Assert.Single(page.FindAll(".staff-conversation"));
    }

    [Fact]
    public async Task A_failed_send_keeps_the_draft()
    {
        _reports.Setup(r => r.ListAsync()).ReturnsAsync([]);
        _reports.Setup(r => r.CreateAsync(It.IsAny<CreateSupportReportRequest>())).ThrowsAsync(new HttpRequestException());
        var page = Render<Help>();

        await page.Find("#report-description").InputAsync(new() { Value = "It crashed" });
        await page.Find(".support-form .mud-button-root").ClickAsync();

        Assert.Equal("It crashed", page.Find("#report-description").GetAttribute("value"));
        Assert.Contains("It is still here", page.Find("#report-error").TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_typed_reply_is_not_dropped_without_asking(bool discard)
    {
        JSInterop.Setup<bool>("confirm", _ => true).SetResult(discard);
        _reports.Setup(r => r.ListAsync()).ReturnsAsync([Report("Which card?", "WaitingForCustomer", Now), Report("All done", "Resolved", Now)]);
        var page = Render<Help>();
        await page.Find(".staff-message-compose textarea").ChangeAsync(new() { Value = "The blue one" });

        await page.FindAll(".support-filter button")[1].ClickAsync();

        JSInterop.VerifyInvoke("confirm");
        Assert.Equal(discard ? 0 : 1, page.FindAll(".staff-message-compose").Count);
    }

    [Fact]
    public async Task Sending_a_reply_says_so()
    {
        _reports.Setup(r => r.ListAsync()).ReturnsAsync([Report("Which card?", "WaitingForCustomer", Now)]);
        var page = Render<Help>();
        await page.Find(".staff-message-compose textarea").ChangeAsync(new() { Value = "The blue one" });

        await page.Find(".staff-message-compose").SubmitAsync();

        Assert.Equal("Reply sent.", page.Find(".staff-success").TextContent);
    }

    /// <summary>A reply reopens the only closed conversation, and the list follows it.</summary>
    [Fact]
    public async Task Replying_to_a_closed_conversation_keeps_it_on_screen()
    {
        var done = Report("All done", "Resolved", Now);
        _reports.SetupSequence(r => r.ListAsync()).ReturnsAsync([done]).ReturnsAsync([done with { Status = "New" }]);
        var page = Render<Help>();
        await page.FindAll(".support-filter button")[1].ClickAsync();
        await page.FindAll(".support-report button").Single(b => b.TextContent == "Open conversation").ClickAsync();
        await page.Find(".staff-message-compose textarea").ChangeAsync(new() { Value = "It happened again" });

        await page.Find(".staff-message-compose").SubmitAsync();

        page.WaitForAssertion(() => Assert.Contains("All done", page.Find(".support-list").TextContent));
        Assert.DoesNotContain("No open conversations.", page.Markup);
        Assert.Single(page.FindAll(".staff-conversation"));
    }

    private static SupportReportResponse Report(string title, string status, DateTimeOffset updated) =>
        new(Guid.NewGuid(), "Support", status, title, title, null, updated.AddDays(-1), updated);
}
