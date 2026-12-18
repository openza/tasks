using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Fact]
    public async Task Workflow_draft_does_not_reopen_task_completed_through_cli()
    {
        var store = await CreateStoreAsync();
        const string id = "synthetic_workflow_draft";
        await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Workflow draft" });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        vm.DetailStatusIndex = 1;

        AssertSuccess(await RunAsync("task", "complete", id));
        await vm.RefreshExternalTaskChangesAsync();
        Assert.Equal(id, vm.SelectedTask?.Task.Id);
        Assert.True(await vm.SaveSelectedAsync());

        var saved = Assert.IsType<TaskItem>(await store.GetTaskAsync(id));
        Assert.True(saved.IsCompleted);
        Assert.Equal(TaskWorkflowStatus.Next, saved.WorkflowStatus);
    }

    [Fact]
    public async Task Saved_workflow_draft_does_not_override_a_later_cli_status()
    {
        var store = await CreateStoreAsync();
        const string id = "synthetic_workflow_resave";
        await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Workflow draft" });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        vm.DetailStatusIndex = 1;
        AssertSuccess(await RunAsync("task", "complete", id));
        await vm.RefreshExternalTaskChangesAsync();
        Assert.True(await vm.SaveSelectedAsync());
        Assert.Equal(TaskWorkflowStatus.Next, (await store.GetTaskAsync(id))!.WorkflowStatus);

        AssertSuccess(await RunAsync("task", "update", id, "--status", "waiting"));
        await vm.RefreshExternalTaskChangesAsync();
        vm.DetailNotes = "New notes";
        Assert.True(await vm.SaveSelectedAsync());

        var saved = Assert.IsType<TaskItem>(await store.GetTaskAsync(id));
        Assert.True(saved.IsCompleted);
        Assert.Equal(TaskWorkflowStatus.Waiting, saved.WorkflowStatus);
        Assert.Equal("New notes", saved.Notes);
    }

    [Fact]
    public async Task Moving_an_open_task_through_cli_preserves_disjoint_notes()
    {
        var store = await CreateStoreAsync();
        const string id = "synthetic_moved_draft";
        await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Moving task" });
        const string target = "Synthetic destination";
        AssertSuccess(await RunAsync("space", "create", target));
        var spaces = await store.GetSpacesAsync();
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(),
            preferencesStore: new DesktopPreferencesStore(Path.Combine(_directory, "preferences.json")));
        await vm.SelectSpaceAsync(new SpaceNavigationItemViewModel(spaces.Single(space => space.Id == SpaceIds.Default)));
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        vm.DetailNotes = "Unsaved notes";

        AssertSuccess(await RunAsync("task", "update", id, "--space", target));
        await vm.RefreshExternalTaskChangesAsync();

        Assert.Empty(vm.Tasks);
        var destination = spaces.Single(space => space.Name == target).Id;
        Assert.Equal(destination, vm.SelectedTask?.Task.SpaceId);
        Assert.Equal("Unsaved notes", vm.DetailNotes);
        Assert.True(await vm.SaveSelectedAsync());
        var saved = Assert.IsType<TaskItem>(await store.GetTaskAsync(id));
        Assert.Equal(destination, saved.SpaceId);
        Assert.Equal("Unsaved notes", saved.Notes);
    }

    [Fact]
    public async Task Detected_cli_write_refreshes_the_open_task_and_preserves_a_disjoint_draft()
    {
        var store = await CreateStoreAsync();
        const string id = "synthetic_cli_writer";
        await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Before CLI update" });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        using var monitor = new TaskDatabaseChangeMonitor(store.DatabasePath);
        vm.DetailNotes = "Draft from the desktop";

        AssertSuccess(await RunAsync("task", "update", id, "--title", "Updated through CLI"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!monitor.TakeChange()) await Task.Delay(20, timeout.Token);
        await vm.RefreshExternalTaskChangesAsync();

        Assert.Equal(id, vm.SelectedTask?.Task.Id);
        Assert.Equal("Updated through CLI", vm.DetailTitle);
        Assert.Equal("Draft from the desktop", vm.DetailNotes);
        Assert.True(await vm.SaveSelectedAsync());
        Assert.Equal("Draft from the desktop", (await store.GetTaskAsync(id))!.Notes);
    }

    [Fact]
    public async Task Overlapping_cli_refresh_keeps_the_disjoint_fields_of_the_draft()
    {
        var store = await CreateStoreAsync();
        const string id = "synthetic_mixed_draft";
        await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Original title" });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        vm.DetailTitle = "Stale desktop title";
        vm.DetailNotes = "Unrelated notes draft";
        AssertSuccess(await RunAsync("task", "update", id, "--title", "Newer CLI title"));

        await vm.RefreshExternalTaskChangesAsync();

        Assert.Equal(id, vm.SelectedTask?.Task.Id);
        Assert.Equal("Newer CLI title", vm.DetailTitle);
        Assert.Equal("This task was updated elsewhere. The view has been refreshed.", vm.StatusMessage);
        Assert.Equal("Unrelated notes draft", vm.DetailNotes);
        Assert.True(await vm.SaveSelectedAsync());
        var saved = (await store.GetTaskAsync(id))!;
        Assert.Equal("Newer CLI title", saved.Title);
        Assert.Equal("Unrelated notes draft", saved.Notes);
    }

    [Fact]
    public async Task Overlapping_cli_edit_reloads_the_open_task_without_exposing_its_id()
    {
        var store = await CreateStoreAsync();
        const string id = "synthetic_stale_task";
        await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Before CLI update" });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        vm.DetailTitle = "Stale desktop edit";
        AssertSuccess(await RunAsync("task", "update", id, "--title", "Newer CLI title"));

        Assert.False(await vm.SaveSelectedAsync());
        Assert.Equal(id, vm.SelectedTask?.Task.Id);
        Assert.Equal("Newer CLI title", vm.DetailTitle);
        Assert.Equal("Newer CLI title", (await store.GetTaskAsync(id))!.Title);
        Assert.Equal("This task was updated elsewhere. The view has been refreshed.", vm.StatusMessage);
    }
}
