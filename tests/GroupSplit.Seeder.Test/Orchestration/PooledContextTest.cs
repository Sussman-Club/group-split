using GroupSplit.Data;
using GroupSplit.Data.PostgreSQL;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GroupSplit.Seeder.Test.Orchestration;

/// <summary>
/// Services ask for <see cref="AppDbContext"/>; the host registers a pooled
/// <see cref="PostgreSqlAppDbContext"/>. Both names have to reach the same pooled instance,
/// or every scope builds a second context from scratch beside the pooled one (#336).
/// </summary>
public class PooledContextTest
{
    private static IHost Compose()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration["ConnectionStrings:db"] =
            "Host=localhost;Database=groupsplit;Username=test;Password=unused";
        builder.AddPostgreSqlAppDbContext("db");
        return builder.Build();
    }

    [Fact]
    public void A_scope_has_one_context_under_both_names()
    {
        using var host = Compose();
        using var scope = host.Services.CreateScope();

        Assert.Same(scope.ServiceProvider.GetRequiredService<PostgreSqlAppDbContext>(),
            scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    [Fact]
    public void The_context_services_ask_for_comes_back_from_the_pool()
    {
        using var host = Compose();
        AppDbContext first;
        using (var scope = host.Services.CreateScope())
        {
            first = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        }

        using var next = host.Services.CreateScope();

        Assert.Same(first, next.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
