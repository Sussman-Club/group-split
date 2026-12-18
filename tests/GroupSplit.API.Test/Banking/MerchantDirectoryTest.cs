using GroupSplit.API.Services.Banking;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Banking;

/// <summary>
/// A sync looks up every place on a page at once, then resolves the rows one at a time from
/// what it found.
/// </summary>
public class MerchantDirectoryTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMerchantDirectory Directory => GetService<IMerchantDirectory>();

    [Fact]
    public async Task A_preloaded_alias_resolves_to_its_merchant()
    {
        var canonical = await Stored("Corner Store");
        await InAnotherScope(db =>
        {
            db.Add(new MerchantAlias
            {
                MerchantId = canonical.Id,
                Name = "CORNER #123",
                NormalizedName = "corner #123"
            });
            return db.SaveChangesAsync(Ct);
        });

        await Directory.PreloadAsync(["Corner #123", null, " "], Ct);

        Assert.Equal(canonical.Id, (await Directory.ResolveAsync("Corner #123", null, Ct))!.Id);
    }

    [Fact]
    public async Task Preloaded_names_resolve_from_what_the_preload_read()
    {
        var lidl = await Stored("Lidl");

        await Directory.PreloadAsync(["LIDL", "Aldi", "Lidl"], Ct);

        // Changed behind the directory's back after the preload. Resolving still answers
        // from the preload, which shows it did not read again.
        await InAnotherScope(async db =>
        {
            db.Remove(await db.Set<Merchant>().SingleAsync(merchant => merchant.Id == lidl.Id, Ct));
            db.Add(new Merchant { Name = "Aldi", NormalizedName = "aldi", FirstSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        Assert.Equal(lidl.Id, (await Directory.ResolveAsync("lidl", null, Ct))!.Id);

        var aldi = await Directory.ResolveAsync("Aldi", null, Ct);
        Assert.Equal(EntityState.Added, GetService<AppDbContext>().Entry(aldi!).State);
        Assert.Same(aldi, await Directory.ResolveAsync("ALDI", null, Ct));
    }

    private async Task<Merchant> Stored(string name)
    {
        var merchant = new Merchant
        {
            Name = name,
            NormalizedName = name.ToLowerInvariant(),
            FirstSeenAt = DateTimeOffset.UtcNow
        };
        await InAnotherScope(db =>
        {
            db.Add(merchant);
            return db.SaveChangesAsync(Ct);
        });
        return merchant;
    }

    private async Task InAnotherScope(Func<AppDbContext, Task> change)
    {
        using var scope = GetService<IServiceScopeFactory>().CreateScope();
        await change(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
