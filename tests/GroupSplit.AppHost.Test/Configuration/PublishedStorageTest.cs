using Aspire.Hosting;
using GroupSplit.AppHost.Extensions;
using Projects;

namespace GroupSplit.AppHost.Test.Configuration;

/// <summary>
/// The deployed storage listens on loopback too, where its start-up script and healthcheck
/// look for it.
/// </summary>
/// <remarks>
/// Read off the Compose file the publisher writes, because the address comes from the RustFS
/// integration: an update of that package changed it, and the first thing to notice was a
/// production deploy rolling back.
/// </remarks>
public sealed class PublishedStorageTest : IDisposable
{
    private readonly DirectoryInfo _output = Directory.CreateTempSubdirectory("groupsplit-compose-");

    public void Dispose() => _output.Delete(recursive: true);

    [Fact]
    public async Task The_storage_listens_on_every_interface()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            // Where Assets/rustfs/create-buckets.sh is read from.
            ProjectDirectory = GroupSplit_AppHost.ProjectPath,
            Args =
            [
                "--operation", "publish",
                "--step", "publish-compose",
                "--output-path", _output.FullName
            ]
        });

        builder.AddDockerComposeEnvironment("compose");
        builder.AddRustFs("storage").AsDeployedRustFs("receipts").WithRustFsConsole();

        await using (var app = builder.Build())
        {
            await app.RunAsync(TestContext.Current.CancellationToken);
        }

        var yaml = await File.ReadAllTextAsync(
            Path.Combine(_output.FullName, "docker-compose.yaml"),
            TestContext.Current.CancellationToken);

        Assert.Contains("RUSTFS_ADDRESS: \":9000\"", yaml);
        Assert.Contains("RUSTFS_CONSOLE_ADDRESS: \":9001\"", yaml);
    }
}
