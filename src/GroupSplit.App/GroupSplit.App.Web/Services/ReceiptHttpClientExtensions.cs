using GroupSplit.Shared;

#pragma warning disable EXTEXP0001

namespace GroupSplit.App.Web.Services;

public static class ReceiptHttpClientExtensions
{
    public static IHttpClientBuilder ConfigureReceiptHttpClient(this IServiceCollection services) =>
        services.AddHttpClient<IReceiptsClient, ReceiptsClient>()
            // Receipt reading can outlast the default ten-second attempt timeout. Upload
            // streams cannot be replayed safely, so use one bounded request without retries.
            // Three minutes, as the shared registration gives every other host: a reading may
            // take the API's whole two-minute budget, and this setting is applied last, so a
            // shorter one here cut readings off in the server-rendered app and left the
            // receipt unread.
            .RemoveAllResilienceHandlers()
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromMinutes(3));
}
