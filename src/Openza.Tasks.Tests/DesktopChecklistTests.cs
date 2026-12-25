using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

/// <summary>The open task's checklist (openza/tasks#206): add, rename, move, delete with Undo, Turn into project.</summary>
public sealed class DesktopChecklistTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-tasks-checklist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Items_added_in_one_second_keep_the_order_they_were_typed()
    {
        var (store, vm) = await OpenAsync(CreateTask("trip", "Plan the trip"));

        foreach (var title in new[] { "Book flights", "Reserve the hotel", "Copy of passport", "Pack sunscreen", "Buy adapter" })
            Assert.True(await vm.AddChecklistItemAsync(title));

        Assert.Equal(["Book flights", "Reserve the hotel", "Copy of passport", "Pack sunscreen", "Buy adapter"],
            vm.VisibleSubtasks.Select(item => item.Task.Title));
        Assert.Equal("trip", vm.SelectedTask!.Task.Id);
        var stored = await store.GetTasksAsync(new TaskQuery { ParentId = "trip", Kind = TaskListKind.All, IncludeSubtasks = true });
        Assert.Equal(5, stored.Count);
        Assert.All(stored, item => Assert.Equal(TaskItemStatus.None, item.Status));
        Assert.False(await vm.AddChecklistItemAsync("   "));
        Assert.Equal(5, vm.VisibleSubtasks.Count);
    }

    [Fact]
    public async Task Items_can_be_renamed_moved_and_deleted_with_undo_that_keeps_the_task_open()
    {
        var (_, vm) = await OpenAsync(CreateTask("trip", "Plan the trip"));
        foreach (var title in new[] { "One", "Two", "Three" }) await vm.AddChecklistItemAsync(title);

        Assert.True(await vm.RenameChecklistItemAsync(vm.VisibleSubtasks[1], "Two, renamed"));
        Assert.False(await vm.RenameChecklistItemAsync(vm.VisibleSubtasks[1], "  "));
        Assert.Equal("Two, renamed", vm.VisibleSubtasks[1].Task.Title);

        Assert.True(await vm.MoveChecklistItemAsync(vm.VisibleSubtasks[2], ChecklistMove.Up));
        Assert.Equal(["One", "Three", "Two, renamed"], vm.VisibleSubtasks.Select(item => item.Task.Title));

        var deleted = vm.VisibleSubtasks[0];
        await vm.DeleteChecklistItemAsync(deleted);
        Assert.Equal("Item deleted", vm.StatusMessage);
        Assert.True(vm.CanUndoTaskDeletion);
        Assert.Equal(["Three", "Two, renamed"], vm.VisibleSubtasks.Select(item => item.Task.Title));

        await vm.ChangeRecentlyDeletedAsync(vm.TaskDeletionUndoId, permanently: false);
        Assert.Equal("Item restored", vm.StatusMessage);
        Assert.Equal("trip", vm.SelectedTask!.Task.Id);
        Assert.Equal(["One", "Three", "Two, renamed"], vm.VisibleSubtasks.Select(item => item.Task.Title));
    }

    [Fact]
    public async Task Connected_app_tasks_take_no_new_items_and_their_subtasks_stay_read_only()
    {
        var parent = CreateTask("todoist-parent", "From Todoist") with { SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "t1" };
        var child = CreateTask("todoist-child", "Read only") with { ParentId = parent.Id, SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "t2" };
        var (_, vm) = await OpenAsync(parent, child);

        Assert.False(vm.CanAddChecklistItem);
        Assert.False(vm.CanTurnSelectedTaskIntoProject);
        Assert.True(vm.ShowChecklist);
        Assert.False(MainWindowViewModel.CanEditChecklistItem(Assert.Single(vm.VisibleSubtasks)));
        Assert.False(await vm.AddChecklistItemAsync("New"));
        Assert.False(await vm.RenameChecklistItemAsync(vm.VisibleSubtasks[0], "Renamed"));
    }

    [Fact]
    public async Task Turn_into_project_stays_on_the_list_and_says_what_it_made()
    {
        var (store, vm) = await OpenAsync(CreateTask("trip", "Plan the trip") with { Status = TaskItemStatus.Next });
        Assert.False(vm.CanTurnSelectedTaskIntoProject);
        foreach (var title in new[] { "Book flights", "Pack" }) await vm.AddChecklistItemAsync(title);
        Assert.True(vm.CanTurnSelectedTaskIntoProject);

        var plan = await vm.PreviewTurnSelectedTaskIntoProjectAsync();
        Assert.Contains("Its 2 open items become tasks there", TurnIntoProjectText.Describe(plan));
        var listBefore = vm.SelectedNavigation;

        var projectId = await vm.TurnSelectedTaskIntoProjectAsync();

        Assert.NotNull(projectId);
        Assert.Same(listBefore, vm.SelectedNavigation);
        Assert.Equal("Project \"Plan the trip\" created with 2 tasks.", vm.StatusMessage);
        var moved = await store.GetTasksAsync(new TaskQuery { ProjectId = projectId, Kind = TaskListKind.All });
        Assert.Equal(2, moved.Count);
        Assert.All(moved, task => Assert.Null(task.ParentId));
    }

    private async Task<(SqliteTaskStore Store, MainWindowViewModel Vm)> OpenAsync(params TaskItem[] tasks)
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        foreach (var task in tasks) await store.UpsertTaskAsync(task);
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == tasks[0].Id));
        return (store, vm);
    }

    private static TaskItem CreateTask(string id, string title) => new()
    {
        Id = id,
        SpaceId = SpaceIds.Default,
        IntegrationId = IntegrationIds.Local,
        Title = title,
        Status = TaskItemStatus.Inbox,
        Priority = 3, // the app's normal priority
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    public void Dispose() => TestDirectory.Delete(_directory);
}
