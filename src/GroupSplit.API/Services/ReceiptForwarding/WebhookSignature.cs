using System.Security.Cryptography;
using System.Text;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>
/// Resend signs its webhooks the Svix way: HMAC-SHA256, keyed with the base64 part of the
/// <c>whsec_</c> secret, over <c>{svix-id}.{svix-timestamp}.{body}</c>.
/// </summary>
/// <remarks>
/// <c>svix-signature</c> may carry several space-separated <c>v1,{base64}</c> entries while
/// a secret is being rolled; any one of them matching is enough. The timestamp has to be
/// within five minutes of now, so a captured delivery cannot be replayed later.
/// </remarks>
public static class WebhookSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static bool Verify(string secret, string? id, string? timestamp, string? signatures, string body, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(signatures)
            || !long.TryParse(timestamp, out var seconds)
            || Math.Abs((now - DateTimeOffset.FromUnixTimeSeconds(seconds)).TotalSeconds) > Tolerance.TotalSeconds
            || Key(secret) is not { } key)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));
        foreach (var entry in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.StartsWith("v1,", StringComparison.Ordinal) && Decode(entry[3..]) is { } given
                && CryptographicOperations.FixedTimeEquals(given, expected))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>What Resend would send for <paramref name="body"/>; for tests and local runs.</summary>
    public static string Sign(string secret, string id, string timestamp, string body) =>
        "v1," + Convert.ToBase64String(HMACSHA256.HashData(Key(secret)!, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));

    private static byte[]? Key(string secret) =>
        Decode(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret["whsec_".Length..] : secret);

    private static byte[]? Decode(string base64)
    {
        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
