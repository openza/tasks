using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>Design step 8: hold the first upload, then "Use my Personal Cloud tasks", "Combine both" or Cancel.</summary>
public sealed partial class PersonalCloudPairingComparisonTests
{
    private static readonly PersonalCloudConnectionProfile Connection = new()
    {
        InstanceId = Instance, DeviceId = Device, ServiceOrigin = new("https://synthetic.invalid"),
        ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task A_choice_holds_the_download_and_every_upload_and_edits_stay_here_only()
    {
        var store = await WaitingForChoiceAsync();

        var comparison = (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!;
        Assert.Equal(PersonalCloudPairingComparisonState.AwaitingChoice, comparison.State);
        Assert.Equal((3, 3, 1, 1, 1, 1), (comparison.Counts!.LocalTasks, comparison.Counts.CloudTasks, comparison.Counts.SameId,
            comparison.Counts.SameSource, comparison.Counts.OnlyHere, comparison.Counts.OnlyInCloud));
        // Nothing from the cloud is here yet, and the download is kept for the choice.
        Assert.Null(await store.GetTaskAsync("task_cloud_only"));
        Assert.Equal("Example here", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM personal_cloud_workspace_bootstraps"));
        Assert.True(store.IsPersonalCloudUploadHeldForPairing(Instance, Device));

        // An edit is saved here only, as on a computer without Personal Cloud.
        var service = new TaskApplicationService(store, () => Connection);
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Added after pairing" });
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(1, await store.CountPersonalCloudPairingEditsAsync(Instance, Device));
    }

    [Fact]
    public async Task Use_my_Personal_Cloud_tasks_replaces_the_tasks_here_and_uploads_nothing()
    {
        var store = await WaitingForChoiceAsync();
        var counts = (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.Counts!;

        var result = await store.ApplyPersonalCloudPairingChoiceAsync(Instance, Device, PersonalCloudPairingChoice.UseCloud, counts);

        Assert.False(result.CountsChanged);
        Assert.Equal(["task_cloud_only", "task_cloud_source", "task_test"], (await store.GetTasksAsync(new TaskQuery { IncludeSubtasks = true }))
            .Where(task => task.IntegrationId == IntegrationIds.Local).Select(task => task.Id).Order());
        Assert.Equal("Example", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        // No task is uploaded. (The test cloud lacks the default Space, which is all that could be staged.)
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId.StartsWith("task_", StringComparison.Ordinal));
        Assert.Equal(PersonalCloudPairingComparisonState.Complete, (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.State);
        Assert.False(store.IsPersonalCloudUploadHeldForPairing(Instance, Device));
        Assert.Null(await ScalarAsync(store, "PRAGMA foreign_key_check"));
    }

    [Fact]
    public async Task Combine_both_links_the_Todoist_match_keeps_tasks_only_here_and_returns_edits_made_before_the_choice()
    {
        var store = await WaitingForChoiceAsync(editAfterPairing: true);
        var counts = (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.Counts!;

        var result = await store.ApplyPersonalCloudPairingChoiceAsync(Instance, Device, PersonalCloudPairingChoice.Combine, counts);

        // The Todoist task took the cloud task's ID, with its Connected link.
        Assert.Null(await store.GetTaskAsync("task_local_source"));
        Assert.NotNull(await store.GetTaskAsync("task_cloud_source"));
        Assert.Equal("task_cloud_source", await ScalarAsync(store, "SELECT adopted_task_id FROM provider_source_items WHERE id='source_pairing'"));
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));
        Assert.NotNull(await store.GetTaskAsync("task_cloud_only"));
        // The cloud's version is here first; the title edit made after pairing comes back as an edit to apply.
        Assert.Equal("Example", (await store.GetTaskAsync("task_test"))!.Title);
        var edit = Assert.Single(result.Edits);
        Assert.Equal(("task_test", "Example here", "Edited after pairing"), (edit.TaskId, edit.AtPairing.Title, edit.BeforeChoice.Title));
        // Only the task that is only here is uploaded.
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.Equal(["task_only_here"], (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device))
            .Select(entry => entry.EntityId).Where(id => id.StartsWith("task_", StringComparison.Ordinal)).Distinct());

        var service = new TaskApplicationService(store, () => Connection);
        Assert.Equal(1, await service.ApplyEditsMadeBeforePairingChoiceAsync(result.Edits));
        Assert.Equal("Edited after pairing", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Contains(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == "task_test");
    }

    [Fact]
    public async Task Changed_counts_apply_nothing_and_return_the_new_numbers()
    {
        var store = await WaitingForChoiceAsync();
        var shown = (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.Counts!;
        await store.UpsertTaskAsync(new TaskItem { Id = "task_new_here", Title = "Added while the window was open" });

        var result = await store.ApplyPersonalCloudPairingChoiceAsync(Instance, Device, PersonalCloudPairingChoice.UseCloud, shown);

        Assert.True(result.CountsChanged);
        Assert.Equal(2, result.Counts.OnlyHere);
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));
        Assert.Null(await store.GetTaskAsync("task_cloud_only"));
        Assert.Equal(result.Counts, (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.Counts);
    }

    [Fact]
    public async Task Waiting_Todoist_changes_stop_use_my_Personal_Cloud_tasks()
    {
        var store = await WaitingForChoiceAsync();
        var counts = (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.Counts!;
        await ExecuteAsync(store, "INSERT INTO pending_completions(id,task_id,provider,provider_task_id,created_at) VALUES('pending_pairing','task_only_here','todoist','synthetic',1)");

        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.ApplyPersonalCloudPairingChoiceAsync(Instance, Device, PersonalCloudPairingChoice.UseCloud, counts));

        Assert.Equal("provider_changes_waiting", refused.Code);
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));
    }

    [Fact]
    public async Task Forgetting_a_cancelled_pairing_removes_the_download_and_keeps_every_task()
    {
        var store = await WaitingForChoiceAsync(editAfterPairing: true);

        await store.ForgetPersonalCloudPairingAsync(Instance, Device);

        Assert.Null(await store.GetPersonalCloudPairingComparisonAsync(Instance, Device));
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM personal_cloud_workspace_bootstraps"));
        Assert.Equal("Edited after pairing", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.NotNull(await store.GetTaskAsync("task_only_here"));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    /// <summary>
    /// Here: task_test (also in the cloud), task_only_here, and task_local_source from Todoist, which the cloud has
    /// as task_cloud_source. The cloud also has task_cloud_only.
    /// </summary>
    private async Task<SqliteTaskStore> WaitingForChoiceAsync(bool editAfterPairing = false)
    {
        var store = await StoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_test", Title = "Example here" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_only_here", Title = "Only here" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_local_source", Title = "From Todoist", SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default", SourceExternalId = "synthetic_external",
        });
        await ExecuteAsync(store, """
            INSERT INTO provider_source_items(id,integration_id,provider_connection_id,external_id,provider_task_id,title,adoption_state,adopted_task_id)
              VALUES('source_pairing','todoist','todoist_default','synthetic_external','synthetic_provider','From Todoist','adopted','task_local_source');
            """);
        await store.BeginPersonalCloudInitialSyncAsync(Instance, Device);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        if (editAfterPairing)
            await new TaskApplicationService(store, () => Connection).UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = "task_test", Title = OptionalValue<string?>.Set("Edited after pairing"),
            });
        var source = System.Text.Json.JsonDocument.Parse(PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new TaskItem
        {
            Title = "From Todoist", SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic_external", Priority = 2,
        })!)).RootElement.Clone();
        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => BootstrapAsync(store, paged: true, 9,
        [
            PersonalCloudWorkspaceTests.TaskRecord(),
            PersonalCloudWorkspaceTests.TaskRecord("task_cloud_only"),
            With(PersonalCloudWorkspaceTests.TaskRecord("task_cloud_source"), ("source", source)),
        ]));
        Assert.True(refused.Code == "pairing_choice_required", refused.Code + ": " + refused.Message);
        return store;
    }

    private static object With(object value, params (string Name, object? Value)[] fields)
    {
        using var document = System.Text.Json.JsonDocument.Parse(PersonalCloudK0Codec.Serialize(value));
        var result = document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value.Clone());
        foreach (var (name, field) in fields) result[name] = field;
        return result;
    }

    private static async Task ExecuteAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand(); command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand(); command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}
