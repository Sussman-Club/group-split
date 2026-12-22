namespace GroupSplit.API.Test.Base;

/// <summary>
/// One <see cref="ApiEndpointHost"/> for a whole test class, as an <c>IClassFixture</c>.
/// Starting a host costs about half a second, which is most of what an endpoint test takes, so
/// a class whose tests only need an account of their own takes one view per test with
/// <see cref="AsNewUser"/> instead of starting a host each.
/// </summary>
/// <remarks>
/// The views share the database, the captured logs and every singleton. A test that counts
/// rows across the whole database, reads <see cref="ApiEndpointHost.Logs"/> without picking
/// out its own entries, or replaces a service with <c>configure</c> keeps a host of its own.
/// </remarks>
public sealed class SharedApiEndpointHost : IAsyncLifetime
{
    private ApiEndpointHost _host = null!;

    /// <inheritdoc cref="ApiEndpointHost.AsNewUser"/>
    internal ApiEndpointHost AsNewUser() => _host.AsNewUser();

    public async ValueTask InitializeAsync() => _host = await ApiEndpointHost.StartAsync();

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
