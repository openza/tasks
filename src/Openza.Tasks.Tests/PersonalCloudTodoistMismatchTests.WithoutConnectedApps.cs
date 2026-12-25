using System.Net.Http.Json;
using System.Text.Json;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>Against the real Worker: a computer paired without access to connected apps adds a Todoist task.</summary>
public sealed partial class PersonalCloudTodoistMismatchTests
{
    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Todoist_task_added_on_a_computer_without_connected_apps_access_waits_there_and_the_rest_syncs()
    {
        var id = $"no-access-{Guid.NewGuid():N}";
        _todoist.Add(id, "Synthetic " + id);
        var summary = await new TaskSyncEngine(_other.Store).SyncAsync(_todoist.Provider);
        Assert.True(summary.Success, summary.Error);
        var source = Assert.Single(await _other.Store.GetProviderSourceItemsAsync(IntegrationIds.Todoist), item => item.ExternalId == id);
        var held = (await _other.Store.AdoptProviderSourceItemAsync(source.Id))!;
        // As each Personal Cloud sync in the app does.
        await _other.Store.StageUnpublishedTasksForPersonalCloudAsync(_other.Profile.InstanceId, _other.Profile.DeviceId);
        var plain = await _other.Service.CreateTaskAsync(new() { Title = "Synthetic plain " + id });

        // Before the fix this refused every upload from this computer.
        await _other.SyncAsync();
        await _other.SyncAsync();

        var web = (await _web.GetFromJsonAsync<JsonElement>("/v1/tasks")).GetProperty("tasks").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray();
        Assert.Contains(plain.Id, web);
        Assert.DoesNotContain(held.Id, web);
        var line = SqliteTaskStore.DescribeHeldForConnectedApps(await _other.Store.GetHeldForConnectedAppsAsync(_other.Profile.InstanceId));
        Assert.StartsWith("1 Todoist task stays on this computer.", line);
        Assert.DoesNotContain(await _other.Store.GetPersonalCloudTaskConflictsAsync(_other.Profile.InstanceId), conflict => conflict.TaskId == plain.Id);
        Assert.Empty(_todoist.Writes);
    }
}

public sealed partial class PersonalCloudTodoistMismatchTests
{
    [LocalWorkerTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Same_Todoist_task_added_by_a_computer_with_access_while_another_holds_it(bool editedWhileHeld)
    {
        var id = $"both-{editedWhileHeld}-{Guid.NewGuid():N}";
        _todoist.Add(id, "Synthetic " + id);
        Assert.True((await new TaskSyncEngine(_other.Store).SyncAsync(_todoist.Provider)).Success);
        var source = Assert.Single(await _other.Store.GetProviderSourceItemsAsync(IntegrationIds.Todoist), item => item.ExternalId == id);
        var held = (await _other.Store.AdoptProviderSourceItemAsync(source.Id))!;
        await _other.Store.StageUnpublishedTasksForPersonalCloudAsync(_other.Profile.InstanceId, _other.Profile.DeviceId);
        await _other.SyncAsync();
        if (editedWhileHeld)
        {
            await _other.Service.UpdateTaskAsync(new() { TaskId = held.Id, Notes = OptionalValue<string?>.Set("Synthetic note typed while held") });
            await _other.SyncAsync();
        }

        var heldBefore = (await _other.Store.GetHeldForConnectedAppsAsync(_other.Profile.InstanceId)).Count;
        var linked = await AdoptAsync(id, add: false);
        await _other.SyncAsync();
        await _other.SyncAsync();

        var onOther = (await _other.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }))
            .Where(task => task.Title == "Synthetic " + id).Select(task => task.Id).Order().ToArray();
        var heldAfter = (await _other.Store.GetHeldForConnectedAppsAsync(_other.Profile.InstanceId)).Count;
        if (editedWhileHeld)
        {
            // Nothing typed on this computer is dropped: both copies stay, and the held one keeps its note.
            Assert.Equal(new[] { held.Id, linked.Id }.Order().ToArray(), onOther);
            Assert.Equal("Synthetic note typed while held", (await _other.Store.GetTaskAsync(held.Id))!.Notes);
            Assert.Equal(heldBefore, heldAfter);
        }
        else
        {
            Assert.Equal([linked.Id], onOther);
            Assert.Equal(heldBefore - 1, heldAfter);
            Assert.Equal(ProviderSourceAdoptionStates.NotAdopted,
                Assert.Single(await _other.Store.GetProviderSourceItemsAsync(IntegrationIds.Todoist), item => item.ExternalId == id).AdoptionState);
        }
        Assert.Empty(await _other.Store.GetPendingPersonalCloudOutboxAsync(_other.Profile.InstanceId, _other.Profile.DeviceId));
        Assert.Equal(1, (await _web.GetFromJsonAsync<JsonElement>("/v1/tasks")).GetProperty("tasks").EnumerateArray()
            .Count(item => item.GetProperty("title").GetString() == "Synthetic " + id));
        Assert.Empty(_todoist.Writes);
    }
}
