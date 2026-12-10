using System.Net.Http.Headers;
using Duende.AccessTokenManagement.OpenIdConnect;
using GroupSplit.App.Shared.Services;
using GroupSplit.Shared.Errors;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Transforms;

#pragma warning disable ASP0018

namespace GroupSplit.App.Web;

public static class WebAppExtensions
{
    /// <summary>
    /// Path Keycloak is forwarded from. Matches the AppHost's
    /// <c>KeycloakDeploymentExtensions.RelativePath</c>, which is what Keycloak is told
    /// to serve at. Distinct from the <c>/auth</c> group <c>MapIdentity</c> owns.
    /// </summary>
    private const string KeycloakPrefix = "/idp";

    /// <summary>
    /// The one realm the browser has any business with. Everything else Keycloak serves --
    /// the admin console, the <c>master</c> realm, the admin REST API, the welcome page -- is
    /// for the operators and the workers, which reach Keycloak inside the network.
    /// </summary>
    internal const string KeycloakRealm = "group-split";

    /// <summary>
    /// Path bank providers send webhooks to. Matches the API's own <c>WebhooksApi</c> route,
    /// and is deliberately left on the forwarded path so the API still sees which provider
    /// is calling.
    /// </summary>
    public const string WebhookPrefix = "/webhooks";

    /// <summary>
    /// Where token-bearing clients reach the API. A separate top-level segment rather than
    /// a path under <c>/api</c>, which the forwarder there would swallow and proxy on as if
    /// it were an API route.
    /// </summary>
    private const string NativeApiPrefix = "/native/api";

    /// <summary>
    /// How long a proxied API call may go without a byte before the forwarder gives up.
    /// YARP's default is 100 seconds, which a receipt reading -- two minutes at most, and one
    /// retry of a fast failure -- can outlast while the API is still working on it.
    /// </summary>
    internal static readonly ForwarderRequestConfig ApiForwarding = new() { ActivityTimeout = TimeSpan.FromMinutes(3) };

    extension(IEndpointRouteBuilder app)
    {
        /// <summary>
        /// The browser's door to the API: authenticated by this app's cookie, and the
        /// session's access token put on the request on the way through.
        /// <para>
        /// A write is refused unless it shows it came from this app's own pages -- see
        /// <see cref="RefuseCrossSiteWrites{TBuilder}"/>. SameSite=Lax alone does not cover
        /// it: a bodyless POST or a multipart upload is a "simple" request with no
        /// preflight, and a sibling subdomain on the same site gets the cookie attached.
        /// </para>
        /// </summary>
        public RouteGroupBuilder MapApiForwarder()
        {
            var group = app.MapGroup("/api");

            group.RequireAuthorization();
            group.RefuseCrossSiteWrites();

            group.MapForwarder("{*path}", "https+http://api", ApiForwarding, b =>
            {
                b.AddRequestTransform(async requestTransformContext =>
                {
                    if (requestTransformContext.Path.StartsWithSegments("/api", out var other))
                    {
                        requestTransformContext.Path = other;
                    }

                    // Refreshed first if it is due, by the token manager rather than here.
                    var result = await requestTransformContext.HttpContext.GetUserAccessTokenAsync();

                    if (!result.WasSuccessful(out var token, out var failure))
                    {
                        // Signing out is safe here, unlike from a component: this is an
                        // ordinary proxied request and nothing has been written to the
                        // response yet, so it can still set its cookie. And it is the right
                        // thing to do, because nothing else will -- the tokens no longer
                        // live in the ticket, so the cookie handler has stopped having an
                        // opinion about them, and a session whose tokens are gone would
                        // otherwise look signed in until the cookie idled out.
                        var logger = requestTransformContext.HttpContext.RequestServices
                            .GetRequiredService<ILoggerFactory>()
                            .CreateLogger(typeof(WebAppExtensions));

                        logger.LogInformation(
                            "No access token for a proxied API call; signing out. {Error} ({Description})",
                            failure.Error, failure.ErrorDescription);

                        await requestTransformContext.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

                        return;
                    }

                    requestTransformContext.ProxyRequest.Headers.Authorization =
                        new AuthenticationHeaderValue("Bearer", token.AccessToken.ToString());
                });
            });

            return group;
        }

        /// <summary>
        /// The door for clients that hold a token rather than a session: the CLI, and the
        /// MAUI app once it can be pointed at a deployment.
        /// <para>
        /// <c>MapApiForwarder</c> above cannot serve them. It authenticates with this app's
        /// cookie and then <em>replaces</em> the Authorization header with the token from
        /// that session, so a caller arriving with its own bearer token is challenged and,
        /// if it somehow got past, would have its token thrown away. That is right for the
        /// browser, which must never hold a token, and wrong for everything else.
        /// </para>
        /// <para>
        /// Anonymous, and deliberately so: domain data endpoints in the API enforce authorization; the anonymous merchant-image
        /// route returns only shared brand images. Health checks answer only on a management
        /// port that is never published. So there is nothing behind this to reach without a
        /// token, and authenticating here as well would mean validating the same token twice
        /// and maintaining a second scheme in this app to do it. The header is passed
        /// through untouched and the API decides, which is what it already does for every
        /// request the browser sends through the other route.
        /// </para>
        /// <para>
        /// Antiforgery is off for the same reason it is off for Keycloak: these callers have
        /// no session and no antiforgery token, and the API is not cookie-authenticated, so
        /// there is no ambient credential for a cross-site request to abuse.
        /// </para>
        /// <para>
        /// The prefix is stripped, unlike the Keycloak route, because the API serves at the
        /// root and knows nothing of the path this app publishes it under.
        /// </para>
        /// </summary>
        public RouteGroupBuilder MapNativeApiForwarder()
        {
            var group = app.MapGroup(NativeApiPrefix);

            group.MapForwarder("{*path}", "https+http://api", ApiForwarding, builder =>
            {
                builder.AddRequestTransform(context =>
                {
                    if (context.Path.StartsWithSegments(NativeApiPrefix, out var rest))
                    {
                        context.Path = rest;
                    }

                    return ValueTask.CompletedTask;
                });
            });

            group.AllowAnonymous().DisableAntiforgery();

            return group;
        }

        /// <summary>Forwards MCP and its public OAuth metadata without substituting browser credentials.</summary>
        public void MapMcpForwarder()
        {
            app.MapForwarder("/mcp/{**path}", "https+http://mcp", new ForwarderRequestConfig(),
                    transforms => transforms.AddOriginalHost(true))
                .AllowAnonymous().DisableAntiforgery();
            app.MapForwarder("/.well-known/oauth-protected-resource/mcp", "https+http://mcp", new ForwarderRequestConfig(),
                    transforms => transforms.AddOriginalHost(true))
                .AllowAnonymous().DisableAntiforgery();
        }

        /// <summary>
        /// Carries Keycloak on this app's own origin, so a deployment publishes one port
        /// rather than one per service -- the same arrangement <c>MapApiForwarder</c> gives
        /// the API. The browser still drives the OIDC redirects itself; they just stay
        /// same-origin.
        /// <para>
        /// A straight passthrough: the prefix is deliberately left on the forwarded path,
        /// because Keycloak is configured to serve at it (<c>KC_HTTP_RELATIVE_PATH</c>) and
        /// scopes its session cookies to the paths it generates. Stripping the prefix here
        /// would mint cookies the browser never sends back, and sign-in would loop silently.
        /// </para>
        /// <para>
        /// Anonymous by necessity: these are the pages a challenge sends the browser to, so
        /// requiring authentication would be a redirect loop. Antiforgery is off because
        /// Keycloak's own login forms carry its tokens, not this app's.
        /// </para>
        /// <para>
        /// Mapped in every environment. Locally the authority points straight at Keycloak's
        /// own endpoint, which leaves this route unused rather than wrong, and that is
        /// cheaper than branching the pipeline on the environment.
        /// </para>
        /// <para>
        /// Only two subtrees go through: the app's realm, which carries the sign-in pages,
        /// the OIDC endpoints the API and this app read their metadata and keys from, and the
        /// account console; and <c>/resources</c>, the static files those pages load. It used to
        /// be the whole prefix, which put the admin console and the <c>master</c> realm's token
        /// endpoint on the public origin -- one password away from every identity in the realm.
        /// Anything else under the prefix answers 404 here and never reaches Keycloak.
        /// </para>
        /// <para>
        /// A path carrying an encoded slash or a backslash is refused as well. Kestrel resolves
        /// <c>..</c> segments before routing sees them, but it leaves <c>%2F</c> encoded, and a
        /// path that routes as the app's realm here must not be one Keycloak reads as another.
        /// </para>
        /// </summary>
        public IEndpointConventionBuilder MapKeycloakForwarder()
        {
            var keycloak = app.MapGroup(KeycloakPrefix);

            keycloak.MapForwarder($"/realms/{KeycloakRealm}/{{**path}}", "http://keycloak");
            keycloak.MapForwarder("/resources/{**path}", "http://keycloak");
            keycloak.Map("/{**path}", () => Results.NotFound());

            return keycloak
                .AllowAnonymous()
                .DisableAntiforgery()
                .RefuseAmbiguousPaths();
        }

        /// <summary>
        /// Carries a bank provider's webhooks through to the API.
        /// <para>
        /// The <c>/api</c> forwarder requires authentication, and a provider has no account
        /// here and no token, so its calls would be answered with a 401 and the app would
        /// simply never hear that anything had changed. This is the same passthrough
        /// without that requirement.
        /// </para>
        /// <para>
        /// Anonymous is not unguarded. The API verifies the provider's signature over the
        /// exact bytes forwarded here before it reads any of them, so what stands in for a
        /// token is cryptographic rather than absent -- and this hop must not disturb those
        /// bytes, which is why it is a passthrough and not a transform.
        /// </para>
        /// <para>
        /// Antiforgery is off for the same reason Keycloak's is: the caller is not a browser
        /// carrying this app's tokens.
        /// </para>
        /// </summary>
        public IEndpointConventionBuilder MapWebhookForwarder()
            => app.MapForwarder($"{WebhookPrefix}/{{*path}}", "https+http://api")
                .AllowAnonymous()
                .DisableAntiforgery();
    }

    /// <summary>
    /// Answers 403 <see cref="ErrorCodes.CrossSiteRequestRefused"/> to a write that does not
    /// show it was sent by this app's own pages, before it is forwarded anywhere.
    /// </summary>
    /// <remarks>
    /// Reads are let through: a GET changes nothing, and refusing one would break a receipt
    /// opened in a new tab, which arrives with <c>Sec-Fetch-Site: none</c>.
    /// </remarks>
    private static TBuilder RefuseCrossSiteWrites<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.Add(endpoint =>
        {
            // As in RefuseAmbiguousPaths: a forwarder's delegate is already here.
            if (endpoint.RequestDelegate is not { } next)
            {
                return;
            }

            endpoint.RequestDelegate = context => IsFromOwnPages(context.Request)
                ? next(context)
                : RefuseCrossSite(context);
        });

        return builder;
    }

    /// <summary>
    /// Whether <paramref name="request"/> is a read, or a write that shows it came from
    /// this origin's own pages: <c>Sec-Fetch-Site: same-origin</c>, which every current
    /// browser sends, or the <see cref="SameOriginRequest"/> header the app's client adds,
    /// which no other origin can add without a preflight this app never answers.
    /// </summary>
    internal static bool IsFromOwnPages(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        || HttpMethods.IsHead(request.Method)
        || HttpMethods.IsOptions(request.Method)
        || string.Equals(request.Headers["Sec-Fetch-Site"], "same-origin", StringComparison.OrdinalIgnoreCase)
        || request.Headers.ContainsKey(SameOriginRequest.HeaderName);

    /// <summary>The problem the API would have written, in the shape the app reads.</summary>
    private static Task RefuseCrossSite(HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(WebAppExtensions));

        logger.LogWarning(
            "Refused a cross-site {Method} to {Path} (Sec-Fetch-Site: {FetchSite}, Origin: {Origin}).",
            context.Request.Method, context.Request.Path,
            context.Request.Headers["Sec-Fetch-Site"].ToString(), context.Request.Headers.Origin.ToString());

        var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Type = "https://groupsplit.app/errors/" + ErrorCodes.CrossSiteRequestRefused.ToLowerInvariant().Replace('_', '-'),
            Title = "The request did not come from this app",
            Detail = "A change was sent to this app's API without proof that one of its own pages sent it, so it was not forwarded.",
            Extensions =
            {
                [GroupSplit.Shared.ProblemDetails.CodeExtension] = ErrorCodes.CrossSiteRequestRefused,
                [GroupSplit.Shared.ProblemDetails.TraceIdExtension] =
                    System.Diagnostics.Activity.Current?.Id ?? context.TraceIdentifier
            }
        };

        return Results.Problem(problem).ExecuteAsync(context);
    }

    /// <summary>
    /// Answers 404 for a path whose segments the next hop could split differently from
    /// routing: one with an encoded slash or backslash still in it, or a literal backslash.
    /// </summary>
    private static TBuilder RefuseAmbiguousPaths<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.Add(endpoint =>
        {
            // The forwarders are built from a request delegate, so theirs is already here. A
            // route handler's may not be yet when conventions run; the only one in the group is
            // the catch-all, which answers 404 whatever the path.
            if (endpoint.RequestDelegate is not { } next)
            {
                return;
            }

            endpoint.RequestDelegate = context =>
            {
                if (!IsUnambiguous(context.Request.Path))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }

                return next(context);
            };
        });

        return builder;
    }

    /// <summary>
    /// Whether <paramref name="path"/> has no encoded separator, no backslash and no semicolon
    /// left in it. The semicolon is for matrix parameters, which some servers strip before
    /// resolving <c>..</c> -- the shape of <c>/..;/</c> traversals. Keycloak never puts one in a path.
    /// </summary>
    internal static bool IsUnambiguous(PathString path)
    {
        var value = path.Value ?? string.Empty;

        return !value.Contains('\\')
               && !value.Contains(';')
               && !value.Contains("%2F", StringComparison.OrdinalIgnoreCase)
               && !value.Contains("%5C", StringComparison.OrdinalIgnoreCase);
    }
}
