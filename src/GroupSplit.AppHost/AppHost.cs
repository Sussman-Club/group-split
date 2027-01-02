using GroupSplit.AppHost.Extensions;
using Microsoft.Extensions.Configuration;
using Scalar.Aspire;
using OpenAIExtensions = GroupSplit.AppHost.Extensions.OpenAIExtensions;

#pragma warning disable ASPIRECOMPUTE003, ASPIREPROBES001, ASPIRETERMINAL001, ASPIREPOSTGRES001, ASPIREBROWSERLOGS001, ASPIREPIPELINES001, ASPIREPIPELINES003, ASPIREINTERACTION001, ASPIREDOTNETPROJECT001

// Named once: the API reaches the bucket through the reference below, and the deployed
// storage container is told to create it by the same name.
const string receiptsBucket = "receipts";

var builder = DistributedApplication.CreateBuilder(args);

var dbServer = builder
    .AddPostgres("db-server")
    .WithDataVolume()
    .WithOtlpExporter();

var db = dbServer.AddDatabase("db", "groupsplit");

// The server and the bucket are held separately because only the server can be prepared for
// deployment, where the bucket has to be created by the container rather than by the
// orchestrator. See AsDeployedRustFs.
var storageServer = builder.AddRustFs("storage")
    .WithDataVolume();

var storage = storageServer.AddBucket(receiptsBucket);

var azureOpenAiParameters = builder.AddAzureOpenAIReceiptTranscriptionParameters();

// A Microsoft Foundry account, reached by its key. Receipt reading uses its OpenAI-compatible
// route; the name and parameters say Azure OpenAI because that is what they were first used for,
// and the deployment's secrets are named after them.
var azureOpenAi = OpenAIExtensions.AddOpenAI(builder, "azure-openai")
    .WithApiKey(azureOpenAiParameters.ApiKey)
    .WithEndpoint(azureOpenAiParameters.Endpoint);

var azureOpenAiReceiptModel = azureOpenAi.WithModel(
    "receipt-transcription", azureOpenAiParameters.Model);

// Microsoft-Decision-1, which suggests a group and category for an imported bank row. Not an
// OpenAI model: a Microsoft one on the same Foundry account, read with the same key. Empty
// leaves the suggestions off.
var azureOpenAiFilingModel = azureOpenAi.WithFoundryModel(
    "filing-suggestions", azureOpenAiParameters.DecisionDeployment);

// Plaid is SaaS-managed too. The API client selects Sandbox or Production from Plaid__Environment;
// this external resource is the local dashboard dependency and uses Plaid's Sandbox endpoint.
var plaid = builder.AddExternalService("plaid", new Uri("https://sandbox.plaid.com"));

var keycloakDb = dbServer.AddDatabase("keycloak-db", "keycloak");

// Backs the web app's sign-in ticket and token stores. Held in the web container's own
// memory, both went with it on every deploy: the cookie still decrypted, the session it
// named was gone, and everybody was challenged again.
var cache = builder.AddRedis("cache")
    .WithDataVolume()
    .WithPersistence(TimeSpan.FromSeconds(30))
    .WithOtlpExporter();

// What the API deletes a deleted account's Keycloak login with. Keycloak imports it into a fresh
// realm, the worker below holds an existing realm to it, and the API signs in with it.
var accountDeletionSecret = builder.AddAccountDeletionSecret();

// The secret of groupsplit-mcp-exchange, the client the MCP server trades an assistant's token
// through for one the API accepts. Like the one above: generated locally, a deploy secret
// otherwise, and held by the worker on a realm that already exists.
var mcpExchangeClientSecret = (builder.ExecutionContext.IsRunMode
        ? builder.AddParameter("mcp-exchange-client-secret",
            new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: true)
        : builder.AddParameter("mcp-exchange-client-secret", secret: true))
    .WithDescription("Secret of the groupsplit-mcp-exchange client in the group-split realm. Any long random string.");

var keycloak = builder.AddKeycloak("keycloak")
    // Pinned so an Aspire upgrade does not move Keycloak on its own: a minor release can change
    // what its Admin API accepts, as 26.8.2 did with the kc-admin-api scope (realms.json).
    .WithImageTag("26.8")
    .WithGoogleSignIn()
    .WithSelfRegistration()
    .WithAccountDeletionSecret(accountDeletionSecret)
    .WithEnvironment("MCP_EXCHANGE_CLIENT_SECRET", mcpExchangeClientSecret)
    .WithPostgres(keycloakDb)
    .WaitFor(keycloakDb)
    .WithOtlpExporter()
    // The realm records sign-in and admin events (realms.json), and its jboss-logging listener
    // writes each one to the container log as well. It logs a successful one at debug unless
    // told otherwise, which would leave only the failures there.
    .WithEnvironment("KC_SPI_EVENTS_LISTENER__JBOSS_LOGGING__SUCCESS_LEVEL", "info");

// Reconciles the allowlisted realm settings after Keycloak is ready. The same worker runs as
// a one-shot Compose service in deployment, and does not seed demo accounts or touch the app DB.
// Its admin credentials differ by mode, so each branch below gives it its own.
var realmSettings = builder.AddDotnetProject("realm-settings", "../GroupSplit.RealmWorker")
    .WithEnvironment("Realm__Operation", "reconcile")
    .WithAccountDeletionSecret(accountDeletionSecret)
    .WithEnvironment("MCP_EXCHANGE_CLIENT_SECRET", mcpExchangeClientSecret)
    .WithReference(keycloak)
    // The switches realms.json's managed settings follow, e.g. SMTP_ENABLED for the password
    // reset link, with the values Keycloak's own import was given.
    .WithRealmVariablesOf(keycloak)
    .WaitFor(keycloak);

var migrations = db
    .AddEFMigrations("migrations",
        "../GroupSplit.Data.PostgreSQL.Migrations/GroupSplit.Data.PostgreSQL.Migrations.csproj",
        dbContextTypeName: "AppDbContext",
        connectionName: "DefaultConnection",
        configureProjectResource: project => project.ExcludeFromManifest())
    .RunDatabaseUpdateOnStart()
    .PublishAsMigrationBundle(publishContainer: true)
    .PublishAsDockerComposeService((_, service) => service.Restart = "no");

var api = builder.AddDotnetProject("api", "../GroupSplit.API")
    .WaitFor(db)
    .WithReference(db)
    .WithReference(keycloak)
    .WithReference(storage)
    .WithReference(plaid)
    .WithReference(azureOpenAiReceiptModel)
    .WithReference(azureOpenAiFilingModel)
    .WithReference(cache)
    .WaitFor(storage)
    .WaitFor(keycloak)
    .WaitFor(cache)
    .WaitForCompletion(migrations)
    .WithHealthEndpoints()
    // In both modes: locally the credentials come from user secrets and default to nothing,
    // which leaves the API running with bank sync reported as off.
    .WithPlaid()
    .WithAzureOpenAIReceiptTranscription(azureOpenAiParameters)
    .WithReceiptForwarding()
    // Deleting an account deletes its Keycloak login, through a client that can manage users
    // in the app's realm and do nothing else.
    .WithAccountDeletionClient(accountDeletionSecret)
    // Do not serve traffic until the realm settings have been reconciled successfully -- which
    // includes the client above existing, with the secret just given to the API.
    .WaitForCompletion(realmSettings);

// Its issuer, resource and exchange client id are set per mode; see WithMcpIdentity.
var mcp = builder.AddDotnetProject("mcp", "../GroupSplit.Mcp")
    .WithHttpEndpoint(name: "http")
    .WithReference(api)
    .WithReference(keycloak)
    .WithEnvironment("Mcp__ExchangeClientSecret", mcpExchangeClientSecret)
    .WaitFor(api)
    .WaitForCompletion(realmSettings)
    .WaitFor(keycloak)
    .WithHealthEndpoints();


var web = builder.AddDotnetProject("web", "../GroupSplit.App/GroupSplit.App.Web")
    .WithReference(keycloak)
    .WithReference(mcp)
    .WaitFor(api)
    .WithReference(api)
    .WithReference(cache)
    .WaitFor(cache)
    .WithHealthEndpoints()
    .WithBrowserLogs();

web.WithFirebaseWebPush(api);

// Where the links in MCP results point: the web app this MCP server belongs to.
if (builder.ExecutionContext.IsRunMode)
{
    mcp.WithEnvironment("Mcp__AppUrl", web.GetEndpoint("https"));
}

// The MCP server's issuer and resource, and the exchange client both it and the API name. Set
// per mode below: derived locally, operator-supplied public URLs when deployed, where they must
// match the token audience and differ from Aspire's internal endpoints.
void WithMcpIdentity(ReferenceExpression issuer, ReferenceExpression resource, ReferenceExpression exchangeClientId)
{
    mcp.WithEnvironment("Mcp__Issuer", issuer)
        .WithEnvironment("Mcp__Resource", resource)
        .WithEnvironment("Mcp__ExchangeClientId", exchangeClientId);

    // The API names the client a token was exchanged by to tell what was recorded through
    // MCP: an exchanged token's azp is this client, and nobody else's is.
    api.WithEnvironment("Mcp__ExchangeClientId", exchangeClientId);

    // The audience the worker gives the mcp:read and mcp:write scopes.
    realmSettings.WithEnvironment("MCP_RESOURCE", resource);
}

// Each browser store (and an unpacked development build) may use a different ID.
var receiptImporterIds = builder.AddOptionalParameter("receipt-importer-extension-ids", "aaclkbbjgicajpnjoigfjnlmpiocngmp,ajofnofdakhcjkgjijkdenieilgndpeb");
web.WithEnvironment("ReceiptImporter__ExtensionIds", receiptImporterIds);

if (builder.ExecutionContext.IsRunMode)
{
    // Local Firebase credentials stay outside the repository and reach only the API.
    if (builder.Configuration.GetValue<bool>("Push:Enabled"))
    {
        api.WithEnvironment("Push__Enabled", "true")
            .WithEnvironment("Push__ProjectId", builder.Configuration["Push:ProjectId"])
            .WithEnvironment("GOOGLE_APPLICATION_CREDENTIALS", builder.Configuration["GOOGLE_APPLICATION_CREDENTIALS"]);
    }

    // ADB reverse carries these loopback ports to Android without trusting a host
    // development certificate. Opt in only for local Debug acceptance testing.
    if (builder.Configuration.GetValue<bool>("NativeDeviceTesting"))
    {
#pragma warning disable ASPIRECERTIFICATES001
        keycloak.WithoutHttpsCertificate()
            .WithEndpoint("http", endpoint => endpoint.Port = 8180);
#pragma warning restore ASPIRECERTIFICATES001
    }

    // What the AI calls were asked and answered, on their spans, so the dashboard's GenAI
    // view has something to show. Locally only: it is people's merchants and amounts, and a
    // deployment's traces have no business holding them.
    api.WithEnvironment("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT", "true");

    // DBX for browsing, REPL for a psql or redis-cli shell in the dashboard's terminal dock,
    // signed in with the resource's own credentials.
    dbServer.WithDbx().WithRepl();
    cache.WithDbx().WithRepl();

    db.WithPostgresMcp();
    keycloakDb.WithPostgresMcp();

    var mailpit = builder.AddMailPit("mailpit");

    keycloak.AsDevelopmentKeycloak(mailpit);

    // Where a local sign-in may be sent back to: the web app's own endpoint, and nowhere else.
    // Given to Keycloak for a first-boot import and to the worker for a realm that already
    // exists, because the port is the test host's to choose on every run.
    //
    // As the browser sees it, pinned to the localhost network. Keycloak is a container, and an
    // endpoint handed to a container otherwise resolves to the address containers use to reach
    // the host -- so a first-boot import, or a realm reset, stored a redirect URI no browser
    // ever sends. HTTPS when the web app has it, which is every profile but the AppHost's plain
    // "http" one.
    var webScheme = web.Resource.Annotations.OfType<EndpointAnnotation>()
        .Any(endpoint => endpoint.Name == "https")
        ? "https"
        : "http";
    var webOrigin = web.GetEndpoint(webScheme, KnownNetworkIdentifiers.LocalhostNetwork);
    keycloak.WithWebAppOrigin(webOrigin);
    realmSettings
        .WithWebAppOrigin(webOrigin)
        .WithKeycloakAdminAccess(keycloak);

    var realmReset = builder.AddDotnetProject("realm-reset", "../GroupSplit.RealmWorker")
        .WithExplicitStart()
        .WithEnvironment("Realm__Operation", "reset")
        .WithReference(keycloak)
        .WithKeycloakAdminAccess(keycloak)
        .WaitFor(keycloak);

    realmSettings.WithLocalRealmResetCommand(keycloak, realmReset);

    // The realm's issuer as the browser reaches Keycloak, the web app's /mcp route, and the
    // client realms.json names -- so running it locally needs no MCP parameters. Keycloak's
    // endpoint is named http and serves HTTPS whenever Aspire has a certificate to give it.
    WithMcpIdentity(
        ReferenceExpression.Create(
            $"{keycloak.GetEndpoint("http", KnownNetworkIdentifiers.LocalhostNetwork)}/realms/group-split"),
        ReferenceExpression.Create($"{webOrigin}/mcp"),
        ReferenceExpression.Create($"groupsplit-mcp-exchange"));

    builder
        .AddMauiProject("app", "../GroupSplit.App/GroupSplit.App/GroupSplit.App.csproj")
        .AddWindowsDevice()
        .WithReference(api)
        .WaitFor(api);

    builder
        .AddSeeder("seeder", "../GroupSplit.Seeder")
        .WaitFor(db)
        .WithReference(db)
        // For the receipt photos, which go to the bucket the API reads them from.
        .WithReference(storage)
        .WaitFor(storage)
        .WithKeycloakSeeding(keycloak)
        .WithResetAndSeedCommand()
        .WaitForCompletion(migrations);

    builder
        .AddScalarApiReference()
        .WithApiReference(api);

    // Where bank providers are told to deliver webhooks locally, which is the web origin here
    // exactly as it is in a deployment. Off unless WebhookTunnel says otherwise.
    api.WithWebhookTunnel(web);
}
else
{
    var deploymentVersion = builder.Configuration["Deployment:Version"];
    if (string.IsNullOrWhiteSpace(deploymentVersion))
    {
        throw new InvalidOperationException(
            "Deployment:Version must be set when publishing. In CI, set Deployment__Version to an immutable release identifier.");
    }

    var dashboardToken = builder
        .AddParameter("dashboard-token", secret: true)
        .WithDescription("Browser token for the Aspire dashboard, published on the host's loopback port 18888.");

    var compose = builder.AddDockerComposeEnvironment("compose")
        .WithProtectedDashboard(dashboardToken);

    // Dashboard metrics are for trends; five-minute exports avoid rewriting every
    // series every minute. Prometheus host/container scrapes keep their own cadence.
    api.WithEnvironment("OTEL_METRIC_EXPORT_INTERVAL", "300000")
        .WithEnvironment("Telemetry__EssentialMetricsOnly", "true");
    web.WithEnvironment("OTEL_METRIC_EXPORT_INTERVAL", "300000")
        .WithEnvironment("Telemetry__EssentialMetricsOnly", "true");

    // Supplied rather than left to Aspire, which would generate a new one per publish and
    // not match the password the running container was started with.
    cache.WithPassword(
        builder
            .AddParameter("cache-password", secret: true)
            .WithDescription("Password for the Redis session cache."));

    // The stack's single public origin. Has to resolve to the same address from a browser
    // and from inside the Compose network -- "localhost" cannot: a container resolves it to
    // itself, and the two services below fetch OIDC metadata from this address at runtime.
    var hostname = builder
        .AddParameter("web-hostname")
        .WithDescription(
            "Public origin of the web app, scheme included, e.g. https://groupsplit.example.com. "
            + $"Keycloak is served under it at {KeycloakDeploymentExtensions.RelativePath}, and it "
            + "must resolve from inside the Compose network as well as from a browser.");

    var authority = ReferenceExpression.Create(
        $"{hostname}{KeycloakDeploymentExtensions.RelativePath}/realms/group-split");

    WithMcpIdentity(
        ReferenceExpression.Create($"{builder.AddParameter("mcp-issuer")}"),
        ReferenceExpression.Create($"{builder.AddParameter("mcp-resource")}"),
        ReferenceExpression.Create($"{builder.AddParameter("mcp-exchange-client-id")}"));

    // Unpublished, like the API: the web app's forwarder carries it, so the browser reaches
    // it on the web origin under its relative path. Keycloak's port stays off the host.
    keycloak
        .AsDeployedKeycloak(hostname)
        .WithWebAppOrigin(hostname)
        .WithSmtp();

    // The account the realm worker signs in to the admin API as. Not Keycloak's bootstrap
    // admin: KC_BOOTSTRAP_ADMIN_* only creates a user when the master realm has none, so on a
    // Keycloak that already existed the bootstrap name and password need not belong to anybody
    // -- and production's admin is not called "admin". Signed in as a user that does not exist,
    // the worker exits non-zero and the API, which waits for it, never starts.
    var keycloakAdminUser = builder
        .AddParameter("keycloak-admin-user")
        .WithDescription("Username of an existing Keycloak master-realm admin, for the realm worker.");
    var keycloakAdminPassword = builder
        .AddParameter("keycloak-admin-password", secret: true)
        .WithDescription("Password of keycloak-admin-user.");

    realmSettings
        .WithEnvironment("Keycloak__AdminUser", keycloakAdminUser)
        .WithEnvironment("Keycloak__AdminPassword", keycloakAdminPassword)
        .WithWebAppOrigin(hostname)
        // Deployed, Keycloak answers only below its relative path, admin API included. Without
        // this the worker's first call is a 404, it exits non-zero, and the API -- which waits
        // for it to finish -- never starts.
        .WithEnvironment("Keycloak__RelativePath", KeycloakDeploymentExtensions.RelativePath)
        // The admin realm's frontend URL, so the admin console signs in through the SSH tunnel
        // rather than the public origin. See KeycloakDeploymentExtensions.AdminConsolePort.
        .WithEnvironment("Realm__AdminConsoleUrl", KeycloakDeploymentExtensions.AdminConsoleUrl)
        .WithRemoteImageTag(deploymentVersion)
        .PublishAsDockerComposeService((_, service) => service.Restart = "no");

    web
        .WithKeycloakAuthority(authority)
        // The sign-in, antiforgery and OIDC cookies are all protected with this ring, so
        // losing it on every deploy signs everybody out and breaks any sign-in in flight.
        .WithKeyRingVolume(compose, "web-keyring")
        // Exposed the way every other stack on the host is: joined to the shared `internal`
        // network so Caddy dials it as group-split-web -- and no host port, so nothing on
        // the LAN can bypass the proxy. WEB_HOSTNAME must resolve to the Caddyfile route's
        // hostname, or there is no path to the app at all.
        .WithExternalNetwork(compose, "internal", "group-split-web");

    // The API stays internal: the web app forwards to it and the WASM client uses its own origin.
    // It still validates browser-issued tokens, so it needs the same public issuer.
    api
        .WithKeycloakAuthority(authority)
        // Its admin calls go to Keycloak on the Compose network, which answers only below its
        // relative path -- the same reason the realm worker is told it.
        .WithEnvironment("Keycloak__RelativePath", KeycloakDeploymentExtensions.RelativePath)
        // Where bank providers are told to deliver webhooks: the same public origin, whose
        // /webhooks path the web app forwards here.
        .WithBankingOrigin(hostname)
        .WithFirebasePush()
        .WithManagementHealthcheck();

    mcp.WithEnvironment("Mcp__AppUrl", hostname)
        .WithManagementHealthcheck()
        .WithRemoteImageTag(deploymentVersion);

    dbServer.AsDeployedPostgres();

    storageServer
        .AsDeployedRustFs(receiptsBucket)
        .WithRustFsConsole();

    // A remote host can only pull images it can reach, so publish tags into the shared
    // registry rather than leaving them tagged on whatever machine ran the deploy.
    var registry = builder.AddContainerRegistry("registry", "ghcr.io", "sussman-club/group-split");

    // A production release supplies a semantic tag. The CI workflow resolves it to the
    // pushed registry digest before sending the Compose environment to the remote host.
    api.WithRemoteImageTag(deploymentVersion);
    web.WithRemoteImageTag(deploymentVersion);
    migrations.WithRemoteImageTag(deploymentVersion);

    compose
        .WithContainerRegistry(registry)
        .WithComposeDefaults()
        .WithComposeReleasePipeline();
}

builder.Build().Run();
