using GroupSplit.API.Test.Base;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Authorization;

/// <summary>
/// The API has no fallback policy: each route group asks for sign-in itself, so a group
/// that forgot to would be open to anybody. These walk every route the API maps rather
/// than a list kept by hand, so a new one is checked the day it is added (#456).
/// </summary>
public class EndpointAuthorizationTest(SharedApiEndpointHost shared) : IClassFixture<SharedApiEndpointHost>, IAsyncDisposable
{
    private readonly ApiEndpointHost _host = shared.AsNewUser();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private IEnumerable<RouteEndpoint> Endpoints =>
        _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

    private static string Name(RouteEndpoint endpoint) =>
        $"{string.Join(",", endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"])} /{endpoint.RoutePattern.RawText?.TrimStart('/')}";

    private static IReadOnlyList<AuthorizationPolicy> Policies(Endpoint endpoint) =>
        endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>();

    private static bool Open(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
        || (endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Count == 0 && Policies(endpoint).Count == 0);

    [Fact]
    public void Only_the_routes_meant_for_anybody_can_be_reached_signed_out()
    {
        // Up to the first parameter: what a route is, without the constraints spelled into it.
        var open = Endpoints.Where(Open).Select(Name).Select(name => name.Split('{')[0])
            .Order(StringComparer.Ordinal).ToList();

        // A Plaid or Resend webhook carries its own signature, which is checked before
        // anything is read; a merchant logo is public and only staff can upload one.
        Assert.Equal(["GET /merchant-images/", "POST /webhooks/", "POST /webhooks/email"], open);
    }

    [Fact]
    public void Every_staff_route_requires_staff()
    {
        var staff = Endpoints
            .Where(endpoint => endpoint.RoutePattern.RawText?.TrimStart('/').StartsWith("staff/", StringComparison.Ordinal) == true)
            // Anybody signed in may ask whether they are staff; the answer is about themselves.
            .Where(endpoint => endpoint.RoutePattern.RawText?.TrimStart('/') != "staff/access")
            .ToList();

        Assert.NotEmpty(staff);
        Assert.All(staff, endpoint => Assert.True(
            Policies(endpoint).Any(policy => policy.Requirements.OfType<AssertionRequirement>().Any()),
            $"{Name(endpoint)} does not require the staff role."));
    }
}
