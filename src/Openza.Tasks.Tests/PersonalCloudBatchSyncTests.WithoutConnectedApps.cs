using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class PersonalCloudBatchSyncTests
{
    // A computer paired without access to connected apps may still have Todoist connected itself. A Todoist task
    // added to Openza there stays on that computer, and its other changes still reach the cloud.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Todoist_task_added_without_connected_apps_access_waits_and_later_uploads_continue(bool batch)
    {
        var (store, client, handler) = await CreateWithTodoistTaskAsync(batch);

        for (var pass = 0; pass < 2; pass++)
            Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Contains(handler.Envelopes, json => json.Contains("local_after_todoist"));
        Assert.DoesNotContain(handler.Envelopes, json => json.Contains("added_from_todoist"));
        Assert.Equal(0, handler.RefusedForPermission);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Empty(await store.GetPersonalCloudPersistedFailuresAsync(Instance, Device));
        Assert.Equal([IntegrationIds.Todoist], await store.GetHeldForConnectedAppsAsync(Instance));
        Assert.NotNull(await store.GetTaskAsync("added_from_todoist"));
    }

    [Fact]
    public async Task Later_changes_to_a_held_Todoist_task_wait_with_it()
    {
        var (store, client, handler) = await CreateWithTodoistTaskAsync(batch: true);
        Assert.Null((await client.SyncAsync()).BlockedCode);
        var task = (await store.GetTaskAsync("added_from_todoist"))!;

        await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = "Synthetic note" },
            task.Revision, Instance, Device);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_after_edit", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Contains(handler.Envelopes, json => json.Contains("local_after_edit"));
        Assert.DoesNotContain(handler.Envelopes, json => json.Contains("added_from_todoist"));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("Synthetic note", (await store.GetTaskAsync(task.Id))!.Notes);
        Assert.Single(await store.GetHeldForConnectedAppsAsync(Instance));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Held_Todoist_task_uploads_once_the_computer_has_access_to_connected_apps(bool batch)
    {
        var (store, client, handler) = await CreateWithTodoistTaskAsync(batch);
        Assert.Null((await client.SyncAsync()).BlockedCode);
        var task = (await store.GetTaskAsync("added_from_todoist"))!;
        await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = "Synthetic note" },
            task.Revision, Instance, Device);

        // Paired again with access to connected apps: a new sign-in.
        handler.WithoutProviderBridge = false;
        client = await CreateClientAsync(store, handler);
        Assert.Null((await client.SyncAsync()).BlockedCode);

        var create = Assert.Single(handler.Envelopes, json => json.Contains("added_from_todoist") && json.Contains("task.createRich"));
        Assert.Contains("Synthetic note", create);
        Assert.Empty(await store.GetHeldForConnectedAppsAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    // The sign-in can be older than a change to the computer's access. The cloud's refusal must not stop other uploads.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cloud_refusal_for_connected_apps_access_holds_the_task_even_when_the_sign_in_claims_access(bool batch)
    {
        var (store, client, handler) = await CreateWithTodoistTaskAsync(batch);
        handler.TokenClaimsProviderBridge = true;

        for (var pass = 0; pass < 2; pass++)
            Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.True(handler.RefusedForPermission > 0);
        Assert.Contains(handler.Envelopes, json => json.Contains("local_after_todoist"));
        Assert.DoesNotContain(handler.Envelopes, json => json.Contains("added_from_todoist"));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Single(await store.GetHeldForConnectedAppsAsync(Instance));
    }

    [Fact]
    public void Held_tasks_notice_names_the_app_and_count_in_plain_words()
    {
        Assert.Null(SqliteTaskStore.DescribeHeldForConnectedApps([]));
        Assert.Equal("1 Todoist task stays on this computer. Only a computer with access to connected apps can add it to Personal Cloud.",
            SqliteTaskStore.DescribeHeldForConnectedApps([IntegrationIds.Todoist]));
        Assert.Equal("2 Todoist tasks stay on this computer. Only a computer with access to connected apps can add them to Personal Cloud.",
            SqliteTaskStore.DescribeHeldForConnectedApps([IntegrationIds.Todoist, IntegrationIds.Todoist]));
        Assert.Equal("2 tasks from connected apps stay on this computer. Only a computer with access to connected apps can add them to Personal Cloud.",
            SqliteTaskStore.DescribeHeldForConnectedApps([IntegrationIds.Todoist, IntegrationIds.MicrosoftToDo]));
    }

    private async Task<(SqliteTaskStore Store, Openza.Tasks.Core.PersonalCloud.PersonalCloudSyncClient Client, Handler Handler)> CreateWithTodoistTaskAsync(bool batch)
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch);
        handler.WithoutProviderBridge = true;
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "added_from_todoist", Title = "Synthetic from Todoist", SpaceId = SpaceIds.Default,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic_todoist_1", SourceProviderTaskId = "synthetic_todoist_1",
        });
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_after_todoist", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        return (store, client, handler);
    }
}
