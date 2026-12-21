using Aspire.Hosting.ApplicationModel;

namespace GroupSplit.AppHost.Extensions;

/// <summary>
/// Receiving forwarded receipt emails through Resend. The API leaves it off until all three
/// are set; see docs/receipt-forwarding.md.
/// </summary>
public static class ReceiptForwardingExtensions
{
    private const string DomainParameterName = "receipt-forwarding-domain";
    private const string WebhookSecretParameterName = "receipt-forwarding-webhook-secret";
    private const string ApiKeyParameterName = "receipt-forwarding-api-key";

    extension<T>(IResourceBuilder<T> resource) where T : IResourceWithEnvironment
    {
        public IResourceBuilder<T> WithReceiptForwarding()
        {
            var builder = resource.ApplicationBuilder;
            var domain = builder.AddOptionalParameter(DomainParameterName, string.Empty)
                .WithDescription("Domain whose MX points at Resend, for receipt forwarding addresses. Empty leaves forwarding off.");
            var webhookSecret = builder.AddOptionalParameter(WebhookSecretParameterName, string.Empty, secret: true)
                .WithDescription("Signing secret (whsec_...) of the Resend webhook for email.received.");
            var apiKey = builder.AddOptionalParameter(ApiKeyParameterName, string.Empty, secret: true)
                .WithDescription("Resend API key that can read received emails and their attachments.");

            return resource
                .WithEnvironment("ReceiptForwarding__Domain", domain)
                .WithEnvironment("ReceiptForwarding__WebhookSecret", webhookSecret)
                .WithEnvironment("ReceiptForwarding__ApiKey", apiKey);
        }
    }
}
