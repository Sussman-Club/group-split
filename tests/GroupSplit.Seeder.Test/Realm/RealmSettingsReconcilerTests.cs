using System.Text.Json.Nodes;
using GroupSplit.Keycloak;
using GroupSplit.RealmWorker;
using Microsoft.Extensions.Logging.Abstractions;

namespace GroupSplit.Seeder.Test.Realm;

public sealed class RealmSettingsReconcilerTests
{
    [Fact]
    public async Task Existing_realm_gets_the_staff_role_without_user_assignments()
    {
        var admin = new StubRealmAdmin(Imported());
        await Reconcile(admin);
        await Reconcile(admin);
        Assert.Equal("groupsplit-staff", Assert.Single(admin.RealmRoles));
    }

    [Fact]
    public async Task Native_is_created_on_existing_realms_and_its_security_drift_is_repaired()
    {
        var current = Imported();
        var clients = current["clients"]!.AsArray();
        clients.Remove(clients.OfType<JsonObject>().Single(client => client["clientId"]!.GetValue<string>() == "native"));
        var admin = new StubRealmAdmin(current);
        await Reconcile(admin);
        Assert.Contains("create client native", admin.Writes);
        var native = admin.Clients["native"];
        native["redirectUris"] = new JsonArray("https://attacker.example/callback");
        native["directAccessGrantsEnabled"] = true;
        native["attributes"]!["pkce.code.challenge.method"] = "plain";
        await Reconcile(admin);
        native = admin.Clients["native"];
        Assert.Equal("groupsplit://auth/callback", native["redirectUris"]![0]!.GetValue<string>());
        Assert.False(native["directAccessGrantsEnabled"]!.GetValue<bool>());
        Assert.Equal("S256", native["attributes"]!["pkce.code.challenge.method"]!.GetValue<string>());
        var writes = admin.Writes.Count;
        await Reconcile(admin);
        Assert.Equal(writes, admin.Writes.Count);
    }

    private const string Origin = "https://groupsplit.example";

    [Fact]
    public async Task Existing_realms_receive_uniform_session_timeouts_and_the_account_return_link()
    {
        var current = Imported();
        current["rememberMe"] = true;
        current["ssoSessionIdleTimeout"] = 1800;
        current["ssoSessionMaxLifespan"] = 43200;
        var web = KeycloakRealmDefinition.Client(current, "web-app")!;
        web.Remove("baseUrl");
        web.Remove("name");
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.False(admin.RealmData["rememberMe"]!.GetValue<bool>());
        Assert.Equal(1296000, admin.RealmData["ssoSessionIdleTimeout"]!.GetValue<int>());
        Assert.Equal(7776000, admin.RealmData["ssoSessionMaxLifespan"]!.GetValue<int>());
        Assert.Equal($"{Origin}/account", admin.Clients["web-app"]["baseUrl"]!.GetValue<string>());
        Assert.Equal("Group Split", admin.Clients["web-app"]["name"]!.GetValue<string>());
    }

    private const string DeletionSecret = "the-deploy-secret";

    private const string SecretVariable = "KEYCLOAK_ACCOUNT_DELETION_SECRET";

    private const string ExchangeSecret = "the-exchange-secret";

    private const string McpResource = $"{Origin}/mcp";

    private static string? Environment(string name) => name switch
    {
        "WEB_HOSTNAME" => Origin,
        SecretVariable => DeletionSecret,
        "MCP_EXCHANGE_CLIENT_SECRET" => ExchangeSecret,
        "MCP_RESOURCE" => McpResource,
        "SMTP_ENABLED" => "true",
        "SELF_REGISTRATION_ENABLED" => "false",
        _ => null
    };

    /// <summary>The worker's environment on a deployment that lets people sign up.</summary>
    private static string? WithSignUp(string name) => name == "SELF_REGISTRATION_ENABLED" ? "true" : Environment(name);

    /// <summary>The worker's environment on a deployment that sends no mail.</summary>
    private static string? WithoutMail(string name) => name == "SMTP_ENABLED" ? "false" : Environment(name);

    /// <summary>
    /// The realm as a first-boot import with <see cref="Origin"/> would have written it. The
    /// container gets the SMTP relay and Google values as well, which the worker does not.
    /// </summary>
    private static JsonObject Imported(Func<string, string?>? environment = null)
    {
        var definition = KeycloakRealmDefinition.Load();
        var imported = (JsonObject)KeycloakPlaceholders.Expand(definition,
            name => (environment ?? Environment)(name) ?? "set-for-the-container")!;

        // A boolean setting written as a placeholder is stored as the boolean it resolves to.
        foreach (var name in KeycloakRealmDefinition.ManagedSettings)
        {
            if (KeycloakPlaceholders.IsPlaceholder(definition[name]))
            {
                imported[name] = bool.Parse(imported[name]!.GetValue<string>());
            }
        }

        return imported;
    }

    private static Task Reconcile(StubRealmAdmin admin, Func<string, string?>? environment = null) =>
        new RealmSettingsReconciler(admin, NullLogger.Instance, environment ?? Environment)
            .ReconcileAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task Updates_managed_settings_without_replacing_unmanaged_realm_data()
    {
        var current = Imported();
        current["displayName"] = "Old name";
        current["smtpServer"] = new JsonObject { ["host"] = "custom.example" };
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Equal(1, admin.RealmUpdates);
        Assert.Equal("Group Split", admin.RealmData["displayName"]?.GetValue<string>());
        Assert.Equal("custom.example", admin.RealmData["smtpServer"]?["host"]?.GetValue<string>());
    }

    [Fact]
    public async Task Matching_realm_causes_no_update()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin);

        Assert.Equal(0, admin.RealmUpdates);
        Assert.Equal(0, admin.ClientUpdates);
        Assert.Empty(admin.Writes);
    }

    /// <summary>
    /// The realm every deployment so far was created with: <c>web-app</c> accepting any
    /// redirect URI, from any origin, and any post-logout destination.
    /// </summary>
    [Fact]
    public async Task A_wildcard_redirect_on_an_existing_realm_is_replaced_by_the_web_origin()
    {
        var current = Imported();
        var client = KeycloakRealmDefinition.Client(current, "web-app")!;
        client["redirectUris"] = new JsonArray("*");
        client["webOrigins"] = new JsonArray("*");
        client["attributes"]!["post.logout.redirect.uris"] = "+";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        var updated = admin.Clients["web-app"];
        Assert.Equal(1, admin.ClientUpdates);
        Assert.Equal([$"{Origin}/signin-oidc"], Strings(updated["redirectUris"]));
        Assert.Empty(Strings(updated["webOrigins"]));
        Assert.Equal($"{Origin}/signout-callback-oidc",
            updated["attributes"]!["post.logout.redirect.uris"]!.GetValue<string>());
    }

    [Fact]
    public async Task Client_settings_outside_the_allowlist_are_left_alone()
    {
        var current = Imported();
        var client = KeycloakRealmDefinition.Client(current, "web-app")!;
        client["redirectUris"] = new JsonArray("*");
        client["description"] = "Edited by hand";
        client["attributes"]!["pkce.code.challenge.method"] = "plain";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        var updated = admin.Clients["web-app"];
        Assert.Equal("Edited by hand", updated["description"]!.GetValue<string>());
        Assert.Equal("plain", updated["attributes"]!["pkce.code.challenge.method"]!.GetValue<string>());
        Assert.NotNull(updated["protocolMappers"]);
    }

    /// <summary>
    /// Keycloak hands a list of URIs back in its own order. Comparing it as an array would
    /// rewrite the client on every start and make "running it again changes nothing" false.
    /// </summary>
    [Fact]
    public async Task Redirect_uris_differing_only_in_order_or_repetition_are_not_a_change()
    {
        var current = Imported();
        var client = KeycloakRealmDefinition.Client(current, "web-app")!;
        client["redirectUris"] = new JsonArray($"{Origin}/signin-oidc", $"{Origin}/signin-oidc");
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Equal(0, admin.ClientUpdates);
    }

    /// <summary>The post-logout attribute is several URIs joined with <c>##</c>, and a set like the list above.</summary>
    [Fact]
    public async Task A_multi_valued_attribute_in_another_order_is_not_a_change()
    {
        var current = Imported();
        var attributes = KeycloakRealmDefinition.Client(current, "web-app")!["attributes"]!;
        attributes["post.logout.redirect.uris"] =
            $"{Origin}/signout-callback-oidc##{Origin}/signout-callback-oidc";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Equal(0, admin.ClientUpdates);
    }

    /// <summary>
    /// Only attributes are split on <c>##</c>. A realm setting is compared as the string it is,
    /// so a value that differs only in how it would split is still a change.
    /// </summary>
    [Fact]
    public async Task A_realm_setting_is_compared_as_a_whole_string()
    {
        var current = Imported();
        current["displayName"] = "Group Split##Group Split";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Equal(1, admin.RealmUpdates);
        Assert.Equal("Group Split", admin.RealmData["displayName"]!.GetValue<string>());
    }

    private const string AdminConsoleUrl = "http://localhost:8180/idp";

    private static string? DeployedEnvironment(string name) =>
        name == RealmSettingsReconciler.AdminConsoleUrlKey ? AdminConsoleUrl : Environment(name);

    /// <summary>
    /// Deployed, the admin console comes in through an SSH tunnel, and it signs in to the admin
    /// realm -- whose endpoints would otherwise be built on the public origin, where they 404.
    /// </summary>
    [Fact]
    public async Task A_configured_admin_console_address_becomes_the_admin_realm_frontend()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin, DeployedEnvironment);

        Assert.Equal(1, admin.AdminRealmUpdates);
        Assert.Equal(AdminConsoleUrl, admin.AdminRealmData["attributes"]!["frontendUrl"]!.GetValue<string>());
        Assert.Equal("kept", admin.AdminRealmData["attributes"]!["unrelated"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_admin_realm_already_at_the_address_is_not_rewritten()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin, DeployedEnvironment);
        await Reconcile(admin, DeployedEnvironment);

        Assert.Equal(1, admin.AdminRealmUpdates);
    }

    /// <summary>Locally the console is Keycloak's own endpoint, so the admin realm is left exactly as it is.</summary>
    [Fact]
    public async Task Without_an_admin_console_address_the_admin_realm_is_not_touched()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin);

        Assert.Equal(0, admin.AdminRealmReads);
        Assert.Equal(0, admin.AdminRealmUpdates);
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        var current = Imported();
        current["ssoSessionIdleTimeout"] = 1;
        KeycloakRealmDefinition.Client(current, "web-app")!["redirectUris"] = new JsonArray("*");
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);
        var writes = admin.Writes.Count;
        await Reconcile(admin);

        Assert.Equal(1, admin.RealmUpdates);
        Assert.Equal(1, admin.ClientUpdates);
        Assert.Equal(writes, admin.Writes.Count);
    }

    /// <summary>The second-factor subflow of a realm created on Keycloak 26.3 or later.</summary>
    private const string SecondFactorFlow = "Browser - Conditional 2FA";

    /// <summary>The same subflow on a realm created before, which offered only the code.</summary>
    private const string OldSecondFactorFlow = "Browser - Conditional OTP";

    [Fact]
    public async Task A_new_realm_offers_a_security_key_and_recovery_codes_beside_the_code()
    {
        var admin = new StubRealmAdmin(Imported());
        admin.Flows["browser"] = StubRealmAdmin.BrowserFlow(SecondFactorFlow,
            ("auth-otp-form", "ALTERNATIVE"),
            ("webauthn-authenticator", "DISABLED"),
            ("auth-recovery-authn-code-form", "DISABLED"));

        await Reconcile(admin);

        Assert.Equal(
            [
                "0 auth-cookie ALTERNATIVE",
                "0 auth-spnego DISABLED",
                "0 identity-provider-redirector ALTERNATIVE",
                "0 forms ALTERNATIVE",
                "1 auth-username-password-form REQUIRED",
                $"1 {SecondFactorFlow} CONDITIONAL",
                "2 conditional-user-configured REQUIRED",
                "2 auth-otp-form ALTERNATIVE",
                "2 webauthn-authenticator ALTERNATIVE",
                "2 auth-recovery-authn-code-form ALTERNATIVE"
            ],
            Steps(admin, "browser"));
        Assert.DoesNotContain(admin.Writes, write => write.StartsWith("add ", StringComparison.Ordinal));
    }

    /// <summary>
    /// The realm a deployment created before Keycloak 26.3 has: a subflow named for the code
    /// alone, holding nothing else. Keycloak refuses a step added to a built-in flow, so the
    /// code is left working and nothing is written.
    /// </summary>
    [Fact]
    public async Task An_older_realm_keeps_its_code_and_is_not_written_to()
    {
        var admin = new StubRealmAdmin(Imported());
        admin.Flows["browser"] = StubRealmAdmin.BrowserFlow(OldSecondFactorFlow, ("auth-otp-form", "ALTERNATIVE"));
        var before = Steps(admin, "browser");

        await Reconcile(admin);

        Assert.Equal(before, Steps(admin, "browser"));
        Assert.Empty(admin.Writes);
    }

    [Fact]
    public async Task A_code_form_switched_off_by_hand_is_switched_back_on()
    {
        var admin = new StubRealmAdmin(Imported());
        admin.Flows["browser"] = StubRealmAdmin.BrowserFlow(SecondFactorFlow,
            ("auth-otp-form", "DISABLED"),
            ("webauthn-authenticator", "ALTERNATIVE"),
            ("auth-recovery-authn-code-form", "ALTERNATIVE"));

        await Reconcile(admin);

        Assert.Equal(["require auth-otp-form ALTERNATIVE"], admin.Writes);
    }

    [Fact]
    public async Task A_browser_flow_without_the_code_form_is_refused_rather_than_guessed_at()
    {
        var admin = new StubRealmAdmin(Imported());
        admin.Flows["browser"] = StubRealmAdmin.BrowserFlow(SecondFactorFlow);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Reconcile(admin));

        Assert.Contains("auth-otp-form", refused.Message);
    }

    private const string BrokerFlow = "first broker login sign-up false";

    private const string PasswordFlow = "first broker login sign-up true";

    /// <summary>The flow a realm imported before #358 named, nested profile form and all.</summary>
    private const string OldBrokerFlow = "link only first broker login";

    /// <summary>
    /// The realm every deployment so far was created with: a profile form in front of the link,
    /// whose email field went straight into the lookup, and a Google provider that accepted an
    /// address Google had not verified.
    /// </summary>
    private static JsonObject ImportedBeforeTheFix()
    {
        var realm = Imported();

        realm["authenticationFlows"] = JsonNode.Parse(
            $$"""
            [
              { "alias": "{{OldBrokerFlow}}", "topLevel": true, "authenticationExecutions": [
                { "authenticator": "idp-review-profile", "requirement": "REQUIRED", "priority": 10 },
                { "flowAlias": "{{OldBrokerFlow}} user creation or linking", "requirement": "REQUIRED", "priority": 20 } ] },
              { "alias": "{{OldBrokerFlow}} user creation or linking", "topLevel": false, "authenticationExecutions": [
                { "authenticator": "idp-detect-existing-broker-user", "requirement": "REQUIRED", "priority": 10 },
                { "authenticator": "idp-auto-link", "requirement": "REQUIRED", "priority": 20 } ] }
            ]
            """);

        Google(realm)["firstBrokerLoginFlowAlias"] = OldBrokerFlow;
        var config = Google(realm)["config"]!.AsObject();
        config.Remove("filteredByClaim");
        config.Remove("claimFilterName");
        config.Remove("claimFilterValue");

        return realm;
    }

    private static JsonObject Google(JsonObject realm) => KeycloakRealmDefinition.IdentityProvider(realm, "google")!;

    private static string[] Steps(StubRealmAdmin admin, string flow = BrokerFlow) =>
        admin.Flows[flow].Select(execution =>
            $"{execution["level"]} {execution["providerId"] ?? execution["displayName"]} {execution["requirement"]}").ToArray();

    /// <summary>
    /// Opening sign-up turns on mail verification and moves Google to the flow that asks for
    /// the account's password before linking (#358).
    /// </summary>
    [Fact]
    public async Task Opening_sign_up_verifies_mail_and_makes_google_ask_for_the_password()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin, WithSignUp);

        Assert.True(admin.RealmData["registrationAllowed"]!.GetValue<bool>());
        Assert.True(admin.RealmData["verifyEmail"]!.GetValue<bool>());
        Assert.Equal(PasswordFlow, admin.IdentityProviders["google"]["firstBrokerLoginFlowAlias"]!.GetValue<string>());
        Assert.Equal(
            ["0 idp-detect-existing-broker-user REQUIRED", "0 idp-username-password-form REQUIRED"],
            Steps(admin, PasswordFlow));
    }

    /// <summary>
    /// Between the two writes, sign-up open with Google still linking on the address alone is
    /// the pairing the switch exists to prevent. Opening, Google moves first; closing, sign-up
    /// closes first.
    /// </summary>
    [Fact]
    public async Task The_switch_never_leaves_sign_up_open_beside_a_link_on_the_address()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin, WithSignUp);
        Assert.Equal([$"provider google -> {PasswordFlow}", "realm"], admin.Sequence);

        admin.Sequence.Clear();
        await Reconcile(admin);
        Assert.Equal(["realm", $"provider google -> {BrokerFlow}"], admin.Sequence);
        Assert.False(admin.RealmData["registrationAllowed"]!.GetValue<bool>());
        Assert.False(admin.RealmData["verifyEmail"]!.GetValue<bool>());
    }

    /// <summary>
    /// Both flows are kept in shape whichever is in use, so flipping the switch repoints the
    /// provider at a flow that is already right.
    /// </summary>
    [Fact]
    public async Task The_flow_not_in_use_is_kept_ready()
    {
        var current = Imported();
        var admin = new StubRealmAdmin(current);
        admin.Flows[PasswordFlow][1]["requirement"] = "DISABLED";

        await Reconcile(admin);

        Assert.Equal(
            ["0 idp-detect-existing-broker-user REQUIRED", "0 idp-username-password-form REQUIRED"],
            Steps(admin, PasswordFlow));
        Assert.Equal(BrokerFlow, admin.IdentityProviders["google"]["firstBrokerLoginFlowAlias"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_worker_not_told_whether_sign_up_is_open_fails_before_anything_is_written()
    {
        var admin = new StubRealmAdmin(Imported(WithSignUp));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Reconcile(admin, name => name == "SELF_REGISTRATION_ENABLED" ? null : Environment(name)));

        Assert.Contains("SELF_REGISTRATION_ENABLED", failure.Message);
        Assert.Empty(admin.Writes);
        Assert.Equal(0, admin.RealmUpdates);
    }

    [Fact]
    public async Task The_profile_form_in_front_of_the_link_is_taken_out_of_an_existing_realm()
    {
        var admin = new StubRealmAdmin(ImportedBeforeTheFix());

        await Reconcile(admin);

        Assert.Equal(
            ["0 idp-detect-existing-broker-user REQUIRED", "0 idp-auto-link REQUIRED"],
            Steps(admin));
    }

    [Fact]
    public async Task An_existing_google_provider_is_made_to_require_an_address_google_verified()
    {
        var admin = new StubRealmAdmin(ImportedBeforeTheFix());

        await Reconcile(admin);

        var config = admin.IdentityProviders["google"]["config"]!;
        Assert.Equal(1, admin.IdentityProviderUpdates);
        Assert.Equal("true", config["filteredByClaim"]!.GetValue<string>());
        Assert.Equal("email_verified", config["claimFilterName"]!.GetValue<string>());
        Assert.Equal("true", config["claimFilterValue"]!.GetValue<string>());
        Assert.Equal(BrokerFlow, admin.IdentityProviders["google"]["firstBrokerLoginFlowAlias"]!.GetValue<string>());
    }

    /// <summary>
    /// The provider's credentials and switch belong to the container. The secret only ever
    /// reaches the worker masked, and has to survive being written back that way.
    /// </summary>
    [Fact]
    public async Task The_google_provider_keeps_its_credentials_and_its_switch()
    {
        var current = ImportedBeforeTheFix();
        Google(current)["enabled"] = false;
        Google(current)["config"]!["clientId"] = "deployed-client-id";
        Google(current)["config"]!["clientSecret"] = "deployed-secret";
        Google(current)["config"]!["hostedDomain"] = "edited.example";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        var google = admin.IdentityProviders["google"];
        Assert.False(google["enabled"]!.GetValue<bool>());
        Assert.Equal("deployed-client-id", google["config"]!["clientId"]!.GetValue<string>());
        Assert.Equal("deployed-secret", google["config"]!["clientSecret"]!.GetValue<string>());
        Assert.Equal("edited.example", google["config"]!["hostedDomain"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_step_switched_off_by_hand_is_switched_back_on()
    {
        var admin = new StubRealmAdmin(Imported());
        admin.Flows[BrokerFlow][0]["requirement"] = "DISABLED";

        await Reconcile(admin);

        Assert.Equal(
            ["0 idp-detect-existing-broker-user REQUIRED", "0 idp-auto-link REQUIRED"],
            Steps(admin));
    }

    /// <summary>
    /// Pointing the provider at a flow that does not exist yet, or not in its final shape,
    /// would leave a moment where Google sign-in runs something else.
    /// </summary>
    [Fact]
    public async Task A_missing_flow_is_built_before_the_provider_is_pointed_at_it()
    {
        var current = Imported();
        current["authenticationFlows"] = new JsonArray();
        Google(current)["firstBrokerLoginFlowAlias"] = "first broker login";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Equal(
            [
                $"create {BrokerFlow}",
                "add idp-detect-existing-broker-user",
                "add idp-auto-link",
                "require idp-detect-existing-broker-user REQUIRED",
                "require idp-auto-link REQUIRED",
                $"create {PasswordFlow}",
                "add idp-detect-existing-broker-user",
                "add idp-username-password-form",
                "require idp-detect-existing-broker-user REQUIRED",
                "require idp-username-password-form REQUIRED",
                "provider google"
            ],
            admin.Writes);
        Assert.Equal(BrokerFlow, admin.IdentityProviders["google"]["firstBrokerLoginFlowAlias"]!.GetValue<string>());
    }

    /// <summary>
    /// Creating the provider would need the client id and secret, which only the container is
    /// given. Without it nobody signs in through Google, so there is nothing to protect, and
    /// failing the run would only hold the API back.
    /// </summary>
    [Fact]
    public async Task A_realm_without_google_is_not_given_one()
    {
        var current = ImportedBeforeTheFix();
        current["identityProviders"] = new JsonArray();
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Empty(admin.IdentityProviders);
        Assert.Equal(
            ["0 idp-detect-existing-broker-user REQUIRED", "0 idp-auto-link REQUIRED"],
            Steps(admin));
    }

    [Fact]
    public async Task A_second_run_over_the_old_flow_changes_nothing()
    {
        var admin = new StubRealmAdmin(ImportedBeforeTheFix());

        await Reconcile(admin);
        var writes = admin.Writes.Count;
        await Reconcile(admin);

        Assert.Equal(writes, admin.Writes.Count);
        Assert.Equal(1, admin.IdentityProviderUpdates);
    }

    /// <summary>
    /// A redirect URI written as <c>${WEB_HOSTNAME}/signin-oidc</c> matches no request, so
    /// passing the placeholder through would break every sign-in without a word. The run has
    /// to fail instead, and before it has written anything.
    /// </summary>
    [Fact]
    public async Task A_missing_origin_fails_the_run_before_anything_is_written()
    {
        var current = Imported();
        current["displayName"] = "Old name";
        var admin = new StubRealmAdmin(current);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Reconcile(admin, _ => null));

        Assert.Contains("WEB_HOSTNAME", failure.Message);
        Assert.Equal(0, admin.RealmUpdates);
        Assert.Equal(0, admin.ClientUpdates);
    }

    [Fact]
    public async Task A_realm_without_the_web_client_is_reported_rather_than_patched()
    {
        var current = Imported();
        current["clients"] = new JsonArray();
        var admin = new StubRealmAdmin(current);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Reconcile(admin));

        Assert.Contains("web-app", failure.Message);
    }

    /// <summary>
    /// Every realm so far offered "Forgot your password?", whether or not Keycloak could send
    /// the mail. Without a relay it is taken away.
    /// </summary>
    [Fact]
    public async Task Without_mail_the_password_reset_is_no_longer_offered()
    {
        var current = Imported();
        Assert.True(current["resetPasswordAllowed"]!.GetValue<bool>());
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin, WithoutMail);

        Assert.Equal(1, admin.RealmUpdates);
        Assert.False(admin.RealmData["resetPasswordAllowed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task With_mail_the_password_reset_is_offered_again()
    {
        var admin = new StubRealmAdmin(Imported(WithoutMail));

        await Reconcile(admin);

        Assert.Equal(1, admin.RealmUpdates);
        Assert.True(admin.RealmData["resetPasswordAllowed"]!.GetValue<bool>());
    }

    /// <summary>
    /// The switch resolves to the string "false", and Keycloak hands back the boolean. Compared
    /// as written, every run would rewrite the realm.
    /// </summary>
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("False")]
    public async Task The_mail_switch_is_compared_as_the_boolean_keycloak_stores(string smtpEnabled)
    {
        string? Mail(string name) => name == "SMTP_ENABLED" ? smtpEnabled : Environment(name);
        var admin = new StubRealmAdmin(Imported(Mail));

        await Reconcile(admin, Mail);

        Assert.Equal(0, admin.RealmUpdates);
        Assert.Equal(bool.Parse(smtpEnabled), admin.RealmData["resetPasswordAllowed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_worker_not_told_whether_there_is_mail_fails_before_anything_is_written()
    {
        var current = Imported();
        current["displayName"] = "Old name";
        var admin = new StubRealmAdmin(current);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Reconcile(admin, name => name == "SMTP_ENABLED" ? null : Environment(name)));

        Assert.Contains("SMTP_ENABLED", failure.Message);
        Assert.Equal(0, admin.RealmUpdates);
    }

    /// <summary>
    /// The realm every deployment so far was created with: Keycloak's defaults, which record
    /// nothing. Turned on, with the retention, listener and event types the file names.
    /// </summary>
    [Fact]
    public async Task A_realm_recording_no_events_is_made_to_record_them()
    {
        var current = Imported();
        current["eventsEnabled"] = false;
        current.Remove("eventsExpiration");
        current["eventsListeners"] = new JsonArray("jboss-logging");
        current["enabledEventTypes"] = new JsonArray();
        current["adminEventsEnabled"] = false;
        current["adminEventsDetailsEnabled"] = true;
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        var realm = admin.RealmData;
        Assert.Equal(1, admin.RealmUpdates);
        Assert.True(realm["eventsEnabled"]!.GetValue<bool>());
        Assert.Equal(7776000, realm["eventsExpiration"]!.GetValue<long>());
        Assert.Contains("LOGIN", Strings(realm["enabledEventTypes"]));
        Assert.Contains("FEDERATED_IDENTITY_LINK", Strings(realm["enabledEventTypes"]));
        Assert.True(realm["adminEventsEnabled"]!.GetValue<bool>());
        Assert.False(realm["adminEventsDetailsEnabled"]!.GetValue<bool>());
    }

    /// <summary>Keycloak hands the event types back in its own order, which is not a change.</summary>
    [Fact]
    public async Task Event_types_in_another_order_are_not_a_change()
    {
        var current = Imported();
        current["enabledEventTypes"] = new JsonArray(Strings(current["enabledEventTypes"])
            .Reverse().Select(type => (JsonNode?)JsonValue.Create(type)).ToArray());
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Equal(0, admin.RealmUpdates);
    }

    /// <summary>
    /// A browser flow re-pointed at a weaker copy, by hand or by an import, decides how every
    /// sign-in runs. The binding is what is managed, not the flow it names.
    /// </summary>
    [Fact]
    public async Task A_flow_binding_pointed_elsewhere_is_pointed_back()
    {
        var current = Imported();
        current["browserFlow"] = "browser without the password";
        current["firstBrokerLoginFlow"] = "creates accounts";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.Equal(1, admin.RealmUpdates);
        Assert.Equal("browser", admin.RealmData["browserFlow"]!.GetValue<string>());
        Assert.Equal("first broker login", admin.RealmData["firstBrokerLoginFlow"]!.GetValue<string>());
    }

    /// <summary>
    /// The audience pointed at another client is put back; config Keycloak added on its own,
    /// such as the introspection claim a migration gave every mapper, is not a difference.
    /// </summary>
    [Fact]
    public async Task An_audience_mapper_pointed_elsewhere_is_put_back_and_keycloaks_own_entries_kept()
    {
        var current = Imported();
        var config = KeycloakRealmDefinition.ProtocolMapper(
            KeycloakRealmDefinition.Client(current, "native")!, "audience-mapper")!["config"]!;
        config["included.client.audience"] = "web-app";
        config["introspection.token.claim"] = "true";
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);
        await Reconcile(admin);

        Assert.Equal(["update mapper audience-mapper"], admin.Writes);
        AssertAudienceIsApi(admin.Clients["native"]);
        Assert.Equal("true", KeycloakRealmDefinition.ProtocolMapper(admin.Clients["native"], "audience-mapper")!
            ["config"]!["introspection.token.claim"]!.GetValue<string>());
    }

    private static void AssertAudienceIsApi(JsonObject client)
    {
        var mapper = KeycloakRealmDefinition.ProtocolMapper(client, "audience-mapper")!;
        Assert.Equal("oidc-audience-mapper", mapper["protocolMapper"]!.GetValue<string>());
        Assert.Equal("api", mapper["config"]!["included.client.audience"]!.GetValue<string>());
        Assert.Equal("true", mapper["config"]!["access.token.claim"]!.GetValue<string>());
    }

    /// <summary>
    /// The command-line client went with the CLI in #536, but every realm imported before
    /// then still has it, and a login through it would still be accepted.
    /// </summary>
    [Fact]
    public async Task The_retired_cli_client_is_deleted_once_and_not_recreated()
    {
        var current = Imported();
        var legacy = (JsonObject)KeycloakRealmDefinition.Client(current, "native")!.DeepClone();
        legacy["clientId"] = "cli";
        current["clients"]!.AsArray().Add(legacy);
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        Assert.DoesNotContain("cli", admin.Clients.Keys);
        Assert.Equal("delete client cli", Assert.Single(admin.Writes, write => write.Contains("cli", StringComparison.Ordinal)));

        var writes = admin.Writes.Count;
        await Reconcile(admin);
        Assert.Equal(writes, admin.Writes.Count);
    }

    // ---- the account-deletion client -------------------------------------------------------

    private const string DeletionClient = "account-deletion";

    /// <summary>
    /// Every realm deployed so far: imported before the client existed, and never imported
    /// again. Without the worker creating it, deleting an account could not delete the login.
    /// </summary>
    private static JsonObject ImportedBeforeTheDeletionClient()
    {
        var realm = Imported();

        realm["clients"] = new JsonArray(realm["clients"]!.AsArray().OfType<JsonObject>()
            .Where(client => client["clientId"]!.GetValue<string>() != DeletionClient)
            .Select(client => (JsonNode)client.DeepClone())
            .ToArray());
        realm.Remove("users");

        return realm;
    }

    [Fact]
    public async Task A_realm_without_the_deletion_client_is_given_one()
    {
        var admin = new StubRealmAdmin(ImportedBeforeTheDeletionClient());

        await Reconcile(admin);

        var client = admin.Clients[DeletionClient];
        Assert.False(client["publicClient"]!.GetValue<bool>());
        Assert.True(client["serviceAccountsEnabled"]!.GetValue<bool>());
        Assert.False(client["standardFlowEnabled"]!.GetValue<bool>());
        Assert.False(client["directAccessGrantsEnabled"]!.GetValue<bool>());
        Assert.False(client["implicitFlowEnabled"]!.GetValue<bool>());
        Assert.Equal(DeletionSecret, admin.Secrets[DeletionClient]);
        Assert.Equal(["manage-users"], admin.ServiceAccountRoles[DeletionClient]);
        Assert.Contains("kc-admin-api", admin.DefaultClientScopes[DeletionClient]);
        Assert.Equal([$"create client {DeletionClient}", "grant manage-users"], admin.Writes);
    }

    /// <summary>
    /// Production's realm, imported before the file named any scope for the client: it has
    /// Keycloak's defaults, and since 26.8.2 a token from them gets 401 from the Admin API.
    /// </summary>
    [Fact]
    public async Task A_deletion_client_without_the_admin_api_scope_is_given_it_and_keeps_its_others()
    {
        var admin = new StubRealmAdmin(Imported());
        string[] keycloakDefaults = ["service_account", "web-origins", "acr", "profile", "roles", "basic", "email"];
        admin.DefaultClientScopes[DeletionClient] = [.. keycloakDefaults];

        await Reconcile(admin);
        await Reconcile(admin);

        Assert.Equal([.. keycloakDefaults, "kc-admin-api"], admin.DefaultClientScopes[DeletionClient]);
        Assert.Equal(["default scope kc-admin-api"], admin.Writes);
    }

    /// <summary>
    /// The secret is a deploy secret, so rotating it is changing that secret and deploying.
    /// The worker is what carries the new value into Keycloak.
    /// </summary>
    [Fact]
    public async Task A_rotated_secret_is_written_to_the_existing_client()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin, name => name == SecretVariable ? "rotated" : Environment(name));

        Assert.Equal("rotated", admin.Secrets[DeletionClient]);
        Assert.Equal(1, admin.ClientUpdates);
    }

    /// <summary>
    /// A narrow client is only worth having while it stays narrow, so a role somebody granted
    /// it by hand is taken away again, and a missing one is put back.
    /// </summary>
    [Fact]
    public async Task The_service_account_holds_exactly_the_roles_in_the_file()
    {
        var admin = new StubRealmAdmin(Imported());
        admin.ServiceAccountRoles[DeletionClient] = ["view-realm", "manage-realm"];

        await Reconcile(admin);

        Assert.Equal(["manage-users"], admin.ServiceAccountRoles[DeletionClient]);
    }

    /// <summary>
    /// The client must only ever sign in as itself. One that also accepted a browser sign-in or
    /// a password would be a user-management login anybody could try.
    /// </summary>
    [Fact]
    public async Task A_deletion_client_opened_up_by_hand_is_closed_again()
    {
        var current = Imported();
        var client = KeycloakRealmDefinition.Client(current, DeletionClient)!;
        client["standardFlowEnabled"] = true;
        client["directAccessGrantsEnabled"] = true;
        client["publicClient"] = true;
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        var updated = admin.Clients[DeletionClient];
        Assert.False(updated["standardFlowEnabled"]!.GetValue<bool>());
        Assert.False(updated["directAccessGrantsEnabled"]!.GetValue<bool>());
        Assert.False(updated["publicClient"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Creating_the_deletion_client_twice_is_not_attempted()
    {
        var admin = new StubRealmAdmin(ImportedBeforeTheDeletionClient());

        await Reconcile(admin);
        var writes = admin.Writes.Count;
        await Reconcile(admin);

        Assert.Equal(writes, admin.Writes.Count);
        Assert.Equal(0, admin.ClientUpdates);
    }

    /// <summary>
    /// Without the secret the client would be created with none, or kept on an old one the API
    /// is no longer given -- either way every account deletion would leave its login behind.
    /// </summary>
    [Fact]
    public async Task A_missing_secret_fails_the_run_before_anything_is_written()
    {
        var current = ImportedBeforeTheDeletionClient();
        current["displayName"] = "Old name";
        var admin = new StubRealmAdmin(current);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Reconcile(admin, name => name == SecretVariable ? null : Environment(name)));

        Assert.Contains(SecretVariable, failure.Message);
        Assert.Empty(admin.Writes);
        Assert.Equal(0, admin.RealmUpdates);
    }

    private static string[] Strings(JsonNode? node) =>
        node!.AsArray().Select(item => item!.GetValue<string>()).ToArray();

    // ---- what MCP needs ---------------------------------------------------------------

    /// <summary>
    /// Every realm deployed so far was imported without the MCP scopes, and an import that
    /// carried them would have dropped Keycloak's own. The worker adds them, once.
    /// </summary>
    [Fact]
    public async Task An_existing_realm_is_given_the_mcp_scopes_once()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin);

        var read = admin.ClientScopes["mcp:read"];
        var audience = KeycloakRealmDefinition.ProtocolMapper(read, "mcp-resource-audience")!;
        Assert.Equal(McpResource, audience["config"]!["included.custom.audience"]!.GetValue<string>());
        Assert.NotNull(KeycloakRealmDefinition.ProtocolMapper(read, "mcp-exchange-audience"));
        Assert.Contains(read["id"]!.GetValue<string>(), admin.RealmScopes["optional"]);
        Assert.Contains(admin.ClientScopes["mcp:write"]["id"]!.GetValue<string>(), admin.RealmScopes["optional"]);

        var staff = admin.ClientScopes["groupsplit-staff-role"]["id"]!.GetValue<string>();
        Assert.Contains(staff, admin.RealmScopes["default"]);
        Assert.Equal("groupsplit-staff", Assert.Single(admin.ScopeRoles[staff]));

        var writes = admin.ScopeWrites.Count;
        await Reconcile(admin);
        Assert.Equal(writes, admin.ScopeWrites.Count);
    }

    [Fact]
    public async Task A_scope_changed_by_hand_is_put_back()
    {
        var admin = new StubRealmAdmin(Imported());
        await Reconcile(admin);

        var read = admin.ClientScopes["mcp:read"];
        var id = read["id"]!.GetValue<string>();
        KeycloakRealmDefinition.ProtocolMapper(read, "mcp-resource-audience")!["config"]!["included.custom.audience"] =
            "https://elsewhere.example/mcp";
        read["attributes"]!["include.in.token.scope"] = "false";
        admin.RealmScopes["optional"].Remove(id);
        admin.RealmScopes["default"].Add(id);

        await Reconcile(admin);

        read = admin.ClientScopes["mcp:read"];
        Assert.Equal(McpResource, KeycloakRealmDefinition.ProtocolMapper(read, "mcp-resource-audience")!
            ["config"]!["included.custom.audience"]!.GetValue<string>());
        Assert.Equal("true", read["attributes"]!["include.in.token.scope"]!.GetValue<string>());
        Assert.DoesNotContain(id, admin.RealmScopes["default"]);
        Assert.Contains(id, admin.RealmScopes["optional"]);
    }

    /// <summary>
    /// Keycloak's default Trusted Hosts policy trusts nobody, so neither ChatGPT nor Claude
    /// could register itself as a client.
    /// </summary>
    [Fact]
    public async Task The_assistants_are_trusted_to_register_themselves()
    {
        var admin = new StubRealmAdmin(Imported());

        await Reconcile(admin);

        var config = Assert.Single(admin.Components)["config"]!;
        var hosts = config["trusted-hosts"]!.AsArray().Select(host => host!.GetValue<string>()).ToList();
        Assert.Contains("claude.ai", hosts);
        Assert.Contains("chatgpt.com", hosts);
        Assert.Equal("false", config["host-sending-registration-request-must-match"]![0]!.GetValue<string>());
        Assert.Equal("true", config["client-uris-must-match"]![0]!.GetValue<string>());

        var writes = admin.ScopeWrites.Count;
        await Reconcile(admin);
        Assert.Equal(writes, admin.ScopeWrites.Count);
    }

    [Fact]
    public async Task A_realm_without_the_exchange_client_is_given_one_that_can_only_exchange()
    {
        var current = Imported();
        var clients = current["clients"]!.AsArray();
        clients.Remove(clients.OfType<JsonObject>().Single(client => client["clientId"]!.GetValue<string>() == "groupsplit-mcp-exchange"));
        var admin = new StubRealmAdmin(current);

        await Reconcile(admin);

        var exchange = admin.Clients["groupsplit-mcp-exchange"];
        Assert.Equal(ExchangeSecret, admin.Secrets["groupsplit-mcp-exchange"]);
        Assert.Equal("true", exchange["attributes"]!["standard.token.exchange.enabled"]!.GetValue<string>());
        Assert.False(exchange["standardFlowEnabled"]!.GetValue<bool>());
        Assert.False(exchange["serviceAccountsEnabled"]!.GetValue<bool>());
        Assert.Equal("api", KeycloakRealmDefinition.ProtocolMapper(exchange, "api-audience")!
            ["config"]!["included.client.audience"]!.GetValue<string>());
        Assert.DoesNotContain("groupsplit-mcp-exchange", admin.ServiceAccountRoles.Keys);
    }

    [Fact]
    public async Task Token_exchange_switched_off_by_hand_is_switched_back_on()
    {
        var admin = new StubRealmAdmin(Imported());
        admin.Clients["groupsplit-mcp-exchange"]["attributes"]!["standard.token.exchange.enabled"] = "false";

        await Reconcile(admin);

        Assert.Equal("true", admin.Clients["groupsplit-mcp-exchange"]["attributes"]!["standard.token.exchange.enabled"]!.GetValue<string>());
    }

    private sealed class StubRealmAdmin : IKeycloakRealmAdminClient
    {
        public StubRealmAdmin(JsonObject realm)
        {
            RealmData = realm;

            foreach (var client in realm["clients"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                var copy = Store(client);
                var clientId = copy["clientId"]!.GetValue<string>();

                // Keycloak keeps the secret apart from the representation it lists.
                if (copy["secret"]?.GetValue<string>() is { } secret)
                {
                    Secrets[clientId] = secret;
                    copy.Remove("secret");
                }

                if (copy["serviceAccountsEnabled"]?.GetValue<bool>() == true)
                {
                    ServiceAccountRoles[clientId] = KeycloakRealmDefinition
                        .ServiceAccountRoles(realm, clientId).ToList();
                }

                // An import links exactly the scopes the file lists.
                DefaultClientScopes[clientId] = ScopesOf(copy);
            }

            foreach (var provider in realm["identityProviders"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                IdentityProviders[provider["alias"]!.GetValue<string>()] = (JsonObject)provider.DeepClone();
            }

            var flows = realm["authenticationFlows"]?.AsArray().OfType<JsonObject>().ToList() ?? [];

            foreach (var flow in flows.Where(flow => flow["topLevel"]?.GetValue<bool>() == true))
            {
                Flows[flow["alias"]!.GetValue<string>()] = Executions(flow, flows, level: 0).ToList();
            }

            // Built in, so never in the file. Here as the worker leaves it; a test about the
            // second factors replaces it with what Keycloak creates.
            Flows.TryAdd("browser", BrowserFlow(SecondFactorFlow,
                ("auth-otp-form", "ALTERNATIVE"),
                ("webauthn-authenticator", "ALTERNATIVE"),
                ("auth-recovery-authn-code-form", "ALTERNATIVE")));
        }

        /// <summary>
        /// Keycloak's built-in browser flow as its executions endpoint lists it, with the
        /// conditional second-factor subflow named <paramref name="subflow"/> holding
        /// <paramref name="steps"/>.
        /// </summary>
        public static List<JsonObject> BrowserFlow(string subflow, params (string Authenticator, string Requirement)[] steps)
        {
            List<JsonObject> rows =
            [
                Step("auth-cookie", "ALTERNATIVE", 0),
                Step("auth-spnego", "DISABLED", 0),
                Step("identity-provider-redirector", "ALTERNATIVE", 0),
                Subflow("forms", "ALTERNATIVE", 0),
                Step("auth-username-password-form", "REQUIRED", 1),
                Subflow(subflow, "CONDITIONAL", 1),
                Step("conditional-user-configured", "REQUIRED", 2)
            ];

            rows.AddRange(steps.Select(step => Step(step.Authenticator, step.Requirement, 2)));
            return rows;

            static JsonObject Step(string authenticator, string requirement, int level) => new()
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["providerId"] = authenticator,
                ["requirement"] = requirement,
                ["level"] = level
            };

            static JsonObject Subflow(string alias, string requirement, int level) => new()
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["displayName"] = alias,
                ["authenticationFlow"] = true,
                ["requirement"] = requirement,
                ["level"] = level
            };
        }

        /// <summary>
        /// Flattens an imported flow the way Keycloak's executions endpoint lists it: a subflow
        /// is one row, followed by its own executions one level deeper.
        /// </summary>
        private static IEnumerable<JsonObject> Executions(JsonObject flow, List<JsonObject> flows, int level)
        {
            foreach (var execution in flow["authenticationExecutions"]!.AsArray().OfType<JsonObject>()
                         .OrderBy(execution => execution["priority"]!.GetValue<int>()))
            {
                var row = new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["requirement"] = execution["requirement"]!.GetValue<string>(),
                    ["level"] = level
                };

                if (execution["flowAlias"]?.GetValue<string>() is { } subflowAlias)
                {
                    row["displayName"] = subflowAlias;
                    row["authenticationFlow"] = true;
                    yield return row;

                    var subflow = flows.Single(candidate => candidate["alias"]!.GetValue<string>() == subflowAlias);

                    foreach (var child in Executions(subflow, flows, level + 1))
                    {
                        yield return child;
                    }
                }
                else
                {
                    row["providerId"] = execution["authenticator"]!.GetValue<string>();
                    yield return row;
                }
            }
        }

        public Dictionary<string, JsonObject> IdentityProviders { get; } = [];

        public Dictionary<string, List<JsonObject>> Flows { get; } = [];

        public int IdentityProviderUpdates { get; private set; }

        /// <summary>Every call that changed a flow, plus the provider updates, in order.</summary>
        public List<string> Writes { get; } = [];

        public int FlowWrites => Writes.Count(write => !write.StartsWith("provider", StringComparison.Ordinal));

        private const string MaskedSecret = "**********";

        public Task<JsonObject?> GetIdentityProviderAsync(string alias, CancellationToken ct = default)
        {
            if (!IdentityProviders.TryGetValue(alias, out var provider))
            {
                return Task.FromResult<JsonObject?>(null);
            }

            var copy = (JsonObject)provider.DeepClone();

            if (copy["config"]?["clientSecret"] is not null)
            {
                copy["config"]!["clientSecret"] = MaskedSecret;
            }

            return Task.FromResult<JsonObject?>(copy);
        }

        /// <summary>Keeps the stored secret when the mask comes back, as Keycloak does.</summary>
        public Task UpdateIdentityProviderAsync(JsonObject provider, CancellationToken ct = default)
        {
            var alias = provider["alias"]!.GetValue<string>();
            var copy = (JsonObject)provider.DeepClone();

            if (copy["config"]?["clientSecret"]?.GetValue<string>() == MaskedSecret)
            {
                copy["config"]!["clientSecret"] = IdentityProviders[alias]["config"]!["clientSecret"]!.DeepClone();
            }

            IdentityProviders[alias] = copy;
            IdentityProviderUpdates++;
            Writes.Add($"provider {alias}");
            Sequence.Add($"provider {alias} -> {copy["firstBrokerLoginFlowAlias"]}");
            return Task.CompletedTask;
        }

        public Task<bool> FlowExistsAsync(string alias, CancellationToken ct = default) =>
            Task.FromResult(Flows.ContainsKey(alias));

        public Task CreateFlowAsync(string alias, string description, CancellationToken ct = default)
        {
            Assert.False(Flows.ContainsKey(alias), $"Flow '{alias}' already exists.");

            Flows[alias] = [];
            Writes.Add($"create {alias}");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<JsonObject>> GetFlowExecutionsAsync(string alias, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JsonObject>>(
                Flows[alias].Select(execution => (JsonObject)execution.DeepClone()).ToList());

        public Task DeleteExecutionAsync(string executionId, CancellationToken ct = default)
        {
            var flow = Flows.Values.Single(executions => executions.Any(execution => Id(execution) == executionId));
            var index = flow.FindIndex(execution => Id(execution) == executionId);
            var level = flow[index]["level"]!.GetValue<int>();
            var count = 1;

            while (index + count < flow.Count && flow[index + count]["level"]!.GetValue<int>() > level)
            {
                count++;
            }

            flow.RemoveRange(index, count);
            Writes.Add($"delete {executionId}");
            return Task.CompletedTask;
        }

        public Task AddExecutionAsync(string flowAlias, string authenticator, CancellationToken ct = default)
        {
            Flows[flowAlias].Add(new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["providerId"] = authenticator,
                ["requirement"] = "DISABLED",
                ["level"] = 0
            });
            Writes.Add($"add {authenticator}");
            return Task.CompletedTask;
        }

        /// <remarks>
        /// Like Keycloak, takes the alias of a subflow as well as of a top-level flow.
        /// </remarks>
        public Task UpdateExecutionAsync(string flowAlias, JsonObject execution, CancellationToken ct = default)
        {
            var flow = Flows.TryGetValue(flowAlias, out var topLevel)
                ? topLevel
                : Flows.Values.Single(executions => executions.Any(execution =>
                    execution["authenticationFlow"]?.GetValue<bool>() == true
                    && execution["displayName"]?.GetValue<string>() == flowAlias));
            var index = flow.FindIndex(existing => Id(existing) == Id(execution));

            flow[index] = (JsonObject)execution.DeepClone();
            Writes.Add($"require {execution["providerId"]} {execution["requirement"]}");
            return Task.CompletedTask;
        }

        private static string Id(JsonObject execution) => execution["id"]!.GetValue<string>();

        public string Realm => "group-split";

        public JsonObject RealmData { get; private set; }
        public Dictionary<string, JsonObject> Clients { get; } = [];

        public int RealmUpdates { get; private set; }

        /// <summary>Realm and provider writes, in the order they were made.</summary>
        public List<string> Sequence { get; } = [];
        public int ClientUpdates { get; private set; }

        public Task SignInAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public HashSet<string> RealmRoles { get; } = [];
        public Task EnsureRealmRoleAsync(string name, CancellationToken ct = default)
        {
            RealmRoles.Add(name);
            return Task.CompletedTask;
        }

        public Task<JsonObject> GetRealmAsync(CancellationToken ct = default)
            => Task.FromResult((JsonObject)RealmData.DeepClone());

        public Task UpdateRealmAsync(JsonObject updated, CancellationToken ct = default)
        {
            RealmData = (JsonObject)updated.DeepClone();
            RealmUpdates++;
            Sequence.Add("realm");
            return Task.CompletedTask;
        }

        public Task DeleteRealmAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<JsonObject?> GetClientAsync(string clientId, CancellationToken ct = default)
            => Task.FromResult(Clients.TryGetValue(clientId, out var client)
                ? (JsonObject?)client.DeepClone()
                : null);

        /// <summary>Keeps the stored protocol mappers whatever the body says, as Keycloak does.</summary>
        public Task UpdateClientAsync(JsonObject client, CancellationToken ct = default)
        {
            var clientId = client["clientId"]!.GetValue<string>();
            Assert.Equal(Clients[clientId]["id"]!.GetValue<string>(), client["id"]!.GetValue<string>());

            var copy = (JsonObject)client.DeepClone();
            copy["protocolMappers"] = Clients[clientId]["protocolMappers"]?.DeepClone();

            if (copy["secret"]?.GetValue<string>() is { } secret)
            {
                Secrets[clientId] = secret;
                copy.Remove("secret");
            }

            Clients[clientId] = copy;
            ClientUpdates++;
            Writes.Add($"client {clientId}");
            return Task.CompletedTask;
        }

        public Dictionary<string, string> Secrets { get; } = [];

        public Dictionary<string, List<string>> ServiceAccountRoles { get; } = [];

        public Task CreateClientAsync(JsonObject client, CancellationToken ct = default)
        {
            var clientId = client["clientId"]!.GetValue<string>();
            Assert.False(Clients.ContainsKey(clientId), $"Client '{clientId}' already exists.");

            Assert.Null(client["roles"]);

            var copy = Store(client);

            // Keycloak keeps the secret apart from the representation it lists.
            if (copy["secret"]?.GetValue<string>() is { } secret)
            {
                Secrets[clientId] = secret;
                copy.Remove("secret");
            }

            if (copy["serviceAccountsEnabled"]?.GetValue<bool>() == true)
            {
                ServiceAccountRoles[clientId] = [];
            }

            // Creating one through the Admin API links service_account as well, as Keycloak does.
            DefaultClientScopes[clientId] = copy["serviceAccountsEnabled"]?.GetValue<bool>() == true
                ? ["service_account", .. ScopesOf(copy)]
                : ScopesOf(copy);

            Writes.Add($"create client {clientId}");
            return Task.CompletedTask;
        }

        public Task DeleteClientAsync(string id, CancellationToken ct = default)
        {
            var clientId = ClientIdOf(id);
            Clients.Remove(clientId);
            Writes.Add($"delete client {clientId}");
            return Task.CompletedTask;
        }

        public Task CreateProtocolMapperAsync(string clientId, JsonObject mapper, CancellationToken ct = default)
        {
            var client = Clients.Values.Single(candidate => candidate["id"]!.GetValue<string>() == clientId);
            var name = mapper["name"]!.GetValue<string>();
            Assert.Null(KeycloakRealmDefinition.ProtocolMapper(client, name));

            if (client["protocolMappers"] is not JsonArray mappers)
            {
                client["protocolMappers"] = mappers = new JsonArray();
            }

            var copy = (JsonObject)mapper.DeepClone();
            copy["id"] = Guid.NewGuid().ToString();
            mappers.Add(copy);
            Writes.Add($"create mapper {name}");
            return Task.CompletedTask;
        }

        public Task UpdateProtocolMapperAsync(string clientId, JsonObject mapper, CancellationToken ct = default)
        {
            var client = Clients.Values.Single(candidate => candidate["id"]!.GetValue<string>() == clientId);
            var mappers = client["protocolMappers"]!.AsArray();
            var index = mappers.Select((existing, i) => (existing, i))
                .Single(pair => pair.existing!["id"]!.GetValue<string>() == mapper["id"]!.GetValue<string>()).i;

            mappers[index] = mapper.DeepClone();
            Writes.Add($"update mapper {mapper["name"]}");
            return Task.CompletedTask;
        }

        /// <summary>Stores a client the way Keycloak does: with internal ids on it and its mappers.</summary>
        private JsonObject Store(JsonObject client)
        {
            var copy = (JsonObject)client.DeepClone();
            copy["id"] = Guid.NewGuid().ToString();

            foreach (var mapper in copy["protocolMappers"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                mapper["id"] = Guid.NewGuid().ToString();
            }

            Clients[copy["clientId"]!.GetValue<string>()] = copy;
            return copy;
        }

        private string ClientIdOf(string id) =>
            Clients.Single(client => client.Value["id"]!.GetValue<string>() == id).Key;

        public Task<string?> GetClientSecretAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Secrets.GetValueOrDefault(ClientIdOf(id)));

        public Task<IReadOnlyList<string>> GetServiceAccountRolesAsync(
            string id, string roleClientId, CancellationToken ct = default)
        {
            Assert.Equal("realm-management", roleClientId);
            return Task.FromResult<IReadOnlyList<string>>([.. ServiceAccountRoles[ClientIdOf(id)]]);
        }

        public Task GrantServiceAccountRolesAsync(
            string id, string roleClientId, IReadOnlyList<string> roles, CancellationToken ct = default)
        {
            ServiceAccountRoles[ClientIdOf(id)].AddRange(roles);
            Writes.AddRange(roles.Select(role => $"grant {role}"));
            return Task.CompletedTask;
        }

        public Task RevokeServiceAccountRolesAsync(
            string id, string roleClientId, IReadOnlyList<string> roles, CancellationToken ct = default)
        {
            ServiceAccountRoles[ClientIdOf(id)].RemoveAll(roles.Contains);
            Writes.AddRange(roles.Select(role => $"revoke {role}"));
            return Task.CompletedTask;
        }

        public Dictionary<string, List<string>> DefaultClientScopes { get; } = [];

        private static List<string> ScopesOf(JsonObject client) =>
            client["defaultClientScopes"]?.AsArray().Select(scope => scope!.GetValue<string>()).ToList() ?? [];

        public Task<IReadOnlyList<string>> GetDefaultClientScopesAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. DefaultClientScopes[ClientIdOf(id)]]);

        public Task AddDefaultClientScopeAsync(string id, string scope, CancellationToken ct = default)
        {
            var scopes = DefaultClientScopes[ClientIdOf(id)];
            Assert.DoesNotContain(scope, scopes);

            scopes.Add(scope);
            Writes.Add($"default scope {scope}");
            return Task.CompletedTask;
        }

        // ---- client scopes and components ------------------------------------------------

        /// <summary>
        /// Client scopes by name. A realm import makes Keycloak's built-in ones, which the
        /// worker never looks at, so the stub starts with none.
        /// </summary>
        public Dictionary<string, JsonObject> ClientScopes { get; } = [];

        public Dictionary<string, List<string>> RealmScopes { get; } = new()
        {
            ["default"] = [],
            ["optional"] = []
        };

        public Dictionary<string, List<string>> ScopeRoles { get; } = [];

        /// <summary>
        /// The anonymous Trusted Hosts policy Keycloak gives every new realm: no hosts trusted,
        /// and the registering host made to match one.
        /// </summary>
        public List<JsonObject> Components { get; } =
        [
            new()
            {
                ["id"] = "trusted-hosts-id",
                ["name"] = "Trusted Hosts",
                ["providerId"] = "trusted-hosts",
                ["providerType"] = "org.keycloak.services.clientregistration.policy.ClientRegistrationPolicy",
                ["subType"] = "anonymous",
                ["parentId"] = "group-split",
                ["config"] = new JsonObject
                {
                    ["host-sending-registration-request-must-match"] = new JsonArray("true"),
                    ["client-uris-must-match"] = new JsonArray("true")
                }
            }
        ];

        /// <summary>
        /// Every call that changed a client scope or a component. Kept apart from
        /// <see cref="Writes"/>, which the client and flow tests count.
        /// </summary>
        public List<string> ScopeWrites { get; } = [];

        private JsonObject ScopeById(string id) =>
            ClientScopes.Values.Single(scope => scope["id"]!.GetValue<string>() == id);

        public Task<IReadOnlyList<JsonObject>> GetClientScopesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JsonObject>>(
                [.. ClientScopes.Values.Select(scope => (JsonObject)scope.DeepClone())]);

        public Task CreateClientScopeAsync(JsonObject scope, CancellationToken ct = default)
        {
            var name = scope["name"]!.GetValue<string>();
            Assert.False(ClientScopes.ContainsKey(name), $"Client scope '{name}' already exists.");
            Assert.Null(scope["realmDefault"]);
            Assert.Null(scope["realmRoles"]);

            var copy = (JsonObject)scope.DeepClone();
            copy["id"] = Guid.NewGuid().ToString();

            foreach (var mapper in copy["protocolMappers"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                mapper["id"] = Guid.NewGuid().ToString();
            }

            ClientScopes[name] = copy;
            ScopeWrites.Add($"create scope {name}");
            return Task.CompletedTask;
        }

        /// <summary>Keeps the stored protocol mappers whatever the body says, as Keycloak does.</summary>
        public Task UpdateClientScopeAsync(JsonObject scope, CancellationToken ct = default)
        {
            var stored = ScopeById(scope["id"]!.GetValue<string>());
            var copy = (JsonObject)scope.DeepClone();
            copy["protocolMappers"] = stored["protocolMappers"]?.DeepClone();
            ClientScopes[copy["name"]!.GetValue<string>()] = copy;
            ScopeWrites.Add($"update scope {copy["name"]}");
            return Task.CompletedTask;
        }

        public Task CreateClientScopeProtocolMapperAsync(string scopeId, JsonObject mapper, CancellationToken ct = default)
        {
            var scope = ScopeById(scopeId);

            if (scope["protocolMappers"] is not JsonArray mappers)
            {
                scope["protocolMappers"] = mappers = new JsonArray();
            }

            var copy = (JsonObject)mapper.DeepClone();
            copy["id"] = Guid.NewGuid().ToString();
            mappers.Add(copy);
            ScopeWrites.Add($"create scope mapper {mapper["name"]}");
            return Task.CompletedTask;
        }

        public Task UpdateClientScopeProtocolMapperAsync(string scopeId, JsonObject mapper, CancellationToken ct = default)
        {
            var mappers = ScopeById(scopeId)["protocolMappers"]!.AsArray();
            var index = mappers.Select((existing, i) => (existing, i))
                .Single(pair => pair.existing!["id"]!.GetValue<string>() == mapper["id"]!.GetValue<string>()).i;

            mappers[index] = mapper.DeepClone();
            ScopeWrites.Add($"update scope mapper {mapper["name"]}");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<JsonObject>> GetRealmClientScopesAsync(string kind, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JsonObject>>([.. RealmScopes[kind].Select(id => new JsonObject
            {
                ["id"] = id,
                ["name"] = ScopeById(id)["name"]!.GetValue<string>()
            })]);

        public Task AddRealmClientScopeAsync(string kind, string scopeId, CancellationToken ct = default)
        {
            Assert.DoesNotContain(scopeId, RealmScopes[kind == "default" ? "optional" : "default"]);
            RealmScopes[kind].Add(scopeId);
            ScopeWrites.Add($"realm {kind} {ScopeById(scopeId)["name"]}");
            return Task.CompletedTask;
        }

        public Task RemoveRealmClientScopeAsync(string kind, string scopeId, CancellationToken ct = default)
        {
            RealmScopes[kind].Remove(scopeId);
            ScopeWrites.Add($"not realm {kind} {ScopeById(scopeId)["name"]}");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> GetClientScopeRealmRolesAsync(string scopeId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. ScopeRoles.GetValueOrDefault(scopeId) ?? []]);

        public Task AddClientScopeRealmRolesAsync(string scopeId, IReadOnlyList<string> roles, CancellationToken ct = default)
        {
            Assert.All(roles, role => Assert.Contains(role, RealmRoles));

            if (!ScopeRoles.TryGetValue(scopeId, out var held))
            {
                ScopeRoles[scopeId] = held = [];
            }

            held.AddRange(roles);
            ScopeWrites.AddRange(roles.Select(role => $"scope role {role}"));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<JsonObject>> GetComponentsAsync(string type, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JsonObject>>([.. Components
                .Where(component => component["providerType"]!.GetValue<string>() == type)
                .Select(component => (JsonObject)component.DeepClone())]);

        public Task CreateComponentAsync(JsonObject component, CancellationToken ct = default)
        {
            var copy = (JsonObject)component.DeepClone();
            copy["id"] = Guid.NewGuid().ToString();
            Components.Add(copy);
            ScopeWrites.Add($"create component {component["providerId"]}");
            return Task.CompletedTask;
        }

        public Task UpdateComponentAsync(JsonObject component, CancellationToken ct = default)
        {
            var index = Components.FindIndex(existing =>
                existing["id"]!.GetValue<string>() == component["id"]!.GetValue<string>());
            Assert.True(index >= 0);
            Components[index] = (JsonObject)component.DeepClone();
            ScopeWrites.Add($"update component {component["providerId"]}");
            return Task.CompletedTask;
        }

        public string AdminRealm => "master";

        public JsonObject AdminRealmData { get; private set; } = new()
        {
            ["realm"] = "master",
            ["attributes"] = new JsonObject { ["unrelated"] = "kept" }
        };

        public int AdminRealmReads { get; private set; }
        public int AdminRealmUpdates { get; private set; }

        public Task<JsonObject> GetAdminRealmAsync(CancellationToken ct = default)
        {
            AdminRealmReads++;
            return Task.FromResult((JsonObject)AdminRealmData.DeepClone());
        }

        public Task UpdateAdminRealmAsync(JsonObject realm, CancellationToken ct = default)
        {
            AdminRealmData = (JsonObject)realm.DeepClone();
            AdminRealmUpdates++;
            return Task.CompletedTask;
        }
    }
}
