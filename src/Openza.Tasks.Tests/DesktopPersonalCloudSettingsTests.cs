using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using System.Reflection;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Shell;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed partial class DesktopPersonalCloudSettingsTests(EditorTestSession fixture)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Sync_errors_are_independent_of_task_conflict_notices(bool taskConflict, bool expireConflict)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-sync-retry", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            MainWindow? window = null;
            try
            {
                var runtime = Openza.Tasks.Application.Runtime.OpenzaRuntimeContext.Create(
                    Openza.Tasks.Application.Runtime.OpenzaChannel.Dev, directory);
                var store = new SqliteTaskStore(runtime.DatabasePath);
                await store.InitializeAsync();
                await store.UpsertTaskAsync(new TaskItem { Id = "retry-task", Title = "Original" });
                var origin = new Uri("https://sync-retry.example.test/");
                var service = new StubSetupService(new(origin, "worker", "database", "synthetic", origin),
                    new PersonalCloudConnectionProfile
                    {
                        ServiceOrigin = origin, InstanceId = "instance_retry", DeviceId = "device_retry",
                        ArtifactVersion = "synthetic", ConnectedAt = DateTimeOffset.UtcNow,
                    })
                {
                    SyncAction = _ => Task.FromException<PersonalCloudSyncResult>(new IOException("Synthetic sync failure.")),
                };
                var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(),
                    preferencesStore: new(Path.Combine(directory, "settings.json")),
                    personalCloudSetup: service, syncRuntimeOverride: runtime);
                await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));

                await vm.RunTodoistSyncAsync();
                // The failure waits on the Sync page and the Sync mark; nothing covers the task list.
                Assert.DoesNotContain("Synthetic sync failure.", vm.StatusMessage);
                Assert.False(vm.IsStatusMessagePersistent);
                var problem = Assert.Single(vm.SyncProblems);
                Assert.Equal("Personal Cloud didn't finish syncing.", problem.Title);
                Assert.Equal("Synthetic sync failure.", problem.Technical);
                Assert.False(vm.ShowNeedsYouLine);

                if (taskConflict)
                {
                    if (expireConflict) window = new MainWindow(vm);
                    await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
                    vm.DetailTitle = "Unsaved";
                    await store.UpsertTaskAsync(vm.SelectedTask!.Task with { Title = "External change" });
                    await vm.RefreshExternalTaskChangesAsync();
                    Assert.Equal("This task was updated elsewhere. The view has been refreshed.", vm.StatusMessage);
                }

                if (window is not null)
                {
                    var row = window.FindControl<Grid>("TaskStatusRow")!;
                    Assert.True(row.IsVisible);
                    typeof(MainWindow).GetMethod("OnStatusHideTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, [null, EventArgs.Empty]);
                    Assert.False(row.IsVisible);
                    await vm.RunTodoistSyncAsync();
                    Assert.DoesNotContain("Synthetic sync failure.", vm.StatusMessage);
                    Assert.False(row.IsVisible);
                    Assert.True(window.FindControl<Avalonia.Controls.Shapes.Ellipse>("SyncProblemMark")!.IsVisible);
                    Assert.False(window.FindControl<Border>("NeedsYouLine")!.IsVisible);
                    return true;
                }

                service.SyncAction = null;
                await vm.RunTodoistSyncAsync();

                Assert.Equal("Sync complete", vm.SyncNotice);
                if (taskConflict) Assert.Equal("This task was updated elsewhere. The view has been refreshed.", vm.StatusMessage);
                Assert.DoesNotContain("Synthetic sync failure.", vm.StatusMessage);
                Assert.False(vm.IsStatusMessagePersistent);
                Assert.Empty(vm.SyncProblems);
                return true;
            }
            finally
            {
                window?.Close();
                TestDirectory.Delete(directory);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Sync_busy_is_silent_for_automatic_sync_and_a_temporary_note_for_manual_sync()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-sync-busy", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            MainWindow? window = null;
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                await store.QueueCompletionAsync(new PendingCompletion
                {
                    Id = "completion_failed_refresh",
                    TaskId = "task_failed_refresh",
                    Provider = IntegrationIds.Todoist,
                    ProviderTaskId = "provider_failed_refresh",
                    Completed = true,
                    RetryCount = 4,
                });
                var pendingCompletion = Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
                await store.MovePendingCompletionToFailedAsync(
                    pendingCompletion, "Synthetic provider failure.", DateTimeOffset.UtcNow);
                var origin = new Uri("https://sync-busy.example.test/");
                var connection = new PersonalCloudConnectionProfile
                {
                    ServiceOrigin = origin,
                    InstanceId = "instance_sync_busy",
                    DeviceId = "device_sync_busy",
                    ArtifactVersion = "synthetic",
                    ConnectedAt = DateTimeOffset.UtcNow,
                };
                var service = new StubSetupService(new(origin, "worker", "database", "synthetic", origin), connection)
                {
                    SyncAction = _ => Task.FromException<PersonalCloudSyncResult>(
                        new PersonalCloudK0ContractException("sync_busy", "Another sync is already running.")),
                };
                var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
                await preferences.SaveAsync(new() { AutomaticSyncEnabled = true, AutomaticRestorePointsEnabled = false });
                var runtime = Openza.Tasks.Application.Runtime.OpenzaRuntimeContext.Create(
                    Openza.Tasks.Application.Runtime.OpenzaChannel.Dev, directory);
                var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore(),
                    preferencesStore: preferences, personalCloudSetup: service, syncRuntimeOverride: runtime);
                await viewModel.InitializeAsync();
                window = new MainWindow(viewModel);
                var previousResult = viewModel.LastSyncResult;
                var previousStatus = viewModel.StatusMessage;

                await viewModel.RunAutomaticTodoistSyncAsync();
                Assert.Equal(previousResult, viewModel.LastSyncResult);
                Assert.Equal(previousStatus, viewModel.StatusMessage);
                Assert.False(viewModel.IsStatusMessagePersistent);
                Assert.Equal("completion_failed_refresh", Assert.Single(viewModel.FailedProviderWrites).Id);

                await viewModel.RunTodoistSyncAsync();
                Assert.Equal("Another sync is already running.", viewModel.SyncNotice);
                Assert.Equal(previousStatus, viewModel.StatusMessage);
                Assert.False(viewModel.IsStatusMessagePersistent);
                Assert.False(viewModel.IsSyncing);

                var statusOverlay = window.FindControl<Border>("StatusOverlay")!;
                Assert.True(statusOverlay.IsVisible);
                typeof(MainWindow).GetMethod("OnSyncNoticeTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [null, EventArgs.Empty]);
                Assert.False(statusOverlay.IsVisible);
                Assert.Empty(viewModel.SyncNotice);
                Assert.Equal(previousStatus, viewModel.StatusMessage);

                window.FindControl<Button>("SettingsNavigationButton")!
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var settings = window.FindControl<ScrollViewer>("SettingsWorkspace")!;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!settings.IsVisible)
                {
                    await Task.Delay(10, deadline.Token);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.Empty(viewModel.SyncNotice);
                Assert.Equal(previousStatus, viewModel.StatusMessage);
                Assert.False(statusOverlay.IsVisible);
                return true;
            }
            finally { window?.Close(); TestDirectory.Delete(directory); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Sync_busy_does_not_hide_a_successful_provider_in_a_partial_automatic_sync()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-sync-busy-partial", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                var origin = new Uri("https://sync-busy-partial.example.test/");
                var connection = new PersonalCloudConnectionProfile
                {
                    ServiceOrigin = origin,
                    InstanceId = "instance_sync_busy_partial",
                    DeviceId = "device_sync_busy_partial",
                    ArtifactVersion = "synthetic",
                    ConnectedAt = DateTimeOffset.UtcNow,
                };
                var service = new StubSetupService(new(origin, "worker", "database", "synthetic", origin), connection)
                {
                    SyncAction = _ => Task.FromException<PersonalCloudSyncResult>(
                        new PersonalCloudK0ContractException("sync_busy", "Another sync is already running.")),
                };
                var credentials = new InMemoryCredentialStore();
                await credentials.SaveAsync("todoist-token", "synthetic-token");
                var provider = new EmptyTodoistSyncProvider();
                var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
                await preferences.SaveAsync(new() { AutomaticSyncEnabled = true, AutomaticRestorePointsEnabled = false });
                var runtime = Openza.Tasks.Application.Runtime.OpenzaRuntimeContext.Create(
                    Openza.Tasks.Application.Runtime.OpenzaChannel.Dev, directory);
                var viewModel = new MainWindowViewModel(store, credentials,
                    todoistSyncProviderFactory: _ => provider, preferencesStore: preferences,
                    personalCloudSetup: service, syncRuntimeOverride: runtime);
                await viewModel.InitializeAsync();

                await viewModel.RunAutomaticTodoistSyncAsync();

                Assert.True(provider.FetchCount > 0);
                Assert.DoesNotContain("sync_busy", viewModel.LastSyncResult, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("sync_busy", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("already running", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
                return true;
            }
            finally { TestDirectory.Delete(directory); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Failed_provider_writes_are_listed_and_discarded_from_the_sync_workspace()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-failed-provider-write", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                var task = new TaskItem
                {
                    Id = "task_failed_write",
                    Title = "Synthetic failed task",
                    SpaceId = SpaceIds.Default,
                    IntegrationId = IntegrationIds.Local,
                };
                await store.UpsertTaskAsync(task);
                var completion = new PendingCompletion
                {
                    Id = "completion_failed_write",
                    TaskId = task.Id,
                    Provider = IntegrationIds.Todoist,
                    ProviderTaskId = "remote_failed_write",
                    Completed = true,
                    RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
                };
                await store.QueueCompletionAsync(completion);
                Assert.True(await store.MovePendingCompletionToFailedAsync(completion, "Synthetic provider refusal.", DateTimeOffset.UtcNow));

                var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
                await viewModel.RefreshFailedProviderWritesAsync();
                Assert.Equal("Synthetic failed task", Assert.Single(viewModel.FailedProviderWrites).TaskTitle);
                Assert.True(viewModel.HasFailedProviderWrites);

                await viewModel.DiscardFailedProviderWriteAsync(completion.Id);
                Assert.Empty(viewModel.FailedProviderWrites);
                Assert.False(viewModel.HasFailedProviderWrites);
                Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));

                var titleUpdate = new PendingTaskTitleUpdate
                {
                    Id = "title_failed_write",
                    TaskId = task.Id,
                    Provider = IntegrationIds.Todoist,
                    ProviderTaskId = "remote_failed_title",
                    Title = "Synthetic failed title",
                    RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
                };
                await store.QueueTaskTitleUpdateAsync(titleUpdate);
                Assert.True(await store.MovePendingTaskTitleUpdateToFailedAsync(titleUpdate, "Synthetic title refusal.", DateTimeOffset.UtcNow));
                await viewModel.RefreshFailedProviderWritesAsync();
                var visibleTitle = Assert.Single(viewModel.FailedProviderWrites);
                Assert.Equal(ProviderWriteTypes.TitleUpdate, visibleTitle.Type);
                Assert.Equal("Synthetic failed task", visibleTitle.TaskTitle);
                await viewModel.DiscardFailedProviderWriteAsync(titleUpdate.Id);
                Assert.Empty(viewModel.FailedProviderWrites);
                Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
                return true;
            }
            finally { TestDirectory.Delete(directory); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Tasks_no_longer_in_Todoist_are_reviewed_on_the_sync_page()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-missing-provider-task", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                var todoist = new FakeTodoist();
                todoist.Add("keep", "Synthetic keep"); todoist.Add("delete", "Synthetic delete");
                await new TaskSyncEngine(store).SyncAsync(todoist.Provider);
                foreach (var source in await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist))
                    await store.AdoptProviderSourceItemAsync(source.Id);
                todoist.Add("keep", "Synthetic keep").Deleted = true; todoist.Add("delete", "Synthetic delete").Deleted = true;
                await new TaskSyncEngine(store).SyncAsync(todoist.Provider);

                var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
                await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
                {
                    await connection.OpenAsync();
                    var notice = connection.CreateCommand();
                    notice.CommandText = "INSERT INTO sync_notices(kind,entity_id,message) VALUES('label-name','label_synthetic','Synthetic notice')";
                    await notice.ExecuteNonQueryAsync();
                }
                await viewModel.RefreshSyncChangeNoticesAsync();
                Assert.True(viewModel.HasSyncChangeNotices);
                await viewModel.DismissSyncChangeNoticeAsync(Assert.Single(viewModel.SyncChangeNotices, item => item.Message == "Synthetic notice").Id);
                Assert.False(viewModel.HasSyncChangeNotices);

                await viewModel.RefreshMissingProviderTasksAsync();
                Assert.Equal(2, viewModel.MissingProviderTasks.Count);
                Assert.True(viewModel.HasMissingProviderTasks);

                var kept = viewModel.MissingProviderTasks.Single(task => task.Title == "Synthetic keep");
                await viewModel.ReviewMissingProviderTaskAsync(kept.TaskId, delete: false);
                Assert.Equal("Task kept in Openza.", viewModel.StatusMessage);
                Assert.Null((await store.GetTaskAsync(kept.TaskId))!.SourceExternalId);

                var deleted = Assert.Single(viewModel.MissingProviderTasks);
                // A subtask that is still in Todoist stops the deletion, which then changes nothing.
                todoist.Add("child", "Synthetic child");
                await new TaskSyncEngine(store).SyncAsync(todoist.Provider);
                var child = (await store.AdoptProviderSourceItemAsync((await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist)).Single(source => source.ExternalId == "child").Id))!;
                await SetParentAsync(deleted.TaskId);
                await viewModel.ReviewMissingProviderTaskAsync(deleted.TaskId, delete: true);
                Assert.Contains("still linked to Todoist", viewModel.StatusMessage);
                Assert.Equal("delete", (await store.GetTaskAsync(deleted.TaskId))!.SourceExternalId);
                await viewModel.RefreshMissingProviderTasksAsync();
                Assert.Equal(deleted.TaskId, Assert.Single(viewModel.MissingProviderTasks).TaskId);
                Assert.False(viewModel.CanUndoTaskDeletion);
                await SetParentAsync(null);

                async Task SetParentAsync(string? parent)
                {
                    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
                    await connection.OpenAsync();
                    var command = connection.CreateCommand();
                    command.CommandText = "UPDATE tasks SET parent_id=$parent WHERE id=$id";
                    command.Parameters.AddWithValue("$parent", (object?)parent ?? DBNull.Value);
                    command.Parameters.AddWithValue("$id", child.Id);
                    await command.ExecuteNonQueryAsync();
                }

                await viewModel.ReviewMissingProviderTaskAsync(deleted.TaskId, delete: true);
                Assert.Empty(viewModel.MissingProviderTasks);
                Assert.False(viewModel.HasMissingProviderTasks);
                Assert.True(viewModel.CanUndoTaskDeletion);
                Assert.Equal(deleted.TaskId, Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted })).Id);
                Assert.Empty(todoist.Writes);
                return true;
            }
            finally { TestDirectory.Delete(directory); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Send_and_discard_name_the_change_and_the_task()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-failed-change-names", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            MainWindow? window = null;
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
                await store.UpsertProviderSourceItemAsync(new()
                {
                    Id = "source_named", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
                    ExternalId = "remote_named", ProviderTaskId = "remote_named", Title = "Synthetic task",
                });
                var linked = (await store.AdoptProviderSourceItemAsync("source_named"))!;
                var completion = new PendingCompletion
                {
                    Id = "completion_named", TaskId = linked.Id, Provider = IntegrationIds.Todoist,
                    ProviderTaskId = "remote_named", Completed = false, RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
                };
                await store.QueueCompletionAsync(completion);
                Assert.True(await store.MovePendingCompletionToFailedAsync(completion, RestoredProviderWrites.Marker, DateTimeOffset.UtcNow));
                var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
                // Startup opens the page. A click during startup would open it twice, and the second time could outlast the test.
                await preferences.SaveAsync(new() { ShowGetStarted = false, AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false, LastView = "Sync" });
                var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
                window = new MainWindow(viewModel) { Width = 1100, Height = 800 };
                window.Show();
                var workspace = window.FindControl<ScrollViewer>("SyncWorkspace")!;
                List<string?> names = [];
                // The page shows only after all its lists are read.
                for (var attempt = 0; attempt < 200 && (names.Count < 2 || !workspace.IsVisible); attempt++)
                {
                    await Task.Delay(25);
                    if (!viewModel.HasFailedProviderWrites) await viewModel.RefreshFailedProviderWritesAsync();
                    window.UpdateLayout();
                    names = workspace.GetVisualDescendants().OfType<Button>().Where(button => button.Content is "Send" or "Discard" && button.IsVisible)
                        .Select(Avalonia.Automation.AutomationProperties.GetName).ToList();
                }
                Assert.True(workspace.IsVisible);
                Assert.Equal(["Send reopening for Synthetic task", "Discard reopening for Synthetic task"], names);
                return true;
            }
            finally { window?.Close(); TestDirectory.Delete(directory); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Queued_provider_authorization_errors_are_visible_and_discard_removes_the_pending_write()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-provider-auth-write", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                var task = new TaskItem
                {
                    Id = "task_auth_write",
                    Title = "Synthetic auth task",
                    SpaceId = SpaceIds.Default,
                    IntegrationId = IntegrationIds.Local,
                };
                await store.UpsertTaskAsync(task);
                var completion = new PendingCompletion
                {
                    Id = "completion_auth_write",
                    TaskId = task.Id,
                    Provider = IntegrationIds.Todoist,
                    ProviderTaskId = "remote_auth_write",
                    Completed = true,
                };
                await store.QueueCompletionAsync(completion);
                var pending = Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
                Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
                {
                    Id = pending.Id,
                    Type = ProviderWriteTypes.Completion,
                    TaskId = pending.TaskId,
                    Provider = pending.Provider,
                    ProviderTaskId = pending.ProviderTaskId,
                    Completed = pending.Completed,
                    CompletedAt = pending.CompletedAt,
                    CreatedAt = pending.CreatedAt,
                    FailedAt = DateTimeOffset.UtcNow,
                    RetryCount = pending.RetryCount,
                    ErrorMessage = "Permission denied (HTTP 403). Check provider access; this write remains queued.",
                }));

                var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
                await viewModel.RefreshFailedProviderWritesAsync();
                var visible = Assert.Single(viewModel.FailedProviderWrites);
                Assert.Equal("Synthetic auth task", visible.TaskTitle);
                Assert.Contains("Permission denied (HTTP 403)", visible.ErrorMessage, StringComparison.Ordinal);
                Assert.Equal(0, visible.RetryCount);
                Assert.True(viewModel.HasFailedProviderWrites);

                await viewModel.DiscardFailedProviderWriteAsync(completion.Id);
                Assert.Empty(viewModel.FailedProviderWrites);
                Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
                return true;
            }
            finally { TestDirectory.Delete(directory); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_card_choice_preserves_edits_refreshes_values_and_requests_another_choice(bool keepDesktop)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-stale-conflict", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                const string instance = "instance_stale_card", device = "device_stale_card";
                await store.SavePersonalCloudWorkspaceCapabilitiesAsync(instance, true, true);
                await store.ApplyPersonalCloudChangePageAsync(instance, device, PersonalCloudWorkspaceTests.Page(1,
                    [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()], [PersonalCloudWorkspaceTests.TaskRecord()]));
                var task = (await store.GetTaskAsync("task_test"))!;
                var rejected = await store.PatchTaskWithPersonalCloudIntentAsync(task.Id,
                    new Dictionary<string, object?> { ["title"] = "Shown desktop title" }, task.Revision, instance, device);
                await store.ParkPersonalCloudTaskConflictAsync(rejected);
                var origin = new Uri("https://stale-card.example.test/");
                var profile = new PersonalCloudConnectionProfile { ServiceOrigin = origin, InstanceId = instance, DeviceId = device,
                    ArtifactVersion = "synthetic", ConnectedAt = DateTimeOffset.UtcNow };
                var setup = new StubSetupService(new(origin, "worker", "database", "synthetic", origin), profile);
                var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), personalCloudSetup: setup);
                await vm.RefreshPersonalCloudTaskConflictsAsync();
                var shown = Assert.Single(vm.PersonalCloudTaskConflicts);
                task = (await store.GetTaskAsync(task.Id))!;
                await store.PatchTaskWithPersonalCloudIntentAsync(task.Id,
                    new Dictionary<string, object?> { ["title"] = "Later desktop title" }, task.Revision, instance, device);
                await vm.ResolvePersonalCloudTaskConflictAsync(shown.TaskId, keepDesktop, shown.RevisionToken);
                Assert.Equal("Later desktop title", Assert.Single(vm.PersonalCloudTaskConflicts).Title);
                Assert.NotEqual(shown.RevisionToken, Assert.Single(vm.PersonalCloudTaskConflicts).RevisionToken);
                Assert.Contains("Review the refreshed card", vm.PersonalCloudSummaryText);
                Assert.Equal(0, setup.SyncCalls);
                Assert.True(vm.CanResolvePersonalCloudTaskConflicts);
                Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(instance, device));
            }
            finally { TestDirectory.Delete(directory); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Conflict_summary_clears_after_either_resolution_or_sync(bool? keepDesktop)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-conflict-summary", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
                await store.InitializeAsync();
                const string instance = "instance_summary", device = "device_summary";
                await store.SavePersonalCloudWorkspaceCapabilitiesAsync(instance, true, true);
                await store.ApplyPersonalCloudChangePageAsync(instance, device, PersonalCloudWorkspaceTests.Page(1,
                    [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()], [PersonalCloudWorkspaceTests.TaskRecord()]));
                var task = (await store.GetTaskAsync("task_test"))!;
                var rejected = await store.PatchTaskWithPersonalCloudIntentAsync(task.Id,
                    new Dictionary<string, object?> { ["title"] = "Desktop title" }, task.Revision, instance, device);
                await store.ParkPersonalCloudTaskConflictAsync(rejected);
                var origin = new Uri("https://summary.example.test/");
                var profile = new PersonalCloudConnectionProfile { ServiceOrigin = origin, InstanceId = instance,
                    DeviceId = device, ArtifactVersion = "synthetic", ConnectedAt = DateTimeOffset.UtcNow };
                var service = new StubSetupService(new(origin, "worker", "database", "synthetic", origin), profile);
                var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), personalCloudSetup: service);
                await vm.RefreshPersonalCloudTaskConflictsAsync();
                Assert.Contains("1 task(s) have conflicting edits", vm.PersonalCloudSummaryText);
                await vm.RunTodoistSyncAsync();
                Assert.Contains("1 task(s) have conflicting edits", vm.PersonalCloudSummaryText);
                service.SyncAction = _ => Task.FromResult(new PersonalCloudSyncResult(0, 0, 2) { BlockedCode = "sequence_gap", TaskConflictCount = 1 });
                await vm.RunTodoistSyncAsync();
                Assert.Contains("sync blocked (sequence_gap)", vm.PersonalCloudSummaryText);
                Assert.Contains("1 task(s) have conflicting edits", vm.PersonalCloudSummaryText);
                Assert.Contains("sync blocked (sequence_gap)", vm.LastSyncResult);
                Assert.Contains("1 task(s) have conflicting edits", vm.LastSyncResult);
                Assert.DoesNotContain("Other changes can still sync", vm.PersonalCloudSummaryText);
                service.SyncAction = null;

                if (keepDesktop is { } choice)
                {
                    var release = new TaskCompletionSource<PersonalCloudSyncResult>();
                    service.SyncAction = _ => release.Task;
                    var resolving = vm.ResolvePersonalCloudTaskConflictAsync(task.Id, choice);
                    Assert.False(vm.CanResolvePersonalCloudTaskConflicts);
                    await vm.ResolvePersonalCloudTaskConflictAsync(task.Id, choice);
                    release.SetResult(new PersonalCloudSyncResult(1, 1, 2));
                    await resolving;
                    service.SyncAction = null;
                    Assert.True(vm.CanResolvePersonalCloudTaskConflicts);
                    Assert.Equal(3, service.SyncCalls);
                }
                else
                {
                    service.SyncAction = async _ =>
                    {
                        await store.ResolvePersonalCloudTaskConflictAsync(instance, task.Id, false);
                        service.SyncAction = null;
                        return new PersonalCloudSyncResult(1, 1, 2);
                    };
                    await vm.RunTodoistSyncAsync();
                }

                Assert.False(vm.HasPersonalCloudTaskConflicts);
                Assert.DoesNotContain("conflicting edits", vm.PersonalCloudSummaryText);
                Assert.Contains("connected", vm.PersonalCloudSummaryText);
                await vm.RunTodoistSyncAsync();
                Assert.DoesNotContain("conflicting edits", vm.PersonalCloudSummaryText);
            }
            finally { TestDirectory.Delete(directory); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_show_both_conflict_values_and_resolution_buttons_rebase_or_adopt(bool keepDesktop)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-conflict-ui", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            await store.InitializeAsync();
            const string instance = "instance_ui_conflict", device = "device_ui_conflict";
            await store.SavePersonalCloudWorkspaceCapabilitiesAsync(instance, true, true);
            await store.ApplyPersonalCloudChangePageAsync(instance, device, PersonalCloudWorkspaceTests.Page(1,
                [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()], [PersonalCloudWorkspaceTests.TaskRecord()]));
            var task = (await store.GetTaskAsync("task_test"))!;
            var rejected = await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["title"] = "Desktop title" }, task.Revision, instance, device);
            await store.ParkPersonalCloudTaskConflictAsync(rejected);
            var cloud = System.Text.Json.JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord(version: 2))!;
            cloud["title"] = "Cloud title"; cloud["notes"] = "Cloud notes";
            await store.ApplyPersonalCloudChangePageAsync(instance, device, PersonalCloudWorkspaceTests.Page(2, tasks: [cloud]));
            if (!keepDesktop)
                await store.CompleteTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 2, instance, device);
            var origin = new Uri("https://ui-conflict.example.test/");
            var profile = new PersonalCloudConnectionProfile { ServiceOrigin = origin, InstanceId = instance, DeviceId = device, ArtifactVersion = "synthetic", ConnectedAt = DateTimeOffset.UtcNow };
            var service = new StubSetupService(new(origin, "worker", "database", "synthetic", origin), profile);
            var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false });
            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences, personalCloudSetup: service);
            var window = new Openza.Tasks.Desktop.Shell.MainWindow(vm) { Width = 1440, Height = 1000 };
            try
            {
                window.Show();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (vm.SelectedNavigation is null || vm.IsBusy) await Task.Delay(10, deadline.Token);
                window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                var settings = window.FindControl<ScrollViewer>("SettingsWorkspace")!;
                while (!settings.IsVisible || !vm.HasPersonalCloudTaskConflicts) await Task.Delay(10, deadline.Token);
                await window.ShowSettingsSectionAsync("Sync");
                Assert.Single(vm.PersonalCloudTaskConflicts);
                Assert.Contains("1 task(s) have conflicting edits", vm.PersonalCloudSummaryText);
                var texts = settings.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                Assert.Contains("Desktop title", texts); Assert.Contains("Cloud title", texts);
                if (!keepDesktop && Environment.GetEnvironmentVariable("OPENZA_CONFLICT_UI_SCREENSHOT_PATH") is { Length: > 0 } screenshot)
                {
                    using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
                    frame.Save(screenshot, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
                var button = settings.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, keepDesktop ? "Keep this computer's version" : "Use cloud version"));
                Assert.Contains("Desktop title", Avalonia.Automation.AutomationProperties.GetName(button));
                if (!keepDesktop)
                {
                    var keep = settings.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Keep this computer's version"));
                    Assert.False(keep.IsEnabled);
                    Assert.Contains(texts, text => text is not null && text.Contains("Complete task") && text.Contains("discards all parked desktop changes"));
                }
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                while (vm.HasPersonalCloudTaskConflicts || service.SyncCalls == 0 || vm.IsSyncing) await Task.Delay(10, deadline.Token);
                Assert.Equal(1, service.SyncCalls);
                Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(instance));
                Assert.Equal(keepDesktop ? "Desktop title" : "Cloud title", (await store.GetTaskAsync("task_test"))!.Title);
                Assert.Equal("Cloud notes", (await store.GetTaskAsync("task_test"))!.Notes);
            }
            finally { window.Close(); await Task.Delay(100); TestDirectory.Delete(directory); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public Task Blank_pairing_code_is_validated_without_attempting_pairing(string code) => fixture.Session.Dispatch(async () =>
    {
        var service = new StubSetupService(new PersonalCloudProvisioningResult(
            new Uri("https://example.test/"), "worker", "database", "1.2.3", new Uri("https://example.test/#setup=unused")));
        service.PairAction = () => Task.FromException<PersonalCloudConnectionProfile>(new InvalidOperationException("Pairing attempt rejected."));
        var vm = CreateViewModel(service);
        var owner = new Window();
        owner.Show();
        var dialog = new Openza.Tasks.Desktop.Dialogs.PersonalCloudSetupWindow(vm, pairExisting: true);
        dialog.Show(owner);
        try
        {
            dialog.FindControl<TextBox>("ExistingCloudAddress")!.Text = "https://example.test/";
            dialog.FindControl<TextBox>("ExistingPairingGrant")!.Text = code;
            dialog.FindControl<Button>("PairExistingButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(100);
            dialog.UpdateLayout();
            using var frame = dialog.CaptureRenderedFrame();
            var output = Environment.GetEnvironmentVariable("OPENZA_CONTROL_SCREENSHOTS");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                frame!.Save(Path.Combine(output, "3-blank-pairing.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }
            Assert.Equal(0, service.PairCalls);
            Assert.Equal(0, service.SyncCalls);
            Assert.False(vm.IsConnectingPersonalCloud);
            Assert.Contains("Enter the pairing code", dialog.FindControl<TextBlock>("PairingError")!.Text);
        }
        finally { dialog.Close(); owner.Close(); }
        return true;
    }, CancellationToken.None);

    [Theory]
    [InlineData("local_budget_exceeded")]
    [InlineData("local_operation_budget_exceeded")]
    public async Task Upload_only_hold_keeps_manual_retry_available_with_visible_pending_recovery(string code)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-upload-hold-ui", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var connection = new PersonalCloudConnectionProfile { ServiceOrigin = new("https://ui-budget.example.test/"),
                    InstanceId = "instance_ui_budget", DeviceId = "device_ui_budget", ArtifactVersion = "synthetic", ConnectedAt = DateTimeOffset.UtcNow };
                var progress = new PersonalCloudInitialSyncProgress(connection.InstanceId, connection.DeviceId, PersonalCloudInitialSyncPhase.Blocked, 10, 100, code);
                var service = new ProgressStubSetupService(connection, progress) {
                    DispatchStatus = new(code, null, DateTimeOffset.UtcNow, code == "local_budget_exceeded" ? DateTimeOffset.UtcNow.AddHours(1) : null,
                        true, 10, 20, 3000, 10000) { PendingEnvelopes = 90, WriteUnitLimit = 45000, BlockingWriteUnits = 45001 },
                };
                var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
                await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false });
                var vm = new MainWindowViewModel(new SqliteTaskStore(Path.Combine(directory, "tasks.db")), new InMemoryCredentialStore(),
                    preferencesStore: preferences, personalCloudSetup: service);
                await vm.InitializeAsync();
                await vm.RunDeferredStartupAsync();
                Assert.Equal("Uploads paused", vm.PersonalCloudStatusText);
                Assert.True(vm.CanRetryInitialSync);
                Assert.Equal(10, vm.InitialSyncProgress!.Acknowledged);
                Assert.False(vm.InitialSyncProgress.IsComplete);
                if (code == "local_operation_budget_exceeded") Assert.Contains("allow-once", vm.PersonalCloudSummaryDetail);
                await vm.RunTodoistSyncAsync();
                Assert.Equal(1, service.SyncCalls);
                Assert.True(vm.CanRetryInitialSync);
                Assert.False(vm.AutomaticSyncEnabled);
            }
            finally { TestDirectory.Delete(directory); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quota_pause_shows_reset_and_backlog_then_resumes_respecting_automatic_sync(bool automaticSync)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-quota-ui", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var origin = new Uri("https://quota-ui.example.test/");
                var connection = new PersonalCloudConnectionProfile { ServiceOrigin = origin, InstanceId = "instance_quota_ui", DeviceId = "device_quota_ui",
                    ArtifactVersion = "synthetic", ConnectedAt = DateTimeOffset.UtcNow };
                var pause = new PersonalCloudDispatchStatus("daily_quota_exceeded", "d1_rows_read", DateTimeOffset.Parse("2026-10-19T12:00:00Z"),
                    DateTimeOffset.Parse("2026-10-20T00:00:00Z"), true, 10, 25, 3000, 10000) { PendingEnvelopes = 9000 };
                var service = new StubSetupService(new(origin, "worker", "database", "synthetic", origin), connection) { DispatchStatus = pause };
                service.SyncAction = _ => Task.FromException<PersonalCloudSyncResult>(pause.ToException());
                var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
                await preferences.SaveAsync(new() { AutomaticSyncEnabled = automaticSync, AutomaticRestorePointsEnabled = false });
                var vm = new MainWindowViewModel(new SqliteTaskStore(Path.Combine(directory, "tasks.db")), new InMemoryCredentialStore(),
                    preferencesStore: preferences, personalCloudSetup: service);
                await vm.InitializeAsync();
                await vm.RunDeferredStartupAsync();
                Assert.Equal("Paused", vm.PersonalCloudStatusText);
                Assert.True(vm.IsPersonalCloudPaused);
                Assert.Contains("reached today's limit", vm.PersonalCloudSummaryText);
                Assert.Contains("2026-10-20 00:00:00 UTC", vm.PersonalCloudSummaryDetail);
                Assert.Contains("9000 changes remain pending", vm.PersonalCloudSummaryDetail);
                Assert.False(vm.CanRetryInitialSync);
                await vm.RunAutomaticTodoistSyncAsync();
                Assert.Equal(automaticSync ? 1 : 0, service.SyncCalls);
                Assert.Equal(automaticSync, preferences.Load().AutomaticSyncEnabled);
                service.DispatchStatus = null;
                service.SyncAction = null;
                if (automaticSync) await vm.RunAutomaticTodoistSyncAsync();
                else await vm.RunTodoistSyncAsync();
                Assert.False(vm.IsPersonalCloudPaused);
                Assert.Equal("Connected", vm.PersonalCloudStatusText);
                Assert.DoesNotContain("today's limit", vm.PersonalCloudSummaryText);
                Assert.Equal(automaticSync, vm.AutomaticSyncEnabled);
                Assert.Equal(automaticSync, preferences.Load().AutomaticSyncEnabled);
                Assert.Equal(automaticSync ? 2 : 1, service.SyncCalls);
            }
            finally { TestDirectory.Delete(directory); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Native_sync_provider_retry_dispatches_the_selected_request_and_disables_while_busy()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-bridge-ui", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var service = new BridgeStubSetupService();
            var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false });
            var vm = new MainWindowViewModel(new SqliteTaskStore(Path.Combine(directory, "tasks.db")), new InMemoryCredentialStore(),
                preferencesStore: preferences, personalCloudSetup: service);
            var window = new Openza.Tasks.Desktop.Shell.MainWindow(vm) { Width = 1440, Height = 900 };
            try
            {
                window.Show();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (vm.SelectedNavigation is null || vm.IsBusy) await Task.Delay(10, deadline.Token);
                var syncNavigation = window.GetVisualDescendants().OfType<Button>().Single(button =>
                    button.Classes.Contains("nav-command") && button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Sync"));
                syncNavigation.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                while (!window.FindControl<ScrollViewer>("SyncWorkspace")!.IsVisible || window.FindControl<Control>("TaskWorkspace")!.IsVisible)
                    await Task.Delay(10, deadline.Token);
                Assert.False(window.FindControl<Control>("SettingsWorkspace")!.IsVisible);
                vm.ProviderRequests.Add(new("local-rejected-ui", "Synthetic task", "Rejected (provider_rejected).", true));
                vm.ProviderRequests.Add(new("local-pending-ui", "Synthetic pending task", "complete · pending_desktop", false));
                vm.ProviderRequests.Add(new("local-uncertain-ui", "Synthetic uncertain task", "Outcome uncertain. Stop and revoke the old desktop, check provider state, then reconcile in Personal Cloud. Automatic retry is blocked.", false));
                window.UpdateLayout();
                Button? retry = null;
                while ((retry = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => Avalonia.Automation.AutomationProperties.GetName(button) == "Try again")) is null)
                    await Task.Delay(10, deadline.Token);
                Assert.True(retry.IsVisible); Assert.True(retry.IsEnabled);
                if (Environment.GetEnvironmentVariable("OPENZA_BRIDGE_UI_SCREENSHOT_PATH") is { Length: > 0 } screenshot)
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(screenshot))!);
                    frame.Save(screenshot, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
                retry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("local-rejected-ui", service.RetriedTaskId); Assert.True(vm.IsSyncing); Assert.False(retry.IsEnabled);
                service.CompleteRetry();
                while (vm.IsSyncing) await Task.Delay(10, deadline.Token);
                Assert.Equal(1, service.SyncCalls); Assert.Contains("send it again", vm.StatusMessage);
            }
            finally { service.CompleteRetry(); window.Close(); await Task.Delay(100); TestDirectory.Delete(directory); }
            return true;
        }, CancellationToken.None);
    }
    [Fact]
    public async Task Normal_provider_sync_then_cloud_upload_preserves_adopted_completion_and_reopening()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var directory = Path.Combine(Path.GetTempPath(), "openza-cloud-composition", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db")); await store.InitializeAsync();
            var raw = new TaskItem { Id = "todoist_synthetic-recurring", ExternalId = "synthetic-recurring",
                IntegrationId = "todoist", ProviderConnectionId = "todoist_default", Title = "Synthetic recurring source", RecurrenceRule = "every day" };
            var source = TaskSyncEngine.ToProviderSourceItem(raw, "todoist_default", new Dictionary<string, string>());
            await store.UpsertProviderSourceItemAsync(source);
            var adopted = (await store.AdoptProviderSourceItemAsync((await store.GetProviderSourceItemsAsync("todoist")).Single().Id))!;
            const string instance = "instance_composition"; const string device = "device_composition";
            var create = await store.EnqueueExistingTaskForPersonalCloudAsync(adopted.Id, instance, device);
            await store.AcknowledgePersonalCloudMutationAsync(instance, device, Accepted(create, 1));
            var completedAt = DateTimeOffset.Parse("2026-10-11T06:00:00Z");
            await store.CompleteTaskWithPersonalCloudIntentAsync(adopted.Id, completedAt, 1, instance, device);
            var credentials = new InMemoryCredentialStore(); await credentials.SaveAsync("todoist-token", "publicfake-token");
            var provider = new SnapshotProvider(raw);
            var connection = new PersonalCloudConnectionProfile { ServiceOrigin = new Uri("https://composition.example.test/"),
                InstanceId = instance, DeviceId = device, ArtifactVersion = "0.1.0-preview.9", ConnectedAt = DateTimeOffset.UtcNow };
            var service = new StubSetupService(new(connection.ServiceOrigin, "worker", "database", connection.ArtifactVersion, connection.ServiceOrigin), connection);
            var uploadCalls = 0;
            service.SyncAction = async _ =>
            {
                uploadCalls++;
                Assert.Equal(uploadCalls, provider.FetchCalls); // Normal Desktop imports before cloud upload.
                var task = (await store.GetTaskAsync(adopted.Id))!;
                Assert.Equal(uploadCalls == 1, task.IsCompleted);
                Assert.Equal(uploadCalls == 1 ? completedAt : (DateTimeOffset?)null, task.CompletedAt);
                var intent = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(instance, device));
                Assert.Equal(uploadCalls == 1 ? "task.complete" : "task.reopen", intent.Operation);
                await store.AcknowledgePersonalCloudMutationAsync(instance, device, Accepted(intent, uploadCalls + 1));
                return new(1, 0, uploadCalls);
            };
            var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false });
            var vm = new MainWindowViewModel(store, credentials, preferencesStore: preferences,
                personalCloudSetup: service, todoistSyncProviderFactory: _ => provider);
            await vm.RunTodoistSyncAsync();
            Assert.Equal(1, service.SyncCalls); Assert.True((await store.GetTaskAsync(adopted.Id))!.IsCompleted);
            await store.ReopenTaskWithPersonalCloudIntentAsync(adopted.Id, completedAt.AddMinutes(1), 2, instance, device);
            provider.Task = raw with { CompletionState = TaskCompletionState.Completed };
            await vm.RunTodoistSyncAsync();
            Assert.Equal(2, service.SyncCalls); Assert.False((await store.GetTaskAsync(adopted.Id))!.IsCompleted);
            Assert.Equal(0, provider.Actions); Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(instance, device));
        }
        finally { TestDirectory.Delete(directory); }
        static string Accepted(PersonalCloudK1OutboxEntry intent, long version) => PersonalCloudK0Codec.Serialize(new
        { protocolVersion = 1, product = "tasks", mutationId = intent.MutationId, outcome = "accepted", entityId = intent.EntityId,
            entityVersion = version, changeSeq = version, serverAcceptedAt = "2026-10-11T06:00:01.000Z" });
    }

    private sealed class SnapshotProvider(TaskItem task) : ISyncProvider
    {
        public TaskItem Task { get; set; } = task;
        public string IntegrationId => "todoist";
        public int FetchCalls { get; private set; }
        public int Actions { get; private set; }
        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default)
        { FetchCalls++; return System.Threading.Tasks.Task.FromResult(new ProviderSnapshot([Task], [], [])); }
        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default)
        { Actions++; return System.Threading.Tasks.Task.CompletedTask; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandoned_backup_can_be_cancelled_by_button_or_window_close_and_retried(bool closeWindow)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var connection = new PersonalCloudConnectionProfile
            {
                ServiceOrigin = new Uri("https://openza-personal-test.workers.dev/"),
                InstanceId = "instance-test", DeviceId = "device-test", ArtifactVersion = "1.2.3", ConnectedAt = DateTimeOffset.UtcNow,
            };
            var service = new StubSetupService(new(connection.ServiceOrigin, "worker-test", "database-test", "1.2.3", connection.ServiceOrigin), connection);
            service.ExportAction = async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Unreachable");
            };
            var vm = CreateViewModel(service);
            var window = new Openza.Tasks.Desktop.Dialogs.PersonalCloudManageWindow(vm);
            window.Show();
            try
            {
                var export = window.FindControl<Avalonia.Controls.Button>("ExportButton")!;
                var cancel = window.FindControl<Avalonia.Controls.Button>("CancelBackupButton")!;
                var result = window.FindControl<TextBlock>("ResultText")!;
                export.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                Assert.True(vm.IsConnectingPersonalCloud);
                Assert.Equal("Waiting for Cloudflare authorization", vm.PersonalCloudStatusText);
                Assert.Equal(vm.PersonalCloudSummaryText, result.Text);
                Assert.Contains("Complete Cloudflare authorization", result.Text);
                Assert.True(cancel.IsVisible);
                Assert.False(export.IsEnabled);
                if (closeWindow) window.Close();
                else cancel.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (vm.IsConnectingPersonalCloud || cancel.IsVisible) await Task.Delay(10, deadline.Token);
                Assert.True(export.IsEnabled);
                Assert.Equal(connection, service.CurrentConnection);
                Assert.Equal("Connected", vm.PersonalCloudStatusText);
                if (!closeWindow)
                {
                    Assert.Contains("cancelled", result.Text);
                    export.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                    Assert.Contains("Complete Cloudflare authorization", result.Text);
                    Assert.DoesNotContain("cancelled", result.Text);
                    cancel.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                    while (vm.IsConnectingPersonalCloud || cancel.IsVisible) await Task.Delay(10, deadline.Token);
                }
                service.ExportAction = null;
                Assert.True(await vm.ExportPersonalCloudAsync((_, _) => Task.CompletedTask));
                Assert.Equal(closeWindow ? 2 : 3, service.ExportCalls);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Authorization_timeout_clears_busy_and_explains_retry_without_saving()
    {
        var service = new StubSetupService(new(new Uri("https://openza-personal-test.workers.dev/"), "worker", "database", "1.2.3", new Uri("https://example.com/")));
        service.ExportAction = _ => Task.FromException<CloudflareD1Export>(new PersonalCloudK0ContractException("oauth_timeout", "private details"));
        var vm = CreateViewModel(service);
        Assert.False(await vm.ExportPersonalCloudAsync((_, _) => throw new InvalidOperationException("Must not save")));
        Assert.False(vm.IsConnectingPersonalCloud);
        Assert.Contains("authorization expired", vm.PersonalCloudSummaryText);
        Assert.Contains("Download backup again", vm.PersonalCloudSummaryText);
        Assert.DoesNotContain("private details", vm.PersonalCloudSummaryText);
    }
    [Fact]
    public void Connect_action_stays_disabled_when_cloudflare_is_not_configured()
    {
        var vm = CreateViewModel(null);

        Assert.False(vm.CanConnectPersonalCloud);
        Assert.Equal("Not connected", vm.PersonalCloudStatusText);
    }

    [Fact]
    public async Task Successful_permanent_setup_reports_the_paired_instance()
    {
        var service = new StubSetupService(new PersonalCloudProvisioningResult(
            new Uri("https://openza-personal-test.workers.dev/"),
            "openza-personal-test",
            "database-test",
            "1.2.3",
            new Uri("https://openza-personal-test.workers.dev/#setup=owner-bootstrap-grant")));
        var vm = CreateViewModel(service);

        await vm.ConnectPersonalCloudAsync();

        Assert.True(vm.CanConnectPersonalCloud);
        Assert.Equal("Connected", vm.PersonalCloudStatusText);
        Assert.Contains("openza-personal-test.workers.dev", vm.PersonalCloudSummaryText, StringComparison.Ordinal);
        Assert.Equal(1, service.ConnectCalls);
    }

    [Fact]
    public async Task Manual_and_automatic_sync_include_connected_personal_cloud()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var connection = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new Uri("https://openza-personal-test.workers.dev/"),
            InstanceId = "instance-test",
            DeviceId = "device-test",
            ArtifactVersion = "1.2.3",
            ConnectedAt = DateTimeOffset.UtcNow,
        };
        var service = new StubSetupService(
            new PersonalCloudProvisioningResult(
                connection.ServiceOrigin,
                "openza-personal-test",
                "database-test",
                connection.ArtifactVersion,
                new Uri("https://openza-personal-test.workers.dev/#setup=owner-bootstrap-grant")),
            connection,
            new PersonalCloudSyncResult(2, 3, 17));
        var path = Path.Combine(Path.GetTempPath(), $"openza-personal-cloud-sync-ui-{Guid.NewGuid():N}.db");
        var store = new SqliteTaskStore(path);
        await store.InitializeAsync();
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), personalCloudSetup: service);

        await vm.RunTodoistSyncAsync();
        vm.SetAutomaticSyncEnabled(true);
        await vm.RunAutomaticTodoistSyncAsync();

        Assert.Equal(2, service.SyncCalls);
        Assert.Contains("Personal Cloud synced", vm.LastSyncResult, StringComparison.Ordinal);
        Assert.Contains("2 uploaded, 3 downloaded", vm.LastSyncResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_cloud_pairing_uses_the_one_time_grant_and_syncs()
    {
        var service = new StubSetupService(new PersonalCloudProvisioningResult(
            new Uri("https://openza-personal-test.workers.dev/"), "worker", "database", "1.2.3",
            new Uri("https://openza-personal-test.workers.dev/#setup=unused")));
        var vm = CreateViewModel(service);

        var connection = await vm.PairExistingPersonalCloudAsync(
            "https://openza-personal-test.workers.dev/", "pair-this-is-a-long-one-time-code", true);

        Assert.NotNull(connection);
        Assert.Equal("Connected", vm.PersonalCloudStatusText);
        Assert.Equal(1, service.PairCalls);
        Assert.Equal(1, service.SyncCalls);
        Assert.True(service.LastProviderBridge);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pairing_saves_a_copy_of_this_computers_tasks_first_or_changes_nothing(bool copyCanBeSaved)
    {
        var service = new StubSetupService(new PersonalCloudProvisioningResult(
            new Uri("https://openza-personal-test.workers.dev/"), "worker", "database", "1.2.3",
            new Uri("https://openza-personal-test.workers.dev/#setup=unused")));
        var directory = Path.Combine(Path.GetTempPath(), $"openza-pre-pairing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_before_pairing", Title = "Synthetic task", SpaceId = SpaceIds.Default });
        var backupDirectory = Path.Combine(directory, "restore-points");
        if (!copyCanBeSaved) await File.WriteAllTextAsync(backupDirectory, "not a folder");
        var backups = new BackupService(store.DatabasePath, backupDirectory);
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), personalCloudSetup: service, backupService: backups);

        var connection = await vm.PairExistingPersonalCloudAsync(
            "https://openza-personal-test.workers.dev/", "pair-this-is-a-long-one-time-code", false);

        if (copyCanBeSaved)
        {
            Assert.NotNull(connection);
            Assert.Equal(1, service.PairCalls);
            var copy = Assert.Single(backups.ListBackupInfo());
            Assert.Equal(BackupReasons.PrePairing, copy.Reason);
            Assert.Equal(1, copy.TaskCount);
        }
        else
        {
            Assert.Null(connection);
            Assert.Equal(0, service.PairCalls);
            Assert.Equal("Needs attention", vm.PersonalCloudStatusText);
            Assert.Contains("Nothing was changed.", vm.PersonalCloudSummaryText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Personal_Cloud_pairing_alone_enables_first_use_sync_until_disconnected()
    {
        var origin = new Uri("https://openza-personal-test.workers.dev/");
        var service = new StubSetupService(new(origin, "worker", "database", "1.2.3", origin));
        var vm = CreateViewModel(service);
        var syncAvailability = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.HasConnectedTaskApp))
                syncAvailability.Add(vm.HasConnectedTaskApp);
        };

        Assert.False(vm.HasConnectedTaskApp);
        Assert.NotNull(await vm.PairExistingPersonalCloudAsync(origin.AbsoluteUri, "synthetic-pair-code-1234567890", false));
        Assert.True(vm.HasConnectedTaskApp);
        Assert.Contains(true, syncAvailability);

        syncAvailability.Clear();
        Assert.True(await vm.DisconnectPersonalCloudAsync());
        Assert.False(vm.HasConnectedTaskApp);
        Assert.Contains(false, syncAvailability);
    }

    [Theory]
    [InlineData("contract")]
    [InlineData("transport")]
    [InlineData("cancel")]
    public async Task First_sync_failure_after_pairing_preserves_connection_and_does_not_request_a_new_code(string failure)
    {
        var origin = new Uri("https://openza-personal-test.workers.dev/");
        var service = new StubSetupService(new(origin, "worker", "database", "1.2.3", origin));
        using var cancellation = new CancellationTokenSource();
        service.SyncAction = token =>
        {
            if (failure == "cancel")
            {
                cancellation.Cancel();
                return Task.FromCanceled<PersonalCloudSyncResult>(token);
            }
            return Task.FromException<PersonalCloudSyncResult>(failure == "contract"
                ? new PersonalCloudK0ContractException("entity_exists", "private details")
                : new HttpRequestException("private details"));
        };
        var vm = CreateViewModel(service);
        var paired = await vm.PairExistingPersonalCloudAsync(origin.AbsoluteUri, "synthetic-pair-code-1234567890", false, cancellation.Token);
        Assert.NotNull(paired);
        Assert.Equal(service.CurrentConnection, paired);
        Assert.True(vm.IsPersonalCloudConnected);
        Assert.False(vm.IsConnectingPersonalCloud);
        Assert.Equal("Manage Personal Cloud", vm.PersonalCloudActionText);
        Assert.Contains("computer is connected", vm.PersonalCloudSummaryText);
        Assert.Contains("Press Sync", vm.PersonalCloudSummaryText);
        Assert.DoesNotContain("rejected", vm.PersonalCloudSummaryText);
        Assert.DoesNotContain("private details", vm.PersonalCloudSummaryText);
        Assert.Equal(1, service.PairCalls);
    }

    [Fact]
    public async Task Connected_cloud_management_exports_updates_disconnects_and_preserves_local_tasks()
    {
        var connection = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new Uri("https://openza-personal-test.workers.dev/"),
            InstanceId = "instance-test",
            DeviceId = "device-test",
            ArtifactVersion = "1.2.3",
            ConnectedAt = DateTimeOffset.UtcNow,
        };
        var service = new StubSetupService(
            new PersonalCloudProvisioningResult(
                connection.ServiceOrigin, "openza-personal-test", "database-test", "1.2.4",
                new Uri("https://openza-personal-test.workers.dev/#setup=unused")),
            connection);
        var vm = CreateViewModel(service);

        var saved = false;
        Assert.True(await vm.ExportPersonalCloudAsync((export, _) =>
        {
            Assert.Equal("openza-personal-cloud.sql", export.FileName);
            saved = true;
            return Task.CompletedTask;
        }));
        Assert.True(saved);
        Assert.Equal("Personal Cloud backup saved.", vm.PersonalCloudSummaryText);
        Assert.True(await vm.UpgradePersonalCloudAsync());
        Assert.True(await vm.DisconnectPersonalCloudAsync());

        Assert.Equal(1, service.ExportCalls);
        Assert.Equal(1, service.UpgradeCalls);
        Assert.Equal(1, service.DisconnectCalls);
        Assert.False(vm.IsPersonalCloudConnected);
        Assert.Equal("Not connected", vm.PersonalCloudStatusText);
        Assert.Equal("Set up Personal Cloud", vm.PersonalCloudActionText);
    }

    [Fact]
    public async Task Management_desktop_update_requirement_shows_the_update_message_without_claiming_no_cloud_change()
    {
        var origin = new Uri("https://openza-personal-test.workers.dev/");
        const string message = "This Personal Cloud needs Openza Desktop 9.0.0 or newer. Update Openza Desktop first.";
        var service = new StubSetupService(new(origin, "worker", "database", "1.2.3", origin))
        {
            UpgradeAction = _ => Task.FromException<PersonalCloudUpgradeResult>(
                new PersonalCloudK0ContractException("desktop_update_required", message)),
        };
        var vm = CreateViewModel(service);

        Assert.False(await vm.UpgradePersonalCloudAsync());

        Assert.Equal(message, vm.PersonalCloudSummaryText);
        Assert.Equal("Needs attention", vm.PersonalCloudStatusText);
        Assert.False(vm.IsConnectingPersonalCloud);
        Assert.Equal(1, service.UpgradeCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Backup_save_cancellation_or_failure_does_not_report_success_or_change_connection(bool cancelled)
    {
        var connection = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new Uri("https://openza-personal-test.workers.dev/"),
            InstanceId = "instance-test", DeviceId = "device-test", ArtifactVersion = "1.2.3", ConnectedAt = DateTimeOffset.UtcNow,
        };
        var service = new StubSetupService(new(connection.ServiceOrigin, "worker-test", "database-test", "1.2.3", connection.ServiceOrigin), connection);
        var vm = CreateViewModel(service);

        var success = await vm.ExportPersonalCloudAsync((_, _) => cancelled
            ? Task.FromException(new OperationCanceledException())
            : Task.FromException(new IOException("private download details must not be displayed")));

        Assert.False(success);
        Assert.Equal(1, service.ExportCalls);
        Assert.Equal(connection, service.CurrentConnection);
        Assert.False(vm.IsConnectingPersonalCloud);
        Assert.DoesNotContain("backup saved", vm.PersonalCloudSummaryText);
        Assert.DoesNotContain("private download details", vm.PersonalCloudSummaryText);
        Assert.Equal(cancelled ? "Connected" : "Needs attention", vm.PersonalCloudStatusText);
    }

    private static MainWindowViewModel CreateViewModel(IPersonalCloudSetupService? service)
    {
        var path = Path.Combine(Path.GetTempPath(), $"openza-personal-cloud-ui-{Guid.NewGuid():N}.db");
        return new MainWindowViewModel(new SqliteTaskStore(path), new InMemoryCredentialStore(), personalCloudSetup: service);
    }

    private sealed class EmptyTodoistSyncProvider : ISyncProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;
        public int FetchCount { get; private set; }

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default)
        {
            FetchCount++;
            return Task.FromResult(new ProviderSnapshot([], [], []));
        }

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private class StubSetupService(
        PersonalCloudProvisioningResult result,
        PersonalCloudConnectionProfile? connection = null,
        PersonalCloudSyncResult? syncResult = null) : IPersonalCloudSetupService, IPersonalCloudDispatchStatusService
    {
        private PersonalCloudConnectionProfile? _connection = connection;
        public bool IsConfigured => true;
        public PersonalCloudDispatchStatus? DispatchStatus { get; set; }
        public Task<PersonalCloudDispatchStatus?> GetDispatchStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(DispatchStatus);
        public PersonalCloudConnectionProfile? CurrentConnection => _connection;
        public Task OpenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int SyncCalls { get; private set; }
        public Func<CancellationToken, Task<PersonalCloudSyncResult>>? SyncAction { get; set; }
        public virtual Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default)
        {
            SyncCalls++;
            return SyncAction?.Invoke(cancellationToken) ?? Task.FromResult(syncResult ?? new PersonalCloudSyncResult(0, 0, 0));
        }
        public int ExportCalls { get; private set; }
        public Func<CancellationToken, Task<CloudflareD1Export>>? ExportAction { get; set; }
        public Task<CloudflareD1Export> ExportAsync(CancellationToken cancellationToken = default)
        { ExportCalls++; return ExportAction?.Invoke(cancellationToken) ?? Task.FromResult(new CloudflareD1Export("openza-personal-cloud.sql", new Uri("https://downloads.example/openza.sql"))); }
        public int UpgradeCalls { get; private set; }
        public Func<CancellationToken, Task<PersonalCloudUpgradeResult>>? UpgradeAction { get; set; }
        public Task<PersonalCloudUpgradeResult> UpgradeAsync(CancellationToken cancellationToken = default)
        { UpgradeCalls++; return UpgradeAction?.Invoke(cancellationToken) ?? Task.FromResult(new PersonalCloudUpgradeResult(result.ArtifactVersion)); }
        public int DisconnectCalls { get; private set; }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        { DisconnectCalls++; _connection = null; return Task.CompletedTask; }
        public int RemoveCalls { get; private set; }
        public Task RemoveAsync(CancellationToken cancellationToken = default)
        { RemoveCalls++; _connection = null; return Task.CompletedTask; }
        public int ConnectCalls { get; private set; }
        public Task<PersonalCloudProvisioningResult> ConnectAsync(
            CancellationToken cancellationToken = default,
            IProgress<PersonalCloudSetupProgress>? progress = null)
        { ConnectCalls++; return Task.FromResult(result); }
        public int PairCalls { get; private set; }
        public Func<Task<PersonalCloudConnectionProfile>>? PairAction { get; set; }
        public bool LastProviderBridge { get; private set; }
        public Task<PersonalCloudConnectionProfile> PairExistingAsync(
            Uri serviceOrigin,
            string grant,
            string deviceName,
            bool providerBridge,
            CancellationToken cancellationToken = default)
        {
            PairCalls++;
            if (PairAction is not null) return PairAction();
            LastProviderBridge = providerBridge;
            _connection = new PersonalCloudConnectionProfile
            {
                ServiceOrigin = serviceOrigin,
                InstanceId = "instance-test",
                DeviceId = "device-test",
                ArtifactVersion = "1.2.3",
                ConnectedAt = DateTimeOffset.UtcNow,
            };
            return Task.FromResult(_connection!);
        }
    }

    private sealed class ProgressStubSetupService(PersonalCloudConnectionProfile connection, PersonalCloudInitialSyncProgress progress)
        : StubSetupService(new(connection.ServiceOrigin, "worker", "database", "synthetic", connection.ServiceOrigin), connection), IPersonalCloudInitialSyncProgressService
    {
        public event Action<PersonalCloudInitialSyncProgress>? InitialSyncProgressChanged { add { } remove { } }
        public Task<PersonalCloudInitialSyncProgress?> GetInitialSyncProgressAsync(CancellationToken cancellationToken = default) => Task.FromResult<PersonalCloudInitialSyncProgress?>(progress);
    }

    private sealed class BridgeStubSetupService() : StubSetupService(new(new Uri("https://bridge.example.test/"), "worker", "database", "0.1.0-preview.9", new Uri("https://bridge.example.test/")),
        new() { ServiceOrigin = new Uri("https://bridge.example.test/"), InstanceId = "instance-ui", DeviceId = "device-ui", ArtifactVersion = "0.1.0-preview.9", ConnectedAt = DateTimeOffset.UtcNow }), IPersonalCloudProviderBridgeService
    {
        private readonly TaskCompletionSource _retry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? RetriedTaskId { get; private set; }
        public Task RetryProviderCommandAsync(string taskId, CancellationToken cancellationToken = default)
        { RetriedTaskId = taskId; return _retry.Task.WaitAsync(cancellationToken); }
        public void CompleteRetry() => _retry.TrySetResult();
        public Task<PersonalCloudProviderBridgeResult> RunProviderBridgeAsync(IReadOnlyList<PersonalCloudConfiguredProvider> providers,
            CancellationToken cancellationToken = default) => Task.FromResult(new PersonalCloudProviderBridgeResult(0, 0, 0, 0));
    }
}
