using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.Shared;
using Moq;
using MudBlazor;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// The tags an expense carries (#565), picked from its group's in the expense dialogs, and
/// the group's tags in its settings.
/// </summary>
public class TagPickerTest : ComponentTest
{
    private static readonly Guid GroupId = Guid.NewGuid();
    private static readonly GroupTagResponse Mexico = new(Guid.NewGuid(), GroupId, "Mexico trip", 3);
    private static readonly GroupTagResponse Wedding = new(Guid.NewGuid(), GroupId, "Wedding", 1);

    public TagPickerTest()
    {
        Tags.Setup(client => client.GetTagsAsync(GroupId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<GroupTagResponse> { Mexico, Wedding });
    }

    private IRenderedComponent<TagPicker> RenderPicker(IReadOnlyList<Guid> selected, Action<IReadOnlyList<Guid>> changed) =>
        Render<TagPicker>(parameters => parameters
            .Add(picker => picker.GroupId, GroupId)
            .Add(picker => picker.Selected, selected)
            .Add(picker => picker.SelectedChanged, changed));

    [Fact]
    public void The_groups_tags_are_offered_and_the_picked_ones_are_pressed()
    {
        var picker = RenderPicker([Wedding.Id], _ => { });

        picker.WaitForAssertion(() => Assert.Equal(3, picker.FindAll("button.gs-tag-choice").Count));

        var mexico = picker.FindAll("button.gs-tag-choice").Single(button => button.TextContent.Contains("Mexico trip"));
        var wedding = picker.FindAll("button.gs-tag-choice").Single(button => button.TextContent.Contains("Wedding"));
        Assert.Equal("false", mexico.GetAttribute("aria-pressed"));
        Assert.Equal("true", wedding.GetAttribute("aria-pressed"));
    }

    [Fact]
    public async Task Pressing_a_tag_adds_it_and_pressing_it_again_takes_it_off()
    {
        IReadOnlyList<Guid>? picked = null;
        var picker = RenderPicker([Wedding.Id], ids => picked = ids);
        picker.WaitForAssertion(() => Assert.Equal(3, picker.FindAll("button.gs-tag-choice").Count));

        await picker.FindAll("button.gs-tag-choice").Single(button => button.TextContent.Contains("Mexico trip")).ClickAsync(new());
        Assert.Equal([Wedding.Id, Mexico.Id], picked);

        await picker.FindAll("button.gs-tag-choice").Single(button => button.TextContent.Contains("Wedding")).ClickAsync(new());
        Assert.Equal([], picked);
    }

    /// <summary>
    /// "Mexico trip" comes to mind while its first expense is being recorded, so the tag is
    /// made from the expense and is picked as it is made.
    /// </summary>
    [Fact]
    public async Task A_tag_made_from_the_expense_is_saved_to_the_group_and_picked()
    {
        var created = new GroupTagResponse(Guid.NewGuid(), GroupId, "Groceries run", 0);
        Tags.Setup(client => client.CreateTagAsync(It.IsAny<CreateTagRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created);

        IReadOnlyList<Guid>? picked = null;
        var picker = RenderPicker([], ids => picked = ids);
        picker.WaitForAssertion(() => Assert.Equal(3, picker.FindAll("button.gs-tag-choice").Count));

        await picker.Find("button.gs-tag-choice.add").ClickAsync(new());
        var field = picker.FindComponent<MudTextField<string>>();
        await picker.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync("  Groceries run "));
        await picker.FindAll("button").Single(button => button.TextContent.Trim() == "Add").ClickAsync(new());

        Tags.Verify(client => client.CreateTagAsync(
            It.Is<CreateTagRequest>(request => request.GroupId == GroupId && request.Name == "Groceries run"),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal([created.Id], picked);
        picker.WaitForAssertion(() => Assert.Contains(picker.FindAll("button.gs-tag-choice"),
            button => button.TextContent.Contains("Groceries run")));
    }

    [Fact]
    public void The_settings_list_each_tag_with_how_many_expenses_carry_it()
    {
        var card = Render<GroupTagsCard>(parameters => parameters.Add(c => c.GroupId, GroupId));

        card.WaitForAssertion(() =>
        {
            Assert.Contains("Mexico trip", card.Markup, StringComparison.Ordinal);
            Assert.Contains("3 expenses", card.Markup, StringComparison.Ordinal);
            Assert.Contains("1 expense", card.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_group_without_tags_says_what_they_are_for()
    {
        Tags.Setup(client => client.GetTagsAsync(GroupId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<GroupTagResponse>());

        var card = Render<GroupTagsCard>(parameters => parameters.Add(c => c.GroupId, GroupId));

        card.WaitForAssertion(() => Assert.Contains("No tags yet", card.Markup, StringComparison.Ordinal));
    }

    /// <summary>
    /// A tag's name is printed on its expenses in every listing, so a write from the
    /// settings tells the listings to read again.
    /// </summary>
    [Fact]
    public async Task Renaming_a_tag_saves_the_trimmed_name_and_announces_the_change()
    {
        Tags.Setup(client => client.UpdateTagAsync(Mexico.Id, It.IsAny<UpdateTagRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mexico with { Name = "Cancún" });
        var announced = 0;
        Changes.TransactionsChanged += () =>
        {
            announced++;
            return Task.CompletedTask;
        };

        var card = Render<GroupTagsCard>(parameters => parameters.Add(c => c.GroupId, GroupId));
        card.WaitForAssertion(() => Assert.Contains("Mexico trip", card.Markup, StringComparison.Ordinal));

        await card.Find("button[aria-label='Rename Mexico trip']").ClickAsync(new());
        var field = card.FindComponents<MudTextField<string>>().Last();
        await card.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(" Cancún "));
        await card.FindAll("button").Single(button => button.TextContent.Trim() == "Save").ClickAsync(new());

        Tags.Verify(client => client.UpdateTagAsync(Mexico.Id,
            It.Is<UpdateTagRequest>(request => request.Name == "Cancún"), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, announced);
    }

    [Fact]
    public async Task Deleting_a_tag_after_confirming_announces_the_change()
    {
        var announced = 0;
        Changes.TransactionsChanged += () =>
        {
            announced++;
            return Task.CompletedTask;
        };
        var dialogs = Render<MudDialogProvider>();
        var card = Render<GroupTagsCard>(parameters => parameters.Add(c => c.GroupId, GroupId));
        card.WaitForAssertion(() => Assert.Contains("Mexico trip", card.Markup, StringComparison.Ordinal));

        await card.Find("button[aria-label='Delete Mexico trip']").ClickAsync(new());
        await dialogs.FindAll("button").Last(button => button.TextContent.Trim() == "Delete").ClickAsync(new());

        card.WaitForAssertion(() => Assert.Equal(1, announced));
        Tags.Verify(client => client.DeleteTagAsync(Mexico.Id, It.IsAny<CancellationToken>()), Times.Once);
    }
}
