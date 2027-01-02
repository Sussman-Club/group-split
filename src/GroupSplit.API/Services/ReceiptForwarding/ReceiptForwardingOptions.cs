namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>
/// Receiving forwarded receipt emails through Resend. Off until all three are set, so a
/// deployment without the inbound domain shows no address and refuses the webhook.
/// </summary>
public sealed class ReceiptForwardingOptions
{
    public const string SectionName = "ReceiptForwarding";

    /// <summary>The domain whose MX points at Resend, e.g. <c>receipts.example.com</c>.</summary>
    public string? Domain { get; set; }

    /// <summary>The receiving webhook's signing secret, <c>whsec_</c> and base64.</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>A Resend API key allowed to read received emails and their attachments.</summary>
    public string? ApiKey { get; set; }

    public bool Enabled =>
        !string.IsNullOrWhiteSpace(Domain) && !string.IsNullOrWhiteSpace(WebhookSecret) && !string.IsNullOrWhiteSpace(ApiKey);
}
