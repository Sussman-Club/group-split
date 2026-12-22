using System.Text.RegularExpressions;
using Aspire.Hosting.Testing;
using GroupSplit.AppHost.Test.Base;
using Microsoft.Playwright;

namespace GroupSplit.AppHost.Test.Web;

// See HomePageTest for why the analyzer is silenced: Playwright takes no CancellationToken.
#pragma warning disable xUnit1069

/// <summary>
/// A real sign-in, and what the session does afterwards.
/// </summary>
/// <remarks>
/// The gap these fill: nothing else here signs in, so every part of the token path was
/// covered only by unit tests that stub the authority. Between them these three assert the
/// chain end to end -- the sign-in seeds the token store, the API accepts what the store
/// hands out, an access token at its expiry is refreshed without the person doing anything, and
/// signing out ends the session at Keycloak rather than leaving one it will silently hand
/// straight back.
/// <para>
/// They run in the render mode a deployment runs, which the fixture sets: the token used to
/// freeze at page load inside an interactive circuit, and from the WebAssembly mode
/// development uses that is invisible.
/// </para>
/// <para>
/// In the collection that takes the realm apart, so a sign-in never straddles one of its
/// changes. <c>RealmBindingsAndCliClientTest</c> re-points the browser flow and the worker
/// points it back; a login form served under one binding and posted under the other is
/// answered with the password step again, already knowing the account, and the sign-in
/// stops there.
/// </para>
/// </remarks>
[Collection(GoogleFirstBrokerLogin.Collection)]
public class SignedInSessionTest(AppHostFixture appHost) : WebPageTest(appHost)
{
    private readonly AppHostFixture _appHost = appHost;

    private const float OperationTimeoutMs = 60_000;

    [Fact(Timeout = 240_000)]
    public async Task Session_activity_requires_the_antiforgery_token()
    {
        await SignInAsync();
        var statuses = await Page.EvaluateAsync<int[]>("""
            async () => {
                const form = document.getElementById('gs-session-activity');
                const valid = await fetch(form.action, { method: 'POST', body: new FormData(form) });
                const invalid = await fetch(form.action, { method: 'POST', body: new FormData() });
                return [valid.status, invalid.status];
            }
            """);
        Assert.Equal(new[] { 204, 400 }, statuses);
    }

    [Fact(Timeout = 240_000)]
    public async Task Every_sign_in_writes_a_persistent_cookie_with_a_fifteen_day_window()
    {
        await SignInAsync();
        var ticket = await TicketCookieAsync();
        Assert.InRange(ticket.Expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            TimeSpan.FromDays(14).TotalSeconds, TimeSpan.FromDays(15).TotalSeconds + 60);
    }

    [Fact(Timeout = 240_000)]
    public async Task Persistent_sign_in_survives_a_browser_restart_without_another_click()
    {
        await SignInAsync();
        // A fresh browser keeps only cookies with an expiry, not session cookies.
        var saved = (await Context.CookiesAsync()).Where(cookie => cookie.Expires > 0);
        await using var reopened = await Browser.NewContextAsync(ContextOptions());
        await reopened.AddCookiesAsync(saved.Select(cookie => new Cookie
        {
            Name = cookie.Name,
            Value = cookie.Value,
            Domain = cookie.Domain,
            Path = cookie.Path,
            Expires = cookie.Expires,
            HttpOnly = cookie.HttpOnly,
            Secure = cookie.Secure,
            SameSite = cookie.SameSite
        }));
        var page = await reopened.NewPageAsync();
        await page.GotoAsync(Url("/groups"), new PageGotoOptions { Timeout = OperationTimeoutMs });
        await Expect(page.GetByRole(AriaRole.Link, new()
        {
            Name = "Groups",
            Exact = true
        })
            .Filter(new LocatorFilterOptions { Visible = true }).First).ToBeVisibleAsync(Visible);
        Assert.Empty(await page.Locator("#password").AllAsync());
        // The stock Keycloak cookie was session-only and was not restored.
        // The app stays signed in; account management can require verification.
        await page.GotoAsync(Url("auth/account"), new PageGotoOptions { Timeout = OperationTimeoutMs });
        await Expect(page.Locator("#password")).ToBeVisibleAsync(Visible);
    }

    [Fact(Timeout = 240_000)]
    public async Task Account_return_link_and_confirmation_buttons_use_the_app_theme()
    {
        var email = await SignInAsync();
        // Keycloak shows "Sign out all devices" only when another session exists.
        await using var otherDevice = await Browser.NewContextAsync(ContextOptions());
        var otherPage = await otherDevice.NewPageAsync();
        await otherPage.GotoAsync(Url("auth/login?returnUrl=/groups"));
        await otherPage.Locator("#username").FillAsync(email);
        await otherPage.Locator("#password").FillAsync(KeycloakAdmin.AccountPassword);
        await otherPage.Locator("#kc-login").ClickAsync();
        await Expect(otherPage.GetByRole(AriaRole.Link, new()
        {
            Name = "Groups",
            Exact = true
        })
            .Filter(new()
            {
                Visible = true
            }).First).ToBeVisibleAsync(Visible);
        await Page.GotoAsync(Url("/account"), new PageGotoOptions { Timeout = OperationTimeoutMs });
        await Page.GetByRole(AriaRole.Button, new()
        {
            Name = "Manage account",
            Exact = true
        }).ClickAsync();
        var back = Page.GetByRole(AriaRole.Link, new()
        {
            NameRegex = new Regex("Back to Group Split")
        });
        await Expect(back).ToBeVisibleAsync(Visible);
        Assert.Equal(Url("/account"), await back.GetAttributeAsync("href"));
        Assert.True(await back.EvaluateAsync<bool>("el => el.getBoundingClientRect().height >= 44"));

        var devices = Page.GetByRole(AriaRole.Link, new()
        {
            Name = "Device activity",
            Exact = true
        });
        if (!await devices.IsVisibleAsync())
        {
            var security = Page.GetByRole(AriaRole.Button, new()
            {
                Name = "Account security",
                Exact = true
            });
            if (!await security.IsVisibleAsync())
            {
                await Page.Locator(".pf-v5-c-masthead__toggle button").ClickAsync();
            }

            await security.ClickAsync();
        }
        await devices.ClickAsync();
        await Page.GetByRole(AriaRole.Button, new()
        {
            NameRegex = new Regex("Sign out all")
        }).ClickAsync();
        await Page.EmulateMediaAsync(new()
        {
            ColorScheme = ColorScheme.Dark
        });
        await Expect(Page.Locator("html")).ToHaveClassAsync(new Regex("pf-v5-theme-dark"));
        var cancel = Page.GetByRole(AriaRole.Button, new()
        {
            Name = "Cancel",
            Exact = true
        });
        await Expect(cancel).ToBeVisibleAsync(Visible);
        Assert.Equal("0px", await cancel.EvaluateAsync<string>("el => getComputedStyle(el, '::after').borderTopWidth"));
        Assert.Equal("14px", await cancel.EvaluateAsync<string>("el => getComputedStyle(el).borderRadius"));
        var dialog = Page.GetByRole(AriaRole.Dialog);
        Assert.True(await dialog.EvaluateAsync<bool>("el => { const probe = document.createElement('div'); probe.style.backgroundColor = 'var(--gs-surface)'; el.append(probe); const expected = getComputedStyle(probe).backgroundColor; probe.remove(); return getComputedStyle(el).backgroundColor === expected; }"));
        await cancel.ClickAsync();
        await back.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"^{Regex.Escape(Url("/account"))}$"));
    }

    [Fact(Timeout = 240_000)]
    public async Task Expired_local_session_recovers_through_sso_without_a_continue_click()
    {
        await SignInAsync();
        await Context.ClearCookiesAsync(new BrowserContextClearCookiesOptions { Name = "GroupSplit.Auth" });
        await Page.GotoAsync(Url("login?reason=session-expired&returnUrl=%2Fgroups"),
            new PageGotoOptions { Timeout = OperationTimeoutMs });
        await Expect(NavLink("Groups")).ToBeVisibleAsync(Visible);
        await Expect(Page).ToHaveURLAsync(new Regex($"^{Regex.Escape(Url("/groups"))}$"),
            new PageAssertionsToHaveURLOptions { Timeout = OperationTimeoutMs });
    }

    /// <summary>
    /// The whole authenticated path in one assertion. A sign-in that stored no tokens, a
    /// store the API client cannot read, or a token the API rejects all land here as the
    /// page never reaching its own empty state.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task A_signed_in_person_gets_an_answer_from_the_api()
    {
        await SignInAsync();

        await Expect(Groups).ToBeVisibleAsync(Visible);
    }

    /// <summary>
    /// The bug this suite was missing. Inside an interactive circuit there is no request to
    /// hang a refresh on, and the ambient <c>HttpContext</c> belongs to the connection the
    /// circuit was opened over -- so the token was fixed at page load, and a page open
    /// longer than its lifetime got a 401 from everything it touched.
    /// <para>
    /// Navigating by clicking rather than reloading is the whole point: a reload builds a
    /// new circuit with a fresh token and would pass however broken the refresh is.
    /// </para>
    /// <para>
    /// What it proves is that the path runs and the API answers. It cannot see which token
    /// was sent, so a refresh that somehow returned the same working token would pass too
    /// -- but every way this has actually broken (no store, an unreachable store, a
    /// principal the accessor cannot find, a refresh that is never persisted) fails it.
    /// </para>
    /// <para>
    /// There is no waiting out the token. The fixture gives it a lifespan no longer than the
    /// web app's refresh window, so every call from the circuit already counts as at its
    /// expiry and refreshes, the click below included. Sitting through the lifespan would not
    /// add anything either: the API's JWT validation allows five minutes of clock skew, so
    /// the original token would still have been accepted.
    /// </para>
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task A_page_whose_token_is_at_its_expiry_still_reaches_the_api()
    {
        await SignInAsync();
        await Expect(Groups).ToBeVisibleAsync(Visible);

        var failuresBefore = await TokenFailuresAsync();

        await Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Personal Open Just you" })
            .ClickAsync(new LocatorClickOptions { Timeout = OperationTimeoutMs });

        // The personal ledger loads its figures from the API after the click, without
        // reloading the circuit. A fresh account has no transactions to show.
        await Expect(Page.GetByRole(AriaRole.Heading,
                new PageGetByRoleOptions { NameRegex = new Regex("^Nothing recorded") }))
            .ToBeVisibleAsync(Visible);

        // The assertion that means anything. A page that rendered proves little on its own,
        // because a 401 has ApiErrorPresenter sign in again and the session recovers -- so
        // a broken refresh looks like a working one from out here. This is the handler
        // saying it had no token to send, which is what a broken refresh actually is.
        Assert.Equal(failuresBefore, await TokenFailuresAsync());
    }

    /// <summary>
    /// Signing out has to end the session at Keycloak, not just locally. Without the
    /// <c>id_token_hint</c> the sign-out sends, Keycloak cannot tell which session is
    /// ending: the app's own cookie goes, the realm's does not, and the next visit is
    /// handed the same session straight back without anybody typing anything.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task Signing_out_ends_the_session_at_the_authority()
    {
        await SignInAsync();
        await Expect(Groups).ToBeVisibleAsync(Visible);

        // Use the same browser context so the ticket and Keycloak cookies are shared, but a
        // fresh page so the signed-in Blazor circuit cannot race the server-side OIDC
        // redirect after the cookie is revoked.
        await using var logoutPage = await Context.NewPageAsync();
        await SignOutAsync(logoutPage);

        await logoutPage.GotoAsync(
            Url("auth/login?returnUrl=/groups"), new PageGotoOptions { Timeout = OperationTimeoutMs });

        // A realm session that survived the sign-out would send the browser straight back
        // to /groups instead of asking again.
        await Expect(logoutPage.Locator("#password")).ToBeVisibleAsync(Visible);
    }

    /// <summary>
    /// The empty state of the page the sign-in lands on. Specific to the page having been
    /// told, by the API, that there are no shared groups -- which a fresh account is true of;
    /// its personal group is the only one it has.
    /// </summary>
    private ILocator Groups => Page.GetByText("A home, with the bills made clear.");

    /// <summary>
    /// How many times the API client has reported having no token to send. The marker is
    /// the one <c>AuthDelegatingHandler</c> logs, and it is logged for every reason a token
    /// can be unavailable.
    /// </summary>
    private async Task<int> TokenFailuresAsync()
    {
        const string marker = "No access token for";

        var log = await _appHost.ReadLogAsync("web");

        return (log.Length - log.Replace(marker, string.Empty, StringComparison.Ordinal).Length)
               / marker.Length;
    }

    /// <summary>
    /// Signs out the way a person does: the Account page's "Sign out", which posts the
    /// sign-out form with its antiforgery token. A GET of <c>/auth/logout</c> no longer signs
    /// anybody out, so another site cannot do it with a link. The sign-out is a redirect
    /// chain out to the realm and back into a Blazor page, and the document that started it
    /// is superseded on the way -- which can arrive here as ERR_ABORTED even though every hop
    /// was followed.
    /// </summary>
    private async Task SignOutAsync(IPage page)
    {
        await page.GotoAsync(Url("account"), new PageGotoOptions { Timeout = OperationTimeoutMs });

        try
        {
            await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Sign out", Exact = true })
                .ClickAsync(new LocatorClickOptions { Timeout = OperationTimeoutMs });
        }
        catch (PlaywrightException exception) when (exception.Message.Contains("ERR_ABORTED"))
        {
            // The navigation is still in flight. Wait below for its final redirect rather
            // than starting the next navigation while Keycloak is still ending the session.
        }

        // Page.GotoAsync can report ERR_ABORTED when the redirect chain replaces the
        // document that started it. NetworkIdle alone is not a completion signal here: it
        // can be true on the old document while the authority redirect is still pending.
        // The endpoint always sends the browser back to the app root after both the local
        // cookie and the authority session have been signed out.
        await Expect(page).ToHaveURLAsync(
            new Regex($"^{Regex.Escape(Url("/"))}$"),
            new PageAssertionsToHaveURLOptions { Timeout = OperationTimeoutMs });

        await page.WaitForLoadStateAsync(
            LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = OperationTimeoutMs });
    }

    /// <summary>
    /// The nav item on screen. The menu is rendered twice, once in the sidebar and once as
    /// the mobile tab bar, so an unscoped role lookup matches two and Playwright refuses it.
    /// Filter rather than a chained visible= selector, which descends into the link and
    /// matches its icon and label instead of the link itself. Exact, because a role name is
    /// otherwise a case-insensitive substring, and these names are short enough to turn up
    /// inside other ones -- "You" is in "Your account", "Home" in the brand link beside it.
    /// </summary>
    private ILocator NavLink(string name) =>
        Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = name, Exact = true })
            .Filter(new LocatorFilterOptions { Visible = true })
            .First;

    private static LocatorAssertionsToBeVisibleOptions Visible =>
        new()
        {
            Timeout = OperationTimeoutMs
        };

    private string Url(string path) =>
        new Uri(_appHost.Application.GetEndpoint("web"), path).AbsoluteUri;

    /// <summary>The app's own ticket cookie, which is what being signed in amounts to.</summary>
    private async Task<BrowserContextCookiesResult> TicketCookieAsync() =>
        Assert.Single(await Context.CookiesAsync(), cookie => cookie.Name == "GroupSplit.Auth");

    /// <summary>
    /// Signs in as an account made for this test, through Keycloak's own form, and waits
    /// until the page it was sent back to has rendered.
    /// </summary>
    private async Task<string> SignInAsync()
    {
        var email = await _appHost.Keycloak.CreateAccountAsync(TestContext.Current.CancellationToken);
        await Page.GotoAsync(Url("auth/login?returnUrl=/groups"),
            new PageGotoOptions { Timeout = OperationTimeoutMs });
        await Expect(Page.Locator("input[name=rememberMe]")).ToHaveCountAsync(0);

        await Page.FillAsync("#username", email, new PageFillOptions { Timeout = OperationTimeoutMs });
        await Page.FillAsync(
            "#password", KeycloakAdmin.AccountPassword, new PageFillOptions { Timeout = OperationTimeoutMs });

        await Page.ClickAsync("#kc-login", new PageClickOptions { Timeout = OperationTimeoutMs });

        // The app, not the realm: proof the callback was accepted and a session exists.
        // The signed-in nav only renders once the API has returned a user record.
        await Expect(NavLink("Groups")).ToBeVisibleAsync(Visible);
        return email;
    }
}
