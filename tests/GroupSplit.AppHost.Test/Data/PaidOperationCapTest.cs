using Aspire.Hosting.Testing;
using GroupSplit.API.Services;
using GroupSplit.AppHost.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.PostgreSQL;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GroupSplit.AppHost.Test.Data;

/// <summary>
/// The daily cap on paid model calls is checked and raised in one PostgreSQL statement
/// (#461). Calls that arrive together must not all see room for one more.
/// </summary>
public class PaidOperationCapTest(AppHostFixture appHost)
{
    [Fact(Timeout = 120_000)]
    public async Task Calls_at_once_never_pass_the_daily_cap()
    {
        var cs = new NpgsqlConnectionStringBuilder(await appHost.Application.GetConnectionStringAsync("db", TestContext.Current.CancellationToken));
        var database = "paid_cap_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(cs.ConnectionString);
        await admin.OpenAsync(TestContext.Current.CancellationToken);
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
        {
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        try
        {
            cs.Database = database;
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext, PostgreSqlAppDbContext>(options => options.UseNpgsql(cs.ConnectionString,
                b => b.MigrationsAssembly("GroupSplit.Data.PostgreSQL.Migrations")));
            services.Configure<PaidOperationOptions>(options =>
                options.DailyLimits = new() { [PaidOperationNames.ReceiptTranscription] = 5 });
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<PaidOperationGate>();
            await using var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync(TestContext.Current.CancellationToken);
            }
            var gate = provider.GetRequiredService<PaidOperationGate>();

            var taken = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
                gate.TryTake(PaidOperationNames.ReceiptTranscription, TestContext.Current.CancellationToken)));

            Assert.Equal(5, taken.Count(passed => passed));
            var usage = (await gate.List(TestContext.Current.CancellationToken))
                .Single(operation => operation.Operation == PaidOperationNames.ReceiptTranscription);
            Assert.Equal(5, usage.UsedToday);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }
}
