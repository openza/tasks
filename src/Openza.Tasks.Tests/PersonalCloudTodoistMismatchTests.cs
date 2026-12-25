using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

// Runs only against the disposable local Worker fixture (scripts/shared-parity-fixture.mjs in the Personal Cloud repository).
public sealed partial class PersonalCloudTodoistMismatchTests(PersonalCloudTodoistMismatchTests.Fixture fixture)
    : IClassFixture<PersonalCloudTodoistMismatchTests.Fixture>
{
    private readonly HttpClient _web = fixture.Web;
    private readonly FakeTodoist _todoist = fixture.Todoist;
    private readonly Desktop _linked = fixture.Linked;
    private readonly Desktop _other = fixture.Other;

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Todoist_completion_reaches_every_computer_and_Web_after_one_sync_without_an_echo()
    {
        var task = await AdoptAsync("done");
        await _other.SyncAsync();
        _todoist.Add("done", "Synthetic done").CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();

        Assert.Equal("completed", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Equal(TaskCompletionState.Completed, (await _other.Store.GetTaskAsync(task.Id))!.CompletionState);
        for (var pass = 0; pass < 2; pass++) await _linked.SyncAllAsync(_todoist);
        Assert.Empty(_todoist.Writes);
        Assert.Empty(await _linked.Store.GetPersonalCloudProviderCommandsAsync(_linked.Profile.InstanceId));

        // Reopened in Todoist later: open everywhere again.
        await Task.Delay(20);
        _todoist.Add("done", "Synthetic done");
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal("open", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Empty(_todoist.Writes);
        await _linked.SyncAllAsync(_todoist);
        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId), request => request.TaskId == task.Id);

        // And completed there once more.
        await Task.Delay(20);
        _todoist.Add("done", "Synthetic done").CompletedAt = DateTimeOffset.UtcNow;
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal("completed", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Task_left_open_in_the_cloud_by_an_earlier_version_is_completed_on_the_next_sync()
    {
        var task = await AdoptAsync("earlier");
        _todoist.Add("earlier", "Synthetic earlier").CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await new TaskSyncEngine(_linked.Store).SyncAsync(_todoist.Provider);
        await _linked.ExecuteAsync("DELETE FROM personal_cloud_provider_observed_reopens");
        Assert.Equal("open", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());

        await _linked.SyncAsync();

        Assert.Equal("completed", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Task_completed_on_Web_and_in_Todoist_settles_without_a_call()
    {
        var task = await AdoptAsync("both");
        await CompleteOnWebAsync(task.Id);
        _todoist.Add("both", "Synthetic both").CompletedAt = DateTimeOffset.UtcNow;

        await _linked.SyncAllAsync(_todoist);

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal("completed", cloud.GetProperty("completionState").GetString());
        Assert.Equal("confirmed", cloud.GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Repeating_occurrence_only_moves_the_date_in_the_cloud()
    {
        var item = _todoist.Add("daily", "Synthetic daily"); item.Repeats = "every day"; item.DueDate = "2026-12-01";
        var task = await AdoptAsync("daily", add: false);
        item.DueDate = "2026-12-02";

        await _linked.SyncAllAsync(_todoist);

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal("open", cloud.GetProperty("completionState").GetString());
        Assert.Equal("2026-12-02", cloud.GetProperty("source").GetProperty("plannedOn").GetString());
        Assert.Equal(new DateOnly(2026, 12, 2), (await _linked.Store.GetTaskAsync(task.Id))!.PlannedOn);
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Request_from_Web_is_settled_when_Todoist_already_completed_or_deleted_the_task()
    {
        var completed = await AdoptAsync("already");
        var gone = await AdoptAsync("gone");
        await CompleteOnWebAsync(completed.Id);
        await CompleteOnWebAsync(gone.Id);
        _todoist.Add("already", "Synthetic already").CompletedAt = DateTimeOffset.UtcNow.AddDays(-120);
        await _linked.SetLastSeenAsync(DateTimeOffset.UtcNow.AddDays(-150));
        _todoist.Add("gone", "Synthetic gone").Deleted = true;

        await _linked.SyncAsync();
        var result = await _linked.Bridge.RunAsync([new(_todoist.Provider, "synthetic-account")]);
        await _linked.SyncAsync();

        Assert.Equal((1, 1), (result.Confirmed, result.Cancelled));
        Assert.Empty(_todoist.Writes);
        Assert.Equal("confirmed", (await WebTaskAsync(completed.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.Equal("cancelled", (await WebTaskAsync(gone.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId),
            request => request.TaskId == completed.Id || request.TaskId == gone.Id);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Dismissed_request_is_cancelled_in_the_cloud()
    {
        var task = await AdoptAsync("dismiss");
        await CompleteOnWebAsync(task.Id);
        await _linked.SyncAsync();

        await _linked.Bridge.DismissAsync(task.Id);
        await _linked.SyncAsync();

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal("cancelled", cloud.GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.Equal("completed", cloud.GetProperty("completionState").GetString());
        await _linked.SyncAllAsync(_todoist);
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Deleted_Todoist_tasks_are_unlinked_or_deleted_in_the_cloud_after_review()
    {
        var kept = await AdoptAsync("kept");
        var deleted = await AdoptAsync("deleted");
        await _other.SyncAsync();
        _todoist.Add("kept", "Synthetic kept").Deleted = true;
        _todoist.Add("deleted", "Synthetic deleted").Deleted = true;
        await _linked.SyncAllAsync(_todoist);
        var missing = (await _linked.Store.GetMissingProviderTasksAsync()).Select(task => task.TaskId).ToArray();
        Assert.Contains(kept.Id, missing);
        Assert.Contains(deleted.Id, missing);
        Assert.Equal(JsonValueKind.Object, (await WebTaskAsync(kept.Id)).GetProperty("source").ValueKind);

        Assert.NotNull(await _linked.Service.KeepMissingProviderTaskAsync(kept.Id));
        // Both choices are made before the next sync: the link must be dropped before the deletion arrives.
        await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Service.KeepMissingProviderTaskAsync(deleted.Id))!);
        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();

        Assert.Equal(JsonValueKind.Null, (await WebTaskAsync(kept.Id)).GetProperty("source").ValueKind);
        Assert.Null((await _other.Store.GetTaskAsync(kept.Id))!.SourceIntegrationId);
        Assert.Contains(await _other.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted }), task => task.Id == deleted.Id);
        foreach (var desktop in new[] { _linked, _other })
            Assert.DoesNotContain(await desktop.Store.GetPersonalCloudTaskConflictsAsync(desktop.Profile.InstanceId),
                conflict => conflict.TaskId == kept.Id || conflict.TaskId == deleted.Id);
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Keeping_a_task_that_repeats_in_Todoist_keeps_it_repeating_in_the_cloud()
    {
        var id = $"repeat-{Guid.NewGuid():N}";
        var item = _todoist.Add(id, "Synthetic " + id);
        item.DueDate = DateOnly.FromDateTime(DateTime.Today).AddDays(3).ToString("yyyy-MM-dd");
        item.Repeats = "every week";
        var task = await AdoptAsync(id, add: false);
        await _other.SyncAsync();
        _todoist.Add(id, "Synthetic " + id).Deleted = true;
        await _linked.SyncAllAsync(_todoist);

        var kept = await _linked.Service.KeepMissingProviderTaskWithRepeatAsync(task.Id);
        Assert.NotNull(kept?.Repeat);
        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal(JsonValueKind.Null, cloud.GetProperty("source").ValueKind);
        Assert.Equal(kept!.Repeat!.ToString(), cloud.GetProperty("recurrenceRule").GetString());
        var other = (await _other.Store.GetTaskAsync(task.Id))!;
        Assert.Null(other.SourceIntegrationId);
        Assert.Equal(kept.Repeat.ToString(), other.RecurrenceRule);
        foreach (var desktop in new[] { _linked, _other })
            Assert.DoesNotContain(await desktop.Store.GetPersonalCloudTaskConflictsAsync(desktop.Profile.InstanceId),
                conflict => conflict.TaskId == task.Id);
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Two_computers_creating_the_same_label_end_with_one()
    {
        var name = $"Errand {Guid.NewGuid():N}";
        foreach (var desktop in new[] { _linked, _other })
        {
            var label = new LabelItem { Id = $"label_{Guid.NewGuid():N}", Name = name, SpaceId = SpaceIds.Default, IntegrationId = IntegrationIds.Local };
            await desktop.Store.UpsertLabelAsync(label);
            await desktop.Store.QueueScopedLabelAsync(label, desktop.Profile, CancellationToken.None);
            await desktop.Store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = $"task_{Guid.NewGuid():N}", Title = name, SpaceId = SpaceIds.Default, Labels = [label] },
                desktop.Profile.InstanceId, desktop.Profile.DeviceId);
        }
        await _linked.SyncAsync();
        await _other.Client.SyncAsync();
        await _other.SyncAsync();
        await _linked.SyncAsync();

        foreach (var desktop in new[] { _linked, _other })
        {
            var label = Assert.Single(await desktop.Store.GetLabelsAsync(), label => label.Name == name);
            var tasks = (await desktop.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox })).Where(task => task.Title == name).ToArray();
            Assert.Equal(2, tasks.Length);
            Assert.All(tasks, task => Assert.Equal(label.Id, Assert.Single(task.Labels).Id));
        }
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Dismissed_reopen_keeps_the_task_open_everywhere_until_Todoist_shows_it_open()
    {
        var task = await AdoptAsync("dismissed-reopen");
        _todoist.Add("dismissed-reopen", "Synthetic dismissed-reopen").CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await _linked.SyncAllAsync(_todoist);
        // The second computer reads the same Todoist account but does not deliver requests.
        await _other.SyncAsync();
        await new TaskSyncEngine(_other.Store).SyncAsync(_todoist.Provider);
        await _other.SyncAsync();
        await OnWebAsync(task.Id, "task.reopen", now => new { reopenedAt = now });
        await _linked.SyncAsync();

        await _linked.Bridge.DismissAsync(task.Id);
        for (var pass = 0; pass < 2; pass++)
        {
            await _linked.SyncAllAsync(_todoist);
            await _other.SyncAsync();
            await new TaskSyncEngine(_other.Store).SyncAsync(_todoist.Provider);
            await _other.SyncAsync();
        }

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal(("open", "cancelled"), (cloud.GetProperty("completionState").GetString(), cloud.GetProperty("externalCommand").GetProperty("state").GetString()));
        foreach (var desktop in new[] { _linked, _other })
            Assert.Equal(TaskCompletionState.Open, (await desktop.Store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Empty(_todoist.Writes);

        // Open in Todoist, then completed there: that completion counts again.
        await Task.Delay(20);
        _todoist.Add("dismissed-reopen", "Synthetic dismissed-reopen");
        await _linked.SyncAllAsync(_todoist);
        await Task.Delay(20);
        _todoist.Add("dismissed-reopen", "Synthetic dismissed-reopen").CompletedAt = DateTimeOffset.UtcNow;
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal("completed", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Another_Todoist_account_leaves_requests_waiting_and_lists_nothing_as_missing()
    {
        var task = await AdoptAsync("account-a");
        await CompleteOnWebAsync(task.Id);
        var missing = (await _linked.Store.GetMissingProviderTasksAsync()).Count;
        _todoist.Account = "synthetic-account-b";
        try
        {
            await _linked.SyncAllAsync(_todoist);
            Assert.Equal(missing, (await _linked.Store.GetMissingProviderTasksAsync()).Count);
            Assert.Equal("pending_desktop", (await WebTaskAsync(task.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        }
        finally { _todoist.Account = "synthetic-account-a"; }
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal("confirmed", (await WebTaskAsync(task.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.Equal(["/tasks/account-a/close"], _todoist.Writes);
        _todoist.Writes.Clear();
    }

    [LocalWorkerTheory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Deleted_task_that_was_linked_comes_back_with_Undo(bool olderWorker, bool syncBeforeUndo, bool syncAfterKeeping)
    {
        var id = $"undo-{olderWorker}-{syncBeforeUndo}-{syncAfterKeeping}";
        var task = await AdoptAsync(id);
        _todoist.Add(id, "Synthetic " + id).Deleted = true;
        await _linked.SyncAllAsync(_todoist);
        _linked.Transport.HidesSourceUnlink = olderWorker;
        try
        {
            await _linked.Service.KeepMissingProviderTaskAsync(task.Id);
            if (syncAfterKeeping) Assert.Null((await _linked.Client.SyncAsync()).BlockedCode);
            await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Store.GetTaskAsync(task.Id))!);
            if (syncBeforeUndo) await SyncOnceAsync();
            await _linked.Service.RestoreRecentlyDeletedTaskAsync(task.Id);
            await SyncOnceAsync();
        }
        finally { _linked.Transport.HidesSourceUnlink = false; }
        Assert.Equal("Synthetic " + id, (await _linked.Store.GetTaskAsync(task.Id))?.Title);
        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();
        Assert.Equal(JsonValueKind.Null, (await WebTaskAsync(task.Id)).GetProperty("source").ValueKind);

        async Task SyncOnceAsync() => Assert.Equal(olderWorker ? "upgrade_required" : null, (await _linked.Client.SyncAsync()).BlockedCode);

        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudTaskConflictsAsync(_linked.Profile.InstanceId), conflict => conflict.TaskId == task.Id);
        foreach (var desktop in new[] { _linked, _other })
            Assert.Contains(await desktop.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }), item => item.Title == "Synthetic " + id);
    }

    [LocalWorkerTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Task_with_an_unfinished_request_survives_delete_and_Undo_and_is_released_by_the_computer_that_sent_it(bool syncAfterKeeping, bool syncBeforeUndo)
    {
        var id = $"busy-{syncAfterKeeping}-{syncBeforeUndo}";
        var task = await UncertainRequestAsync(_linked, id);
        _todoist.Items[id].Deleted = true;
        Assert.True((await new TaskSyncEngine(_linked.Store).SyncAsync(_todoist.Provider)).Success);
        await _linked.Service.KeepMissingProviderTaskAsync(task.Id);
        if (syncAfterKeeping) Assert.Null((await _linked.Client.SyncAsync()).BlockedCode);
        await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Store.GetTaskAsync(task.Id))!);
        var behind = await _linked.Service.CreateTaskAsync(new CreateTaskRequest { Title = "Synthetic behind " + id });
        var waiting = new List<(string? Code, string? Shown)>();
        if (syncBeforeUndo) await SyncWhileWaitingAsync();
        await _linked.Service.RestoreRecentlyDeletedTaskAsync(task.Id);
        await SyncWhileWaitingAsync();
        Assert.Equal("Synthetic behind " + id, (await WebTaskAsync(behind.Id)).GetProperty("title").GetString());

        // Todoist does not have the task any more, so this computer can end its own request, even without asking Todoist.
        await _linked.Bridge.RunAsync([]);
        await _linked.SyncAsync();
        await AssertReleasedAsync(task.Id, "Synthetic " + id);
        Assert.Empty(_todoist.Writes);
        Assert.All(waiting, item =>
        {
            Assert.Equal(PersonalCloudSyncResult.TaskLinkWaitingCode, item.Code);
            Assert.Contains("next sync", item.Shown);
        });

        async Task SyncWhileWaitingAsync()
        {
            var code = (await _linked.Client.SyncAsync()).BlockedCode;
            waiting.Add((code, (await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId)).FirstOrDefault(request => request.TaskId == task.Id)?.Status));
        }
    }

    [LocalWorkerTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Cloud_that_does_not_let_this_computer_unlink_holds_only_that_task(bool syncAfterKeeping)
    {
        var id = $"refused-{syncAfterKeeping}";
        var task = await AdoptAsync(id);
        _todoist.Items[id].Deleted = true;
        await _linked.SyncAllAsync(_todoist);
        _linked.Transport.RefusesSourceUnlink = true;
        try
        {
            await _linked.Service.KeepMissingProviderTaskAsync(task.Id);
            if (syncAfterKeeping) Assert.Null((await _linked.Client.SyncAsync()).BlockedCode);
            await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Store.GetTaskAsync(task.Id))!);
            var behind = await _linked.Service.CreateTaskAsync(new CreateTaskRequest { Title = "Synthetic behind " + id });
            Assert.Equal(PersonalCloudSyncResult.TaskLinkWaitingCode, (await _linked.Client.SyncAsync()).BlockedCode);
            Assert.Equal("Synthetic behind " + id, (await WebTaskAsync(behind.Id)).GetProperty("title").GetString());
            Assert.Equal(new(0, 2) { HeldForTaskLink = 2 }, await _linked.Store.GetPersonalCloudWaitingChangesAsync(_linked.Profile.InstanceId, _linked.Profile.DeviceId));
            await _linked.Service.RestoreRecentlyDeletedTaskAsync(task.Id);
            Assert.Equal(PersonalCloudSyncResult.TaskLinkWaitingCode, (await _linked.Client.SyncAsync()).BlockedCode);
        }
        finally { _linked.Transport.RefusesSourceUnlink = false; }
        await _linked.SyncAsync();
        await AssertReleasedAsync(task.Id, "Synthetic " + id);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Unfinished_request_for_a_task_that_Todoist_deleted_is_ended_by_the_next_sync()
    {
        var task = await UncertainRequestAsync(_linked, "busy-gone");
        _todoist.Items["busy-gone"].Deleted = true;
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal("rejected", (await WebTaskAsync(task.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        await _linked.Service.KeepMissingProviderTaskAsync(task.Id);
        await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Store.GetTaskAsync(task.Id))!);
        await _linked.SyncAsync();
        await _linked.Service.RestoreRecentlyDeletedTaskAsync(task.Id);
        await _linked.SyncAsync();
        await AssertReleasedAsync(task.Id, "Synthetic busy-gone");
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Unfinished_request_of_a_lost_computer_holds_the_task_until_the_owner_reconciles_it()
    {
        const string id = "busy-lost";
        var lost = await fixture.ConnectAsync("lost.db", bridge: true);
        var task = await UncertainRequestAsync(lost, id);
        _todoist.Items[id].Deleted = true;
        await _linked.SyncAllAsync(_todoist);
        await _linked.Service.KeepMissingProviderTaskAsync(task.Id);
        await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Store.GetTaskAsync(task.Id))!);
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Equal(PersonalCloudSyncResult.TaskLinkWaitingCode, (await _linked.Client.SyncAsync()).BlockedCode);
            await _linked.Bridge.RunAsync([new(_todoist.Provider, "synthetic-account")]);
        }
        Assert.Contains("on another computer", Assert.Single(await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId),
            request => request.TaskId == task.Id).Status);

        using (var revoked = await _web.PostAsJsonAsync($"/auth/devices/{lost.Profile.DeviceId}/revoke", new { })) revoked.EnsureSuccessStatusCode();
        var deliveries = await _web.GetFromJsonAsync<JsonElement>("/auth/provider-deliveries");
        var claim = deliveries.GetProperty("deliveries").EnumerateArray().Single(item => item.GetProperty("taskId").GetString() == task.Id).GetProperty("claimId").GetString();
        using (var reconciled = await _web.PostAsJsonAsync("/auth/provider-deliveries/reconcile", new { claimId = claim, deliveryHostStopped = true, providerStateChecked = true }))
            reconciled.EnsureSuccessStatusCode();
        await _linked.SyncAsync();
        await _linked.Service.RestoreRecentlyDeletedTaskAsync(task.Id);
        await _linked.SyncAsync();
        await AssertReleasedAsync(task.Id, "Synthetic " + id);
    }

    // Completed on Web; the computer sent it to Todoist and got no clear answer.
    private async Task<TaskItem> UncertainRequestAsync(Desktop sender, string id)
    {
        var task = await AdoptAsync(id);
        await sender.SyncAsync();
        await CompleteOnWebAsync(task.Id);
        _todoist.WriteFailure = System.Net.HttpStatusCode.InternalServerError;
        try { await sender.SyncAllAsync(_todoist); }
        finally { _todoist.WriteFailure = null; }
        Assert.Single(_todoist.Writes);
        _todoist.Writes.Clear();
        Assert.Equal("pending_desktop", (await WebTaskAsync(task.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        await _linked.SyncAsync();
        return task;
    }

    private async Task AssertReleasedAsync(string taskId, string title)
    {
        var web = await WebTaskAsync(taskId);
        Assert.Equal((title, JsonValueKind.Null), (web.GetProperty("title").GetString(), web.GetProperty("source").ValueKind));
        Assert.Equal(title, (await _linked.Store.GetTaskAsync(taskId))?.Title);
        await _other.SyncAsync();
        Assert.Contains(await _other.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }), item => item.Id == taskId);
        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudTaskConflictsAsync(_linked.Profile.InstanceId), conflict => conflict.TaskId == taskId);
        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId), request => request.TaskId == taskId);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Duplicate_new_label_keeps_a_Space_chosen_later_and_frees_the_uploads_behind_it()
    {
        var name = $"Errand {Guid.NewGuid():N}";
        await NewLabelAsync(_linked, name, SpaceIds.Default);
        await _linked.SyncAsync();
        var space = await NewSpaceAsync();
        var mine = await NewLabelAsync(_other, name, SpaceIds.Default);
        await _other.Store.ChangeLabelScopeAsync(mine with { SpaceId = space }, force: true, cloud: _other.Profile);
        var behind = $"task_{Guid.NewGuid():N}";
        await _other.Store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = behind, Title = name, SpaceId = space, Labels = [mine with { SpaceId = space }] },
            _other.Profile.InstanceId, _other.Profile.DeviceId);

        await _other.SyncAsync();
        await _linked.SyncAsync();

        foreach (var desktop in new[] { _linked, _other })
        {
            Assert.Equal(space, Assert.Single(await desktop.Store.GetLabelsAsync(), label => label.Name == name).SpaceId);
            Assert.Equal(name, Assert.Single((await desktop.Store.GetTaskAsync(behind))!.Labels).Name);
        }
        Assert.Empty(await _other.Store.GetSyncNoticesAsync());
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Label_clashes_that_cannot_be_joined_are_settled_and_reported()
    {
        var name = $"Errand {Guid.NewGuid():N}";
        var space = await NewSpaceAsync();
        await NewLabelAsync(_linked, name, space);
        await _linked.SyncAsync();

        // A new label for all Spaces, brought by a scoped upload and by a task.
        var all = await NewLabelAsync(_other, name, null);
        var first = $"task_{Guid.NewGuid():N}";
        await _other.Store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = first, Title = name, SpaceId = SpaceIds.Default, Labels = [all] },
            _other.Profile.InstanceId, _other.Profile.DeviceId);
        await _other.SyncAsync();
        Assert.Equal((all.Id, name + " (2)"), (await _other.Store.GetTaskAsync(first))!.Labels.Select(label => (label.Id, label.Name)).Single());
        Assert.Single(await _other.Store.GetSyncNoticesAsync(), notice => notice.Message.Contains(name + " (2)"));

        // A task that brings a new label of a name the cloud already has for all Spaces.
        var shared = name + " shared";
        await NewLabelAsync(_linked, shared, null);
        await _linked.SyncAsync();
        var embedded = new LabelItem { Id = $"label_{Guid.NewGuid():N}", Name = shared, IntegrationId = IntegrationIds.Local };
        await _other.Store.UpsertLabelAsync(embedded);
        var second = $"task_{Guid.NewGuid():N}";
        await _other.Store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = second, Title = name, SpaceId = space, Labels = [embedded] },
            _other.Profile.InstanceId, _other.Profile.DeviceId);
        await _other.SyncAsync();
        Assert.Empty(await _other.Store.GetPersonalCloudTaskConflictsAsync(_other.Profile.InstanceId));
        Assert.Equal(Assert.Single(await _linked.Store.GetLabelsAsync(), label => label.Name == shared).Id, Assert.Single((await _other.Store.GetTaskAsync(second))!.Labels).Id);

        // Moving an existing label to a Space where another computer has just made one of that name.
        var moving = name + " moving";
        var existing = await NewLabelAsync(_other, moving, SpaceIds.Default);
        var third = $"task_{Guid.NewGuid():N}";
        await _other.Store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = third, Title = name, SpaceId = SpaceIds.Default, Labels = [existing] },
            _other.Profile.InstanceId, _other.Profile.DeviceId);
        await _other.SyncAsync();
        await NewLabelAsync(_linked, moving, space);
        await _linked.Client.SyncAsync();
        await _other.Store.ChangeLabelScopeAsync(existing with { SpaceId = space }, force: true, cloud: _other.Profile);
        await _other.Service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = third, Title = OptionalValue<string?>.Set(name + " edited") });
        await _other.SyncAsync();
        Assert.Equal((existing.Id, SpaceIds.Default), (await _other.Store.GetTaskAsync(third))!.Labels.Select(label => (label.Id, label.SpaceId)).Single());
        Assert.Equal(name + " edited", (await WebTaskAsync(third)).GetProperty("title").GetString());
        Assert.Empty(await _other.Store.GetPersonalCloudTaskConflictsAsync(_other.Profile.InstanceId));
        Assert.Single(await _other.Store.GetSyncNoticesAsync(), notice => notice.Message.Contains($"“{moving}”"));
        foreach (var notice in await _other.Store.GetSyncNoticesAsync()) await _other.Store.DismissSyncNoticeAsync(notice.Id);
    }

    private static async Task<LabelItem> NewLabelAsync(Desktop desktop, string name, string? spaceId)
    {
        var label = new LabelItem { Id = $"label_{Guid.NewGuid():N}", Name = name, SpaceId = spaceId, IntegrationId = IntegrationIds.Local };
        await desktop.Store.UpsertLabelAsync(label);
        await desktop.Store.QueueScopedLabelAsync(label, desktop.Profile, CancellationToken.None);
        return label;
    }

    private async Task<string> NewSpaceAsync()
    {
        var space = await _linked.Service.CreateSpaceAsync($"Synthetic {Guid.NewGuid():N}");
        await _linked.SyncAsync();
        await _other.SyncAsync();
        return space.Id;
    }

    private async Task<TaskItem> AdoptAsync(string id, bool add = true)
    {
        if (add) _todoist.Add(id, "Synthetic " + id);
        await _linked.SyncAllAsync(_todoist);
        var source = Assert.Single(await _linked.Store.GetProviderSourceItemsAsync(IntegrationIds.Todoist), item => item.ExternalId == id);
        var task = (await _linked.Store.AdoptProviderSourceItemAsync(source.Id))!;
        await _linked.Store.StageUnpublishedTasksForPersonalCloudAsync(_linked.Profile.InstanceId, _linked.Profile.DeviceId);
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal(JsonValueKind.Object, (await WebTaskAsync(task.Id)).GetProperty("source").ValueKind);
        return task;
    }

    private async Task<JsonElement> WebTaskAsync(string id)
    {
        var payload = await _web.GetFromJsonAsync<JsonElement>("/v1/tasks");
        return payload.GetProperty("tasks").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id).Clone();
    }

    private Task CompleteOnWebAsync(string id) => OnWebAsync(id, "task.complete", now => new { completedAt = now });

    private async Task OnWebAsync(string id, string operation, Func<string, object> payload)
    {
        var now = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow);
        using var response = await _web.PostAsJsonAsync("/v1/tasks/mutations", new
        {
            protocolVersion = 1, product = "tasks", instanceId = _linked.Profile.InstanceId, deviceId = fixture.WebActor, deviceSequence = ++fixture.WebSequence,
            mutationId = $"mutation_{Guid.NewGuid():N}", operation, entityId = id,
            baseEntityVersion = (await WebTaskAsync(id)).GetProperty("entityVersion").GetInt64(), payload = payload(now), clientCreatedAt = now,
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-todoist-mismatch", Guid.NewGuid().ToString("N"));
        public HttpClient Web { get; } = new();
        internal FakeTodoist Todoist { get; } = new();
        public string WebActor { get; } = $"web_{Guid.NewGuid():N}";
        public long WebSequence;
        internal Desktop Linked { get; private set; } = null!;
        internal Desktop Other { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            if (Environment.GetEnvironmentVariable("OPENZA_SHARED_ACCEPTANCE_ORIGIN") is not { Length: > 0 } value) return;
            var origin = new Uri(value);
            Assert.True(origin.IsLoopback && origin.Scheme == "http");
            Directory.CreateDirectory(_directory);
            Web.BaseAddress = origin;
            Assert.Equal("openza-shared-parity", (await Web.GetFromJsonAsync<JsonElement>("/__synthetic-fixture")).GetProperty("fixture").GetString());
            Web.DefaultRequestHeaders.Add("Origin", "https://personal-cloud.local");
            Web.DefaultRequestHeaders.Add("x-openza-csrf", "synthetic-csrf");
            Linked = await ConnectAsync("linked.db", bridge: true);
            Other = await ConnectAsync("other.db", bridge: false);
        }

        public Task DisposeAsync()
        {
            Web.Dispose();
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(_directory);
            return Task.CompletedTask;
        }

        internal async Task<Desktop> ConnectAsync(string file, bool bridge)
        {
            var origin = Web.BaseAddress!;
            var transport = new DeviceTransport();
            var http = new HttpClient(transport) { BaseAddress = origin };
            var identity = new PersonalCloudDeviceIdentityClient(http, new InMemoryCredentialStore());
            using var pairing = await Web.PostAsJsonAsync("/auth/pairing-grants", new { });
            pairing.EnsureSuccessStatusCode();
            var grant = await pairing.Content.ReadFromJsonAsync<JsonElement>();
            var paired = await identity.PairAsync(origin, grant.GetProperty("grant").GetString()!, "Synthetic mismatch acceptance", bridge);
            transport.DeviceId = paired.DeviceId;
            var profile = new PersonalCloudConnectionProfile
            {
                ServiceOrigin = origin, InstanceId = paired.InstanceId, DeviceId = paired.DeviceId, ArtifactVersion = "synthetic-test", ConnectedAt = DateTimeOffset.UtcNow,
            };
            var store = new SqliteTaskStore(Path.Combine(_directory, file)) { PersonalCloudConnection = () => profile };
            await store.InitializeAsync();
            var desktop = new Desktop(store, new TaskApplicationService(store, () => profile), profile, new(http, identity, store, profile),
                new(store, new(http, identity, profile), profile), transport);
            await desktop.SyncAsync();
            return desktop;
        }
    }

    internal sealed record Desktop(SqliteTaskStore Store, TaskApplicationService Service, PersonalCloudConnectionProfile Profile,
        PersonalCloudSyncClient Client, PersonalCloudProviderBridge Bridge, DeviceTransport Transport)
    {
        public async Task SyncAsync()
        {
            for (var pass = 0; pass < 20; pass++)
            {
                Assert.Null((await Client.SyncAsync()).BlockedCode);
                if ((await Store.GetPendingPersonalCloudOutboxAsync(Profile.InstanceId, Profile.DeviceId)).Count == 0) return;
            }
            Assert.Fail("Disposable shared outbox did not drain.");
        }

        /// <summary>One "Sync now": the connected app, the cloud, requests to the app, then the cloud again.</summary>
        public async Task SyncAllAsync(FakeTodoist todoist)
        {
            var summary = await new TaskSyncEngine(Store).SyncAsync(todoist.Provider);
            Assert.True(summary.Success, summary.Error);
            await SyncAsync();
            await Bridge.RunAsync([new(todoist.Provider, "synthetic-account")]);
            await SyncAsync();
        }

        public Task SetLastSeenAsync(DateTimeOffset at) =>
            ExecuteAsync($"UPDATE provider_source_items SET last_seen_at={at.ToUnixTimeMilliseconds()}");

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Store.DatabasePath};Pooling=False");
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    // The fixture's test mode names the calling computer in a header for requests to a connected app.
    internal sealed class DeviceTransport() : DelegatingHandler(new HttpClientHandler())
    {
        public string? DeviceId { get; set; }
        /// <summary>Answers like a Worker from before computers could unlink a task.</summary>
        public bool HidesSourceUnlink { get; set; }
        /// <summary>Answers like a Worker that lets only computers with access to connected apps unlink a task.</summary>
        public bool RefusesSourceUnlink { get; set; }
        /// <summary>Answers as if a request for the task had already started. Unlike a refused sign-in, this keeps the access token.</summary>
        public bool SourceUnlinkIsBusy { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (DeviceId is not null) request.Headers.Add("x-openza-test-device", DeviceId);
            if ((RefusesSourceUnlink || SourceUnlinkIsBusy) && request.Content is not null && (await request.Content.ReadAsStringAsync(cancellationToken)).Contains("\"source.unlink\""))
                return RefusesSourceUnlink
                    ? new(System.Net.HttpStatusCode.Unauthorized) { Content = JsonContent.Create(new { error = new { code = "unauthorized" } }) }
                    : new(System.Net.HttpStatusCode.Conflict) { Content = JsonContent.Create(new { error = new { code = "command_busy", retryable = false } }) };
            var response = await base.SendAsync(request, cancellationToken);
            if (!HidesSourceUnlink || request.RequestUri!.AbsolutePath != "/health") return response;
            var health = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
            Assert.True(health["capabilities"]!.AsObject().Remove("sourceUnlink"));
            response.Content = JsonContent.Create(health);
            return response;
        }
    }

    private sealed class LocalWorkerTheoryAttribute : TheoryAttribute
    {
        public LocalWorkerTheoryAttribute() => Skip = new LocalWorkerFactAttribute().Skip;
    }

    private sealed class LocalWorkerFactAttribute : FactAttribute
    {
        public LocalWorkerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENZA_SHARED_ACCEPTANCE_ORIGIN")))
                Skip = "Opt-in acceptance against the disposable local Worker fixture.";
        }
    }
}
