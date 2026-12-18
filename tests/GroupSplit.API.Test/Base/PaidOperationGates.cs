using GroupSplit.API.Services;
using GroupSplit.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Base;

/// <summary>A paid-operation gate over an in-memory database of its own.</summary>
internal static class PaidOperationGates
{
    public static PaidOperationGate Over(Dictionary<string, int>? limits = null, TimeProvider? clock = null)
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(database));
        services.Configure<PaidOperationOptions>(options =>
        {
            if (limits is not null)
            {
                options.DailyLimits = limits;
            }
        });
        services.AddSingleton(clock ?? TimeProvider.System);
        services.AddSingleton<PaidOperationGate>();
        return services.BuildServiceProvider().GetRequiredService<PaidOperationGate>();
    }
}
