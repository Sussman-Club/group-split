using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.Hosting.Testing;
using GroupSplit.AppHost.Test.Base;

namespace GroupSplit.AppHost.Test.Web;

/// <summary>
/// The second factors a password account can set up (#362), against the running Keycloak: which
/// ones the browser flow offers, that one set up is then asked for, and that the realm worker
/// switches one back on.
/// </summary>
/// <remarks>
/// In the collection that takes the realm's flows apart and reruns the worker, because a sign-in
/// started under one browser flow and posted under another does not finish.
/// </remarks>
[Collection(GoogleFirstBrokerLogin.Collection)]
public partial class SecondFactorTest(AppHostFixture appHost)
{
    private const string Realm = "group-split";

    private const string BrowserExecutions = $"admin/realms/{Realm}/authentication/flows/browser/executions";

    private static readonly string[] SecondFactors =
        ["auth-otp-form", "webauthn-authenticator", "auth-recovery-authn-code-form"];

    private KeycloakAdmin Admin => appHost.Keycloak;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = 120_000)]
    public async Task The_running_realm_offers_a_code_a_security_key_and_recovery_codes()
    {
        var (_, steps) = await SecondFactorStepsAsync();

        foreach (var authenticator in SecondFactors)
        {
            Assert.Equal("ALTERNATIVE", steps.GetValueOrDefault(authenticator));
        }
    }

    /// <summary>
    /// Sets up an authenticator app the way a person does, through the page Keycloak shows,
    /// then signs in again: the password alone stops at the code, and the code finishes it.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task A_password_account_with_a_code_set_up_cannot_sign_in_with_the_password_alone()
    {
        var email = await Admin.CreateAccountAsync(Ct);
        var userId = Assert.Single((await Admin.GetAsync(
                $"admin/realms/{Realm}/users?email={Uri.EscapeDataString(email)}&exact=true", Ct))
            .EnumerateArray()).GetProperty("id").GetString()!;

        await Admin.SendAsync(HttpMethod.Put, $"admin/realms/{Realm}/users/{userId}",
            new { requiredActions = new[] { "CONFIGURE_TOTP" } }, Ct);

        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        string secret;

        using (var setup = Browser())
        {
            var page = await SubmitPasswordAsync(setup, email);
            Assert.Equal(HttpStatusCode.OK, page.Status);

            var form = Form(page.Html, "kc-totp-settings-form");
            secret = WebUtility.HtmlDecode(TotpSecret().Match(page.Html).Groups["secret"].Value);
            Assert.False(string.IsNullOrEmpty(secret), "The setup page has no secret to put in an authenticator app.");

            var configured = await PostAsync(setup, form, new Dictionary<string, string>
            {
                ["totp"] = Code(secret, step),
                ["totpSecret"] = secret,
                ["userLabel"] = "Test phone"
            });

            Assert.Equal(HttpStatusCode.Found, configured.Status);
        }

        using var browser = Browser();
        var signIn = await SubmitPasswordAsync(browser, email);

        Assert.Equal(HttpStatusCode.OK, signIn.Status);

        // The next period's code: Keycloak refuses one it has already accepted, and allows a
        // period either side of the current one.
        var finished = await PostAsync(browser, Form(signIn.Html, "kc-otp-login-form"),
            new Dictionary<string, string> { ["otp"] = Code(secret, step + 1) });

        Assert.Equal(HttpStatusCode.Found, finished.Status);
    }

    /// <summary>
    /// Switches the security key off by hand, as an operator in the admin console might, and
    /// runs the worker again.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task The_worker_switches_a_second_factor_turned_off_by_hand_back_on()
    {
        var (subflow, _) = await SecondFactorStepsAsync();
        // Sent back whole: Keycloak applies the priority it is given as well as the requirement.
        var webAuthn = JsonNode.Parse((await Admin.GetAsync(BrowserExecutions, Ct)).EnumerateArray()
            .Single(execution => Provider(execution) == "webauthn-authenticator").GetRawText())!.AsObject();
        webAuthn["requirement"] = "DISABLED";

        await Admin.SendAsync(HttpMethod.Put,
            $"admin/realms/{Realm}/authentication/flows/{Uri.EscapeDataString(subflow)}/executions", webAuthn, Ct);
        Assert.Equal("DISABLED", (await SecondFactorStepsAsync()).Steps["webauthn-authenticator"]);

        await appHost.RunRealmWorkerAsync();

        Assert.Equal("ALTERNATIVE", (await SecondFactorStepsAsync()).Steps["webauthn-authenticator"]);
    }

    /// <summary>
    /// The subflow that holds the one-time code form, and the requirement of each step in it.
    /// </summary>
    private async Task<(string Subflow, Dictionary<string, string> Steps)> SecondFactorStepsAsync()
    {
        var executions = (await Admin.GetAsync(BrowserExecutions, Ct)).EnumerateArray().ToList();
        var code = executions.FindIndex(execution => Provider(execution) == "auth-otp-form");

        Assert.True(code > 0, "The browser flow has no one-time code form.");

        var level = executions[code].GetProperty("level").GetInt32();
        var parent = executions.Take(code).Last(execution => execution.GetProperty("level").GetInt32() == level - 1);

        var steps = executions
            .Skip(executions.IndexOf(parent) + 1)
            .TakeWhile(execution => execution.GetProperty("level").GetInt32() >= level)
            .Where(execution => execution.GetProperty("level").GetInt32() == level && Provider(execution) is not null)
            .ToDictionary(execution => Provider(execution)!, execution => execution.GetProperty("requirement").GetString()!);

        return (parent.GetProperty("displayName").GetString()!, steps);
    }

    private static string? Provider(JsonElement execution) =>
        execution.TryGetProperty("providerId", out var provider) ? provider.GetString() : null;

    private HttpClient Browser() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
        {
            BaseAddress = appHost.Application.GetEndpoint("keycloak", "http")
        };

    /// <summary>
    /// Starts a sign-in for the web app, as a browser would, and submits the account's password.
    /// </summary>
    private async Task<(HttpStatusCode Status, string Html)> SubmitPasswordAsync(HttpClient browser, string email)
    {
        using var page = await browser.GetAsync(
            "realms/group-split/protocol/openid-connect/auth"
            + "?client_id=web-app&response_type=code&scope=openid"
            + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256"
            + $"&redirect_uri={Uri.EscapeDataString($"{WebOrigin}/signin-oidc")}",
            Ct);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        return await PostAsync(browser, Form(await page.Content.ReadAsStringAsync(Ct), "kc-form-login"),
            new Dictionary<string, string>
            {
                ["username"] = email,
                ["password"] = KeycloakAdmin.AccountPassword
            });
    }

    private string WebOrigin => appHost.Application.GetEndpoint("web", "https").GetLeftPart(UriPartial.Authority);

    /// <summary>
    /// Posts a Keycloak form and follows Keycloak's own redirects -- a required action is a
    /// redirect to its page -- until it shows a page or sends the browser back to the app.
    /// </summary>
    /// <returns>200 and the page, or 302 when the next stop is the app.</returns>
    private async Task<(HttpStatusCode Status, string Html)> PostAsync(HttpClient browser, string action,
        Dictionary<string, string> fields)
    {
        var response = await browser.PostAsync(action, new FormUrlEncodedContent(fields), Ct);

        while (response.StatusCode == HttpStatusCode.Found
               && response.Headers.Location is { } location
               && !location.ToString().StartsWith(WebOrigin, StringComparison.Ordinal))
        {
            response.Dispose();
            response = await browser.GetAsync(location, Ct);
        }

        using (response)
        {
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }
    }

    /// <summary>Where the form with this id posts to.</summary>
    private static string Form(string html, string id)
    {
        var form = Regex.Match(html, $@"<form[^>]*\bid=""{Regex.Escape(id)}""[^>]*>").Value;
        var action = WebUtility.HtmlDecode(FormAction().Match(form).Groups["action"].Value);

        Assert.False(string.IsNullOrEmpty(action), $"The page has no form '{id}'.");
        return action;
    }

    /// <summary>
    /// The code an authenticator app shows for <paramref name="secret"/> in the 30-second period
    /// <paramref name="step"/>: RFC 6238 with SHA-1 and six digits, Keycloak's default policy. The
    /// key is the secret's own bytes, which is what Keycloak validates against.
    /// </summary>
    private static string Code(string secret, long step)
    {
        var counter = BitConverter.GetBytes(step);

        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(counter);
        }

        var hash = HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), counter);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];

        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"\baction=""(?<action>[^""]+)""")]
    private static partial Regex FormAction();

    [GeneratedRegex(@"\bname=""totpSecret""[^>]*\bvalue=""(?<secret>[^""]+)""")]
    private static partial Regex TotpSecret();
}
