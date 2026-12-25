using System.Net.Http.Json;
using System.Text.Json;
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
