using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 1)]
    public async Task Personal_cloud_sync_table_shows_what_is_left(int waiting, int conflicts)
    {
        var connection = await SaveSyncOutputConnectionAsync();
        var cloud = new CliFakePersonalCloudSyncService(connection) { RemainingChanges = waiting, TaskConflictCount = conflicts };
        var dependencies = new CliDependencies(_ => new ThrowingCredentialStore(), (_, _) => new CliFullSyncProvider(), (_, _, _, _) => cloud);

        var result = await RunInProcessAsync(dependencies, "personal-cloud", "sync", "--yes");

        AssertSuccess(result);
        var lines = SplitOutputLines(result.Stdout);
        Assert.Contains($"Still waiting  {waiting}", lines);
        Assert.Contains($"Needs a decision  {conflicts}", lines);
    }

    [Fact]
    public async Task Personal_cloud_sync_reports_a_delivery_failure_when_the_follow_up_also_fails()
    {
        var connection = await SaveSyncOutputConnectionAsync();
        var cloud = new CliFakePersonalCloudSyncService(connection)
        { BridgeError = "synthetic delivery failure", FollowUpError = "synthetic upload failure" };
        var dependencies = new CliDependencies(_ => new ThrowingCredentialStore(), (_, _) => new CliFullSyncProvider(), (_, _, _, _) => cloud);

        var result = await RunInProcessAsync(dependencies, "personal-cloud", "sync", "--yes");

        Assert.NotEqual(0, result.ExitCode);
        Assert.StartsWith("synthetic upload failure", result.Stderr);
        Assert.Contains("Provider bridge: failed (synthetic delivery failure)", result.Stderr);
    }

    private async Task<PersonalCloudConnectionProfile> SaveSyncOutputConnectionAsync()
    {
        await CreateStoreAsync();
        var connection = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new("https://sync-output.example.test/"),
            InstanceId = "instance_00000000000000000000000000000001",
            DeviceId = "device_00000000000000000000000000000001", ArtifactVersion = "1.2.3", ConnectedAt = DateTimeOffset.UtcNow,
        };
        await new JsonPersonalCloudConnectionStore(Path.Combine(_directory, "personal-cloud-connection.json")).SaveAsync(connection);
        return connection;
    }
}
