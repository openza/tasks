using System.Collections.Specialized;
using System.Reflection;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class DesktopStartupRefreshTests(EditorTestSession fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_publishes_workspace_before_maintenance_and_compacts_only_after_a_restore_point(bool canBackUp)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("openza-desktop-startup-");
            try
            {
                var path = Path.Combine(directory.FullName, "tasks.db");
                var backupDirectory = Path.Combine(directory.FullName, "restore-points");
                if (!canBackUp) await File.WriteAllTextAsync(backupDirectory, "not a directory");
                var store = new SqliteTaskStore(path);
                await store.InitializeAsync();
                await store.UpsertTaskAsync(new TaskItem { Id = "task", Title = "Visible before maintenance" });
                await using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    await db.OpenAsync();
                    using var command = db.CreateCommand();
                    command.CommandText = "INSERT INTO personal_cloud_history_maintenance VALUES (1, 1)";
                    await command.ExecuteNonQueryAsync();
                }

                var dailyExistedAtCompaction = false;
                var backup = new BackupService(path, backupDirectory, databaseReplacementLeaseFactory: () =>
                {
                    dailyExistedAtCompaction = new BackupService(path, backupDirectory).ListBackupInfo()
                        .Any(info => info.Reason == BackupReasons.Daily);
                    return new MemoryStream();
                });
                var preferences = new DesktopPreferencesStore(Path.Combine(directory.FullName, "settings.json"));
                await preferences.SaveAsync(new() { AutomaticRestorePointsEnabled = true, AutomaticSyncEnabled = false });
                var credentials = new BlockingCredentials();
                var vm = new MainWindowViewModel(store, credentials, preferencesStore: preferences, backupService: backup);
                await vm.InitializeAsync();
                Assert.Single(vm.Tasks);
                Assert.Equal(1, vm.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox).Count);
                Assert.False(credentials.Started.Task.IsCompleted);
                Assert.False(Directory.Exists(backupDirectory));

                var deferred = vm.RunDeferredStartupAsync();
                try
                {
                    await credentials.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(vm.IsFinishingStartup);
                    Assert.False(vm.IsBusy);
                    Assert.False(vm.IsSyncing);
                    Assert.Equal(canBackUp, dailyExistedAtCompaction);
                    if (canBackUp)
                        Assert.Contains(backup.ListBackupInfo(), info => info.Reason == BackupReasons.PreCompaction);
                    else
                        Assert.Contains("Could not finish startup maintenance", vm.StatusMessage);
                }
                finally { credentials.Release.TrySetResult(null); await deferred; }
                Assert.False(vm.IsFinishingStartup);
            }
            finally { TestDirectory.Delete(directory.FullName); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Large_refresh_reads_off_dispatcher_and_preserves_items_until_they_change()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("openza-desktop-refresh-");
            try
            {
                var sqlite = new SqliteTaskStore(Path.Combine(directory.FullName, "tasks.db"));
                await sqlite.InitializeAsync();
                var project = new ProjectItem { Id = "project", Name = "Project" };
                var label = new LabelItem { Id = "label", Name = "Label" };
                await sqlite.UpsertProjectAsync(project);
                await sqlite.UpsertLabelAsync(label);
                for (var index = 0; index < 2_000; index++)
                    await sqlite.UpsertTaskAsync(new TaskItem
                    {
                        Id = $"task-{index}", Title = $"Task {index}", ProjectId = project.Id, Labels = [label],
                    });

                var store = DispatchProxy.Create<ITaskStore, ThreadCheckingStore>();
                var proxy = (ThreadCheckingStore)store;
                proxy.Inner = sqlite;
                var preferences = new DesktopPreferencesStore(Path.Combine(directory.FullName, "settings.json"));
                var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
                await vm.InitializeAsync();
                var selectedProject = Assert.Single(vm.ProjectItems);
                await vm.SelectProjectAsync(selectedProject);
                var paneRows = vm.ProjectPaneRows;
                var allTasksRow = paneRows[0];
                await vm.SelectTaskAsync(vm.Tasks[0]);
                var selectedTask = vm.SelectedTask;
                var taskEntry = vm.TaskEntries.First(entry => entry.Task == selectedTask);
                var projectOption = vm.ProjectOptions[1];
                var suggestion = Assert.Single(vm.LabelSuggestions);
                var changes = new List<NotifyCollectionChangedAction>();
                vm.Tasks.CollectionChanged += (_, e) => changes.Add(e.Action);
                vm.TaskEntries.CollectionChanged += (_, e) => changes.Add(e.Action);
                vm.ProjectItems.CollectionChanged += (_, e) => changes.Add(e.Action);
                ((INotifyCollectionChanged)paneRows).CollectionChanged += (_, e) => changes.Add(e.Action);
                vm.ProjectOptions.CollectionChanged += (_, e) => changes.Add(e.Action);
                vm.LabelSuggestions.CollectionChanged += (_, e) => changes.Add(e.Action);

                await vm.ApplySearchAsync();
                Assert.Empty(changes);
                Assert.Empty(proxy.UiThreadReads);
                Assert.Equal(2_000, vm.Tasks.Count);
                Assert.Same(selectedTask, vm.SelectedTask);
                Assert.Same(selectedProject, vm.SelectedProject);
                Assert.Same(paneRows, vm.ProjectPaneRows);
                Assert.Same(allTasksRow, Assert.Single(paneRows, row => row.Title == "All tasks"));
                Assert.Same(selectedProject, vm.SelectedProjectPaneRow);
                Assert.Contains(taskEntry, vm.TaskEntries);
                Assert.Same(projectOption, vm.ProjectOptions[1]);
                Assert.Same(suggestion, Assert.Single(vm.LabelSuggestions));

                await sqlite.UpsertTaskAsync(selectedTask!.Task with { Title = "Edited elsewhere" });
                await sqlite.UpsertProjectAsync(project with { Name = "Renamed project" });
                await vm.ApplySearchAsync();
                Assert.Equal("Edited elsewhere", vm.SelectedTask?.Title);
                Assert.Same(vm.SelectedTask, taskEntry.Task);
                Assert.Same(selectedProject, vm.SelectedProject);
                Assert.Same(selectedProject, Assert.Single(paneRows, row => row.Title == "Renamed project"));

                vm.SearchText = "no matching tasks";
                await vm.ApplySearchAsync();
                Assert.Empty(vm.Tasks);
                Assert.Empty(vm.TaskEntries);
                Assert.Null(vm.SelectedTask);
                Assert.Same(selectedProject, vm.SelectedProject);
                Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, changes);
            }
            finally { TestDirectory.Delete(directory.FullName); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Switching_tasks_hides_previous_details_and_rejects_stale_reads(bool blockSubtasks)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("openza-desktop-task-details-");
            try
            {
                var sqlite = new SqliteTaskStore(Path.Combine(directory.FullName, "tasks.db"));
                await sqlite.InitializeAsync();
                foreach (var id in new[] { "first", "second", "third" })
                {
                    await sqlite.UpsertTaskAsync(new TaskItem { Id = id, Title = id });
                    await sqlite.UpsertTaskAsync(new TaskItem { Id = $"{id}-child", Title = id, ParentId = id });
                    await sqlite.UpsertTaskExternalLinkAsync(new TaskExternalLinkInfo
                    {
                        Id = $"{id}-link", TaskId = id, IntegrationId = IntegrationIds.GitHub,
                        Kind = TaskExternalLinkKinds.Issue, ExternalId = $"example/repo#{id}",
                    });
                }

                var store = DispatchProxy.Create<ITaskStore, ThreadCheckingStore>();
                var proxy = (ThreadCheckingStore)store;
                proxy.Inner = sqlite;
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                proxy.Intercept = (method, args) => blockSubtasks
                    ? method.Name == nameof(ITaskStore.GetTasksAsync) && args?[0] is TaskQuery { ParentId: "second" }
                        ? Pause(() => sqlite.GetTasksAsync((TaskQuery)args[0]!)) : null
                    : method.Name == nameof(ITaskStore.GetTaskExternalLinksAsync) && Equals(args?[0], "second")
                        ? Pause(() => sqlite.GetTaskExternalLinksAsync("second")) : null;

                async Task<T> Pause<T>(Func<Task<T>> read)
                {
                    entered.SetResult();
                    await release.Task;
                    return await read();
                }

                var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(),
                    preferencesStore: new DesktopPreferencesStore(Path.Combine(directory.FullName, "settings.json")));
                await vm.InitializeAsync();
                await vm.SelectTaskAsync(vm.Tasks.Single(row => row.Task.Id == "first"));
                Assert.Equal("first-child", Assert.Single(vm.VisibleSubtasks).Task.Id);
                Assert.Equal("first-link", vm.SelectedGitHubLink?.Id);
                var pending = vm.SelectTaskAsync(vm.Tasks.Single(row => row.Task.Id == "second"));
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (blockSubtasks)
                    {
                        Assert.Empty(vm.Subtasks);
                        Assert.Empty(vm.VisibleSubtasks);
                    }
                    else
                        Assert.Equal("second-child", Assert.Single(vm.VisibleSubtasks).Task.Id);
                    Assert.Null(vm.SelectedGitHubLink);
                    Assert.Equal("Create GitHub issue", vm.GitHubActionText);
                    await vm.SelectTaskAsync(vm.Tasks.Single(row => row.Task.Id == "third"));
                }
                finally { release.TrySetResult(); await pending; }
                Assert.Equal("third-child", Assert.Single(vm.VisibleSubtasks).Task.Id);
                Assert.Equal("third-link", vm.SelectedGitHubLink?.Id);
                Assert.Equal("Open GitHub issue", vm.GitHubActionText);
            }
            finally { TestDirectory.Delete(directory.FullName); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reminder_edit_during_post_save_refresh_is_preserved_and_saved(bool clearReminder)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("openza-desktop-reminder-refresh-");
            try
            {
                var sqlite = new SqliteTaskStore(Path.Combine(directory.FullName, "tasks.db"));
                await sqlite.InitializeAsync();
                var originalReminder = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds());
                DateTimeOffset? editedReminder = clearReminder ? null : originalReminder.AddHours(1);
                await sqlite.UpsertTaskAsync(new TaskItem { Id = "task", Title = "Original", ReminderAt = originalReminder });
                var store = DispatchProxy.Create<ITaskStore, ThreadCheckingStore>();
                var proxy = (ThreadCheckingStore)store;
                proxy.Inner = sqlite;
                var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(),
                    preferencesStore: new DesktopPreferencesStore(Path.Combine(directory.FullName, "settings.json")));
                await vm.InitializeAsync();
                await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var snapshots = 0;
                proxy.Intercept = (method, args) => method.Name == nameof(ITaskStore.GetTaskListRefreshSnapshotAsync) &&
                    Interlocked.Increment(ref snapshots) == 1 ? Pause((TaskQuery)args![0]!) : null;

                async Task<TaskListRefreshSnapshot> Pause(TaskQuery query)
                {
                    var snapshot = await sqlite.GetTaskListRefreshSnapshotAsync(query);
                    entered.SetResult();
                    await release.Task;
                    return snapshot;
                }

                vm.DetailTitle = "Saved title";
                var save = vm.SaveSelectedAsync();
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    vm.DetailReminder = editedReminder;
                }
                finally { release.TrySetResult(); await save; }
                Assert.True(await save);
                var stored = await sqlite.GetTaskAsync("task");
                Assert.Equal("Saved title", stored?.Title);
                Assert.Equal(editedReminder, stored?.ReminderAt);
                Assert.Equal(editedReminder, vm.DetailReminder);
            }
            finally { TestDirectory.Delete(directory.FullName); }
            return true;
        }, CancellationToken.None);
    }

    public class ThreadCheckingStore : DispatchProxy
    {
        public ITaskStore Inner { get; set; } = null!;
        public List<string> UiThreadReads { get; } = [];
        public Func<MethodInfo, object?[]?, object?>? Intercept { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name is nameof(ITaskStore.GetLabelsAsync) or nameof(ITaskStore.GetTaskListRefreshSnapshotAsync)
                or nameof(ITaskStore.GetProjectsAsync) or nameof(ITaskStore.GetTaskExternalLinksAsync)
                or nameof(ITaskStore.GetTasksAsync) && Dispatcher.UIThread.CheckAccess())
                UiThreadReads.Add(targetMethod.Name);
            return Intercept?.Invoke(targetMethod, args) ?? targetMethod.Invoke(Inner, args);
        }
    }

    private sealed class BlockingCredentials : ICredentialStore
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return Release.Task;
        }
        public Task SaveAsync(string key, string value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
