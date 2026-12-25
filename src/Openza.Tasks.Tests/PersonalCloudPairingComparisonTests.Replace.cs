using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>Design step 10: "Replace this computer's tasks" later, only when nothing here waits to be sent.</summary>
public sealed partial class PersonalCloudPairingComparisonTests
{
    [Fact]
    public async Task Replacing_later_takes_the_clouds_tasks_and_removes_the_ones_only_here()
    {
        var store = await PairedAndSyncedAsync();
        var transfer = await StageAsync(store, 12, [WithTitle(PersonalCloudWorkspaceTests.TaskRecord(), "Example from the cloud"),
            PersonalCloudWorkspaceTests.TaskRecord("task_cloud_new")]);

        await store.UpsertProjectAsync(new ProjectItem { Id = "project_todoist_empty", Name = "Empty in Todoist", IntegrationId = IntegrationIds.Todoist });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_only_here", Name = "Only here" });
        var preview = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);
        Assert.Equal(new PersonalCloudReplacePreview(TasksHere: 2, TasksInCloud: 2, Kept: 1, Removed: 1, Added: 1), preview);
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));

        var result = await store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, preview);

        Assert.False(result.CountsChanged);
        Assert.Equal(["task_cloud_new", "task_test"], (await store.GetTasksAsync(new TaskQuery { IncludeSubtasks = true }))
            .Where(task => task.IntegrationId == IntegrationIds.Local).Select(task => task.Id).Order());
        Assert.Equal("Example from the cloud", (await store.GetTaskAsync("task_test"))!.Title);
        // An empty project made here goes; one mirrored from Todoist was never uploaded and stays.
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM projects WHERE id='project_only_here'"));
        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM projects WHERE id='project_todoist_empty'"));
        Assert.Equal(12L, await ScalarAsync(store, $"SELECT last_change_seq FROM personal_cloud_checkpoints WHERE instance_id='{Instance}'"));
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM personal_cloud_workspace_bootstraps"));
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId.StartsWith("task_", StringComparison.Ordinal));
        Assert.Null(await ScalarAsync(store, "PRAGMA foreign_key_check"));
    }

    [Fact]
    public async Task Replacing_later_with_changed_counts_replaces_nothing_and_returns_the_new_numbers()
    {
        var store = await PairedAndSyncedAsync();
        var transfer = await StageAsync(store, 12, [PersonalCloudWorkspaceTests.TaskRecord()]);
        var shown = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);
        await store.UpsertTaskAsync(new TaskItem { Id = "task_new_here", Title = "Added while the window was open" });

        var result = await store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, shown);

        Assert.True(result.CountsChanged);
        Assert.Equal(2, result.Preview.Removed);
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));
        Assert.NotNull(await store.GetTaskAsync("task_new_here"));
    }

    [Fact]
    public async Task Replacing_later_is_refused_while_anything_here_waits_to_be_sent()
    {
        var store = await PairedAndSyncedAsync();
        Assert.Null(await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device));

        await ExecuteAsync(store, "INSERT INTO pending_completions(id,task_id,provider,provider_task_id,created_at) VALUES('pending_replace','task_only_here','todoist','synthetic',1)");
        Assert.Equal(new PersonalCloudReplaceBlocker(PersonalCloudReplaceBlocker.ProviderChangesWaiting, "Todoist"),
            await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device));
        await ExecuteAsync(store, "DELETE FROM pending_completions");

        await new TaskApplicationService(store, () => Connection).CreateTaskAsync(new CreateTaskRequest { Title = "Not uploaded yet" });
        Assert.Equal(PersonalCloudReplaceBlocker.ChangesWaiting, (await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device))!.Code);
        var transfer = await StageAsync(store, 12, [PersonalCloudWorkspaceTests.TaskRecord()]);
        var preview = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);
        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, preview));
        Assert.Equal(PersonalCloudReplaceBlocker.ChangesWaiting, refused.Code);
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));
        await ExecuteAsync(store, "DELETE FROM personal_cloud_outbox");

        await ExecuteAsync(store, $"""
            INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json)
              VALUES('synthetic_conflict','{Instance}','{Device}','task_test',1,'{"{}"}')
            """);
        Assert.Equal(PersonalCloudReplaceBlocker.ConflictsOpen, (await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device))!.Code);
        await ExecuteAsync(store, "DELETE FROM personal_cloud_task_conflicts");

        await ExecuteAsync(store, "UPDATE personal_cloud_initial_sync SET phase='Uploading'");
        Assert.Equal(PersonalCloudReplaceBlocker.FirstSyncNotFinished, (await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device))!.Code);
    }

    [Fact]
    public async Task An_empty_download_never_replaces_the_tasks_here()
    {
        var store = await PairedAndSyncedAsync();
        var transfer = await StageAsync(store, 12, []);

        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer));
        Assert.Equal(PersonalCloudReplaceBlocker.CloudEmpty, refused.Code);
        refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, new PersonalCloudReplacePreview(2, 0, 0, 2, 0)));
        Assert.Equal(PersonalCloudReplaceBlocker.CloudEmpty, refused.Code);
        Assert.NotNull(await store.GetTaskAsync("task_test"));
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));
    }

    /// <summary>Paired, first sync finished with task_test from the cloud; task_only_here was added here without an upload.</summary>
    private async Task<SqliteTaskStore> PairedAndSyncedAsync()
    {
        var store = await StoreAsync();
        await store.BeginPersonalCloudInitialSyncAsync(Instance, Device);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await BootstrapAsync(store, paged: true, 9, [PersonalCloudWorkspaceTests.TaskRecord()]);
        await ExecuteAsync(store, "UPDATE personal_cloud_initial_sync SET phase='Complete'");
        await store.UpsertTaskAsync(new TaskItem { Id = "task_only_here", Title = "Only here" });
        return store;
    }

    private static async Task<string> StageAsync(SqliteTaskStore store, long checkpoint, object[] tasks)
    {
        string[] names = ["spaces", "projects", "tasks", "labels", "taskLabels", "tombstones", "sourceDescriptors", "externalCommands", "scopes", "catalog", "intents", "routes"];
        object[] Records(string name) => name switch
        {
            "spaces" => [PersonalCloudWorkspaceTests.Space()], "projects" => [PersonalCloudWorkspaceTests.Project()], "tasks" => tasks, _ => [],
        };
        var transfer = await store.BeginPersonalCloudWorkspaceBootstrapAsync(Instance, Device);
        var sections = names.Where(name => Records(name).Length > 0).ToArray();
        string? cursor = null;
        for (var index = 0; index < sections.Length; index++)
        {
            var next = index + 1 < sections.Length ? $"cursor_replace_{checkpoint}_{index}" : null;
            cursor = await store.StagePersonalCloudWorkspaceBootstrapPageAsync(transfer, cursor, PersonalCloudK0Codec.Serialize(new Dictionary<string, object?>
            {
                ["protocolVersion"] = 1, ["product"] = "tasks", ["checkpoint"] = checkpoint, ["hasMore"] = next is not null, ["nextCursor"] = next,
                ["snapshot"] = names.ToDictionary(name => name, name => name == sections[index] ? Records(name) : []),
            }));
        }
        return transfer;
    }

    private static object WithTitle(object task, string title) => With(task, ("title", title));
}
