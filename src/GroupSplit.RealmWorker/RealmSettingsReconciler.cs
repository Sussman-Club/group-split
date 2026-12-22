using System.Text.Json.Nodes;
using GroupSplit.Keycloak;

namespace GroupSplit.RealmWorker;

/// <summary>
/// Brings the allowlisted realm, client and identity provider settings, and the first broker
/// login flow, back to the checked-in realm export; makes the confidential clients the
/// application signs in as exist with the secret it was given; makes the client scopes and
/// the client registration policy MCP needs exist; deletes the clients the app no longer has;
/// and, when an admin console address is configured, points the admin realm at it.
/// </summary>
/// <param name="environment">
/// Resolves the <c>${...}</c> placeholders the export carries, from the same variables the
/// Keycloak container is given for its first-boot import, and reads
/// <see cref="AdminConsoleUrlKey"/>.
/// </param>
public sealed class RealmSettingsReconciler(
    IKeycloakRealmAdminClient keycloak,
    ILogger logger,
    Func<string, string?> environment)
{
    /// <summary>
    /// Where operators reach the admin console, when that is not the public origin. Deployed,
    /// the public origin no longer serves the admin console or the admin realm, and an operator
    /// comes in through an SSH tunnel instead.
    /// </summary>
    public const string AdminConsoleUrlKey = "Realm:AdminConsoleUrl";

    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        var desired = Desired();

        // Sign-up and the Google link have to change in the order that never pairs them
        // unsafely (#358). Opening sign-up, Google is moved to the flow that asks for the
        // password first; closing it, sign-up is closed before Google goes back to linking on
        // the address alone.
        var openingSignUp = desired["registrationAllowed"]?.GetValue<bool>() == true;

        if (openingSignUp)
        {
            await ReconcileBrokeringAsync(desired, ct);
        }

        await ReconcileRealmAsync(desired, ct);

        if (!openingSignUp)
        {
            await ReconcileBrokeringAsync(desired, ct);
        }

        await keycloak.EnsureRealmRoleAsync("groupsplit-staff", ct);

        foreach (var managed in KeycloakRealmDefinition.ManagedClients)
        {
            await ReconcileClientAsync(desired, managed, ct);
        }

        foreach (var service in KeycloakRealmDefinition.ServiceClients)
        {
            await ReconcileServiceClientAsync(desired, service, ct);
        }

        var owned = (JsonObject)KeycloakPlaceholders.Expand(KeycloakRealmDefinition.LoadManaged(), environment)!;

        foreach (var scope in owned["clientScopes"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            await ReconcileClientScopeAsync(scope, ct);
        }

        foreach (var policy in owned["anonymousClientRegistrationPolicies"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            await ReconcileAnonymousRegistrationPolicyAsync(policy, ct);
        }

        foreach (var clientId in owned["retiredClients"]?.AsArray().Select(node => node!.GetValue<string>()) ?? [])
        {
            await DeleteRetiredClientAsync(clientId, ct);
        }

        if (owned["secondFactors"] is JsonObject secondFactors)
        {
            await ReconcileSecondFactorsAsync(secondFactors, ct);
        }

        if (environment(AdminConsoleUrlKey) is { Length: > 0 } adminConsoleUrl)
        {
            await ReconcileAdminFrontendAsync(adminConsoleUrl, ct);
        }
    }

    /// <summary>
    /// The first broker login flows, then the providers that name them. Every flow a provider
    /// can name is kept in shape, not only the one it names now, so the provider is only ever
    /// pointed at a flow that already says what the file says.
    /// </summary>
    private async Task ReconcileBrokeringAsync(JsonObject desired, CancellationToken ct)
    {
        foreach (var flow in desired["authenticationFlows"]!.AsArray().OfType<JsonObject>())
        {
            await ReconcileFlowAsync(flow, ct);
        }

        foreach (var managed in KeycloakRealmDefinition.ManagedIdentityProviders)
        {
            await ReconcileIdentityProviderAsync(desired, managed, ct);
        }
    }

    /// <summary>
    /// Offers a password account every second factor <c>realm-managed.json</c> lists: a code
    /// from an authenticator app, a security key or passkey, and recovery codes for when the
    /// other two are lost (#362).
    /// </summary>
    /// <remarks>
    /// Keycloak's built-in browser flow asks for a second factor in a conditional subflow, and
    /// only of someone who has set one up in the account console, so nobody is made to. Only
    /// the requirements of that subflow's steps are touched; the flow stays Keycloak's, as the
    /// note on <see cref="KeycloakRealmDefinition.ManagedSettings"/> says.
    /// <para>
    /// The subflow is found by the first authenticator listed, the one-time code form, rather
    /// than by its name. A realm created on Keycloak 26.3 or later calls it "Browser -
    /// Conditional 2FA" and holds the security key and recovery codes switched off. An older
    /// one calls it "Browser - Conditional OTP" and holds the code form alone, and Keycloak
    /// refuses a step added to a built-in flow, so the worker says what is missing and goes on:
    /// the code still works, and failing would stop every deployment over it.
    /// </para>
    /// </remarks>
    private async Task ReconcileSecondFactorsAsync(JsonObject secondFactors, CancellationToken ct)
    {
        var flow = secondFactors["flow"]!.GetValue<string>();
        var authenticators = secondFactors["authenticators"]!.AsArray()
            .Select(node => node!.GetValue<string>())
            .ToList();
        var (subflow, steps) = SecondFactorSteps(await keycloak.GetFlowExecutionsAsync(flow, ct), flow, authenticators[0]);
        var switchedOn = new List<string>();

        foreach (var execution in steps)
        {
            if (!authenticators.Contains(execution["providerId"]?.GetValue<string>() ?? "")
                || execution["requirement"]?.GetValue<string>() == "ALTERNATIVE")
            {
                continue;
            }

            execution["requirement"] = "ALTERNATIVE";
            await keycloak.UpdateExecutionAsync(subflow, execution, ct);
            switchedOn.Add(execution["providerId"]!.GetValue<string>());
        }

        var missing = authenticators
            .Where(authenticator => steps.All(execution => execution["providerId"]?.GetValue<string>() != authenticator))
            .ToList();

        if (missing.Count > 0)
        {
            logger.LogWarning(
                "Flow {Flow} on Keycloak realm {Realm} has no step for [{Missing}], and Keycloak does not let a step "
                + "be added to a built-in flow, so those second factors are not offered. The realm predates "
                + "Keycloak 26.3, which created the subflow with every one of them.",
                subflow, keycloak.Realm, string.Join(", ", missing));
        }

        if (switchedOn.Count > 0)
        {
            logger.LogInformation("Switched on the second factors [{Authenticators}] in flow {Flow} on Keycloak realm {Realm}.",
                string.Join(", ", switchedOn), subflow, keycloak.Realm);
        }
        else if (missing.Count == 0)
        {
            logger.LogInformation(
                "Flow {Flow} on Keycloak realm {Realm} already offers every second factor.", subflow, keycloak.Realm);
        }
    }

    /// <summary>
    /// The alias of the subflow that holds <paramref name="anchor"/>, and its steps.
    /// </summary>
    /// <remarks>
    /// Keycloak lists a flow depth first, each subflow as one row named by its alias and
    /// followed by its own steps one level deeper, so the subflow is the last row above the
    /// anchor that sits one level up, and its steps are the rows after it at the anchor's level.
    /// </remarks>
    private (string Subflow, List<JsonObject> Steps) SecondFactorSteps(IReadOnlyList<JsonObject> executions,
        string flow, string anchor)
    {
        var index = executions.ToList().FindIndex(execution => execution["providerId"]?.GetValue<string>() == anchor);

        if (index < 0 || Level(executions[index]) == 0)
        {
            throw new InvalidOperationException(
                $"Flow '{flow}' on Keycloak realm {keycloak.Realm} has no subflow holding {anchor}, "
                + "so there is nowhere to offer the other second factors.");
        }

        var level = Level(executions[index]);
        var parent = executions.ToList().FindLastIndex(index, execution => Level(execution) == level - 1);
        var steps = executions
            .Skip(parent + 1)
            .TakeWhile(execution => Level(execution) >= level)
            .Where(execution => Level(execution) == level)
            .ToList();

        return (executions[parent]["displayName"]!.GetValue<string>(), steps);
    }

    private static int Level(JsonObject execution) => execution["level"]?.GetValue<int>() ?? 0;

    /// <summary>
    /// Gives the admin realm its own frontend URL: the admin console's address.
    /// </summary>
    /// <remarks>
    /// <c>KC_HOSTNAME_ADMIN</c> moves where the console itself is served, but the console signs
    /// in to the admin realm, and a realm's endpoints follow <c>KC_HOSTNAME</c> -- the public
    /// origin -- unless the realm names a frontend URL of its own. Left there, the console's
    /// sign-in and its third-party-cookie check go to the public host, which answers 404 for
    /// the admin realm, and the console hangs on a blank page. Only the admin realm is pointed
    /// elsewhere; the app realm keeps the public origin its users and tokens need.
    /// </remarks>
    private async Task ReconcileAdminFrontendAsync(string adminConsoleUrl, CancellationToken ct)
    {
        var current = await keycloak.GetAdminRealmAsync(ct);

        if (current["attributes"] is not JsonObject attributes)
        {
            current["attributes"] = attributes = new JsonObject();
        }

        if (attributes["frontendUrl"]?.GetValue<string>() == adminConsoleUrl)
        {
            logger.LogInformation("Keycloak admin realm {Realm} already uses the admin console address.",
                keycloak.AdminRealm);
            return;
        }

        attributes["frontendUrl"] = adminConsoleUrl;

        await keycloak.UpdateAdminRealmAsync(current, ct);
        logger.LogInformation("Pointed Keycloak admin realm {Realm} at the admin console address {Url}.",
            keycloak.AdminRealm, adminConsoleUrl);
    }

    /// <summary>
    /// The managed values alone, cut out of the realm export and with their placeholders
    /// resolved -- in one pass, so a missing variable fails the run before anything is
    /// written, and names every variable that is missing rather than the first.
    /// </summary>
    /// <remarks>
    /// Only what is managed is resolved. The export also carries placeholders for the SMTP
    /// relay and Google sign-in, which the Keycloak container is given and this worker is not;
    /// resolving the whole file would demand those secrets for no reason. The worker is given
    /// only the switches a managed setting follows, such as <c>SMTP_ENABLED</c>.
    /// </remarks>
    private JsonObject Desired()
    {
        var definition = KeycloakRealmDefinition.Load();
        var managed = Pick(definition, KeycloakRealmDefinition.ManagedSettings);
        var clients = new JsonArray();

        foreach (var client in KeycloakRealmDefinition.ManagedClients)
        {
            var source = KeycloakRealmDefinition.Client(definition, client.ClientId)!;

            // A client that may be created is wanted whole, since creating it writes all of it.
            // Only a client with nothing environment-specific in it is allowed to be.
            if (client.CreateWhenMissing)
            {
                clients.Add(source.DeepClone());
                continue;
            }

            var picked = Pick(source, client.Properties);

            picked["clientId"] = client.ClientId;
            picked["attributes"] = Pick((JsonObject)source["attributes"]!, client.Attributes);
            picked["protocolMappers"] = new JsonArray(client.ProtocolMappers
                .Select(name => KeycloakRealmDefinition.ProtocolMapper(source, name)!.DeepClone())
                .ToArray());
            clients.Add(picked);
        }

        managed["clients"] = clients;

        // Whole clients rather than a few properties of one, because these may have to be
        // created -- and with their secret, which is a placeholder the deployment fills.
        var serviceClients = new JsonArray();

        foreach (var service in KeycloakRealmDefinition.ServiceClients)
        {
            var source = KeycloakRealmDefinition.Client(definition, service.ClientId)!;
            var picked = Pick(source,
                [.. KeycloakRealmDefinition.ServiceClientProperties, "name", "description", "protocol", "secret",
                    "defaultClientScopes"]);

            picked["clientId"] = service.ClientId;
            picked["attributes"] = Pick(source["attributes"] as JsonObject ?? [], service.Attributes);
            picked["protocolMappers"] = new JsonArray(service.ProtocolMappers
                .Select(name => KeycloakRealmDefinition.ProtocolMapper(source, name)!.DeepClone())
                .ToArray());
            picked["roles"] = new JsonArray(KeycloakRealmDefinition.ServiceAccountRoles(definition, service.ClientId)
                .Select(role => (JsonNode?)JsonValue.Create(role)).ToArray());
            serviceClients.Add(picked);
        }

        managed["serviceClients"] = serviceClients;

        var providers = new JsonArray();
        var flows = new JsonArray();

        foreach (var provider in KeycloakRealmDefinition.ManagedIdentityProviders)
        {
            var source = KeycloakRealmDefinition.IdentityProvider(definition, provider.Alias)!;
            var picked = Pick(source, provider.Properties);

            picked["alias"] = provider.Alias;
            picked["config"] = Pick((JsonObject)source["config"]!, provider.Config);
            providers.Add(picked);

            foreach (var flowAlias in KeycloakRealmDefinition.FirstBrokerLoginFlows(source))
            {
                flows.Add(KeycloakRealmDefinition.Flow(definition, flowAlias)!.DeepClone());
            }
        }

        managed["identityProviders"] = providers;
        managed["authenticationFlows"] = flows;

        var expanded = (JsonObject)KeycloakPlaceholders.Expand(managed, environment)!;

        // A switch written as a placeholder -- "resetPasswordAllowed": "${SMTP_ENABLED}" --
        // resolves to the string "true", while Keycloak stores a boolean and hands one back.
        // Compared as written it would differ on every run, and the realm would be rewritten
        // every time; it is compared, and written, as the boolean Keycloak's import makes of it.
        foreach (var name in KeycloakRealmDefinition.ManagedSettings)
        {
            if (KeycloakPlaceholders.IsPlaceholder(definition[name])
                && expanded[name] is JsonValue resolved
                && resolved.TryGetValue<string>(out var text)
                && bool.TryParse(text, out var value))
            {
                expanded[name] = value;
            }
        }

        return expanded;

        static JsonObject Pick(JsonObject source, IEnumerable<string> names) =>
            new(names.Select(name => KeyValuePair.Create(name, source[name]?.DeepClone())));
    }

    private async Task ReconcileRealmAsync(JsonObject desired, CancellationToken ct)
    {
        var current = await keycloak.GetRealmAsync(ct);
        var changed = Apply(current, desired, KeycloakRealmDefinition.ManagedSettings);

        if (changed.Count == 0)
        {
            logger.LogInformation("Keycloak realm {Realm} already matches the repository settings.", keycloak.Realm);
            return;
        }

        await keycloak.UpdateRealmAsync(current, ct);
        logger.LogInformation(
            "Updated {Count} settings on Keycloak realm {Realm}: {Settings}.",
            changed.Count, keycloak.Realm, string.Join(", ", changed));
    }

    private async Task ReconcileClientAsync(JsonObject desired, ManagedClient managed, CancellationToken ct)
    {
        var wanted = KeycloakRealmDefinition.Client(desired, managed.ClientId)!;
        var current = await keycloak.GetClientAsync(managed.ClientId, ct);

        if (current is null && managed.CreateWhenMissing)
        {
            // A realm imported before the client existed. Nothing in it depends on where the
            // app runs, so the file's definition is the client an import would have created.
            await keycloak.CreateClientAsync((JsonObject)wanted.DeepClone(), ct);
            logger.LogWarning(
                "Keycloak realm {Realm} had no client {ClientId}; created it from the repository definition.",
                keycloak.Realm, managed.ClientId);

            current = await keycloak.GetClientAsync(managed.ClientId, ct)
                ?? throw new InvalidOperationException(
                    $"Created client '{managed.ClientId}' on Keycloak realm {keycloak.Realm}, but it cannot be read back.");
        }

        // Otherwise a realm without the client is one the import never finished, or one
        // somebody edited by hand. Creating a client that depends on the environment here would
        // make this a second importer, so it is reported instead and the run fails.
        if (current is null)
        {
            throw new InvalidOperationException(
                $"Keycloak realm {keycloak.Realm} has no client '{managed.ClientId}'. "
                + "Reset the realm so it is imported again, or create the client from realms.json.");
        }

        var changed = Apply(current, wanted, managed.Properties);

        if (managed.Attributes.Length > 0)
        {
            if (current["attributes"] is not JsonObject attributes)
            {
                current["attributes"] = attributes = new JsonObject();
            }

            changed.AddRange(Apply(attributes, (JsonObject)wanted["attributes"]!, managed.Attributes, multiValued: true)
                .Select(name => $"attributes.{name}"));
        }

        // The client first, written back with the mappers it was read with, and the mappers
        // after it through their own calls.
        if (changed.Count > 0)
        {
            await keycloak.UpdateClientAsync(current, ct);
            logger.LogInformation(
                "Updated {Count} settings on client {ClientId} of Keycloak realm {Realm}: {Settings}.",
                changed.Count, managed.ClientId, keycloak.Realm, string.Join(", ", changed));
        }

        var mappers = await ReconcileProtocolMappersAsync(current, wanted, managed.ProtocolMappers, managed.ClientId, ct);

        if (changed.Count == 0 && mappers == 0)
        {
            logger.LogInformation(
                "Client {ClientId} on Keycloak realm {Realm} already matches the repository settings.",
                managed.ClientId, keycloak.Realm);
        }
    }

    /// <summary>
    /// Gives each managed protocol mapper the file's type and config values, creating it when
    /// the client has none by that name.
    /// </summary>
    /// <remarks>
    /// Only the config entries the file names are compared. Keycloak adds entries of its own
    /// to a mapper over time -- a migration gave every mapper <c>introspection.token.claim</c>
    /// -- and those are kept rather than fought over on every run.
    /// </remarks>
    /// <returns>How many mappers were written.</returns>
    private async Task<int> ReconcileProtocolMappersAsync(
        JsonObject current, JsonObject wanted, IEnumerable<string> names, string clientName, CancellationToken ct)
    {
        var clientId = current["id"]!.GetValue<string>();
        var written = 0;

        foreach (var name in names)
        {
            var desired = KeycloakRealmDefinition.ProtocolMapper(wanted, name)!;
            var existing = KeycloakRealmDefinition.ProtocolMapper(current, name);

            if (existing is null)
            {
                await keycloak.CreateProtocolMapperAsync(clientId, (JsonObject)desired.DeepClone(), ct);
                logger.LogInformation(
                    "Added protocol mapper {Mapper} to client {ClientId} of Keycloak realm {Realm}.",
                    name, clientName, keycloak.Realm);
                written++;
                continue;
            }

            var changed = Apply(existing, desired, ["protocol", "protocolMapper"]);

            if (existing["config"] is not JsonObject config)
            {
                existing["config"] = config = new JsonObject();
            }

            var desiredConfig = (JsonObject)desired["config"]!;

            changed.AddRange(Apply(config, desiredConfig, desiredConfig.Select(entry => entry.Key).ToList())
                .Select(key => $"config.{key}"));

            if (changed.Count == 0)
            {
                continue;
            }

            await keycloak.UpdateProtocolMapperAsync(clientId, existing, ct);
            logger.LogInformation(
                "Updated protocol mapper {Mapper} of client {ClientId} on Keycloak realm {Realm}: {Settings}.",
                name, clientName, keycloak.Realm, string.Join(", ", changed));
            written++;
        }

        return written;
    }

    /// <summary>
    /// Makes a client the application signs in as exist, and hold exactly what the file says:
    /// its flows, the secret the deployment gives it, and its service account's roles -- and at
    /// least the default client scopes the file gives it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Created when missing, unlike <c>web-app</c>. The realm every deployment so far runs on
    /// was imported before this client existed, and import never runs again on a realm that
    /// has data -- so without this the client would be a manual step on every existing realm,
    /// production's and every developer's, and a forgotten one would leave every deleted
    /// account's login standing.
    /// </para>
    /// <para>
    /// The secret is compared rather than written blind, so a second run changes nothing; it
    /// is never logged. Rotating it is changing the deploy secret: the next run writes it here,
    /// and the API, given the same value, signs in with it.
    /// </para>
    /// </remarks>
    private async Task ReconcileServiceClientAsync(JsonObject desired, ServiceClient service, CancellationToken ct)
    {
        var wanted = desired["serviceClients"]!.AsArray().OfType<JsonObject>()
            .Single(client => client["clientId"]!.GetValue<string>() == service.ClientId);
        var secret = wanted["secret"]!.GetValue<string>();
        var roles = wanted["roles"]!.AsArray().Select(role => role!.GetValue<string>()).ToList();

        var current = await keycloak.GetClientAsync(service.ClientId, ct);

        if (current is null)
        {
            var created = (JsonObject)wanted.DeepClone();
            created.Remove("roles");

            await keycloak.CreateClientAsync(created, ct);
            logger.LogInformation("Created client {ClientId} on Keycloak realm {Realm}.", service.ClientId, keycloak.Realm);

            current = await keycloak.GetClientAsync(service.ClientId, ct)
                ?? throw new InvalidOperationException(
                    $"Created client '{service.ClientId}' on Keycloak realm {keycloak.Realm}, but it does not read back.");
        }
        else
        {
            var changed = Apply(current, wanted, KeycloakRealmDefinition.ServiceClientProperties);

            if (service.Attributes.Length > 0)
            {
                if (current["attributes"] is not JsonObject attributes)
                {
                    current["attributes"] = attributes = new JsonObject();
                }

                changed.AddRange(Apply(attributes, (JsonObject)wanted["attributes"]!, service.Attributes, multiValued: true)
                    .Select(name => $"attributes.{name}"));
            }

            if (await keycloak.GetClientSecretAsync(Id(current), ct) != secret)
            {
                current["secret"] = secret;
                changed.Add("secret");
            }

            if (changed.Count > 0)
            {
                await keycloak.UpdateClientAsync(current, ct);
                logger.LogInformation(
                    "Updated {Count} settings on client {ClientId} of Keycloak realm {Realm}: {Settings}.",
                    changed.Count, service.ClientId, keycloak.Realm, string.Join(", ", changed));
            }
            else
            {
                logger.LogInformation(
                    "Client {ClientId} on Keycloak realm {Realm} already matches the repository settings.",
                    service.ClientId, keycloak.Realm);
            }
        }

        // At least the file's scopes rather than exactly: Keycloak links default scopes of its
        // own to a client, service_account among them, and those are left alone. The file's are
        // the ones the client cannot work without -- since Keycloak 26.8.2 the Admin API answers
        // 401 to a token without kc-admin-api, and a realm imported earlier has no client with it.
        var scopes = wanted["defaultClientScopes"]?.AsArray().Select(scope => scope!.GetValue<string>()).ToList() ?? [];
        var linked = await keycloak.GetDefaultClientScopesAsync(Id(current), ct);

        foreach (var scope in scopes.Except(linked, StringComparer.Ordinal))
        {
            await keycloak.AddDefaultClientScopeAsync(Id(current), scope, ct);
            logger.LogInformation(
                "Made {Scope} a default client scope of client {ClientId} on Keycloak realm {Realm}.",
                scope, service.ClientId, keycloak.Realm);
        }

        await ReconcileProtocolMappersAsync(current, wanted, service.ProtocolMappers, service.ClientId, ct);

        // A client that signs in as nobody has no service account to hold roles.
        if (wanted["serviceAccountsEnabled"]?.GetValue<bool>() != true)
        {
            return;
        }

        var held = await keycloak.GetServiceAccountRolesAsync(
            Id(current), KeycloakRealmDefinition.RealmManagementClientId, ct);
        var missing = roles.Except(held, StringComparer.Ordinal).ToList();
        var extra = held.Except(roles, StringComparer.Ordinal).ToList();

        if (missing.Count > 0)
        {
            await keycloak.GrantServiceAccountRolesAsync(
                Id(current), KeycloakRealmDefinition.RealmManagementClientId, missing, ct);
        }

        if (extra.Count > 0)
        {
            await keycloak.RevokeServiceAccountRolesAsync(
                Id(current), KeycloakRealmDefinition.RealmManagementClientId, extra, ct);
        }

        if (missing.Count > 0 || extra.Count > 0)
        {
            logger.LogInformation(
                "Service account of client {ClientId} on Keycloak realm {Realm}: granted [{Granted}], revoked [{Revoked}].",
                service.ClientId, keycloak.Realm, string.Join(", ", missing), string.Join(", ", extra));
        }

        static string Id(JsonObject client) => client["id"]!.GetValue<string>();
    }

    /// <summary>
    /// Makes a client scope exist and hold the file's description, attributes, protocol
    /// mappers and realm roles, and puts it among the realm's default or optional scopes.
    /// </summary>
    /// <remarks>
    /// The realm's default and optional scopes are what a new client is given, including one
    /// an assistant registers for itself, so that list is what lets ChatGPT and Claude ask
    /// for <c>mcp:read</c>. A client that already exists keeps the scopes it has. Roles are
    /// added and never revoked: a scope that maps a role applies only to users holding one,
    /// so the file's roles are the ones that must be there.
    /// </remarks>
    private async Task ReconcileClientScopeAsync(JsonObject wanted, CancellationToken ct)
    {
        var name = wanted["name"]!.GetValue<string>();
        var current = await FindClientScopeAsync(name, ct);

        if (current is null)
        {
            var created = (JsonObject)wanted.DeepClone();
            created.Remove("realmDefault");
            created.Remove("realmRoles");

            await keycloak.CreateClientScopeAsync(created, ct);
            logger.LogInformation("Created client scope {Scope} on Keycloak realm {Realm}.", name, keycloak.Realm);

            current = await FindClientScopeAsync(name, ct)
                ?? throw new InvalidOperationException(
                    $"Created client scope '{name}' on Keycloak realm {keycloak.Realm}, but it does not read back.");
        }
        else
        {
            var changed = Apply(current, wanted, ["description", "protocol"]);

            if (current["attributes"] is not JsonObject attributes)
            {
                current["attributes"] = attributes = new JsonObject();
            }

            var desiredAttributes = wanted["attributes"] as JsonObject ?? [];

            changed.AddRange(Apply(attributes, desiredAttributes, desiredAttributes.Select(entry => entry.Key).ToList())
                .Select(key => $"attributes.{key}"));

            if (changed.Count > 0)
            {
                await keycloak.UpdateClientScopeAsync(current, ct);
                logger.LogInformation(
                    "Updated {Count} settings on client scope {Scope} of Keycloak realm {Realm}: {Settings}.",
                    changed.Count, name, keycloak.Realm, string.Join(", ", changed));
            }

            await ReconcileScopeMappersAsync(current, wanted, ct);
        }

        var id = current["id"]!.GetValue<string>();

        if (wanted["realmDefault"]?.GetValue<string>() is { } kind)
        {
            var other = kind == "default" ? "optional" : "default";

            // A scope is one or the other; Keycloak refuses to add it to both.
            if ((await keycloak.GetRealmClientScopesAsync(other, ct)).Any(scope => Named(scope, name)))
            {
                await keycloak.RemoveRealmClientScopeAsync(other, id, ct);
            }

            if (!(await keycloak.GetRealmClientScopesAsync(kind, ct)).Any(scope => Named(scope, name)))
            {
                await keycloak.AddRealmClientScopeAsync(kind, id, ct);
                logger.LogInformation("Made {Scope} a realm {Kind} client scope on Keycloak realm {Realm}.",
                    name, kind, keycloak.Realm);
            }
        }

        var roles = wanted["realmRoles"]?.AsArray().Select(role => role!.GetValue<string>()).ToList() ?? [];

        if (roles.Count > 0)
        {
            var held = await keycloak.GetClientScopeRealmRolesAsync(id, ct);
            var missing = roles.Except(held, StringComparer.Ordinal).ToList();

            if (missing.Count > 0)
            {
                foreach (var role in missing)
                {
                    await keycloak.EnsureRealmRoleAsync(role, ct);
                }

                await keycloak.AddClientScopeRealmRolesAsync(id, missing, ct);
                logger.LogInformation("Mapped realm roles [{Roles}] on client scope {Scope} of Keycloak realm {Realm}.",
                    string.Join(", ", missing), name, keycloak.Realm);
            }
        }

        static bool Named(JsonObject scope, string name) => scope["name"]?.GetValue<string>() == name;
    }

    private async Task<JsonObject?> FindClientScopeAsync(string name, CancellationToken ct) =>
        (await keycloak.GetClientScopesAsync(ct))
        .FirstOrDefault(scope => scope["name"]?.GetValue<string>() == name);

    /// <summary>
    /// The client scope's protocol mappers, held by name as a client's are: created when
    /// missing, and given the file's type and named config values.
    /// </summary>
    private async Task ReconcileScopeMappersAsync(JsonObject current, JsonObject wanted, CancellationToken ct)
    {
        var scopeId = current["id"]!.GetValue<string>();
        var scopeName = wanted["name"]!.GetValue<string>();

        foreach (var desired in wanted["protocolMappers"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var name = desired["name"]!.GetValue<string>();
            var existing = KeycloakRealmDefinition.ProtocolMapper(current, name);

            if (existing is null)
            {
                await keycloak.CreateClientScopeProtocolMapperAsync(scopeId, (JsonObject)desired.DeepClone(), ct);
                logger.LogInformation("Added protocol mapper {Mapper} to client scope {Scope} of Keycloak realm {Realm}.",
                    name, scopeName, keycloak.Realm);
                continue;
            }

            var changed = Apply(existing, desired, ["protocol", "protocolMapper"]);

            if (existing["config"] is not JsonObject config)
            {
                existing["config"] = config = new JsonObject();
            }

            var desiredConfig = (JsonObject)desired["config"]!;

            changed.AddRange(Apply(config, desiredConfig, desiredConfig.Select(entry => entry.Key).ToList())
                .Select(key => $"config.{key}"));

            if (changed.Count > 0)
            {
                await keycloak.UpdateClientScopeProtocolMapperAsync(scopeId, existing, ct);
                logger.LogInformation(
                    "Updated protocol mapper {Mapper} of client scope {Scope} on Keycloak realm {Realm}: {Settings}.",
                    name, scopeName, keycloak.Realm, string.Join(", ", changed));
            }
        }
    }

    private const string ClientRegistrationPolicyType =
        "org.keycloak.services.clientregistration.policy.ClientRegistrationPolicy";

    /// <summary>
    /// Holds one of the policies anonymous client registration runs, by provider, to the file's
    /// config -- Trusted Hosts, which is what lets ChatGPT and Claude register themselves and
    /// nobody else redirect anywhere.
    /// </summary>
    /// <remarks>
    /// Keycloak gives every realm its default policies as it creates it, so this normally
    /// updates one. It creates the policy only on a realm somebody stripped of it. Only the
    /// config entries the file names are compared; the other policies are left as they are.
    /// </remarks>
    private async Task ReconcileAnonymousRegistrationPolicyAsync(JsonObject wanted, CancellationToken ct)
    {
        var providerId = wanted["providerId"]!.GetValue<string>();
        var desiredConfig = (JsonObject)wanted["config"]!;
        var current = (await keycloak.GetComponentsAsync(ClientRegistrationPolicyType, ct))
            .FirstOrDefault(component => component["subType"]?.GetValue<string>() == "anonymous"
                                         && component["providerId"]?.GetValue<string>() == providerId);

        if (current is null)
        {
            var realm = await keycloak.GetRealmAsync(ct);

            await keycloak.CreateComponentAsync(new JsonObject
            {
                ["name"] = providerId,
                ["providerId"] = providerId,
                ["providerType"] = ClientRegistrationPolicyType,
                ["subType"] = "anonymous",
                ["parentId"] = realm["id"]?.DeepClone(),
                ["config"] = desiredConfig.DeepClone()
            }, ct);
            logger.LogWarning("Keycloak realm {Realm} had no anonymous {Policy} client registration policy; created it.",
                keycloak.Realm, providerId);
            return;
        }

        if (current["config"] is not JsonObject config)
        {
            current["config"] = config = new JsonObject();
        }

        var changed = Apply(config, desiredConfig, desiredConfig.Select(entry => entry.Key).ToList());

        if (changed.Count == 0)
        {
            logger.LogInformation("Anonymous client registration policy {Policy} on Keycloak realm {Realm} already matches.",
                providerId, keycloak.Realm);
            return;
        }

        await keycloak.UpdateComponentAsync(current, ct);
        logger.LogInformation(
            "Updated the anonymous client registration policy {Policy} on Keycloak realm {Realm}: {Settings}.",
            providerId, keycloak.Realm, string.Join(", ", changed));
    }

    /// <summary>
    /// Deletes a client the application no longer has, so a token or login made through it
    /// stops working instead of lingering on every realm imported while it existed.
    /// </summary>
    private async Task DeleteRetiredClientAsync(string clientId, CancellationToken ct)
    {
        if (await keycloak.GetClientAsync(clientId, ct) is not { } retired)
        {
            return;
        }

        await keycloak.DeleteClientAsync(retired["id"]!.GetValue<string>(), ct);
        logger.LogWarning("Deleted the retired client {ClientId} from Keycloak realm {Realm}.", clientId, keycloak.Realm);
    }

    private async Task ReconcileIdentityProviderAsync(
        JsonObject desired, ManagedIdentityProvider managed, CancellationToken ct)
    {
        var wanted = KeycloakRealmDefinition.IdentityProvider(desired, managed.Alias)!;

        // Not created when missing: its client id and secret are the container's, and a realm
        // without the provider has nobody signing in through it, so there is nothing to secure.
        var current = await keycloak.GetIdentityProviderAsync(managed.Alias, ct);

        if (current is null)
        {
            logger.LogWarning(
                "Keycloak realm {Realm} has no identity provider {Alias}; its settings were not reconciled.",
                keycloak.Realm, managed.Alias);
            return;
        }

        var changed = Apply(current, wanted, managed.Properties);

        if (current["config"] is not JsonObject config)
        {
            current["config"] = config = new JsonObject();
        }

        changed.AddRange(Apply(config, (JsonObject)wanted["config"]!, managed.Config)
            .Select(name => $"config.{name}"));

        if (changed.Count == 0)
        {
            logger.LogInformation(
                "Identity provider {Alias} on Keycloak realm {Realm} already matches the repository settings.",
                managed.Alias, keycloak.Realm);
            return;
        }

        await keycloak.UpdateIdentityProviderAsync(current, ct);
        logger.LogInformation(
            "Updated {Count} settings on identity provider {Alias} of Keycloak realm {Realm}: {Settings}.",
            changed.Count, managed.Alias, keycloak.Realm, string.Join(", ", changed));
    }

    /// <summary>
    /// Makes a flow run exactly the file's authenticators, in its order, with its requirements.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rebuilt rather than patched: a flow that differs at all is emptied and refilled. Keycloak
    /// can only append an execution and nudge it one place at a time, so patching a reordered
    /// or nested flow into shape would be most of an importer. The definition is held to a flat
    /// list of authenticators, which keeps the rebuild to a handful of calls.
    /// </para>
    /// <para>
    /// A sign-in arriving mid-rebuild meets a flow that is empty or short of its last step, so
    /// it ends with no account chosen and fails. It cannot land in the wrong account.
    /// </para>
    /// </remarks>
    private async Task ReconcileFlowAsync(JsonObject flow, CancellationToken ct)
    {
        var alias = flow["alias"]!.GetValue<string>();
        var wanted = KeycloakRealmDefinition.Steps(flow);

        if (!await keycloak.FlowExistsAsync(alias, ct))
        {
            await keycloak.CreateFlowAsync(alias, flow["description"]?.GetValue<string>() ?? "", ct);
            logger.LogInformation("Created authentication flow {Flow} on Keycloak realm {Realm}.", alias, keycloak.Realm);
        }

        var current = await keycloak.GetFlowExecutionsAsync(alias, ct);

        if (Matches(current, wanted))
        {
            logger.LogInformation(
                "Authentication flow {Flow} on Keycloak realm {Realm} already matches the repository.",
                alias, keycloak.Realm);
            return;
        }

        // Only the top level: removing a subflow's execution takes the subflow with it.
        foreach (var execution in current.Where(execution => Level(execution) == 0))
        {
            await keycloak.DeleteExecutionAsync(execution["id"]!.GetValue<string>(), ct);
        }

        foreach (var step in wanted)
        {
            await keycloak.AddExecutionAsync(alias, step.Authenticator, ct);
        }

        var added = await keycloak.GetFlowExecutionsAsync(alias, ct);

        if (added.Count != wanted.Count
            || added.Zip(wanted).Any(pair => pair.First["providerId"]?.GetValue<string>() != pair.Second.Authenticator))
        {
            throw new InvalidOperationException(
                $"Rebuilt authentication flow '{alias}' on Keycloak realm {keycloak.Realm}, but it reads back as "
                + $"[{Describe(added)}] rather than [{string.Join(", ", wanted)}].");
        }

        foreach (var (execution, step) in added.Zip(wanted))
        {
            if (execution["requirement"]?.GetValue<string>() == step.Requirement)
            {
                continue;
            }

            execution["requirement"] = step.Requirement;
            await keycloak.UpdateExecutionAsync(alias, execution, ct);
        }

        logger.LogInformation(
            "Rebuilt authentication flow {Flow} on Keycloak realm {Realm}. It ran [{Previous}]; it now runs [{Current}].",
            alias, keycloak.Realm, Describe(current), string.Join(", ", wanted));

        static bool Matches(IReadOnlyList<JsonObject> current, IReadOnlyList<FlowStep> wanted) =>
            current.Count == wanted.Count
            && current.Zip(wanted).All(pair =>
                Level(pair.First) == 0
                && pair.First["authenticationFlow"]?.GetValue<bool>() != true
                && pair.First["providerId"]?.GetValue<string>() == pair.Second.Authenticator
                && pair.First["requirement"]?.GetValue<string>() == pair.Second.Requirement);

        static string Describe(IEnumerable<JsonObject> executions) =>
            string.Join(", ", executions.Select(execution =>
                $"{execution["providerId"] ?? execution["displayName"]} {execution["requirement"]}"));
    }

    /// <summary>Copies each named value that differs from <paramref name="desired"/> onto <paramref name="current"/>.</summary>
    /// <param name="multiValued">
    /// Whether a string holds several values joined with <c>##</c>, as a client attribute such
    /// as <c>post.logout.redirect.uris</c> does. Only then is it compared as a set; an ordinary
    /// realm setting that happened to contain <c>##</c> must still compare as the string it is.
    /// </param>
    /// <returns>The names that changed.</returns>
    private static List<string> Apply(
        JsonObject current, JsonObject desired, IEnumerable<string> names, bool multiValued = false)
    {
        var changed = new List<string>();

        foreach (var name in names)
        {
            var value = desired[name];

            if (Same(current[name], value, multiValued))
            {
                continue;
            }

            current[name] = value?.DeepClone();
            changed.Add(name);
        }

        return changed;
    }

    /// <summary>
    /// Equality as Keycloak means it. A list of URIs is a set, and Keycloak hands it back in
    /// whatever order it stores it, so comparing it as an array would rewrite the client on
    /// every run. A multi-valued attribute is one string joined with <c>##</c>, for the same reason.
    /// </summary>
    private static bool Same(JsonNode? current, JsonNode? desired, bool multiValued)
    {
        if (current is JsonArray currentItems && desired is JsonArray desiredItems)
        {
            return Values(currentItems).SetEquals(Values(desiredItems));
        }

        if (multiValued
            && current is JsonValue currentValue && desired is JsonValue desiredValue
            && currentValue.TryGetValue<string>(out var currentText)
            && desiredValue.TryGetValue<string>(out var desiredText))
        {
            return Split(currentText).SetEquals(Split(desiredText));
        }

        return JsonNode.DeepEquals(current, desired);

        static HashSet<string> Values(JsonArray items) =>
            items.Select(item => item?.ToJsonString() ?? "null").ToHashSet(StringComparer.Ordinal);

        static HashSet<string> Split(string text) =>
            text.Split("##", StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }
}
