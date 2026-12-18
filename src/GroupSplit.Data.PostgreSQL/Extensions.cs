using Aspire.Npgsql.EntityFrameworkCore.PostgreSQL;
using GroupSplit.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace GroupSplit.Data.PostgreSQL;

public static class Extensions
{
    extension(IHostApplicationBuilder appBuilder)
    {
        public IHostApplicationBuilder AddPostgreSqlAppDbContext(
            string connectionName,
            Action<NpgsqlEntityFrameworkCorePostgreSQLSettings>? configureSettings = null,
            Action<DbContextOptionsBuilder>? configureDbContextOptions = null)
        {
            appBuilder.AddNpgsqlDbContext<PostgreSqlAppDbContext>(connectionName, configureSettings,
                configureDbContextOptions);

            // The same pooled instance under the name services ask for. Registering the type
            // itself would build a second, unpooled context in every scope.
            appBuilder.Services.TryAddScoped<AppDbContext>(provider =>
                provider.GetRequiredService<PostgreSqlAppDbContext>());

            return appBuilder;
        }
    }
}
