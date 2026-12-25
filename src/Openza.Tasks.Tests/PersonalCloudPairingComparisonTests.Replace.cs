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

    [Fact]
    public async Task A_task_deleted_in_the_cloud_counts_as_removed_and_added_counts_only_new_cloud_tasks()
    {
        var store = await PairedAndSyncedAsync();
        var transfer = await StageAsync(store, 12, [With(PersonalCloudWorkspaceTests.TaskRecord(version: 2), ("deletedAt", "2026-01-02T00:00:00.000Z")),
            PersonalCloudWorkspaceTests.TaskRecord("task_cloud_new")]);

        var preview = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);

        Assert.Equal(new PersonalCloudReplacePreview(TasksHere: 2, TasksInCloud: 1, Kept: 0, Removed: 2, Added: 1), preview);
        await store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, preview);
        Assert.Equal(["task_cloud_new"], (await store.GetTasksAsync(new TaskQuery { IncludeSubtasks = true }))
            .Where(task => task.IntegrationId == IntegrationIds.Local).Select(task => task.Id));
    }

    [Fact]
    public async Task Tasks_in_Recently_deleted_that_the_cloud_never_had_are_counted_before_they_are_removed()
    {
        var store = await PairedAndSyncedAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_trashed_here", Title = "In Recently deleted here" });
        await ExecuteAsync(store, "INSERT INTO recently_deleted_tasks(task_id,root_id,deleted_at) VALUES('task_trashed_here','task_trashed_here',1)");
        var transfer = await StageAsync(store, 12, [PersonalCloudWorkspaceTests.TaskRecord()]);

        var preview = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);

        Assert.Equal(new PersonalCloudReplacePreview(TasksHere: 2, TasksInCloud: 1, Kept: 1, Removed: 1, Added: 0, RemovedFromRecentlyDeleted: 1), preview);
        await store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, preview);
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_trashed_here'"));
    }

    [Fact]
    public async Task A_task_in_Recently_deleted_whose_cloud_copy_can_no_longer_be_restored_is_counted()
    {
        var store = await PairedAndSyncedAsync();
        await ExecuteAsync(store, "INSERT INTO recently_deleted_tasks(task_id,root_id,deleted_at) VALUES('task_test','task_test',1)");
        const string deletedAt = "2026-11-01T00:00:00.000Z";
        var transfer = await StageAsync(store, 12, [PersonalCloudWorkspaceTests.TaskRecord("task_cloud_new")],
            [new { entityKind = "task", entityId = "task_test", entityVersion = 3L, deletedAt, purgeAfter = (string?)null, restorable = false }]);

        var preview = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);

        Assert.Equal(1, preview.RemovedFromRecentlyDeleted);
        await store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, preview);
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_test'"));
    }

    [Fact]
    public async Task An_empty_download_never_empties_Recently_deleted_here_either()
    {
        var store = await PairedAndSyncedAsync();
        await ExecuteAsync(store, """
            INSERT INTO recently_deleted_tasks(task_id,root_id,deleted_at) VALUES('task_test','task_test',1);
            INSERT INTO recently_deleted_tasks(task_id,root_id,deleted_at) VALUES('task_only_here','task_only_here',1);
            """);
        var transfer = await StageAsync(store, 12, []);

        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer));

        Assert.Equal(PersonalCloudReplaceBlocker.CloudEmpty, refused.Code);
    }

    [Fact]
    public async Task A_write_waiting_for_Todoist_on_a_mirrored_task_refuses_so_the_copy_stays_restorable()
    {
        var store = await PairedAndSyncedAsync();
        await ExecuteAsync(store, "INSERT INTO pending_completions(id,task_id,provider,provider_task_id,created_at) VALUES('pending_mirrored','task_mirrored_from_todoist','todoist','synthetic',1)");

        Assert.Equal(new PersonalCloudReplaceBlocker(PersonalCloudReplaceBlocker.ProviderChangesWaiting, "Todoist"),
            await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device));
    }

    [Fact]
    public async Task A_task_in_Recently_deleted_in_both_places_keeps_what_exists_only_here()
    {
        var store = await PairedAndSyncedAsync();
        await ExecuteAsync(store, """
            INSERT INTO time_entries(id,task_id,start_time) VALUES('time_entry_replace','task_test',1);
            INSERT INTO task_enhancements(id,task_id,type,content) VALUES('enhancement_replace','task_test','checklist','Example');
            INSERT INTO recently_deleted_tasks(task_id,root_id,deleted_at) VALUES('task_test','task_test',1);
            """);
        const string deletedAt = "2026-12-20T00:00:00.000Z";
        var transfer = await StageAsync(store, 12,
            [With(PersonalCloudWorkspaceTests.TaskRecord(version: 2), ("deletedAt", deletedAt)), PersonalCloudWorkspaceTests.TaskRecord("task_cloud_new")],
            [new { entityKind = "task", entityId = "task_test", entityVersion = 2L, deletedAt, purgeAfter = "2027-01-19T00:00:00.000Z", restorable = true }]);

        var preview = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);
        Assert.Equal(0, preview.RemovedFromRecentlyDeleted);
        await store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, preview);

        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM recently_deleted_tasks WHERE task_id='task_test'"));
        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM time_entries WHERE task_id='task_test'"));
        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM task_enhancements WHERE task_id='task_test'"));
    }

    [Fact]
    public async Task Waiting_completions_and_provider_observations_refuse_replacing()
    {
        var store = await PairedAndSyncedAsync();
        await ExecuteAsync(store, $"INSERT INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at) VALUES('{Instance}','task_test','observation_replace',1)");
        Assert.Equal(PersonalCloudReplaceBlocker.ChangesWaiting, (await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device))!.Code);
    }

    [Fact]
    public async Task A_cancelled_Connected_command_not_yet_queued_refuses_replacing()
    {
        var store = await PairedAndSyncedAsync();
        await ExecuteAsync(store, $"INSERT INTO personal_cloud_provider_command_cancellations(instance_id,device_id,task_id,requested_seq,reason,created_at) VALUES('{Instance}','{Device}','task_test',1,'cancelled_attempt',1)");
        Assert.Equal(PersonalCloudReplaceBlocker.ChangesWaiting, (await store.GetPersonalCloudReplaceBlockerAsync(Instance, Device))!.Code);
    }

    [Fact]
    public async Task An_empty_Space_that_still_holds_a_label_does_not_stop_replacing()
    {
        var store = await PairedAndSyncedAsync();
        await ExecuteAsync(store, """
            INSERT INTO spaces(id,name) VALUES('space_only_here','Only here');
            INSERT INTO labels(id,name,space_id) VALUES('label_in_space_only_here','Example','space_only_here');
            """);
        var transfer = await StageAsync(store, 12, [PersonalCloudWorkspaceTests.TaskRecord()]);
        var preview = await store.PreviewPersonalCloudReplaceAsync(Instance, Device, transfer);

        Assert.False((await store.ReplacePersonalCloudTasksAsync(Instance, Device, transfer, preview)).CountsChanged);
        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM spaces WHERE id='space_only_here'"));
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

    private static async Task<string> StageAsync(SqliteTaskStore store, long checkpoint, object[] tasks, object[]? tombstones = null)
    {
        string[] names = ["spaces", "projects", "tasks", "labels", "taskLabels", "tombstones", "sourceDescriptors", "externalCommands", "scopes", "catalog", "intents", "routes"];
        object[] Records(string name) => name switch
        {
            "spaces" => [PersonalCloudWorkspaceTests.Space()], "projects" => [PersonalCloudWorkspaceTests.Project()], "tasks" => tasks,
            "tombstones" => tombstones ?? [], _ => [],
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
