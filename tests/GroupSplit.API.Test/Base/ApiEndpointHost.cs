using Amazon.S3;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using GroupSplit.API.Endpoints;
using GroupSplit.API.Errors;
using GroupSplit.API.Extensions;
using GroupSplit.API.Middleware;
using GroupSplit.API.Services;
using GroupSplit.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace GroupSplit.API.Test.Base;

/// <summary>
/// Boots the API's real HTTP pipeline — routing, model binding, the authorization
/// policies, the validation filter, the exception handlers and
/// <see cref="CurrentUserMiddleware"/> — over a <see cref="TestServer"/>, so a test can
/// send a request and read the status code and body the endpoints actually produce.
/// <para>
/// The service tests below this reach past all of that and call a service directly, which
/// is why 372 lines of endpoint code sat uncovered and why two of the defects on this
/// branch lived exactly here. Two things are swapped out and nothing else: Keycloak, for a
/// scheme that authenticates whoever the test says, and Postgres, for the in-memory
/// provider the rest of the suite uses. The pipeline in between is the deployed one, put
/// together the same way <c>Program.cs</c> puts it together.
/// </para>
/// </summary>
internal sealed class ApiEndpointHost : IAsyncDisposable
{
    /// <summary>
    /// A route the API does not have, whose handler throws. It is how the tests reach the
    /// last exception handler: nothing in the real API is meant to get there.
    /// </summary>
    public const string ThrowingRoute = "/test/throw";

    /// <summary>What the throwing route throws, so a test can check that none of it leaks.</summary>
    public const string ThrowingMessage = "SELECT secret FROM table -- must never reach a client";

    private readonly WebApplication _app;
    private readonly CapturingLoggerProvider _logs;

    /// <summary>
    /// Whether disposing this stops the app. A view from <see cref="AsNewUser"/> shares the
    /// app with the host it came from and leaves it running.
    /// </summary>
    private readonly bool _ownsApp;

    private ApiEndpointHost(WebApplication app, CapturingLoggerProvider logs, string subject, bool ownsApp = true)
    {
        _app = app;
        _logs = logs;
        _ownsApp = ownsApp;

        Subject = subject;
        Client = app.GetTestServer().CreateClient();
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SubjectHeader, subject);
    }

    /// <summary>A client whose requests arrive authenticated as the host's own user.</summary>
    public HttpClient Client { get; }

    /// <summary>The identity provider subject <see cref="Client"/> signs in as.</summary>
    public string Subject { get; }

    public IServiceProvider Services => _app.Services;

    /// <summary>Everything the API logged since the host started, in order.</summary>
    public IReadOnlyList<CapturedLog> Logs => _logs.Entries;

    /// <summary>
    /// A second client on the same server, authenticated as somebody else. The API
    /// provisions a user on first sight, so this is a real separate account sharing no
    /// group with the first — which is what an authorization test needs.
    /// </summary>
    public HttpClient ClientForAnotherUser()
    {
        var client = _app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Add(
            TestAuthenticationHandler.SubjectHeader, Guid.NewGuid().ToString());
        return client;
    }

    /// <summary>
    /// A client signed in as a subject of the test's choosing, with the email it names --
    /// for the cases where the two have to disagree with what is stored: somebody recreated
    /// in Keycloak, with a new subject and an address an existing row already holds.
    /// </summary>
    public HttpClient ClientFor(string subject, string email)
    {
        var client = _app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SubjectHeader, subject);
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.EmailHeader, email);
        return client;
    }

    /// <summary>
    /// <see cref="Client"/>'s user, with a token issued to <paramref name="authorizedParty"/>:
    /// what a request through the MCP server looks like once its token has been exchanged.
    /// </summary>
    public HttpClient ClientIssuedTo(string authorizedParty)
    {
        var client = _app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SubjectHeader, Subject);
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.AuthorizedPartyHeader, authorizedParty);
        return client;
    }

    /// <summary>
    /// The same running app, seen by somebody it has not met yet: a fresh subject with no
    /// groups, rows or rate-limit history of its own. This is what lets a test class share one
    /// host (see <see cref="SharedApiEndpointHost"/>) and still give every test an empty
    /// account. Disposing the view closes its client and leaves the app running.
    /// </summary>
    public ApiEndpointHost AsNewUser() => new(_app, _logs, Guid.NewGuid().ToString(), ownsApp: false);

    /// <summary>A client with no credentials at all.</summary>
    public HttpClient AnonymousClient() => _app.GetTestServer().CreateClient();

    /// <param name="configure">
    /// Extra registrations for this host, applied after the production list so they can
    /// replace what is in it. For the things a test genuinely has to stand in for -- a bank
    /// provider, say -- and not for narrowing what exists.
    /// </param>
    public static async Task<ApiEndpointHost> StartAsync(Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });

        builder.WebHost.UseTestServer();

        var logs = new CapturingLoggerProvider();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        builder.Services
            .AddAuthentication(TestAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                TestAuthenticationHandler.SchemeName, _ => { });

        builder.Services.AddAuthorizationBuilder();

        // Filing suggestions use HybridCache in production. Keep the endpoint host
        // self-contained while exercising the same service graph.
        builder.Services.AddDistributedMemoryCache();
        builder.Services.AddHybridCache();

        // One database per host, so tests cannot see each other's rows.
        var databaseName = $"EndpointDb_{Guid.NewGuid()}";
        // Transactions are Postgres's concern; here they are a no-op, not a failure.
        builder.Services.AddDbContext<AppDbContext>(
            options => options.UseInMemoryDatabase(databaseName)
                .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));

        // The same registrations Program.cs makes, minus the ones that need Aspire.
        // The production list, so a test host cannot drift from what actually runs.
        builder.Services.AddDomainServices();
        builder.Services.AddReceiptInboxEvents<AppDbContext>();
        builder.Services.AddApiValidation();
        builder.Services.AddApiErrorHandling();
        builder.Services.AddApiRateLimiting();

        // The real host gets this from Aspire's RustFS resource. Endpoint tests should not
        // need a live object store just to resolve a route that happens to share the domain
        // service graph, so default to a mock that attachment-focused tests can configure.
        builder.Services.AddSingleton(Mock.Of<IAmazonS3>());
        builder.Services.Configure<ReceiptStorageOptions>(options => options.BucketName = "receipts-test");
        builder.Services.Configure<GroupSplit.API.Services.Plans.PlanOptions>(options => options.NewAccountsConnected = true);

        // Keycloak's admin API, which the real host reaches over the network.
        builder.Services.AddSingleton<FakeKeycloakUserRemoval>();
        builder.Services.AddSingleton<GroupSplit.Keycloak.IKeycloakUserRemoval>(
            provider => provider.GetRequiredService<FakeKeycloakUserRemoval>());


        configure?.Invoke(builder.Services);

        var app = builder.Build();

        // Order matters and is the order Program.cs uses: error handling first, so it wraps
        // everything; the middleware that resolves the caller after authentication and
        // before authorization.
        app.UseApiErrorHandling();
        app.UseAuthentication();
        app.UseMiddleware<CurrentUserMiddleware>();
        app.UseAuthorization();
        app.UseApiRateLimiting();

        app.MapDomainApi();

        app.MapGet(ThrowingRoute, () => { throw new InvalidOperationException(ThrowingMessage); })
            .RequireAuthorization();

        // Route groups build their endpoints again each time they are read, and two readers
        // ask: the authorization policy cache when the host starts and the route matcher on the
        // first request. Each build compiles every request delegate (about 0.4 s), and most
        // endpoint tests start a host of their own, so one composite in front of the groups --
        // which keeps what it built -- halves what each of those tests pays to start.
        var routes = (IEndpointRouteBuilder)app;
        var builtOnce = new CompositeEndpointDataSource(routes.DataSources.ToList());
        routes.DataSources.Clear();
        routes.DataSources.Add(builtOnce);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                .Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        }

        await app.StartAsync(TestContext.Current.CancellationToken);

        return new ApiEndpointHost(app, logs, Guid.NewGuid().ToString());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();

        if (!_ownsApp)
        {
            return;
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>
    /// Stands in for the Keycloak bearer handler. A request carrying the subject header is
    /// authenticated as that subject and nothing else changes, so the endpoints see the
    /// same claim <see cref="UserProvisioner"/> reads in production; a request without one
    /// is anonymous, which is what makes the 401s in these tests real.
    /// </summary>
    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";
        public const string SubjectHeader = "X-Test-Subject";

        /// <summary>The email claim, when a test needs one other than the subject's own.</summary>
        public const string EmailHeader = "X-Test-Email";

        /// <summary>
        /// The <c>azp</c> claim: the client a token was issued to, which is how the API tells a
        /// token the MCP server exchanged.
        /// </summary>
        public const string AuthorizedPartyHeader = "X-Test-Azp";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(SubjectHeader, out var subject)
                || string.IsNullOrWhiteSpace(subject))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var email = Request.Headers.TryGetValue(EmailHeader, out var given)
                        && !string.IsNullOrWhiteSpace(given)
                ? given.ToString()
                : $"{subject}@example.test";

            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, subject!),
                    new Claim(ClaimTypes.Email, email)
                ],
                SchemeName);

            if (Request.Headers.TryGetValue(AuthorizedPartyHeader, out var authorizedParty))
            {
                identity.AddClaim(new Claim("azp", authorizedParty.ToString()));
            }

            if (Request.Headers.TryGetValue("X-Test-Realm-Access", out var realmAccess))
            {
                identity.AddClaim(new Claim("realm_access", realmAccess.ToString()));
            }

            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }

    public sealed record CapturedLog(LogLevel Level, string Category, string Message, Exception? Exception);

    /// <summary>
    /// Keeps what the API logs, so a test can check that a 500 was logged at Error with the
    /// trace id the client was given -- the property the whole scheme rests on.
    /// </summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLog> _entries = new();

        public IReadOnlyList<CapturedLog> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLog> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new CapturedLog(logLevel, category, formatter(state, exception), exception));
        }
    }
}
