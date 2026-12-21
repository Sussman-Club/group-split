using System.Diagnostics.CodeAnalysis;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services.Banking;

/// <summary>
/// Turns the name a provider puts on a row into the one shared <see cref="Merchant"/> that
/// stands for that place.
/// </summary>
public interface IMerchantDirectory
{
    /// <summary>
    /// The merchant for a provider's name and logo, creating it the first time that place
    /// is seen, or null when the provider named no merchant at all.
    /// </summary>
    /// <remarks>
    /// Added to the change tracker and not saved: the caller owns the transaction, and a
    /// sync saves its rows a page at a time. Calling this twice for the same name in one
    /// scope returns the same instance both times, saved or not.
    /// </remarks>
    Task<Merchant?> ResolveAsync(string? name, string? logoUrl, CancellationToken ct = default);

    /// <summary>
    /// Looks up every one of <paramref name="names"/> at once, so that resolving them one at
    /// a time afterwards needs no query each.
    /// </summary>
    Task PreloadAsync(IEnumerable<string?> names, CancellationToken ct = default);
}

/// <inheritdoc />
/// <remarks>
/// Scoped, and the cache with it: one sync run meets the same shop on dozens of rows, and
/// this is what makes that one insert and dozens of links rather than a query per row.
/// <para>
/// Two concurrent syncs can still race to create the same merchant -- both look, neither
/// finds, both insert -- and the unique index on the normalized name is what catches it.
/// The loser's <c>SaveChanges</c> throws, the run reports itself
/// <see cref="SyncOutcome.Interrupted"/>, and the next run over the same pages finds the
/// row the winner wrote. The cursor did not move, so nothing is lost by that; holding a
/// lock over a table shared by every connection would cost more than the collision does.
/// </para>
/// </remarks>
public sealed class MerchantDirectory(AppDbContext dbContext, TimeProvider clock) : IMerchantDirectory
{
    /// <summary>
    /// Keyed by the normalized name, which is the column the unique index is on -- so the
    /// cache can only ever agree with the database about what counts as the same place.
    /// </summary>
    private readonly Dictionary<string, Merchant> _seen = [];

    /// <summary>
    /// Normalized names already looked up and not found, so resolving one creates the row
    /// without asking again. Whatever is created goes into <see cref="_seen"/>, which is
    /// checked first.
    /// </summary>
    private readonly HashSet<string> _absent = [];

    /// <remarks>
    /// Two reads for a whole page, one over the aliases and one over the names, in place of
    /// up to two per place the page names. An alias wins over a merchant of the same name,
    /// as it does in <see cref="ResolveAsync"/>.
    /// </remarks>
    public async Task PreloadAsync(IEnumerable<string?> names, CancellationToken ct = default)
    {
        var wanted = names
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => Normalize(name!))
            .Where(normalized => !_seen.ContainsKey(normalized) && !_absent.Contains(normalized))
            .Distinct()
            .ToList();

        if (wanted.Count == 0)
        {
            return;
        }

        var aliased = await dbContext.Set<MerchantAlias>()
            .Where(alias => wanted.Contains(alias.NormalizedName))
            .Select(alias => new { alias.NormalizedName, alias.MerchantId })
            .ToListAsync(ct);
        var aliasedIds = aliased.Select(alias => alias.MerchantId).ToList();
        var found = await dbContext.Set<Merchant>()
            .Where(merchant => wanted.Contains(merchant.NormalizedName) || aliasedIds.Contains(merchant.Id))
            .ToListAsync(ct);

        foreach (var normalized in wanted)
        {
            var alias = aliased.FirstOrDefault(alias => alias.NormalizedName == normalized);
            var stored = alias is not null
                ? found.FirstOrDefault(merchant => merchant.Id == alias.MerchantId)
                : found.FirstOrDefault(merchant => merchant.NormalizedName == normalized);

            if (stored is null)
            {
                _absent.Add(normalized);
            }
            else
            {
                _seen[normalized] = stored;
            }
        }
    }

    public async Task<Merchant?> ResolveAsync(string? name, string? logoUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var display = Display(name);
        var normalized = display.ToLowerInvariant();

        // A logo from anywhere but the provider's own image hosts is dropped rather than
        // stored, and the row is kept: the place is real even when the address is not one
        // every viewer's browser should be sent to. See MerchantLogos.
        logoUrl = MerchantLogos.Usable(Clip(logoUrl, 512));

        if (_seen.TryGetValue(normalized, out var cached))
        {
            return Freshen(cached, logoUrl);
        }

        var stored = _absent.Contains(normalized)
            ? null
            : await dbContext.Set<MerchantAlias>().Where(a => a.NormalizedName == normalized)
                  .Select(a => a.Merchant).FirstOrDefaultAsync(ct)
              ?? await dbContext.Set<Merchant>().FirstOrDefaultAsync(merchant => merchant.NormalizedName == normalized, ct);

        if (stored is not null)
        {
            _seen[normalized] = stored;
            return Freshen(stored, logoUrl);
        }

        var created = new Merchant
        {
            Name = display,
            NormalizedName = normalized,
            LogoUrl = logoUrl,
            FirstSeenAt = clock.GetUtcNow()
        };

        dbContext.Add(created);
        _seen[normalized] = created;

        return created;
    }

    /// <summary>
    /// A logo the provider has now for a place we had none for. The reason the ledger holds
    /// a link and not a copy: this lights up every expense already filed against the place,
    /// and it is why the cache hands back the tracked entity rather than a snapshot.
    /// </summary>
    /// <remarks>
    /// One direction only. A provider that stops sending a logo it used to send is far more
    /// likely to be having a bad afternoon than to be telling us the shop lost its sign, and
    /// blanking the column on that would take the logo off every row at once.
    /// </remarks>
    private static Merchant Freshen(Merchant merchant, string? logoUrl)
    {
        if (merchant.LogoUrl is null && logoUrl is not null)
        {
            merchant.LogoUrl = logoUrl;
            merchant.Version = Guid.NewGuid();
        }

        return merchant;
    }

    private static string Display(string name) => Clip(name.Trim(), 128);

    private static string Normalize(string name) => Display(name).ToLowerInvariant();

    /// <summary>
    /// The columns have lengths and the provider's strings do not, the same way the imported
    /// row's own text is clipped.
    /// </summary>
    [return: NotNullIfNotNull(nameof(value))]
    private static string? Clip(string? value, int maxLength) =>
        value is { Length: var length } && length > maxLength ? value[..maxLength] : value;
}
