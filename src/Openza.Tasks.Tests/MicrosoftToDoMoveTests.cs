using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed class MicrosoftToDoMoveTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-mstodo-move", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Move_links_lists_imports_only_waiting_open_tasks_and_disconnect_keeps_them()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, viewModel, provider) = await CreateAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "work", Name = "Work" });
        var service = new TaskApplicationService(store);
        var existing = await service.CreateProjectAsync("work", "Existing");
        provider.Tasks =
        [
            Source("first", "list1"),
            Source("second", "list2"),
            Source("completed", "list1") with { CompletionState = TaskCompletionState.Completed },
            Source("ignored", "list1"),
            Source("unmapped", "list3"),
        ];
        await viewModel.RunTodoistSyncAsync();
        var sources = await store.GetProviderSourceItemsAsync(IntegrationIds.MicrosoftToDo);
        await store.SkipProviderSourceItemAsync(sources.Single(item => item.ExternalId == "ignored").Id);
        var options = Assert.IsType<MicrosoftToDoMoveOptions>(await viewModel.GetMicrosoftToDoMoveOptionsAsync());
        Assert.Equal(4, options.Lists.Count);
        var summary = await viewModel.MoveMicrosoftToDoListsAsync(options.AccountId,
        [
            new("list1", "First", SpaceIds.Default, null),
            new("list2", "Second", "work", existing.Id),
            new("list3", "Third", null, null),
            new("list4", "Empty", "work", null),
        ], new BatchProgressViewModel());

        Assert.Equal("3 lists linked · 1 list skipped · 2 tasks added · 3 tasks skipped", summary);
        var destinations = await service.GetMicrosoftToDoDestinationsAsync(options.AccountId);
        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });
        Assert.Equal(2, tasks.Count);
        var first = tasks.Single(task => task.Title == "first");
        Assert.Equal(destinations["list1"]!.ProjectId, first.ProjectId);
        Assert.Equal(2, first.Priority);
        Assert.Equal(TaskWorkflowStatus.Inbox, first.WorkflowStatus);
        Assert.Equal(existing.Id, tasks.Single(task => task.Title == "second").ProjectId);
        Assert.Null(destinations["list3"]);
        Assert.Equal("Empty", (await store.GetProjectAsync(destinations["list4"]!.ProjectId))!.Name);
        Assert.Empty(await service.GetMicrosoftToDoDestinationsAsync("some-other-account"));

        provider.Tasks = [.. provider.Tasks, Source("later", "list1")];
        await viewModel.RunTodoistSyncAsync();
        Assert.Equal(2, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);
        var waiting = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.MicrosoftToDo),
            item => item.ExternalId == "later");
        await viewModel.AdoptConnectedTaskAsync(new ConnectedTaskViewModel(waiting));
        var later = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }),
            task => task.Title == "later");
        Assert.Equal(first.ProjectId, later.ProjectId);

        await viewModel.DisconnectMicrosoftAsync();
        Assert.False(viewModel.IsMicrosoftToDoConnected);
        Assert.Equal(3, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);
    }

    [Fact]
    public async Task Move_Stop_keeps_committed_tasks_and_resuming_reuses_the_project()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, viewModel, provider) = await CreateAsync();
        provider.Tasks = Enumerable.Range(0, 43).Select(index => Source($"task-{index}", "list1")).ToArray();
        await viewModel.RunTodoistSyncAsync();
        var accountId = (await viewModel.GetMicrosoftToDoMoveOptionsAsync())!.AccountId;
        var progress = new BatchProgressViewModel();
        progress.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BatchProgressViewModel.Completed) && progress.Completed > 0)
                progress.Stop();
        };

        var stopped = await viewModel.MoveMicrosoftToDoListsAsync(accountId,
            [new("list1", "First", SpaceIds.Default, null)], progress);
        Assert.StartsWith("Stopped", stopped);
        Assert.Equal(20, progress.Completed);
        Assert.Equal(20, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);

        var project = (await viewModel.GetMicrosoftToDoMoveOptionsAsync())!.Destinations["list1"]!;
        await viewModel.MoveMicrosoftToDoListsAsync(accountId,
            [new("list1", "First", project.SpaceId, project.ProjectId)], new BatchProgressViewModel());
        Assert.Single(await store.GetProjectsAsync());
        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });
        Assert.Equal(43, tasks.Count);
        Assert.All(tasks, task => Assert.Equal(project.ProjectId, task.ProjectId));
    }

    private async Task<(SqliteTaskStore Store, MainWindowViewModel ViewModel, MicrosoftProvider Provider)> CreateAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "settings.json"));
        await preferences.SaveAsync(new() { MicrosoftToDoAccount = new("move-test-account", "move@example.invalid") });
        var provider = new MicrosoftProvider();
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences,
            microsoftAuth: new MicrosoftAuth(), microsoftSyncProviderFactory: _ => provider,
            syncRuntimeOverride: OpenzaRuntimeContext.Create(OpenzaChannel.Dev, _directory));
        return (store, viewModel, provider);
    }

    [Fact]
    public async Task Disconnect_takes_over_repeating_tasks_and_reconnecting_does_not_link_them_again()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, viewModel, provider) = await CreateAsync();
        var daily = RepeatRule.Daily().ToString();
        var today = DateOnly.FromDateTime(DateTime.Now);
        provider.Tasks =
        [
            Source("daily", "list1") with { RecurrenceRule = daily, DeadlineOn = today },
            Source("unreadable", "list1") with { RecurrenceRule = "relativeYearly", DeadlineOn = today },
            Source("once", "list1"),
        ];
        await viewModel.RunTodoistSyncAsync();
        foreach (var item in await store.GetProviderSourceItemsAsync(IntegrationIds.MicrosoftToDo))
            await viewModel.AdoptConnectedTaskAsync(new ConnectedTaskViewModel(item));

        await viewModel.DisconnectMicrosoftAsync();

        Assert.Equal("Microsoft To Do disconnected; 1 repeating task now repeats in Openza", viewModel.StatusMessage);
        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });
        var taken = tasks.Single(task => task.Title == "daily");
        Assert.Equal((daily, (string?)null), (taken.RecurrenceRule, taken.SourceIntegrationId));
        Assert.True(TaskApplicationService.HasOpenzaRepeat(taken));
        Assert.Equal(IntegrationIds.MicrosoftToDo, tasks.Single(task => task.Title == "unreadable").SourceIntegrationId);
        Assert.Equal(IntegrationIds.MicrosoftToDo, tasks.Single(task => task.Title == "once").SourceIntegrationId);

        var service = new TaskApplicationService(store);
        await service.SetCompletedAsync(taken.Id, true);
        var next = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }),
            task => task.Title == "daily" && task.IsOpen);
        Assert.Equal(today.AddDays(1), next.DeadlineOn);

        // Signed in again, as the Connect button leaves it.
        await new DesktopPreferencesStore(Path.Combine(_directory, "settings.json"))
            .SaveAsync(new() { MicrosoftToDoAccount = new("move-test-account", "move@example.invalid") });
        await store.SetIntegrationActiveAsync(IntegrationIds.MicrosoftToDo, true);
        await store.SetIntegrationConfiguredAsync(IntegrationIds.MicrosoftToDo, true);
        await viewModel.RunTodoistSyncAsync();
        Assert.Equal(4, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);
        Assert.Null((await store.GetTaskAsync(taken.Id))!.SourceIntegrationId);
    }

    [Fact]
    public async Task Delete_removes_a_To_Do_task_from_Openza_only_and_Undo_brings_it_back_unlinked()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var (store, viewModel, provider) = await CreateAsync();
        provider.Tasks = [Source("gone", "list1")];
        await viewModel.RunTodoistSyncAsync();
        var item = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.MicrosoftToDo));
        await viewModel.AdoptConnectedTaskAsync(new ConnectedTaskViewModel(item));
        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));

        await viewModel.DeleteSelectedAsync(task);
        Assert.Equal("Removed from Openza. It stays in Microsoft To Do.", viewModel.StatusMessage);
        await viewModel.RunTodoistSyncAsync();
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.MicrosoftToDo));

        await viewModel.ChangeRecentlyDeletedAsync(task.Id, permanently: false);
        Assert.Equal("Restored. It is no longer linked to Microsoft To Do.", viewModel.StatusMessage);
        await viewModel.RunTodoistSyncAsync();
        var restored = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        Assert.Equal((task.Id, (string?)null), (restored.Id, restored.SourceIntegrationId));
    }

    private static TaskItem Source(string title, string list) => new()
    {
        Id = title, ExternalId = title, IntegrationId = IntegrationIds.MicrosoftToDo,
        Title = title, ProjectId = list, Priority = 1,
    };

    private sealed class MicrosoftProvider : ISyncProvider
    {
        public string IntegrationId => IntegrationIds.MicrosoftToDo;
        public IReadOnlyList<TaskItem> Tasks { get; set; } = [];
        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot(Tasks, Enumerable.Range(1, 4).Select(index => new ProjectItem
            {
                Id = $"list{index}", Name = $"List {index}", IntegrationId = IntegrationIds.MicrosoftToDo,
            }).ToArray(), []));
        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class MicrosoftAuth : IDesktopMicrosoftAuthService
    {
        public Task<MicrosoftAccess> ConnectAsync(string feature, Func<SignInCode, Task> showCode, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<string?> GetTokenAsync(string feature, MicrosoftAccount? account, CancellationToken cancellationToken = default) =>
            Task.FromResult(account is null ? null : "fake");
        public Task DisconnectAsync(string feature) => Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
