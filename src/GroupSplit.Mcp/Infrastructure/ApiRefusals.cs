using GroupSplit.Shared;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

/// <summary>
/// Hands the API's refusal to the assistant. The SDK reports any other exception as a bare
/// "An error occurred invoking", which leaves the assistant no code to act on. A 4xx body is
/// the API's problem document, written for clients; a 5xx still gets the SDK's generic text.
/// </summary>
public static class ApiRefusals
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, ct) =>
        {
            try
            {
                return await next(context, ct);
            }
            catch (ApiException e) when (e.StatusCode is >= 400 and < 500)
            {
                return new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"The GroupSplit API refused the call (HTTP {e.StatusCode}): {e.Response}" }]
                };
            }
        };

    /// <summary>For the tools that call the API without the generated client.</summary>
    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new ApiException("The HTTP status code of the response was not expected.", (int)response.StatusCode, body,
                new Dictionary<string, IEnumerable<string>>(), null!);
        }
    }
}
