using System.Security.Cryptography;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GroupSplit.API.Services.ReceiptForwarding;

/// <summary>Each user's forwarding address, and the user an incoming address belongs to.</summary>
public sealed class ReceiptForwardingService(AppDbContext db, ICurrentUser user, TimeProvider clock,
    IOptions<ReceiptForwardingOptions> options)
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    private ReceiptForwardingOptions Options => options.Value;

    /// <summary>The caller's address, made on first ask.</summary>
    public async Task<ReceiptForwardingResponse> Get(CancellationToken ct)
    {
        if (!Options.Enabled)
        {
            return new(null);
        }

        var address = await Find(ct);
        if (address is null)
        {
            address = new ReceiptForwardingAddress { UserId = user.User.Id, Token = NewToken(), CreatedAt = clock.GetUtcNow() };
            db.Add(address);
            await db.SaveChangesAsync(ct);
        }

        return new(AddressFor(address.Token));
    }

    /// <summary>
    /// A new address for the caller. Mail sent to the old one is ignored from now on, so a
    /// leaked address stops working.
    /// </summary>
    public async Task<ReceiptForwardingResponse> Rotate(CancellationToken ct)
    {
        if (!Options.Enabled)
        {
            return new(null);
        }

        var address = await Find(ct);
        if (address is null)
        {
            return await Get(ct);
        }

        address.Token = NewToken();
        address.CreatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new(AddressFor(address.Token));
    }

    /// <summary>
    /// The account the first of <paramref name="recipients"/> on the forwarding domain
    /// belongs to, or null when none is a current address.
    /// </summary>
    public async Task<User?> Owner(IEnumerable<string> recipients, CancellationToken ct)
    {
        var tokens = recipients.Select(TokenIn).OfType<string>().Distinct().ToArray();
        if (tokens.Length == 0)
        {
            return null;
        }

        var owner = await db.Set<ReceiptForwardingAddress>().AsNoTracking()
            .Where(address => tokens.Contains(address.Token))
            .Join(db.Set<User>(), address => address.UserId, account => account.Id, (_, account) => account)
            .FirstOrDefaultAsync(ct);
        return owner is { Kind: UserKind.Account } ? owner : null;
    }

    private Task<ReceiptForwardingAddress?> Find(CancellationToken ct) =>
        db.Set<ReceiptForwardingAddress>().FirstOrDefaultAsync(address => address.UserId == user.User.Id, ct);

    private string AddressFor(string token) => $"{token}@{Options.Domain!.Trim().ToLowerInvariant()}";

    /// <summary>
    /// The local part of <paramref name="recipient"/> when it is on the forwarding domain and
    /// shaped like a token. Takes a bare address or <c>Name &lt;address&gt;</c>.
    /// </summary>
    private string? TokenIn(string recipient)
    {
        var address = recipient.Trim();
        if (address.LastIndexOf('<') is var open and >= 0 && address.EndsWith('>'))
        {
            address = address[(open + 1)..^1];
        }

        var at = address.LastIndexOf('@');
        if (at <= 0 || !string.Equals(address[(at + 1)..], Options.Domain?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = address[..at].ToLowerInvariant();
        return token.Length == ReceiptForwardingAddress.TokenLength && token.All(Alphabet.Contains) ? token : null;
    }

    /// <summary>Eighty random bits, in letters and digits that survive being read aloud.</summary>
    internal static string NewToken() =>
        string.Create(ReceiptForwardingAddress.TokenLength, 0, static (chars, _) =>
        {
            Span<byte> bytes = stackalloc byte[chars.Length];
            RandomNumberGenerator.Fill(bytes);
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = Alphabet[bytes[i] & 31];
            }
        });
}
