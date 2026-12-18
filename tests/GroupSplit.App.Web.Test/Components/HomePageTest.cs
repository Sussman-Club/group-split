using Bunit;
using GroupSplit.App.Shared.Pages;
using GroupSplit.App.Shared.Services;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// The signed-out home page tells a visitor how to reach GroupSplit from ChatGPT or Claude. The
/// address it gives has to be the MCP server's, on the site the visitor can actually reach.
/// </summary>
public sealed class HomePageTest : ComponentTest
{
    public HomePageTest() => Services.AddSingleton(Mock.Of<IGroupsClient>());

    [Fact]
    public void A_visitor_is_given_the_assistant_address_on_the_site_they_are_on()
    {
        var page = Render<Home>();

        Assert.Equal("http://localhost/mcp", page.Find(".gs-landing-assistants code").TextContent);
    }

    /// <summary>
    /// The Android app's WebView has a local origin, which no assistant can reach.
    /// </summary>
    [Fact]
    public void In_the_android_app_the_assistant_address_is_the_public_site()
    {
        Services.AddSingleton(new AppLinks(new Uri("https://groupsplit.sussman.win/")));

        var page = Render<Home>();

        Assert.Equal("https://groupsplit.sussman.win/mcp", page.Find(".gs-landing-assistants code").TextContent);
    }
}
