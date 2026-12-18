using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;

/// <summary>Exchanges the current request's user token for an API token on outgoing API requests.</summary>
/// <remarks>
/// The API token is reused for up to a minute, keyed by a hash of the user token it was
/// exchanged for, so one conversation's tool calls share an exchange instead of paying a
/// Keycloak round trip each. A minute rather than the token's whole life: the exchange is
/// where Keycloak refuses a disabled user or a revoked session, and a token reused for
/// nearly five minutes kept such a user working for that long.
/// </remarks>
public sealed class ApiTokenExchangeHandler(IHttpClientFactory clients, IHttpContextAccessor accessor, IConfiguration config, IMemoryCache cache) : DelegatingHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>How long before its expiry an API token stops being reused.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(30);

    /// <summary>The longest an API token is reused, however long it has left.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    /// <summary>How long an API token that expires in <paramref name="expiresIn"/> seconds is reused.</summary>
    public static TimeSpan ReuseFor(int? expiresIn)
    {
        var left = TimeSpan.FromSeconds(expiresIn ?? 0) - Slack;
        return left < Longest ? left : Longest;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var context = accessor.HttpContext ?? throw new InvalidOperationException("No HTTP request.");
        if (context.User.Identity?.IsAuthenticated != true ||
            !AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var authorization) ||
            !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(authorization.Parameter))
        {
            throw new UnauthorizedAccessException("An authenticated bearer token is required.");
        }

        var key = "api-token:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(authorization.Parameter)));
        if (!cache.TryGetValue(key, out string? apiToken) || apiToken is null)
        {
            var token = await Exchange(authorization.Parameter, ct);
            apiToken = token.AccessToken;
            var lifetime = ReuseFor(token.ExpiresIn);
            if (lifetime > TimeSpan.Zero)
            {
                cache.Set(key, apiToken, lifetime);
            }
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
        return await base.SendAsync(request, ct);
    }

    private async Task<ExchangeResponse> Exchange(string subjectToken, CancellationToken ct)
    {
        // Keycloak authenticates this confidential client and verifies that the incoming
        // token was issued to it as an audience. Never send that token to the API.
        using var exchange = new HttpRequestMessage(HttpMethod.Post,
            config["Mcp:Issuer"]!.TrimEnd('/') + "/protocol/openid-connect/token");
        exchange.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["subject_token"] = subjectToken,
            ["audience"] = "api",
            ["client_id"] = config["Mcp:ExchangeClientId"]!,
            ["client_secret"] = config["Mcp:ExchangeClientSecret"]!
        });
        using var tokenResponse = await clients.CreateClient("exchange").SendAsync(exchange, ct);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Keycloak token exchange failed ({(int)tokenResponse.StatusCode}).");
        }
        var token = await tokenResponse.Content.ReadFromJsonAsync<ExchangeResponse>(Json, ct);
        if (string.IsNullOrWhiteSpace(token?.AccessToken) || !string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Keycloak returned an invalid exchange response.");
        }
        return token;
    }

    private sealed record ExchangeResponse([property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("token_type")] string TokenType,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn);
}
