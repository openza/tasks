using System.Text.Json;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

// personal-cloud replace-tasks (#251, design step 10): counts first, a dry run changes nothing, --yes is needed.
public sealed partial class CliContractTests
{
    [Fact]
    public async Task Replace_tasks_prints_the_counts_and_replaces_only_with_yes()
    {
        var connection = await SaveSyncOutputConnectionAsync();
        var cloud = new CliReplaceTasksService(connection, new PersonalCloudReplacePreview(42, 118, 35, 7, 83));
        var dependencies = new CliDependencies(_ => new ThrowingCredentialStore(), (_, _) => new CliFullSyncProvider(), (_, _, _, _) => cloud);

        var dryRun = await RunInProcessAsync(dependencies, "personal-cloud", "replace-tasks", "--dry-run", "--format", "json");
        AssertSuccess(dryRun);
        using (var document = JsonDocument.Parse(dryRun.Stdout))
        {
            var data = document.RootElement.GetProperty("data");
            Assert.False(data.GetProperty("replaced").GetBoolean());
            Assert.Equal(7, data.GetProperty("removed").GetInt32());
            Assert.Equal(83, data.GetProperty("added").GetInt32());
        }
        Assert.Equal(0, cloud.Replacements);

        var unconfirmed = await RunInProcessAsync(dependencies, "personal-cloud", "replace-tasks");
        Assert.Equal(5, unconfirmed.ExitCode);
        Assert.Contains("7 tasks on this computer will be removed, and 83 tasks from Personal Cloud will be added.", unconfirmed.Stderr);
        Assert.Equal(0, cloud.Replacements);

        // The number read in the dry run must still hold.
        var unexpected = await RunInProcessAsync(dependencies, "personal-cloud", "replace-tasks", "--yes", "--expect-removed", "2");
        Assert.Equal(4, unexpected.ExitCode);
        Assert.Equal(0, cloud.Replacements);

        var confirmed = await RunInProcessAsync(dependencies, "personal-cloud", "replace-tasks", "--yes", "--expect-removed", "7", "--format", "json");
        Assert.True(confirmed.ExitCode == 0, confirmed.Stderr);
        Assert.Equal(1, cloud.Replacements);
        Assert.True(cloud.CopySaved);
        Assert.Contains("Before replacing tasks", confirmed.Stderr);
        using (var document = JsonDocument.Parse(confirmed.Stdout))
            Assert.True(document.RootElement.GetProperty("data").GetProperty("replaced").GetBoolean());
    }

    [Fact]
    public async Task Replace_tasks_is_refused_while_changes_wait_and_names_the_app()
    {
        var connection = await SaveSyncOutputConnectionAsync();
        var cloud = new CliReplaceTasksService(connection, new PersonalCloudReplacePreview(1, 1, 1, 0, 0))
        {
            Blocker = new PersonalCloudReplaceBlocker(PersonalCloudReplaceBlocker.ProviderChangesWaiting, "Microsoft To Do"),
        };
        var dependencies = new CliDependencies(_ => new ThrowingCredentialStore(), (_, _) => new CliFullSyncProvider(), (_, _, _, _) => cloud);

        var result = await RunInProcessAsync(dependencies, "personal-cloud", "replace-tasks", "--yes", "--format", "json");

        Assert.Equal(6, result.ExitCode);
        using var error = JsonDocument.Parse(result.Stderr);
        Assert.Equal(PersonalCloudReplaceBlocker.ProviderChangesWaiting, error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("Microsoft To Do. Sync first, then try again.", error.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, cloud.Replacements);
    }

    private sealed class CliReplaceTasksService(PersonalCloudConnectionProfile connection, PersonalCloudReplacePreview preview)
        : IPersonalCloudSyncService, IPersonalCloudReplaceTasksService
    {
        public PersonalCloudReplaceBlocker? Blocker { get; init; }
        public int Replacements { get; private set; }
        public PersonalCloudConnectionProfile? CurrentConnection => connection;
        public Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default) => Task.FromResult(new PersonalCloudSyncResult(0, 0, 0));
        public Task<PersonalCloudReplaceBlocker?> GetReplaceTasksBlockerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Blocker);
        public Task<PersonalCloudReplacePreview> PreviewReplaceTasksAsync(CancellationToken cancellationToken = default) =>
            Blocker is { } blocker ? Task.FromException<PersonalCloudReplacePreview>(blocker.ToException()) : Task.FromResult(preview);
        public bool CopySaved { get; private set; }
        public async Task<PersonalCloudReplaceResult> ReplaceTasksAsync(PersonalCloudReplacePreview shown, Func<CancellationToken, Task> saveCopy,
            CancellationToken cancellationToken = default)
        {
            await saveCopy(cancellationToken);
            CopySaved = true;
            Replacements++;
            return new PersonalCloudReplaceResult(false, shown);
        }
    }
}
