using System.Net.Http.Json;
using System.Text.Json;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>Openza repeats on tasks that Todoist completed or lost, and what the cloud receives.</summary>
public sealed partial class PersonalCloudTodoistMismatchTests
{
    private static readonly string Daily = RepeatRule.Daily().ToString();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Todoist_completion_of_a_task_with_an_Openza_rule_reaches_the_cloud_without_a_next_round()
    {
        var task = await AdoptAsync("rule-done");
        await OnWebAsync(task.Id, "task.patch", _ => new { fields = new { recurrenceRule = Daily } });
        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();
        Assert.Equal(Daily, (await _linked.Store.GetTaskAsync(task.Id))!.RecurrenceRule);
        _todoist.Items["rule-done"].CompletedAt = DateTimeOffset.UtcNow;

        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();
        await _other.SyncAsync();
        await _linked.SyncAllAsync(_todoist);

        await AssertRoundsAsync(task.Id, "rule-done", completed: 1, open: 0);
        Assert.Equal(Daily, (await WebTaskAsync(task.Id)).GetProperty("recurrenceRule").GetString());
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Kept_task_repeats_in_Openza_on_every_computer(bool linkWaits, bool syncWhileWaiting)
    {
        var id = $"rule-kept-{linkWaits}-{syncWhileWaiting}";
        var task = await LoseRepeatingAsync(id);
        _linked.Transport.SourceUnlinkIsBusy = linkWaits;
        try
        {
            var kept = (await _linked.Service.KeepMissingProviderTaskAsync(task.Id))!;
            // Todoist's "every day" carries over as the same Openza repeat.
            Assert.Equal(Daily, kept.RecurrenceRule);
            if (syncWhileWaiting) await _linked.Client.SyncAsync();
            await RepeatDailyAsync(task.Id);
            if (syncWhileWaiting) await _linked.Client.SyncAsync();
            await _linked.Service.SetCompletedAsync(task.Id, true);
            await _linked.Client.SyncAsync();
        }
        finally { _linked.Transport.SourceUnlinkIsBusy = false; }
        await _linked.SyncAsync();
        await _linked.SyncAsync();
        await AssertRoundsAsync(task.Id, id, completed: 1, open: 1);
        var web = await WebTaskAsync(task.Id);
        Assert.Equal((JsonValueKind.Null, Daily), (web.GetProperty("source").ValueKind, web.GetProperty("recurrenceRule").GetString()));
        Assert.Equal(Daily, (await WebTaskAsync(TaskApplicationService.NextRoundId(task.Id))).GetProperty("recurrenceRule").GetString());

        // Undo of the finish takes the next round back everywhere.
        await _linked.Service.SetCompletedAsync(task.Id, false);
        await _linked.SyncAllAsync(_todoist);
        await AssertRoundsAsync(task.Id, id, completed: 0, open: 1);
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Undo_of_a_deleted_repeating_task_keeps_one_task_with_its_rule(bool linkWaits)
    {
        var id = $"rule-undo-{linkWaits}";
        var task = await LoseRepeatingAsync(id);
        _linked.Transport.SourceUnlinkIsBusy = linkWaits;
        try
        {
            await _linked.Service.KeepMissingProviderTaskAsync(task.Id);
            await _linked.Service.DeleteTaskFromSnapshotAsync(await RepeatDailyAsync(task.Id));
            await _linked.Client.SyncAsync();
            await _linked.Service.RestoreRecentlyDeletedTaskAsync(task.Id);
            await _linked.Client.SyncAsync();
        }
        finally { _linked.Transport.SourceUnlinkIsBusy = false; }
        await _linked.SyncAsync();
        await AssertRoundsAsync(task.Id, id, completed: 0, open: 1);
        Assert.Equal(Daily, (await WebTaskAsync(task.Id)).GetProperty("recurrenceRule").GetString());

        await _linked.Service.SetCompletedAsync(task.Id, true);
        await _linked.SyncAllAsync(_todoist);
        await AssertRoundsAsync(task.Id, id, completed: 1, open: 1);
        Assert.Empty(_todoist.Writes);
    }

    /// <summary>A task that repeated in Todoist and was deleted there.</summary>
    private async Task<TaskItem> LoseRepeatingAsync(string id)
    {
        var item = _todoist.Add(id, "Synthetic " + id); item.Repeats = "every day"; item.DueDate = Today.ToString("yyyy-MM-dd");
        var task = await AdoptAsync(id, add: false);
        item.Deleted = true;
        await _linked.SyncAllAsync(_todoist);
        return task;
    }

    private Task<TaskItem> RepeatDailyAsync(string taskId) => _linked.Service.UpdateTaskAsync(new UpdateTaskRequest
    {
        TaskId = taskId, PlannedOn = OptionalValue<DateOnly?>.Set(Today), RecurrenceRule = OptionalValue<string?>.Set(Daily),
    });

    /// <summary>The same rounds on this computer, on Web and on the other computer, without a conflict.</summary>
    private async Task AssertRoundsAsync(string taskId, string id, int completed, int open)
    {
        await _other.SyncAsync();
        var web = (await _web.GetFromJsonAsync<JsonElement>("/v1/tasks")).GetProperty("tasks").EnumerateArray()
            .Where(item => item.GetProperty("title").GetString() == "Synthetic " + id).Select(item => item.GetProperty("completionState").GetString()).ToArray();
        Assert.Equal((completed, open), (web.Count(state => state == "completed"), web.Count(state => state == "open")));
        foreach (var desktop in new[] { _linked, _other })
        {
            var rounds = (await desktop.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Where(item => item.Title == "Synthetic " + id).ToArray();
            Assert.Contains(rounds, item => item.Id == taskId);
            Assert.Equal((completed, open), (rounds.Count(item => item.IsCompleted), rounds.Count(item => item.IsOpen)));
            Assert.Empty(await desktop.Store.GetPersonalCloudTaskConflictsAsync(desktop.Profile.InstanceId));
        }
        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId), request => request.TaskId == taskId);
    }
}

public sealed partial class PersonalCloudTodoistMismatchTests
{
    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Leaving_Microsoft_To_Do_unlinks_a_repeating_task_and_every_computer_keeps_the_repeat()
    {
        var source = new ProviderSourceItem
        {
            Id = "mstodo_leave", ExternalId = "mstodo_leave", IntegrationId = IntegrationIds.MicrosoftToDo,
            ProviderConnectionId = "mstodo_default", Title = "Synthetic leave", RecurrenceRule = Daily,
            DeadlineOn = Today, SnapshotJson = "{}",
        };
        await _linked.Store.UpsertProviderSourceItemAsync(source);
        var task = (await _linked.Store.AdoptProviderSourceItemAsync(source.Id))!;
        await _linked.Store.StageUnpublishedTasksForPersonalCloudAsync(_linked.Profile.InstanceId, _linked.Profile.DeviceId);
        await _linked.SyncAsync();
        await _other.SyncAsync();
        Assert.Equal(IntegrationIds.MicrosoftToDo, (await _other.Store.GetTaskAsync(task.Id))!.SourceIntegrationId);
        // The other computer also has To Do connected and knows the item as this task.
        var there = source with { AdoptionState = ProviderSourceAdoptionStates.Adopted, AdoptedTaskId = task.Id };
        await _other.Store.UpsertProviderSourceItemAsync(there);

        Assert.Equal(1, await _linked.Service.TakeOverMicrosoftToDoRepeatsAsync());
        await _linked.SyncAsync();
        await _other.SyncAsync();

        var web = await WebTaskAsync(task.Id);
        Assert.Equal((JsonValueKind.Null, Daily), (web.GetProperty("source").ValueKind, web.GetProperty("recurrenceRule").GetString()));
        var other = (await _other.Store.GetTaskAsync(task.Id))!;
        Assert.Equal((Daily, (string?)null), (other.RecurrenceRule, other.SourceIntegrationId));
        Assert.True(TaskApplicationService.HasOpenzaRepeat(other));
        // Its next To Do sync must not link the task again.
        await _other.Store.UpsertProviderSourceItemAsync(there with { AdoptionState = ProviderSourceAdoptionStates.NotAdopted, AdoptedTaskId = null });
        await _other.SyncAsync();
        Assert.Null((await _other.Store.GetTaskAsync(task.Id))!.SourceIntegrationId);

        await _linked.Service.SetCompletedAsync(task.Id, true);
        await _linked.SyncAsync();
        await _linked.SyncAsync();
        await AssertRoundsAsync(task.Id, "leave", completed: 1, open: 1);
    }
}

public sealed partial class PersonalCloudTodoistMismatchTests
{
    [LocalWorkerTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Delete_of_a_linked_task_removes_it_everywhere_in_Openza_and_leaves_the_app_alone(bool syncedFirst)
    {
        var name = $"remove-{syncedFirst}";
        var source = new ProviderSourceItem
        {
            Id = name, ExternalId = name, IntegrationId = IntegrationIds.MicrosoftToDo,
            ProviderConnectionId = "mstodo_default", Title = "Synthetic " + name, SnapshotJson = "{}",
        };
        await _linked.Store.UpsertProviderSourceItemAsync(source);
        var task = (await _linked.Store.AdoptProviderSourceItemAsync(source.Id))!;
        await _linked.Store.StageUnpublishedTasksForPersonalCloudAsync(_linked.Profile.InstanceId, _linked.Profile.DeviceId);
        var there = source with { AdoptionState = ProviderSourceAdoptionStates.Adopted, AdoptedTaskId = task.Id };
        if (syncedFirst)
        {
            await _linked.SyncAsync();
            await _other.SyncAsync();
            await _other.Store.UpsertProviderSourceItemAsync(there);
        }

        await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Store.GetTaskAsync(task.Id))!);
        await _linked.SyncAsync();
        await _linked.SyncAsync();
        await _other.SyncAsync();
        if (syncedFirst) await _other.Store.UpsertProviderSourceItemAsync(there with { AdoptionState = ProviderSourceAdoptionStates.NotAdopted, AdoptedTaskId = null });
        await _other.SyncAsync();
        // The app still lists the item; it is not added again.
        await _linked.Store.UpsertProviderSourceItemAsync(source);
        await _linked.SyncAsync();

        foreach (var desktop in new[] { _linked, _other })
        {
            Assert.DoesNotContain(await desktop.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }), item => item.Title == source.Title);
            Assert.Empty(await desktop.Store.GetPersonalCloudTaskConflictsAsync(desktop.Profile.InstanceId));
        }
        Assert.DoesNotContain((await _web.GetFromJsonAsync<JsonElement>("/v1/tasks")).GetProperty("tasks").EnumerateArray(),
            item => item.GetProperty("title").GetString() == source.Title && item.GetProperty("deletedAt").ValueKind == JsonValueKind.Null);

        await _linked.Service.RestoreRecentlyDeletedTaskAsync(task.Id);
        await _linked.SyncAsync();
        await _other.SyncAsync();
        var restored = (await _other.Store.GetTaskAsync(task.Id))!;
        Assert.Null(restored.SourceIntegrationId);
        Assert.Empty(await _linked.Store.GetPersonalCloudTaskConflictsAsync(_linked.Profile.InstanceId));
    }
}
