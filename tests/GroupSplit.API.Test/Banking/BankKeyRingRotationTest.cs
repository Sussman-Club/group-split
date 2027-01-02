using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GroupSplit.API.Extensions;
using GroupSplit.API.Services.Banking;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GroupSplit.API.Test.Banking;

/// <summary>
/// Replacing the certificate that wraps the bank key ring, with real certificates and the ring
/// kept in the database the way the API keeps it.
/// </summary>
/// <remarks>
/// Each host is one deployment: the same database, a different configuration. What matters is
/// the last one, which has only the new certificate. It has to read everything stored, or the
/// old certificate is still needed and replacing it achieved nothing.
/// </remarks>
public class BankKeyRingRotationTest
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Old = Certificate("old");

    private static readonly string New = Certificate("new");

    private readonly InMemoryDatabaseRoot _root = new();

    private readonly string _database = $"rotation-{Guid.NewGuid():N}";

    [Fact]
    public async Task After_a_rotation_the_new_certificate_alone_reads_every_stored_value()
    {
        await StoreAsync(Old, accessToken: "access-sandbox-1", publicToken: "public-sandbox-1");

        using (var rotating = Host(New, previous: Old))
        {
            await rotating.RotateBankKeyRing(Ct);
        }

        using var after = Host(New);

        Assert.Equal(["access-sandbox-1", "public-sandbox-1"], await ReadAsync(after));
        await after.VerifyBankKeyRing(Ct);
    }

    /// <summary>
    /// Without the rotation the new certificate cannot read what the old one protected. This is
    /// what makes the test above mean anything.
    /// </summary>
    [Fact]
    public async Task Without_a_rotation_the_new_certificate_alone_reads_nothing()
    {
        await StoreAsync(Old, accessToken: "access-sandbox-1");

        using var swapped = Host(New);

        await Assert.ThrowsAsync<InvalidOperationException>(() => swapped.VerifyBankKeyRing(Ct));
    }

    /// <summary>
    /// The deployment that swapped the certificate without the previous one, was refused by
    /// the verifier, and is then given both. That first start left a key the new certificate
    /// wraps, so no key is needed; the tokens still have to move.
    /// </summary>
    [Fact]
    public async Task A_ring_that_already_has_a_key_from_the_new_certificate_still_moves_its_tokens()
    {
        await StoreAsync(Old, accessToken: "access-sandbox-1");

        using (var swapped = Host(New))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => swapped.VerifyBankKeyRing(Ct));
        }

        using (var rotating = Host(New, previous: Old))
        {
            await rotating.RotateBankKeyRing(Ct);
        }

        using var after = Host(New);

        Assert.Equal(["access-sandbox-1"], await ReadAsync(after));
    }

    /// <summary>
    /// A deploy that fails is rolled back to the old certificate alone, which cannot open the
    /// new one's key and so makes itself another, newer one. Deploying both again has to get
    /// past that key instead of refusing to start until it expires.
    /// </summary>
    [Fact]
    public async Task A_rotation_that_was_rolled_back_can_be_run_again()
    {
        await StoreAsync(Old, accessToken: "access-sandbox-1");

        using (var rotating = Host(New, previous: Old))
        {
            await rotating.RotateBankKeyRing(Ct);
        }

        using (var rolledBack = Host(Old))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => rolledBack.VerifyBankKeyRing(Ct));
        }

        // Whatever it stored meanwhile is under that newer key.
        await StoreAsync(Old, accessToken: "access-sandbox-2");

        using (var again = Host(New, previous: Old))
        {
            await again.RotateBankKeyRing(Ct);
        }

        using var after = Host(New);

        Assert.Equal(["access-sandbox-1", "access-sandbox-2"], (await ReadAsync(after)).Order());
    }

    [Fact]
    public async Task A_second_start_with_both_certificates_changes_nothing()
    {
        await StoreAsync(Old, accessToken: "access-sandbox-1", publicToken: "public-sandbox-1");

        using var rotating = Host(New, previous: Old);
        await rotating.RotateBankKeyRing(Ct);
        var stored = await CiphertextsAsync();
        var keys = KeyIds(rotating);

        await rotating.RotateBankKeyRing(Ct);

        Assert.Equal(stored, await CiphertextsAsync());
        Assert.Equal(keys, KeyIds(rotating));
    }

    /// <summary>
    /// Data Protection makes the next key a couple of days before the current one expires. One
    /// the old certificate wrapped would become the default on its activation date, and new
    /// tokens would be written under the old certificate again.
    /// </summary>
    [Fact]
    public async Task A_key_the_old_certificate_wrapped_ahead_of_time_is_revoked()
    {
        await StoreAsync(Old, accessToken: "access-sandbox-1");
        Guid upcoming;

        using (var before = Host(Old))
        {
            upcoming = before.Services.GetRequiredService<IKeyManager>()
                .CreateNewKey(DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(90)).KeyId;
        }

        using var rotating = Host(New, previous: Old);
        await rotating.RotateBankKeyRing(Ct);

        Assert.True(rotating.Services.GetRequiredService<IKeyManager>().GetAllKeys()
            .Single(key => key.KeyId == upcoming).IsRevoked);
    }

    [Fact]
    public void A_previous_certificate_without_a_current_one_is_refused()
    {
        var e = Assert.Throws<InvalidOperationException>(() => Host(current: null, previous: Old));

        Assert.Contains("PreviousKeyRingCertificate", e.Message);
    }

    [Fact]
    public async Task Without_a_previous_certificate_nothing_is_rewritten()
    {
        await StoreAsync(New, accessToken: "access-sandbox-1");
        var stored = await CiphertextsAsync();

        using var host = Host(New);
        await host.RotateBankKeyRing(Ct);

        Assert.Equal(stored, await CiphertextsAsync());
    }

    private async Task StoreAsync(string certificate, string accessToken, string? publicToken = null)
    {
        using var host = Host(certificate);
        await using var scope = host.Services.CreateAsyncScope();
        var protector = scope.ServiceProvider.GetRequiredService<IAccessTokenProtector>();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        dbContext.Add(new BankConnection
        {
            UserId = Guid.NewGuid(),
            Provider = FakeBankConnector.Name,
            ProviderItemId = "item-1",
            InstitutionName = "Fake Bank",
            AccessTokenCiphertext = protector.Protect(accessToken),
            LinkedAt = DateTimeOffset.UtcNow
        });

        if (publicToken is not null)
        {
            dbContext.Add(new PendingBankLink
            {
                UserId = Guid.NewGuid(),
                Provider = FakeBankConnector.Name,
                PublicTokenCiphertext = protector.Protect(publicToken),
                StartedAt = DateTimeOffset.UtcNow
            });
        }

        await dbContext.SaveChangesAsync(Ct);
    }

    private static async Task<string[]> ReadAsync(IHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var protector = scope.ServiceProvider.GetRequiredService<IAccessTokenProtector>();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var tokens = await dbContext.Set<BankConnection>().Select(connection => connection.AccessTokenCiphertext)
            .ToListAsync(Ct);
        tokens.AddRange(await dbContext.Set<PendingBankLink>().Select(pending => pending.PublicTokenCiphertext!)
            .ToListAsync(Ct));

        return [.. tokens.Select(protector.Unprotect)];
    }

    private async Task<string[]> CiphertextsAsync()
    {
        await using var dbContext = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database, _root).Options);

        var stored = await dbContext.Set<BankConnection>().Select(connection => connection.AccessTokenCiphertext)
            .ToListAsync(Ct);
        stored.AddRange(await dbContext.Set<PendingBankLink>().Select(pending => pending.PublicTokenCiphertext ?? "")
            .ToListAsync(Ct));

        return [.. stored];
    }

    private static Guid[] KeyIds(IHost host) =>
        [.. host.Services.GetRequiredService<IKeyManager>().GetAllKeys().Select(key => key.KeyId).Order()];

    /// <summary>
    /// The API's own key ring registration, over a database every host here shares.
    /// </summary>
    private IHost Host(string? current, string? previous = null)
    {
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Test" });

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{BankingOptions.SectionName}:{nameof(BankingOptions.KeyRingCertificate)}"] = current,
            [$"{BankingOptions.SectionName}:{nameof(BankingOptions.PreviousKeyRingCertificate)}"] = previous
        });

        builder.Services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(_database, _root));
        builder.Services.AddScoped<IAccessTokenProtector, DataProtectionAccessTokenProtector>();
        builder.AddBankKeyRing();

        return builder.Build();
    }

    private static string Certificate(string name)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        return Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12));
    }
}
