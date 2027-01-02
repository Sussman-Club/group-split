using System.Buffers.Binary;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using GroupSplit.API.Extensions;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.Banking;

/// <summary>
/// Moves the bank access-token key ring from the certificate in
/// <see cref="BankingOptions.PreviousKeyRingCertificate"/> to the one in
/// <see cref="BankingOptions.KeyRingCertificate"/>.
/// </summary>
/// <remarks>
/// Reading the old keys with the new certificate configured is one line,
/// <c>UnprotectKeysWithAnyCertificate</c>, and on its own it changes nothing that matters.
/// Data Protection never rewraps a key it has stored, so every stored token would still be
/// encrypted under a key the old certificate opens, and the old certificate would have to stay
/// configured for as long as those tokens live. Replacing a certificate that leaked would then
/// protect nothing.
/// <para>
/// So this makes sure a key the new certificate wraps is the one in use, then re-encrypts every
/// stored value with it. After that, nothing stored needs the old certificate, and removing it
/// from the configuration loses nothing. The old keys stay in the table, because Data
/// Protection never deletes one, but they no longer open anything.
/// </para>
/// <para>
/// It does not change the tokens themselves. A copy of the database taken before the
/// rotation, together with the old certificate, still opens the same live tokens. Ending
/// that takes the tokens dying at the provider: <c>docs/deployment.md</c> covers it.
/// </para>
/// <para>
/// Runs on every start while the previous certificate is set, and does nothing once there is
/// nothing left to move, so a second start is harmless.
/// </para>
/// </remarks>
public static class BankKeyRingRotation
{
    /// <summary>Data Protection's own default, so a key made here lives as long as any other.</summary>
    private static readonly TimeSpan KeyLifetime = TimeSpan.FromDays(90);

    extension(IHost host)
    {
        /// <summary>
        /// Rotates when a previous certificate is configured; otherwise returns at once.
        /// </summary>
        /// <remarks>
        /// Called before <c>VerifyBankKeyRing</c> and before the host runs, for the same reason
        /// that one is: no request may protect a token while the ring is changing keys.
        /// </remarks>
        public async Task RotateBankKeyRing(CancellationToken ct = default)
        {
            var section = host.Services.GetRequiredService<IConfiguration>().GetSection(BankingOptions.SectionName);

            if (string.IsNullOrWhiteSpace(section[nameof(BankingOptions.PreviousKeyRingCertificate)]))
            {
                return;
            }

            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(BankKeyRingRotation));

            // AddBankKeyRing has already refused a previous certificate without a current one.
            var current = KeyRingExtensions.Load(section[nameof(BankingOptions.KeyRingCertificate)]!);
            var keyManager = host.Services.GetRequiredService<IKeyManager>();

            await using var scope = host.Services.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<IAccessTokenProtector>();

            var wrapped = WrappedWith(current,
                await dbContext.DataProtectionKeys.AsNoTracking().Select(key => key.Xml).ToListAsync(ct));
            var now = DateTimeOffset.UtcNow;
            var keys = keyManager.GetAllKeys();

            // A key the old certificate wrapped and that is not active yet: Data Protection makes
            // the next key a couple of days before the current one expires. Left alone, it would
            // become the default on its activation date and new tokens would be written under the
            // old certificate again. Nothing can have been encrypted with it yet, so revoking it
            // costs nothing.
            foreach (var key in keys.Where(key => !key.IsRevoked && key.ActivationDate > now && !wrapped.Contains(key.KeyId)))
            {
                keyManager.RevokeKey(key.KeyId, "Wrapped with the previous key-ring certificate.");
                logger.LogInformation("Revoked bank key {KeyId}, which the previous certificate wrapped and was not "
                                      + "active yet.", key.KeyId);
            }

            // The ring writes with the key activated last. One the current certificate wraps being
            // active is not enough: a rotation that was rolled back leaves a newer one, made by
            // the previous certificate on its own.
            var newest = keys.Where(key => !key.IsRevoked && key.ActivationDate <= now).MaxBy(key => key.ActivationDate);
            if (newest is null || newest.ExpirationDate <= now || !wrapped.Contains(newest.KeyId))
            {
                var key = keyManager.CreateNewKey(now, now + KeyLifetime);
                wrapped.Add(key.KeyId);
                logger.LogInformation("Created bank key {KeyId}, wrapped with the current certificate.", key.KeyId);
            }

            // The default key is still the ring's choice, not this class's, so ask it: protect
            // something and read which key wrote it. Only now, because the ring keeps answering
            // with what it had cached for a while after a key is added.
            if (KeyIdOf(protector.Protect("key-ring-rotation-probe")) is not { } used || !wrapped.Contains(used))
            {
                throw new InvalidOperationException(
                    "The bank key ring still protects new values with a key the previous certificate wraps, so "
                    + "re-encrypting the stored tokens would not move them. Nothing was rewritten.");
            }

            var rewritten = 0;
            var unreadable = 0;

            foreach (var connection in await dbContext.Set<BankConnection>().ToListAsync(ct))
            {
                connection.AccessTokenCiphertext = Rewrap(connection.AccessTokenCiphertext)!;
            }

            foreach (var pending in await dbContext.Set<PendingBankLink>().ToListAsync(ct))
            {
                pending.PublicTokenCiphertext = Rewrap(pending.PublicTokenCiphertext);
                pending.ItemCiphertext = Rewrap(pending.ItemCiphertext);
            }

            await dbContext.SaveChangesAsync(ct);

            if (unreadable > 0)
            {
                // Left as they were, and not a reason to stop: these could not be read before
                // this ran either, and BankKeyRingVerifier decides whether that stops the host.
                logger.LogWarning("{Count} stored bank values could not be read with either certificate and were "
                                  + "left as they were.", unreadable);
            }

            logger.LogInformation(
                "Re-encrypted {Count} stored bank values with a key the current certificate wraps. Nothing stored "
                + "needs {Section}:{Previous} any more; remove it and deploy again.",
                rewritten, BankingOptions.SectionName, nameof(BankingOptions.PreviousKeyRingCertificate));

            string? Rewrap(string? ciphertext)
            {
                if (string.IsNullOrWhiteSpace(ciphertext) || KeyIdOf(ciphertext) is { } keyId && wrapped.Contains(keyId))
                {
                    return ciphertext;
                }

                try
                {
                    var plaintext = protector.Unprotect(ciphertext);
                    rewritten++;
                    return protector.Protect(plaintext);
                }
                catch (AccessTokenUnreadableException)
                {
                    unreadable++;
                    return ciphertext;
                }
            }
        }
    }

    /// <summary>
    /// The ids of the stored keys that <paramref name="certificate"/> wrapped.
    /// </summary>
    /// <remarks>
    /// Data Protection says nothing about which certificate wrapped a key, but the stored XML
    /// does: certificate encryption puts the certificate itself in the key's
    /// <c>X509Certificate</c> element.
    /// </remarks>
    internal static HashSet<Guid> WrappedWith(X509Certificate2 certificate, IEnumerable<string?> keyXml)
    {
        var ids = new HashSet<Guid>();

        foreach (var xml in keyXml)
        {
            if (string.IsNullOrWhiteSpace(xml))
            {
                continue;
            }

            var key = XElement.Parse(xml);
            var wrappedByIt = key.Descendants()
                .Where(element => element.Name.LocalName == "X509Certificate")
                .Any(element => Thumbprint(element.Value) == certificate.Thumbprint);

            if (wrappedByIt && Guid.TryParse(key.Attribute("id")?.Value, out var id))
            {
                ids.Add(id);
            }
        }

        return ids;

        static string? Thumbprint(string base64)
        {
            try
            {
                return X509CertificateLoader.LoadCertificate(Convert.FromBase64String(base64.Trim())).Thumbprint;
            }
            catch (Exception e) when (e is FormatException or System.Security.Cryptography.CryptographicException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The id of the key a Data Protection payload was written with, or null when the value is
    /// not one.
    /// </summary>
    /// <remarks>
    /// A payload starts with a four-byte magic header and then the key id, which is how the
    /// ring knows which key opens it.
    /// </remarks>
    internal static Guid? KeyIdOf(string ciphertext)
    {
        byte[] payload;

        try
        {
            payload = WebEncoders.Base64UrlDecode(ciphertext);
        }
        catch (FormatException)
        {
            return null;
        }

        return payload.Length >= 20 && BinaryPrimitives.ReadUInt32BigEndian(payload) == 0x09F0C9F0
            ? new Guid(payload.AsSpan(4, 16))
            : null;
    }
}
