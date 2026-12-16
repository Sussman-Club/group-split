using Bunit;
using GroupSplit.App.Shared.Components;
using GroupSplit.App.Shared.Extensions;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// One 40px slot in a row's first column, carrying two facts.
/// </summary>
/// <remarks>
/// The decision worth pinning is which fact keeps the tile, and it has been reversed once,
/// so both answers are recorded here rather than only the current one.
/// <para>
/// It used to be the payer: the avatar took the tile and the shop's logo rode its corner,
/// on the argument that a splitting app is about who is owed and that swapping answers the
/// wrong question. That argument assumed swapping loses the payer. It does not -- the payer
/// moves to the corner, and stays in the "Daniel Rivero paid" line beside it as well. What
/// actually settled it was measurement: on the grid rows the corner badge came out at 17px,
/// under the 18px floor the note on it set, so no logo down that column was legible at all.
/// A face at 20px still reads, because initials survive sizes a pictogram does not.
/// </para>
/// <para>
/// So the place takes the tile now. Two things follow that are easy to undo by accident and
/// are therefore asserted below: the corner holds a <em>circle</em>, which is correct
/// exactly because the thing in it is a person, and the inbox's arrangement -- logo on the
/// tile, no payer at all -- is no longer the odd one out but the same arrangement with one
/// fact missing.
/// </para>
/// </remarks>
public class MerchantMarkTest : ComponentTest
{
    [Fact]
    public void A_row_with_a_payer_and_a_shop_leads_with_the_shop()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva")
            .Add(component => component.MerchantName, "Lidl")
            .Add(component => component.MerchantLogoUrl, "https://plaid-merchant-logos.plaid.com/lidl.png"));

        var place = mark.Find("img.gs-mark-place");
        Assert.Equal("https://plaid-merchant-logos.plaid.com/lidl.png", place.GetAttribute("src"));

        // Decorative: the expense is named for the shop beside it, and a screen reader
        // being told "Lidl" twice per row is worse than being told it once.
        Assert.Equal("", place.GetAttribute("alt"));
        Assert.Equal("Lidl", place.GetAttribute("title"));

        // The payer did not go away, it moved to the corner -- which is the whole answer
        // to the objection the old arrangement was built on.
        Assert.Equal("OS", mark.Find(".gs-mark-who").TextContent.Trim());
        Assert.Equal("Omar Silva", mark.Find(".gs-mark-who").GetAttribute("title"));
    }

    /// <summary>
    /// A stored logo off the provider's image hosts is not loaded: every viewer of the row
    /// would otherwise be reporting to whoever runs the server it names. The row falls back
    /// to what a place with no logo looks like.
    /// </summary>
    [Theory]
    [InlineData("https://tracker.example.com/pixel.png")]
    [InlineData("http://plaid-merchant-logos.plaid.com/lidl.png")]
    public void A_logo_from_a_host_that_is_not_the_providers_is_not_rendered(string logo)
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva")
            .Add(component => component.MerchantName, "Lidl")
            .Add(component => component.MerchantLogoUrl, logo));

        Assert.Empty(mark.FindAll("img"));
        Assert.DoesNotContain("tracker.example.com", mark.Markup);
    }

    [Fact]
    public void An_inbox_row_with_a_disallowed_logo_shows_the_places_initials()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.MerchantName, "Blue Bottle")
            .Add(component => component.MerchantLogoUrl, "https://tracker.example.com/pixel.png"));

        Assert.Empty(mark.FindAll("img"));
        Assert.Contains("BB", mark.Markup);
    }

    /// <summary>
    /// The payer's colour is the payer's, wherever they are drawn.
    /// </summary>
    /// <remarks>
    /// The badge is not an <c>Avatar</c> -- at a fifth of the area it carries initials and
    /// a tone and none of the rest -- so the tone has to be applied by hand, and a badge
    /// that skipped it would make one person teal in the corner of one row and clay in the
    /// tile of the next.
    /// </remarks>
    [Fact]
    public void The_payer_on_the_corner_keeps_the_tone_their_avatar_would_have()
    {
        var badge = Render<MerchantMark>(parameters => parameters
                .Add(component => component.PaidByUserName, "Omar Silva")
                .Add(component => component.MerchantLogoUrl, "https://plaid-merchant-logos.plaid.com/lidl.png"))
            .Find(".gs-mark-who");

        var avatar = Render<Avatar>(parameters => parameters
                .Add(component => component.Name, "Omar Silva"))
            .Find(".gs-avatar");

        var tones = new[] { "clay", "ink" };

        Assert.Equal(
            tones.Where(tone => avatar.ClassList.Contains(tone)),
            tones.Where(tone => badge.ClassList.Contains(tone)));
    }

    [Fact]
    public void A_payer_with_no_shop_is_the_avatar_and_nothing_else()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva"));

        Assert.Equal("OS", mark.Find(".gs-avatar").TextContent.Trim());
        Assert.Empty(mark.FindAll("img"));

        // No corner on this one: there is nothing behind the payer to badge them onto, and
        // a lone badge would be a presence dot on nothing.
        Assert.Empty(mark.FindAll(".gs-mark-who"));
    }

    /// <summary>
    /// The mark is one size, because the column is one size.
    /// </summary>
    /// <remarks>
    /// It took a <c>Size</c> the two grids set to "sm", which drew a 28px avatar beside the
    /// 40px tile a settlement gets -- so the first column had two left edges and two right
    /// edges, and the corner badge shrank to 17px along with it. Asserted because the
    /// parameter is exactly the kind of thing that gets handed back.
    /// </remarks>
    [Fact]
    public void The_mark_is_always_the_size_of_the_column()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva"));

        var avatar = mark.Find(".gs-avatar");

        Assert.Contains("mark", avatar.ClassList);
        Assert.DoesNotContain("sm", avatar.ClassList);
    }

    [Fact]
    public void With_nobody_having_paid_yet_the_logo_takes_the_tile_alone()
    {
        // The inbox: an imported row has a shop but no payer, because filing it is the
        // decision nobody has made yet. Same tile as a filed row, minus the corner.
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.MerchantName, "Lidl")
            .Add(component => component.MerchantLogoUrl, "https://plaid-merchant-logos.plaid.com/lidl.png"));

        Assert.Empty(mark.FindAll(".gs-avatar"));
        Assert.Empty(mark.FindAll(".gs-mark-who"));
        Assert.Equal("https://plaid-merchant-logos.plaid.com/lidl.png", mark.Find("img.gs-mark-place").GetAttribute("src"));
    }

    [Fact]
    public void With_neither_a_payer_nor_a_logo_the_shops_initials_stand_in()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.MerchantName, "Pharmacy 88"));

        Assert.Empty(mark.FindAll("img"));

        var avatar = mark.Find(".gs-avatar");
        Assert.Equal("P8", avatar.TextContent.Trim());

        // A tile, not a circle: it stands for a place, and the column's one rule is that a
        // square is a place and a circle is a person.
        Assert.Contains("tile", avatar.ClassList);
    }

    [Fact]
    public void An_empty_logo_is_no_logo_rather_than_an_image_pointing_at_this_page()
    {
        // What an API that sends "" instead of null would do to a row: an img with an empty
        // src resolves to the document itself and renders as a broken image.
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva")
            .Add(component => component.MerchantName, "Lidl")
            .Add(component => component.MerchantLogoUrl, "   "));

        Assert.Empty(mark.FindAll("img"));
    }

    [Fact]
    public void A_logo_that_fails_to_load_uses_the_payer_avatar_fallback()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva")
            .Add(component => component.MerchantName, "Lidl")
            .Add(component => component.MerchantLogoUrl, "https://plaid-merchant-logos.plaid.com/lidl.png"));

        mark.Find("img.gs-mark-place").TriggerEvent("onerror", new EventArgs());

        Assert.Empty(mark.FindAll("img"));
        Assert.Equal("OS", mark.Find(".gs-avatar").TextContent.Trim());
        Assert.Empty(mark.FindAll(".gs-mark-who"));
    }

    /// <summary>
    /// Most expenses have no shop behind them, so for most rows this is the mark: what the
    /// money was for, with the payer on the corner at the same size as on a shop's tile.
    /// </summary>
    [Fact]
    public void A_row_with_a_category_and_no_logo_leads_with_the_category()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva")
            .Add(component => component.CategoryName, "Groceries"));

        var tile = mark.Find(".gs-mark .gs-avatar");
        Assert.Equal("Gr", tile.TextContent.Trim());
        Assert.Equal("Groceries", tile.GetAttribute("title"));
        Assert.Contains("mark", tile.ClassList);
        Assert.Contains("tile", tile.ClassList);
        Assert.Equal("OS", mark.Find(".gs-mark-who").TextContent.Trim());
    }

    [Fact]
    public void A_logo_still_beats_the_category()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva")
            .Add(component => component.MerchantName, "Lidl")
            .Add(component => component.MerchantLogoUrl, "https://plaid-merchant-logos.plaid.com/lidl.png")
            .Add(component => component.CategoryName, "Groceries"));

        Assert.NotNull(mark.Find("img.gs-mark-place"));
        Assert.Empty(mark.FindAll(".gs-avatar"));
    }

    [Fact]
    public void A_logo_that_fails_to_load_falls_back_to_the_category()
    {
        var mark = Render<MerchantMark>(parameters => parameters
            .Add(component => component.PaidByUserName, "Omar Silva")
            .Add(component => component.MerchantName, "Lidl")
            .Add(component => component.MerchantLogoUrl, "https://plaid-merchant-logos.plaid.com/lidl.png")
            .Add(component => component.CategoryName, "Groceries"));

        mark.Find("img.gs-mark-place").TriggerEvent("onerror", new EventArgs());

        Assert.Equal("Gr", mark.Find(".gs-avatar").TextContent.Trim());
        Assert.Equal("OS", mark.Find(".gs-mark-who").TextContent.Trim());
    }

    [Fact]
    public void Two_one_word_categories_with_the_same_first_letter_are_told_apart()
    {
        Assert.NotEqual("Groceries".CategoryInitials(), "Gas".CategoryInitials());
    }

    [Theory]
    [InlineData("Lift passes", "LP")]
    [InlineData("Après-ski", "Ap")]
    [InlineData("comida rápida", "CR")]
    [InlineData("餐饮", "餐饮")]
    [InlineData("X", "X")]
    [InlineData("🎉 Party", "🎉P")]
    [InlineData("  Rent  ", "Re")]
    public void Any_category_name_gives_a_usable_mark(string category, string expected)
    {
        Assert.Equal(expected, category.CategoryInitials());
    }
}
