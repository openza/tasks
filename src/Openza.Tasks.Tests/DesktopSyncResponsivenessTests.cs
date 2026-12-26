using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Application.Tasks;

namespace Openza.Tasks.Tests;

public sealed class DesktopSyncResponsivenessTests : IDisposable
{
    [Fact]
    public async Task Sync_rebinds_renamed_and_new_spaces_without_losing_all_spaces_scope()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, vm, provider) = await CreateAsync();
        await vm.InitializeAsync();
        await vm.SelectSpaceAsync(vm.SpaceItems.Single(item => item.SpaceId is null));
        var selectedScope = vm.SelectedSpace;
        var original = Assert.Single(await store.GetSpacesAsync());
        await store.UpsertSpaceAsync(original with { Name = "Renamed in cloud" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "cloud-space", Name = "Cloud space" });
        provider.Release.TrySetResult();
        await vm.RunTodoistSyncAsync();
        Assert.Same(vm.SpaceItems[0], vm.SelectedSpace);
        Assert.Same(selectedScope, vm.SelectedSpace);
        Assert.Contains(vm.SpaceItems, item => item.Title == "Renamed in cloud");
        Assert.Contains(vm.EditableSpaceItems, item => item.SpaceId == "cloud-space");
        await vm.CreateSpaceAsync("Desktop space");
        Assert.Same(vm.SpaceItems[0], vm.SelectedSpace);
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-sync-ui-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Sync_preserves_unsaved_editor_and_rejects_duplicate_requests()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, vm, provider) = await CreateAsync();
        vm.SetAutomaticSyncEnabled(true);
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(x => x.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        var sync = vm.RunTodoistSyncAsync();
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            vm.DetailTitle = "   "; // Invalid/incomplete typing must not be lost or auto-saved.
            vm.DetailNotes = "Unsaved notes";
            vm.DetailPriorityIndex = 0;
            await vm.RunTodoistSyncAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await vm.RunAutomaticTodoistSyncAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, provider.FetchCalls);
            Assert.True(vm.IsSyncPhaseRunning);
            Assert.StartsWith("Connected apps", vm.SyncNotice);
            Assert.NotEqual(vm.SyncNotice, vm.StatusMessage);
            await vm.SetProjectSortAsync(new());
            Assert.True(vm.IsBusy);
            Assert.True(vm.IsSyncing);
        }
        finally { provider.Release.TrySetResult(); await sync; }
        Assert.Equal("   ", vm.DetailTitle);
        Assert.Equal("Unsaved notes", vm.DetailNotes);
        Assert.Equal(0, vm.DetailPriorityIndex);
        Assert.Equal("task", vm.SelectedTask?.Task.Id);
        Assert.Equal("Original", (await store.GetTaskAsync("task"))!.Title);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsSyncing);
        Assert.False(vm.IsSyncPhaseRunning);
        Assert.Equal("Sync complete", vm.SyncNotice);
        Assert.Equal("Complete", vm.SyncPhases[0].Result);
    }

    [Fact]
    public async Task Saving_a_local_edit_does_not_revert_untouched_fields_updated_by_sync()
    {
        var (store, vm, _) = await CreateAsync();
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(x => x.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        var task = (await store.GetTaskAsync("task"))!;
        var date = new DateOnly(2026, 4, 1);
        await store.UpsertTaskAsync(task with { PlannedOn = date, CompletionState = TaskCompletionState.Completed });
        vm.DetailTitle = "Local title";
        Assert.True(await vm.SaveSelectedAsync());
        var saved = (await store.GetTaskAsync("task"))!;
        Assert.Equal("Local title", saved.Title);
        Assert.Equal(date, saved.PlannedOn);
        Assert.True(saved.IsCompleted);
    }

    [Fact]
    public async Task Failed_sync_releases_guard_and_can_retry()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (_, vm, provider) = await CreateAsync();
        provider.Release.TrySetException(new InvalidOperationException("Offline test"));
        await vm.RunTodoistSyncAsync();
        // The problem waits on the Sync page and the Sync mark instead of covering the task list.
        Assert.DoesNotContain("Offline test", vm.StatusMessage);
        var problem = Assert.Single(vm.SyncProblems);
        Assert.Equal("Todoist didn't finish syncing.", problem.Title);
        Assert.Contains("Offline test", problem.Technical);
        Assert.False(problem.NeedsYou);
        Assert.True(vm.HasSyncProblems);
        Assert.False(vm.ShowNeedsYouLine);
        Assert.False(vm.IsSyncing);
        await vm.RunTodoistSyncAsync();
        Assert.Equal(2, provider.FetchCalls);
    }

    [Fact]
    public async Task A_refused_sign_in_gets_a_line_above_the_list_until_it_is_fixed_or_hidden()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (_, vm, provider) = await CreateAsync();
        provider.Release.TrySetException(new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized));
        await vm.RunTodoistSyncAsync();

        var problem = Assert.Single(vm.SyncProblems);
        Assert.True(problem.NeedsYou);
        Assert.True(problem.OpensSettings);
        Assert.Equal("Todoist needs you to connect it again.", vm.NeedsYouLineText);
        Assert.True(vm.ShowNeedsYouLine);
        Assert.DoesNotContain("Unauthorized", vm.StatusMessage);

        vm.HideNeedsYouLine();
        Assert.False(vm.ShowNeedsYouLine);
        Assert.True(vm.HasSyncProblems);

        provider.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Release.TrySetResult();
        await vm.RunTodoistSyncAsync();
        Assert.Empty(vm.SyncProblems);
        Assert.False(vm.HasSyncProblems);
        Assert.False(vm.ShowNeedsYouLine);
    }

    [Fact]
    public async Task A_closed_line_comes_back_when_the_same_problem_returns_after_a_fix()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (_, vm, provider) = await CreateAsync();
        provider.Release.TrySetException(new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized));
        await vm.RunTodoistSyncAsync();
        vm.HideNeedsYouLine();

        provider.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Release.TrySetResult();
        await vm.RunTodoistSyncAsync();
        provider.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Release.TrySetException(new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized));
        await vm.RunTodoistSyncAsync();

        Assert.True(vm.ShowNeedsYouLine);
    }

    [Fact]
    public async Task Disconnecting_the_app_clears_its_problem()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (_, vm, provider) = await CreateAsync();
        provider.Release.TrySetException(new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized));
        await vm.RunTodoistSyncAsync();
        Assert.True(vm.HasSyncProblems);
        Assert.Equal("Sync, 1 problem", vm.SyncNavigationName);

        await vm.DisconnectTodoistAsync();

        Assert.False(vm.HasSyncProblems);
        Assert.False(vm.ShowNeedsYouLine);
        Assert.Equal("Sync", vm.SyncNavigationName);
    }

    [Fact]
    public void An_expired_Microsoft_sign_in_counts_as_needing_the_person()
    {
        var summary = Openza.Tasks.Core.Sync.SyncSummary.Failed(Openza.Tasks.Core.Models.IntegrationIds.MicrosoftToDo,
            new Openza.Tasks.Core.Sync.ProviderSignInRequiredException("Sign in to your Microsoft account again."));
        Assert.Equal(Openza.Tasks.Core.Sync.SyncSummary.AuthenticationRequiredCode, summary.ErrorCode);
    }

    [Fact]
    public async Task Incoming_snapshot_preserves_newer_pending_local_completion_and_date()
    {
        var (store, _, _) = await CreateAsync();
        var source = new ProviderSourceItem
        {
            Id = "source", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "remote", ProviderTaskId = "remote", Title = "Remote", PlannedOn = new DateOnly(2026, 1, 1),
        };
        await store.UpsertProviderSourceItemAsync(source);
        var task = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        var service = new TaskApplicationService(store);
        var planned = new DateOnly(2026, 3, 1);
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, PlannedOn = OptionalValue<DateOnly?>.Set(planned) });
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, Completed = OptionalValue<bool>.Set(true) });
        var local = (await store.GetTaskAsync(task.Id))!;
        await store.UpsertProviderSourceItemAsync(source with { PlannedOn = new DateOnly(2026, 2, 1), CompletionState = TaskCompletionState.Open });
        var refreshed = (await store.GetTaskAsync(task.Id))!;
        Assert.True(refreshed.IsCompleted);
        Assert.Equal(local.CompletedAt, refreshed.CompletedAt);
        Assert.Equal(planned, refreshed.PlannedOn);
        Assert.NotEmpty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.NotEmpty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Completion_acknowledges_only_dates_queued_before_request()
    {
        var (store, _, provider) = await CreateAsync();
        await store.QueueCompletionAsync(new PendingCompletion { Id = "complete", TaskId = "task", Provider = IntegrationIds.Todoist, ProviderTaskId = "remote", Completed = true });
        var old = new PendingTaskDateUpdate { Id = "old", TaskId = "task", Provider = IntegrationIds.Todoist, ProviderTaskId = "remote", PlannedOn = new DateOnly(2026, 1, 1) };
        await store.QueueTaskDateUpdateAsync(old);
        provider.Complete = () => store.QueueTaskDateUpdateAsync(old with { Id = "new", PlannedOn = new DateOnly(2026, 2, 1) });
        await new TaskSyncEngine(store).SyncPendingCompletionsAsync(provider);
        Assert.Equal("new", Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist)).Id);
    }

    [Fact]
    public async Task Navigation_and_saving_finish_while_provider_is_waiting()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, vm, provider) = await CreateAsync();
        var sync = vm.RunTodoistSyncAsync();
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await vm.SelectNavigationAsync(vm.NavigationItems.Single(x => x.Kind == TaskListKind.Open)).WaitAsync(TimeSpan.FromSeconds(2));
            await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
            vm.DetailTitle = "Edited during sync";
            Assert.True(await vm.SaveSelectedAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("Edited during sync", (await store.GetTaskAsync("task"))!.Title);
        }
        finally { provider.Release.TrySetResult(); await sync; }
    }

    [Fact]
    public async Task Provider_refresh_updates_the_open_task_and_preserves_selection()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, vm, provider) = await CreateAsync();
        var source = new ProviderSourceItem
        {
            Id = "source", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "remote", ProviderTaskId = "remote", Title = "Original provider task",
        };
        await store.UpsertProviderSourceItemAsync(source);
        var task = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(x => x.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(vm.Tasks.Single(x => x.Task.Id == task.Id));
        provider.Snapshot = new([new TaskItem
        {
            Id = "provider-task", IntegrationId = IntegrationIds.Todoist, ExternalId = "remote",
            Title = "New provider title", SpaceId = task.SpaceId,
        }], [], []);
        var sync = vm.RunTodoistSyncAsync();
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.DetailNotes = "Local draft";
        provider.Release.TrySetResult();
        await sync;

        Assert.Equal(task.Id, vm.SelectedTask?.Task.Id);
        Assert.Equal("New provider title", vm.DetailTitle);
        Assert.Equal("Local draft", vm.DetailNotes);
        var updated = (await store.GetTaskAsync(task.Id))!;
        Assert.True(updated.Revision > task.Revision);
        Assert.True(await vm.SaveSelectedAsync());
        var saved = (await store.GetTaskAsync(task.Id))!;
        await vm.RunTodoistSyncAsync();
        var unchanged = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(saved.Revision, unchanged.Revision);
        Assert.Equal(saved.UpdatedAt, unchanged.UpdatedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_or_delete_accepts_a_disjoint_write_while_provider_is_waiting(bool delete)
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, vm, provider) = await CreateAsync();
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(x => x.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        var sync = vm.RunTodoistSyncAsync();
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var task = (await store.GetTaskAsync("task"))!;
            await store.UpsertTaskAsync(task with { Title = "Changed during sync" });
            Assert.Equal("Original", vm.DetailTitle);

            if (delete)
            {
                await vm.DeleteSelectedAsync();
                Assert.Null(await store.GetTaskAsync(task.Id));
                Assert.Equal("Task deleted", vm.StatusMessage);
                Assert.True(vm.CanUndoTaskDeletion);
            }
            else
            {
                await vm.ToggleSelectedCompletionAsync();
                var completed = (await store.GetTaskAsync(task.Id))!;
                Assert.True(completed.IsCompleted);
                Assert.Equal("Changed during sync", completed.Title);
                Assert.Equal("Task completed", vm.StatusMessage);
            }
        }
        finally { provider.Release.TrySetResult(); await sync; }
    }

    [Fact]
    public async Task Undo_follows_the_latest_deletion_and_ends_with_its_message_or_a_missing_task()
    {
        var (store, vm, _) = await CreateAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "second", Title = "Second" });
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(x => x.Kind == TaskListKind.Open));

        await vm.DeleteTaskFromRowAsync(vm.Tasks.Single(item => item.Task.Id == "task"));
        await vm.DeleteTaskFromRowAsync(vm.Tasks.Single(item => item.Task.Id == "second"));
        Assert.Equal("second", vm.TaskDeletionUndoId);
        Assert.True(vm.CanUndoTaskDeletion);
        await vm.ChangeRecentlyDeletedAsync(vm.TaskDeletionUndoId, permanently: false);
        Assert.NotNull(await store.GetTaskAsync("second"));
        Assert.Null(await store.GetTaskAsync("task"));
        Assert.False(vm.CanUndoTaskDeletion);

        await vm.DeleteTaskFromRowAsync(vm.Tasks.Single(item => item.Task.Id == "second"));
        await vm.CreateSpaceAsync("Unrelated");
        Assert.NotEqual("Task deleted", vm.StatusMessage);
        Assert.False(vm.CanUndoTaskDeletion);

        await store.UpsertTaskAsync(new TaskItem { Id = "third", Title = "Third" });
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(x => x.Kind == TaskListKind.Open));
        await vm.DeleteTaskFromRowAsync(vm.Tasks.Single(item => item.Task.Id == "third"));
        Assert.True(vm.CanUndoTaskDeletion);
        await store.ChangeRecentlyDeletedAsync("third", permanently: true);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => vm.ChangeRecentlyDeletedAsync("third", permanently: false));
        Assert.False(vm.CanUndoTaskDeletion);
        Assert.Null(vm.TaskDeletionUndoId);
    }

    [Fact]
    public async Task Empty_reports_kept_tasks_and_never_claims_a_deletion_that_did_not_happen()
    {
        var (store, vm, _) = await CreateAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "second", Title = "Second" });
        var service = new TaskApplicationService(store);
        await service.DeleteTaskAsync("task");
        await service.DeleteTaskAsync("second");
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json)
                VALUES('synthetic','i','d','second',1,'{"operation":"task.patch","payload":{"fields":{}}}')
                """;
            await command.ExecuteNonQueryAsync();
        }

        await vm.ChangeRecentlyDeletedAsync(null, permanently: true, visibleIds: ["task", "second"]);
        Assert.Equal("Permanently deleted 1 task. Kept 1 with unsynced changes or a sync conflict.", vm.StatusMessage);
        await vm.ChangeRecentlyDeletedAsync(null, permanently: true, visibleIds: ["second"]);
        Assert.Equal("Nothing was deleted. Kept 1 task with unsynced changes or a sync conflict.", vm.StatusMessage);
        await vm.ChangeRecentlyDeletedAsync(null, permanently: true, visibleIds: ["task"]);
        Assert.Equal("Nothing was deleted", vm.StatusMessage);
        await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => vm.ChangeRecentlyDeletedAsync("second", permanently: true));
        Assert.DoesNotContain("Permanently", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted }));
    }

    [Theory]
    [InlineData(IntegrationIds.Todoist, "todoist_default")]
    [InlineData(IntegrationIds.MicrosoftToDo, "mstodo_default")]
    public async Task Unchanged_provider_observation_does_not_rewrite_an_adopted_task(string integration, string connectionId)
    {
        var (store, _, _) = await CreateAsync();
        var source = new ProviderSourceItem
        {
            Id = "source", IntegrationId = integration, ProviderConnectionId = connectionId,
            ExternalId = "remote", ProviderTaskId = "remote", Title = "Provider task",
        };
        await store.UpsertProviderSourceItemAsync(source);
        var task = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        var before = (await store.GetTaskAsync(task.Id))!;
        await store.UpsertProviderSourceItemAsync(source with { LastSeenAt = source.LastSeenAt.AddMinutes(1) });
        var after = (await store.GetTaskAsync(task.Id))!;

        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.SourceMetadataJson, after.SourceMetadataJson);
    }

    private async Task<(SqliteTaskStore, MainWindowViewModel, SlowProvider)> CreateAsync()
    {
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task", Title = "Original" });
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync("todoist-token", "test-token");
        var provider = new SlowProvider();
        return (store, new MainWindowViewModel(store, credentials, todoistSyncProviderFactory: _ => provider), provider);
    }

    private sealed class SlowProvider : ISyncProvider
    {
        public int FetchCalls { get; private set; }
        public Func<Task> Complete { get; set; } = () => Task.CompletedTask;
        public ProviderSnapshot Snapshot { get; set; } = new([], [], []);
        public string IntegrationId => IntegrationIds.Todoist;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default)
        {
            FetchCalls++;
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return Snapshot;
        }
        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) => Complete();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
