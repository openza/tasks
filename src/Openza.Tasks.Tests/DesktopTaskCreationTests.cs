using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed class DesktopTaskCreationTests : IDisposable
{
    [Fact]
    public async Task No_project_groups_open_tasks_and_updates_project_counts_after_row_edits()
    {
        var store = await CreateStoreAsync();
        var project = new ProjectItem { Id = "garden", Name = "Garden" };
        await store.UpsertProjectAsync(project);
        await store.UpsertTaskAsync(CreateTask("unfiled", "Plant seeds") with { WorkflowStatus = TaskWorkflowStatus.None });
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "no-project.json"));
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await vm.InitializeAsync();

        Assert.Equal("All tasks", vm.ProjectPaneRows[0].Title);
        var noProject = Assert.IsType<NoProjectPaneRow>(vm.ProjectPaneRows[1]);
        var garden = Assert.Single(vm.ProjectItems);
        await vm.SelectProjectPaneRowAsync(noProject);
        Assert.Same(noProject, vm.SelectedProjectPaneRow);
        Assert.Equal("Projects", vm.SelectedSidebarNavigation?.Title);
        Assert.Equal("None", Assert.Single(vm.TaskEntries, entry => entry.IsHeader).GroupTitle);
        Assert.Equal("1", noProject.CountText);

        await vm.SetTaskProjectFromRowAsync(Assert.Single(vm.Tasks), project.Id);
        Assert.Empty(vm.Tasks);
        Assert.Equal("0", noProject.CountText);
        Assert.Contains("1 None", garden.AccessibleName);
        await vm.SelectProjectPaneRowAsync(garden);
        await vm.SetTaskStatusFromRowAsync(Assert.Single(vm.Tasks), TaskItemStatus.Inbox);
        Assert.Equal("1 Inbox · 0 Next", garden.StatusCountsText);
        Assert.Contains("1 Inbox", garden.AccessibleName);
        await vm.SetTaskStatusFromRowAsync(Assert.Single(vm.Tasks), TaskItemStatus.Next);
        Assert.Equal("0 Inbox · 1 Next", garden.StatusCountsText);
        Assert.Equal(project.Id, (await store.GetTaskAsync("unfiled"))?.ProjectId);
    }

    [Fact]
    public void Row_preserves_both_exact_planned_date_and_deadline()
    {
        // Stay away from relative Today/Tomorrow captions, regardless of the run date.
        var planned = new DateTimeOffset(DateTime.Now.Date.AddDays(15).AddHours(12.5));
        var deadline = DateOnly.FromDateTime(planned.LocalDateTime).AddDays(15);
        var row = new TaskListItemViewModel(new TaskItem
        {
            PlannedAt = planned,
            DeadlineOn = deadline,
        }, null);
        Assert.Contains(" · Due ", row.DateText);
        Assert.Contains(planned.ToString("d MMM"), row.DateText);
        Assert.Contains(deadline.ToString("d MMM"), row.DateText);
    }

    [Fact]
    public async Task Add_task_label_suggestions_follow_space_changes_without_a_selected_task()
    {
        var store = await CreateStoreAsync();
        var other = new SpaceItem { Id = "other-space", Name = "Other" };
        await store.UpsertSpaceAsync(other);
        await store.UpsertLabelAsync(new LabelItem { Id = "global", Name = "Global" });
        await store.UpsertLabelAsync(new LabelItem { Id = "default", Name = "Default", SpaceId = SpaceIds.Default });
        await store.UpsertLabelAsync(new LabelItem { Id = "other", Name = "Other", SpaceId = other.Id });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectSpaceAsync(new(new SpaceItem { Id = SpaceIds.Default, Name = "My space" }));
        Assert.Null(vm.SelectedTask);
        Assert.Equal(new[] { "Default", "Global" }, vm.GetAddTaskLabelSuggestions());
        await vm.SelectSpaceAsync(new(other));
        Assert.Null(vm.SelectedTask);
        Assert.Equal(new[] { "Global", "Other" }, vm.GetAddTaskLabelSuggestions());
    }

    [Fact]
    public async Task All_spaces_selection_survives_restart()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "space-restart.db"));
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "space-restart.json"));
        await preferences.SaveAsync(new() { ShowGetStarted = false, AutomaticSyncEnabled = false });
        // With one space the picker is hidden and that space stands in for "All spaces", so this needs two.
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "second", Name = "Second space" });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await vm.InitializeAsync();
        await vm.SelectSpaceAsync(vm.SpaceItems.Single(item => item.SpaceId is null));
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var restarted = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await restarted.InitializeAsync();
        Assert.Same(restarted.SpaceItems[0], restarted.SelectedSpace);
        Assert.Equal(TaskListKind.Open, restarted.SelectedNavigation!.Kind);
    }

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "openza-tasks-desktop-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void About_version_uses_the_desktop_assembly_version()
    {
        var viewModel = new MainWindowViewModel(
            new SqliteTaskStore(Path.Combine(_directory, "about-version.db")),
            new InMemoryCredentialStore());

        Assert.False(string.IsNullOrWhiteSpace(viewModel.AppVersion));
        Assert.NotEqual("unknown", viewModel.AppVersion);
    }

    [Fact]
    public async Task CreateTaskAsync_parses_trims_and_deduplicates_comma_separated_labels()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.CreateTaskAsync(new AddTaskDraft(
            "Review labels",
            string.Empty,
            null,
            0,
            2,
            null,
            " work, Urgent, WORK,  ",
            false));

        var tasks = await store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            IncludeSubtasks = true,
        });

        var task = Assert.Single(tasks);
        Assert.Equal(new[] { "Urgent", "work" }, task.Labels.Select(label => label.Name).Order());
    }

    [Fact]
    public async Task CreateTaskAsync_preserves_completed_status()
    {
        var store = await CreateStoreAsync();
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.CreateTaskAsync(new AddTaskDraft(
            "Already complete", string.Empty, null, 4, 2, null, string.Empty, false));

        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Completed }));
        Assert.True(task.IsCompleted);
        Assert.NotNull(task.CompletedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_and_open_reveals_task_without_replacing_target_view_saved_filters(bool completed)
    {
        var store = await CreateStoreAsync();
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "create-open-filters.json"));
        var target = completed ? "completed" : "tasks";
        var key = $"{SpaceIds.Default}|{target}|all";
        await preferences.SaveAsync(new() { HasSelectedSpace = true, SelectedSpaceId = SpaceIds.Default,
            ShowGetStarted = false, AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false,
            TaskViewSettings = new() { [key] = new() { PriorityFilterIndex = 1, RepeatFilterIndex = 2 } } });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await vm.InitializeAsync();
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        await vm.CreateTaskAsync(new("Reveal created task", "", null, completed ? 4 : 0, 2, null, "", true));
        Assert.Equal("Reveal created task", vm.SelectedTask!.Task.Title);
        Assert.Equal(completed ? TaskListKind.Completed : TaskListKind.Open, vm.SelectedNavigation!.Kind);
        Assert.Equal(0, vm.PriorityFilterIndex); Assert.Equal(0, vm.RepeatFilterIndex);
        Assert.Equal(1, preferences.Load().TaskViewSettings[key].PriorityFilterIndex);
        Assert.Equal(2, preferences.Load().TaskViewSettings[key].RepeatFilterIndex);
        var restarted = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await restarted.InitializeAsync();
        Assert.Equal(1, restarted.PriorityFilterIndex); Assert.Equal(2, restarted.RepeatFilterIndex);
    }

    [Fact]
    public async Task Quick_add_defaults_to_normal_priority()
    {
        var store = await CreateStoreAsync();
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore())
        {
            QuickAddTitle = "Normal priority task",
        };

        await viewModel.AddTaskAsync();

        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        Assert.Equal(3, task.Priority);
    }

    [Fact]
    public void List_filter_summary_and_chips_follow_the_active_filters()
    {
        var viewModel = new MainWindowViewModel(
            new SqliteTaskStore(Path.Combine(_directory, "filters.db")),
            new InMemoryCredentialStore());

        Assert.Equal("Filters", viewModel.FilterSummary);
        Assert.False(viewModel.HasActiveOptionFilters);

        viewModel.PriorityFilterIndex = 2;
        viewModel.RepeatFilterIndex = 1;
        viewModel.SelectedLabelFilter = new LabelOptionViewModel(new LabelItem
        {
            Id = "label-work",
            Name = "Work",
        });

        Assert.Equal("Filters (3)", viewModel.FilterSummary);
        Assert.Equal("Filters, 3 active", viewModel.FilterAutomationName);
        Assert.Equal("Priority: High  ×", viewModel.PriorityFilterChipText);
        Assert.Equal("Repeating: Exclude  ×", viewModel.RepeatFilterChipText);
        Assert.Equal("Label: Work  ×", viewModel.LabelFilterChipText);
        Assert.True(viewModel.HasActiveOptionFilters);

        viewModel.SearchText = "missing";

        Assert.True(viewModel.HasActiveListFilters);
        Assert.Equal("No matching tasks", viewModel.EmptyStateTitle);
        Assert.Equal("Clear filters", viewModel.EmptyStateActionText);
    }

    [Fact]
    public async Task List_refresh_preserves_label_filter_objects_and_selection()
    {
        var store = await CreateStoreAsync();
        await store.UpsertLabelAsync(new LabelItem { Id = "label-focus", Name = "Focus" });
        await store.UpsertLabelAsync(new LabelItem { Id = "label-work", Name = "Work" });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.SelectNavigationAsync(
            viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var originalOptions = viewModel.LabelFilterOptions.ToArray();
        var selected = viewModel.LabelFilterOptions.Single(option => option.LabelId == "label-work");
        viewModel.SelectedLabelFilter = selected;

        await viewModel.ApplyListOptionsAsync();
        await viewModel.ApplyListOptionsAsync();

        Assert.Equal(originalOptions.Length, viewModel.LabelFilterOptions.Count);
        Assert.True(originalOptions.SequenceEqual(viewModel.LabelFilterOptions));
        Assert.Same(selected, viewModel.SelectedLabelFilter);
    }

    [Fact]
    public void Task_row_metadata_uses_the_calm_WinUI_information_hierarchy()
    {
        var task = CreateTask("metadata", "Metadata task") with
        {
            Priority = 3,
            Labels =
            [
                new LabelItem { Id = "gamma", Name = "gamma" },
                new LabelItem { Id = "alpha", Name = "alpha" },
                new LabelItem { Id = "beta", Name = "beta" },
            ],
        };

        var item = new TaskListItemViewModel(
            task,
            "Long project name",
            TaskListKind.Open,
            subtaskProgressText: "2/5 subtasks");

        Assert.False(item.HasPriority);
        Assert.Equal(string.Empty, item.PriorityText);
        Assert.Contains("Long project name", item.MetadataText);
        // The ring shows the status, so the row's text does not repeat it.
        Assert.DoesNotContain("Inbox", item.MetadataText);
        Assert.Contains("@alpha, @beta +1", item.MetadataText);
        Assert.Contains("2/5 subtasks", item.MetadataText);
        Assert.DoesNotContain("@gamma", item.MetadataText);
    }

    [Fact]
    public void Task_row_metadata_hides_redundant_project_and_status_context()
    {
        var task = CreateTask("project-metadata", "Project task") with { Priority = 1 };

        var item = new TaskListItemViewModel(
            task,
            "Current project",
            TaskListKind.Inbox,
            isProjectView: true);

        Assert.True(item.HasPriority);
        Assert.Equal("Urgent", item.PriorityText);
        Assert.DoesNotContain("Current project", item.MetadataText);
        Assert.DoesNotContain("Inbox", item.MetadataText);
    }

    [Fact]
    public async Task Project_editor_updates_name_status_and_favorite_state()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project-edit",
            SpaceId = SpaceIds.Default,
            IntegrationId = IntegrationIds.Local,
            Name = "Original project",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.InitializeAsync();
        viewModel.SelectedProject = Assert.Single(viewModel.ProjectItems, item => item.Project.Id == "project-edit");

        await viewModel.UpdateSelectedProjectAsync(
            "Finished project",
            ProjectLifecycleStates.Completed,
            isFavorite: true);

        var project = Assert.Single(
            await store.GetProjectsAsync(SpaceIds.Default, includeArchived: true),
            item => item.Id == "project-edit");
        Assert.Equal("Finished project", project.Name);
        Assert.Equal(ProjectLifecycleStates.Completed, project.EffectiveStatus);
        Assert.True(project.IsFavorite);
    }

    [Fact]
    public async Task Project_row_actions_target_unselected_project_and_preserve_editor()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProjectAsync(new ProjectItem { Id = "selected", Name = "Selected" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "target", Name = "Target" });
        await store.UpsertTaskAsync(new TaskItem { Id = "draft", Title = "Original", ProjectId = "selected" });
        await store.UpsertTaskAsync(new TaskItem { Id = "target-task", Title = "Preserved", ProjectId = "target" });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.InitializeAsync();
        await vm.SelectProjectAsync(vm.ProjectItems.Single(item => item.Project.Id == "selected"));
        await vm.SelectTaskAsync(Assert.Single(vm.Tasks));
        vm.DetailTitle = "Unsaved title";
        await vm.UpdateProjectAsync("target", "Renamed", ProjectLifecycleStates.Completed, true);

        var projects = await store.GetProjectsAsync(SpaceIds.Default, includeArchived: true);
        Assert.Equal("Selected", projects.Single(item => item.Id == "selected").Name);
        var target = projects.Single(item => item.Id == "target");
        Assert.Equal("Renamed", target.Name);
        Assert.True(target.IsCompleted);
        Assert.True(target.IsFavorite);
        Assert.Equal("selected", vm.SelectedProject?.Project.Id);
        Assert.Equal("Selected", vm.PageTitle);
        Assert.Equal("Unsaved title", vm.DetailTitle);

        await vm.DeleteProjectAsync("target");
        Assert.DoesNotContain(await store.GetProjectsAsync(SpaceIds.Default, includeArchived: true), item => item.Id == "target");
        var task = await store.GetTaskAsync("target-task");
        Assert.NotNull(task);
        Assert.Null(task.ProjectId);
        Assert.Equal(TaskItemStatus.Inbox, task.Status);
        Assert.Equal("selected", vm.SelectedProject?.Project.Id);
        Assert.Equal("Unsaved title", vm.DetailTitle);
    }

    [Fact]
    public async Task Project_row_actions_do_not_edit_managed_or_recreate_deleted_projects()
    {
        var store = await CreateStoreAsync();
        var managed = new ProjectItem { Id = "managed", Name = "Provider project", IntegrationId = IntegrationIds.Todoist };
        await store.UpsertProjectAsync(managed);
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        Assert.False(new ProjectNavigationItemViewModel(managed, 0).CanEdit);
        await vm.UpdateProjectAsync("managed", "Changed", ProjectLifecycleStates.Archived, true);
        await vm.DeleteProjectAsync("managed");
        await vm.UpdateProjectAsync("deleted", "Resurrected", ProjectLifecycleStates.Active, false);
        Assert.Empty(await store.GetProjectsAsync(SpaceIds.Default, includeArchived: true));
        var project = Assert.Single(await store.GetProviderProjectsAsync(IntegrationIds.Todoist, includeArchived: true));
        Assert.Equal("Provider project", project.Name);
        Assert.True(project.IsActive);
    }

    [Fact]
    public async Task Project_selection_survives_task_list_refresh()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project-selected",
            SpaceId = SpaceIds.Default,
            IntegrationId = IntegrationIds.Local,
            Name = "Selected project",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await store.UpsertTaskAsync(CreateTask("project-task", "Project task") with
        {
            ProjectId = "project-selected",
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.InitializeAsync();

        await viewModel.SelectProjectAsync(
            Assert.Single(viewModel.ProjectItems, item => item.Project.Id == "project-selected"));

        Assert.NotNull(viewModel.SelectedProject);
        Assert.Equal("project-selected", viewModel.SelectedProject.Project.Id);
        Assert.Same(
            viewModel.SelectedProject,
            Assert.Single(viewModel.ProjectItems, item => item.Project.Id == "project-selected"));
        Assert.Equal("Selected project", viewModel.PageTitle);
    }

    [Fact]
    public async Task Selected_provider_task_exposes_source_metadata_for_the_inspector()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source-row",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "todoist-source-task",
            ProviderTaskId = "todoist-source-task",
            Title = "Todoist title",
            Description = "Original description",
            SourceProjectName = "Work Tasks",
            Priority = 1,
            PlannedOn = new DateOnly(2026, 8, 17),
            RecurrenceRule = "every weekday",
        });
        await store.UpsertTaskAsync(CreateTask("source-task", "Local title") with
        {
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default",
            SourceExternalId = "todoist-source-task",
            SourceTitle = "Todoist title",
            SourceDescription = "Original description",
            SourceProjectName = "Work Tasks",
            SourcePriority = 1,
            SourcePlannedOn = new DateOnly(2026, 8, 17),
            SourceMetadataJson = "{\"recurrenceRule\":\"every weekday\"}",
            RecurrenceRule = "monthly",
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(viewModel.Tasks.Single(item => item.Task.Id == "source-task"));

        Assert.True(viewModel.HasSourceTask);
        Assert.True(viewModel.HasSourceDescription);
        Assert.Equal("Source: Todoist", viewModel.SourceTaskHeader);
        Assert.Equal("Todoist title", viewModel.SourceTaskTitle);
        Assert.Equal("Work Tasks", viewModel.SourceTaskProject);
        Assert.Equal("Urgent", viewModel.SourceTaskPriority);
        Assert.Equal("every weekday", viewModel.SourceTaskRecurrence);
        Assert.Equal("monthly", viewModel.SelectedTask!.Task.RecurrenceRule);
    }

    [Fact]
    public async Task Detail_label_chips_keep_serialized_labels_in_sync()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("labels", "Edit labels"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));

        Assert.True(viewModel.AddDetailLabels("Work, Urgent, work"));
        Assert.Equal(new[] { "Work", "Urgent" }, viewModel.DetailLabelItems);
        Assert.Equal("Work, Urgent", viewModel.DetailLabels);
        Assert.True(viewModel.RemoveDetailLabel("work"));
        Assert.Equal("Urgent", viewModel.DetailLabels);

        Assert.True(await viewModel.SaveSelectedAsync());
        var task = (await store.GetTaskAsync("labels"))!;
        Assert.Equal("Urgent", Assert.Single(task.Labels).Name);
    }

    [Fact]
    public async Task Subtask_inspector_previews_five_with_progress_and_can_expand()
    {
        var store = await CreateStoreAsync();
        var parent = CreateTask("parent-preview", "Parent");
        await store.UpsertTaskAsync(parent);
        for (var index = 0; index < 6; index++)
        {
            await store.UpsertTaskAsync(CreateTask($"child-{index}", $"Child {index}") with
            {
                ParentId = parent.Id,
                Status = index == 0 ? TaskItemStatus.Completed : TaskItemStatus.Inbox,
            });
        }
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(viewModel.Tasks.Single(item => item.Task.Id == parent.Id));

        Assert.Equal("1/6", viewModel.SubtasksProgressText);
        Assert.Equal(5, viewModel.VisibleSubtasks.Count);
        Assert.True(viewModel.CanToggleSubtasks);
        Assert.Equal("Show all 6 subtasks", viewModel.SubtasksToggleText);

        viewModel.ToggleSubtasks();

        Assert.Equal(6, viewModel.VisibleSubtasks.Count);
        Assert.Equal("Show fewer", viewModel.SubtasksToggleText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Subtask_inspector_keeps_creation_order_across_mixed_completion_priority_and_date(bool imported)
    {
        var store = await CreateStoreAsync();
        TaskItem parent;
        if (imported)
        {
            var source = new ProviderSourceItem { Id = "ordered-source", IntegrationId = IntegrationIds.MicrosoftToDo,
                ProviderConnectionId = "mstodo_default", ExternalId = "ordered", Title = "Ordered parent",
                SnapshotJson = """{"msToDo":{"checklistItems":[{"displayName":"Zulu checked first","isChecked":true},{"displayName":"Middle open","isChecked":false},{"displayName":"Alpha checked last","isChecked":true}]}}""" };
            await store.UpsertProviderSourceItemAsync(source);
            parent = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        }
        else
        {
            parent = CreateTask("ordered-parent", "Ordered parent");
            await store.UpsertTaskAsync(parent);
            var now = DateTimeOffset.UtcNow;
            var titles = new[] { "Zulu checked first", "Middle open", "Alpha checked last" };
            for (var index = 0; index < titles.Length; index++)
                await store.UpsertTaskAsync(CreateTask($"ordered-child-{index}", titles[index]) with
                {
                    ParentId = parent.Id, CreatedAt = now.AddSeconds(index - titles.Length), Priority = 3 - index,
                    PlannedOn = DateOnly.FromDateTime(now.Date.AddDays(index)),
                    CompletionState = index == 1 ? TaskCompletionState.Open : TaskCompletionState.Completed,
                });
        }
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == parent.Id));
        var expected = new[] { "Zulu checked first", "Middle open", "Alpha checked last" };
        Assert.Equal(expected, vm.Subtasks.Select(child => child.Title));
        Assert.Equal(expected, vm.VisibleSubtasks.Select(child => child.Title));
        Assert.Equal("2/3", vm.SubtasksProgressText);
        Assert.Equal("2/3 subtasks", vm.Tasks.Single(item => item.Task.Id == parent.Id).SubtaskProgressText);
        await vm.ToggleSubtaskCompletionAsync(vm.Subtasks[0]);
        Assert.Equal(expected, vm.Subtasks.Select(child => child.Title));
        Assert.Equal("1/3", vm.SubtasksProgressText);
        await store.UpsertTaskAsync(CreateTask("later-child", "Added later") with { ParentId = parent.Id, CreatedAt = DateTimeOffset.UtcNow });
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == parent.Id));
        Assert.Equal(expected.Append("Added later"), vm.Subtasks.Select(child => child.Title));
    }

    [Fact]
    public void Oldest_first_subtask_order_breaks_equal_timestamps_by_id_without_completion_grouping()
    {
        var stamp = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
        var children = new[]
        {
            new TaskItem { Id = "b", ParentId = "parent", CreatedAt = stamp },
            new TaskItem { Id = "a", ParentId = "parent", CreatedAt = stamp, CompletionState = TaskCompletionState.Completed },
        };
        var ordered = TaskListProjection.Build(children, new() { ParentId = "parent", SortMode = TaskSortMode.CreatedNewest,
            SortDirection = TaskSortDirection.Descending, IncludeSubtasks = true });
        Assert.Equal(new[] { "a", "b" }, ordered.Select(child => child.Id));
    }

    [Fact]
    public async Task Provider_date_mismatch_can_be_acknowledged_and_persisted()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "github-source-row",
            IntegrationId = IntegrationIds.GitHub,
            ProviderConnectionId = "github_default",
            ExternalId = "github-source-task",
            ProviderTaskId = "github-source-task",
            Title = "GitHub source task",
            PlannedOn = new DateOnly(2026, 8, 18),
        });
        await store.UpsertTaskAsync(CreateTask("github-linked", "Linked task") with
        {
            SourceIntegrationId = IntegrationIds.GitHub,
            SourceConnectionId = "github_default",
            SourceExternalId = "github-source-task",
            PlannedOn = new DateOnly(2026, 8, 17),
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(viewModel.Tasks.Single(item => item.Task.Id == "github-linked"));

        Assert.True(viewModel.HasSourceDateMismatch);
        Assert.Equal("GitHub date changed", viewModel.SourceDateMismatchTitle);
        Assert.Equal("Use GitHub date", viewModel.UseSourceDatesText);

        await viewModel.KeepOpenzaDatesAsync();

        Assert.False(viewModel.HasSourceDateMismatch);
        var saved = (await store.GetTaskAsync("github-linked"))!;
        Assert.Contains("sourceDateMismatchAcknowledgementKey", saved.LocalMetadataJson);
    }

    [Fact]
    public async Task Provider_date_acknowledgement_does_not_overwrite_incompatible_legacy_metadata()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "legacy-source-row",
            IntegrationId = IntegrationIds.GitHub,
            ProviderConnectionId = "github_default",
            ExternalId = "legacy-source-task",
            ProviderTaskId = "legacy-source-task",
            Title = "Legacy source task",
            PlannedOn = new DateOnly(2026, 8, 18),
        });
        const string metadata = "{\"openza\":\"legacy-value\",\"keep\":true}";
        await store.UpsertTaskAsync(CreateTask("legacy-linked", "Legacy linked task") with
        {
            SourceIntegrationId = IntegrationIds.GitHub,
            SourceConnectionId = "github_default",
            SourceExternalId = "legacy-source-task",
            PlannedOn = new DateOnly(2026, 8, 17),
            LocalMetadataJson = metadata,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(viewModel.Tasks.Single(item => item.Task.Id == "legacy-linked"));

        await viewModel.KeepOpenzaDatesAsync();

        Assert.True(viewModel.HasSourceDateMismatch);
        Assert.Contains("incompatible", viewModel.StatusMessage, StringComparison.CurrentCultureIgnoreCase);
        Assert.Equal(metadata, (await store.GetTaskAsync("legacy-linked"))!.LocalMetadataJson);
    }

    [Fact]
    public async Task Inspector_can_create_and_assign_a_project_without_leaving_the_task()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("project-task", "Assign project"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));
        var selectedView = viewModel.SelectedNavigation;

        Assert.True(await viewModel.CreateProjectForSelectedTaskAsync("New project"));

        var project = Assert.Single(await store.GetProjectsAsync(), item => item.Name == "New project");
        var task = (await store.GetTaskAsync("project-task"))!;
        Assert.Equal(project.Id, task.ProjectId);
        Assert.Same(selectedView, viewModel.SelectedNavigation);
        Assert.Equal("project-task", viewModel.SelectedTask?.Task.Id);
    }

    [Fact]
    public async Task Global_search_respects_include_completed_option()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("open-search", "Needle open"));
        await store.UpsertTaskAsync(CreateTask("completed-search", "Needle completed") with
        {
            Status = TaskItemStatus.Completed,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        var openOnly = await viewModel.SearchGloballyAsync("Needle", includeAllSpaces: true, includeCompletedTasks: false);
        var withCompleted = await viewModel.SearchGloballyAsync("Needle", includeAllSpaces: true, includeCompletedTasks: true);

        Assert.Contains(openOnly, result => result.Id == "open-search");
        Assert.DoesNotContain(openOnly, result => result.Id == "completed-search");
        Assert.Contains(withCompleted, result => result.Id == "completed-search");
    }

    [Fact]
    public async Task Task_row_actions_update_without_opening_the_inspector()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("row-actions", "Row actions"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var row = Assert.Single(viewModel.Tasks);

        await viewModel.SetTaskDateFromRowAsync(row, new DateOnly(2026, 8, 20));
        await viewModel.SetTaskStatusFromRowAsync(row, TaskItemStatus.Waiting);
        await viewModel.SetTaskPriorityFromRowAsync(row, 1);

        var task = (await store.GetTaskAsync("row-actions"))!;
        Assert.Equal(new DateOnly(2026, 8, 20), task.PlannedOn);
        Assert.Equal(TaskItemStatus.Waiting, task.Status);
        Assert.Equal(1, task.Priority);
        Assert.Null(viewModel.SelectedTask);
    }

    [Fact]
    public async Task Completed_task_row_status_action_does_not_reopen_the_task()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("completed-row", "Completed row") with
        {
            CompletionState = TaskCompletionState.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Completed));
        var row = Assert.Single(viewModel.Tasks);

        await viewModel.SetTaskStatusFromRowAsync(row, TaskItemStatus.Waiting);

        var task = (await store.GetTaskAsync("completed-row"))!;
        Assert.True(task.IsCompleted);
        Assert.Equal(TaskWorkflowStatus.Inbox, task.WorkflowStatus);
    }

    [Fact]
    public async Task Group_headers_collapse_and_restore_their_task_rows()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("group-inbox", "Inbox task"));
        await store.UpsertTaskAsync(CreateTask("group-waiting", "Waiting task") with
        {
            WorkflowStatus = TaskWorkflowStatus.Waiting,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();
        var header = viewModel.TaskEntries.First(entry => entry.IsHeader);
        var taskCount = viewModel.TaskEntries.Count(entry => entry.IsTask);

        viewModel.ToggleTaskGroup(header.GroupKey);

        Assert.Contains(viewModel.TaskEntries, entry => entry.IsHeader && entry.GroupKey == header.GroupKey && !entry.IsGroupExpanded);
        Assert.True(viewModel.TaskEntries.Count(entry => entry.IsTask) < taskCount);

        viewModel.ToggleTaskGroup(header.GroupKey);

        Assert.Contains(viewModel.TaskEntries, entry => entry.IsHeader && entry.GroupKey == header.GroupKey && entry.IsGroupExpanded);
        Assert.Equal(taskCount, viewModel.TaskEntries.Count(entry => entry.IsTask));
    }

    [Fact]
    public async Task Collapsed_group_state_does_not_leak_to_another_task_view()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("group-inbox-context", "Inbox task"));
        await store.UpsertTaskAsync(CreateTask("group-waiting-context", "Waiting task") with
        {
            WorkflowStatus = TaskWorkflowStatus.Waiting,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();
        var waitingHeader = viewModel.TaskEntries.Single(entry => entry.IsHeader && entry.GroupTitle == "Waiting For");

        viewModel.ToggleTaskGroup(waitingHeader.GroupKey);
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Waiting));
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();

        Assert.Contains(viewModel.TaskEntries, entry => entry.IsHeader && entry.GroupKey == waitingHeader.GroupKey && entry.IsGroupExpanded);
        Assert.Contains(viewModel.TaskEntries, entry => entry.IsTask && entry.Task?.Task.Id == "group-waiting-context");
    }

    [Fact]
    public async Task Collapsed_group_state_resets_when_space_project_or_group_mode_changes()
    {
        var store = await CreateStoreAsync();
        var otherSpace = new SpaceItem { Id = "group-other-space", Name = "Other space" };
        var firstProject = new ProjectItem
        {
            Id = "group-first-project",
            SpaceId = SpaceIds.Default,
            IntegrationId = IntegrationIds.Local,
            Name = "First project",
        };
        var secondProject = firstProject with
        {
            Id = "group-second-project",
            Name = "Second project",
        };
        await store.UpsertSpaceAsync(otherSpace);
        await store.UpsertProjectAsync(firstProject);
        await store.UpsertProjectAsync(secondProject);
        await store.UpsertTaskAsync(CreateTask("group-default-space", "Default-space task") with
        {
            WorkflowStatus = TaskWorkflowStatus.Waiting,
        });
        await store.UpsertTaskAsync(CreateTask("group-other-space-task", "Other-space task") with
        {
            SpaceId = otherSpace.Id,
            WorkflowStatus = TaskWorkflowStatus.Waiting,
        });
        await store.UpsertTaskAsync(CreateTask("group-first-project-task", "First-project task") with
        {
            ProjectId = firstProject.Id,
            WorkflowStatus = TaskWorkflowStatus.Waiting,
        });
        await store.UpsertTaskAsync(CreateTask("group-second-project-task", "Second-project task") with
        {
            ProjectId = secondProject.Id,
            WorkflowStatus = TaskWorkflowStatus.Waiting,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        var openView = viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open);
        var defaultSpace = new SpaceNavigationItemViewModel(new SpaceItem { Id = SpaceIds.Default, Name = "My space" });

        await viewModel.SelectSpaceAsync(defaultSpace);
        await viewModel.SelectNavigationAsync(openView);
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();
        var waitingKey = viewModel.TaskEntries.Single(entry => entry.IsHeader && entry.GroupTitle == "Waiting For").GroupKey;
        viewModel.ToggleTaskGroup(waitingKey);

        await viewModel.SelectSpaceAsync(new SpaceNavigationItemViewModel(otherSpace));
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();

        Assert.Contains(viewModel.TaskEntries, entry => entry.IsHeader && entry.GroupKey == waitingKey && entry.IsGroupExpanded);
        Assert.Contains(viewModel.TaskEntries, entry => entry.IsTask && entry.Task?.Task.Id == "group-other-space-task");

        await viewModel.SelectSpaceAsync(defaultSpace);
        await viewModel.SelectProjectAsync(new ProjectNavigationItemViewModel(firstProject, 1));
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();
        viewModel.ToggleTaskGroup(waitingKey);

        await viewModel.SelectProjectAsync(new ProjectNavigationItemViewModel(secondProject, 1));
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();

        Assert.Contains(viewModel.TaskEntries, entry => entry.IsHeader && entry.GroupKey == waitingKey && entry.IsGroupExpanded);
        Assert.Contains(viewModel.TaskEntries, entry => entry.IsTask && entry.Task?.Task.Id == "group-second-project-task");

        viewModel.ToggleTaskGroup(waitingKey);
        viewModel.GroupIndex = 4;
        await viewModel.ApplyListOptionsAsync();
        viewModel.GroupIndex = 3;
        await viewModel.ApplyListOptionsAsync();

        Assert.Contains(viewModel.TaskEntries, entry => entry.IsHeader && entry.GroupKey == waitingKey && entry.IsGroupExpanded);
        Assert.Contains(viewModel.TaskEntries, entry => entry.IsTask && entry.Task?.Task.Id == "group-second-project-task");
    }

    [Fact]
    public async Task Tasks_grouping_is_shared_across_projects_and_restart_without_sharing_filters()
    {
        var store = await CreateStoreAsync();
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "shared-grouping.json"));
        var a = new ProjectItem { Id = "group-a", Name = "A" };
        var b = new ProjectItem { Id = "group-b", Name = "B" };
        await store.UpsertProjectAsync(a);
        await store.UpsertProjectAsync(b);
        await preferences.UpdateAsync(settings =>
        {
            settings.TaskViewSettings[$"{SpaceIds.Default}|tasks|all"] = new() { GroupIndex = 4, SortIndex = 3, PriorityFilterIndex = 2 };
            settings.TaskViewSettings[$"{SpaceIds.Default}|tasks|{a.Id}"] = new() { GroupIndex = 6, SortIndex = 1, PriorityFilterIndex = 3 };
            settings.TaskViewSettings[$"{SpaceIds.Default}|tasks|{b.Id}"] = new() { GroupIndex = 5 };
            return settings;
        });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await vm.InitializeAsync();
        await vm.SelectProjectAsync(new(a, 0));
        Assert.Equal(4, vm.GroupIndex);
        Assert.Equal(1, vm.SortIndex);
        Assert.Equal(3, vm.PriorityFilterIndex);
        vm.GroupIndex = 3;
        await vm.ApplyListOptionsAsync();
        await vm.SelectProjectAsync(new(b, 0));
        Assert.Equal(3, vm.GroupIndex);
        Assert.Equal(0, vm.PriorityFilterIndex);
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        Assert.Equal(3, vm.GroupIndex);
        Assert.Equal(3, vm.SortIndex);
        Assert.Equal(2, vm.PriorityFilterIndex);
        vm.GroupIndex = 0;
        await vm.ApplyListOptionsAsync();
        await vm.SelectProjectAsync(new(a, 0));
        Assert.Equal(0, vm.GroupIndex);
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox));
        Assert.Equal(0, vm.GroupIndex);
        vm.GroupIndex = 6;
        await vm.ApplyListOptionsAsync();
        var restarted = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await restarted.InitializeAsync();
        Assert.Equal(6, restarted.GroupIndex);
        await restarted.SelectProjectAsync(new(b, 0));
        Assert.Equal(0, restarted.GroupIndex);
    }

    [Fact]
    public async Task Tasks_grouping_uses_default_without_shared_preference_and_is_separate_by_space()
    {
        var store = await CreateStoreAsync();
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "group-spaces.json"));
        var a = new ProjectItem { Id = "legacy-project", Name = "A" };
        var other = new SpaceItem { Id = "group-other-space", Name = "Other" };
        await store.UpsertProjectAsync(a);
        await store.UpsertSpaceAsync(other);
        await preferences.UpdateAsync(settings =>
        {
            settings.TaskViewSettings[$"{SpaceIds.Default}|tasks|{a.Id}"] = new() { GroupIndex = 6 };
            settings.TaskViewSettings[$"{other.Id}|tasks|all"] = new() { GroupIndex = 5 };
            return settings;
        });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
        await vm.InitializeAsync();
        await vm.SelectProjectAsync(new(a, 0));
        Assert.Equal(2, vm.GroupIndex);
        vm.GroupIndex = 3;
        await vm.ApplyListOptionsAsync();
        await vm.SelectSpaceAsync(new(other));
        Assert.Equal(5, vm.GroupIndex);
        await vm.SelectSpaceAsync(vm.SpaceItems.Single(item => item.SpaceId == SpaceIds.Default));
        Assert.Equal(3, vm.GroupIndex);
    }

    [Fact]
    public async Task List_preferences_are_isolated_and_persisted_by_space_view_and_project()
    {
        var store = await CreateStoreAsync();
        var preferencesPath = Path.Combine(_directory, "view-settings.json");
        var preferencesStore = new DesktopPreferencesStore(preferencesPath);
        var label = new LabelItem { Id = "view-label", Name = "Focused" };
        var otherSpace = new SpaceItem { Id = "view-other-space", Name = "Other space" };
        var project = new ProjectItem
        {
            Id = "view-project",
            SpaceId = SpaceIds.Default,
            IntegrationId = IntegrationIds.Local,
            Name = "View project",
        };
        await store.UpsertSpaceAsync(otherSpace);
        await store.UpsertLabelAsync(label);
        await store.UpsertProjectAsync(project);
        await store.UpsertTaskAsync(CreateTask("view-inbox", "Inbox task"));
        await store.UpsertTaskAsync(CreateTask("view-project-task", "Project task") with { ProjectId = project.Id });
        await store.UpsertTaskAsync(CreateTask("view-other-task", "Other-space task") with { SpaceId = otherSpace.Id });

        var viewModel = new MainWindowViewModel(
            store,
            new InMemoryCredentialStore(),
            preferencesStore: preferencesStore);
        await viewModel.InitializeAsync();

        viewModel.SortIndex = 3;
        viewModel.SortDirectionIndex = 1;
        viewModel.GroupIndex = 4;
        viewModel.PriorityFilterIndex = 2;
        viewModel.RepeatFilterIndex = 1;
        viewModel.SelectedLabelFilter = viewModel.LabelFilterOptions.Single(option => option.LabelId == label.Id);
        await viewModel.ApplyListOptionsAsync();

        await viewModel.SelectNavigationAsync(
            viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Today));

        Assert.Equal(0, viewModel.SortIndex);
        Assert.Equal(0, viewModel.SortDirectionIndex);
        Assert.Equal(0, viewModel.GroupIndex);
        Assert.Equal(0, viewModel.PriorityFilterIndex);
        Assert.Equal(0, viewModel.RepeatFilterIndex);
        Assert.Null(viewModel.SelectedLabelFilter?.LabelId);

        viewModel.PriorityFilterIndex = 3;
        await viewModel.ApplyListOptionsAsync();
        await viewModel.SelectNavigationAsync(
            viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox));

        Assert.Equal(3, viewModel.SortIndex);
        Assert.Equal(1, viewModel.SortDirectionIndex);
        Assert.Equal(4, viewModel.GroupIndex);
        Assert.Equal(2, viewModel.PriorityFilterIndex);
        Assert.Equal(1, viewModel.RepeatFilterIndex);
        Assert.Equal(label.Id, viewModel.SelectedLabelFilter?.LabelId);

        var defaultSpace = viewModel.SelectedSpace!;
        await viewModel.SelectSpaceAsync(new SpaceNavigationItemViewModel(otherSpace));

        Assert.Equal(0, viewModel.SortIndex);
        Assert.Equal(0, viewModel.PriorityFilterIndex);
        Assert.Null(viewModel.SelectedLabelFilter?.LabelId);

        viewModel.PriorityFilterIndex = 1;
        await viewModel.ApplyListOptionsAsync();
        await viewModel.SelectSpaceAsync(defaultSpace);

        Assert.Equal(3, viewModel.SortIndex);
        Assert.Equal(2, viewModel.PriorityFilterIndex);
        Assert.Equal(label.Id, viewModel.SelectedLabelFilter?.LabelId);

        await viewModel.SelectProjectAsync(new ProjectNavigationItemViewModel(project, 1));

        Assert.Equal(0, viewModel.SortIndex);
        Assert.Equal(0, viewModel.SortDirectionIndex);
        Assert.Equal(2, viewModel.GroupIndex);
        Assert.Equal(0, viewModel.PriorityFilterIndex);
        Assert.Equal(0, viewModel.RepeatFilterIndex);
        Assert.Null(viewModel.SelectedLabelFilter?.LabelId);

        viewModel.PriorityFilterIndex = 4;
        await viewModel.ApplyListOptionsAsync();

        var restored = new MainWindowViewModel(
            store,
            new InMemoryCredentialStore(),
            preferencesStore: new DesktopPreferencesStore(preferencesPath));
        await restored.InitializeAsync();
        await restored.SelectProjectAsync(new ProjectNavigationItemViewModel(project, 1));

        Assert.Equal(4, restored.PriorityFilterIndex);
        Assert.Equal(2, restored.GroupIndex);
    }

    [Fact]
    public async Task Switching_space_from_project_preserves_tasks_view_and_restores_space_profile()
    {
        var store = await CreateStoreAsync();
        var preferencesStore = new DesktopPreferencesStore(Path.Combine(_directory, "project-space-settings.json"));
        var otherSpace = new SpaceItem { Id = "project-space-target", Name = "Target space" };
        var project = new ProjectItem
        {
            Id = "project-space-project",
            SpaceId = SpaceIds.Default,
            IntegrationId = IntegrationIds.Local,
            Name = "Source project",
        };
        await store.UpsertSpaceAsync(otherSpace);
        await store.UpsertProjectAsync(project);
        await store.UpsertTaskAsync(CreateTask("project-space-source", "Source task") with { ProjectId = project.Id });
        await store.UpsertTaskAsync(CreateTask("project-space-target-task", "Target task") with { SpaceId = otherSpace.Id });
        await preferencesStore.UpdateAsync(preferences =>
        {
            preferences.TaskViewSettings[$"{otherSpace.Id}|tasks|all"] = new DesktopTaskViewPreferences
            {
                SortIndex = 1,
                GroupIndex = 5,
                PriorityFilterIndex = 3,
            };
            return preferences;
        });
        var viewModel = new MainWindowViewModel(
            store,
            new InMemoryCredentialStore(),
            preferencesStore: preferencesStore);
        await viewModel.InitializeAsync();
        await viewModel.SelectProjectAsync(new ProjectNavigationItemViewModel(project, 1));

        await viewModel.SelectSpaceAsync(new SpaceNavigationItemViewModel(otherSpace));

        Assert.Null(viewModel.SelectedProject);
        Assert.Equal(TaskListKind.Open, viewModel.SelectedNavigation?.Kind);
        Assert.Equal("All tasks", viewModel.PageTitle);
        Assert.Equal(1, viewModel.SortIndex);
        Assert.Equal(5, viewModel.GroupIndex);
        Assert.Equal(3, viewModel.PriorityFilterIndex);
    }

    [Fact]
    public async Task Stale_persisted_label_filter_is_cleared_before_initial_query()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("stale-label-visible", "Visible task"));
        var preferencesStore = new DesktopPreferencesStore(Path.Combine(_directory, "stale-label-settings.json"));
        await preferencesStore.UpdateAsync(preferences =>
        {
            preferences.TaskViewSettings[$"{SpaceIds.Default}|inbox|all"] = new DesktopTaskViewPreferences
            {
                LabelFilterId = "deleted-label",
            };
            return preferences;
        });
        var viewModel = new MainWindowViewModel(
            store,
            new InMemoryCredentialStore(),
            preferencesStore: preferencesStore);

        await viewModel.InitializeAsync();

        Assert.Contains(viewModel.Tasks, task => task.Task.Id == "stale-label-visible");
        Assert.Null(viewModel.SelectedLabelFilter?.LabelId);
        Assert.Null(preferencesStore.Load().TaskViewSettings[$"{SpaceIds.Default}|inbox|all"].LabelFilterId);
    }

    [Fact]
    public async Task Preference_updates_from_multiple_store_instances_are_serialized_and_atomic()
    {
        var path = Path.Combine(_directory, "concurrent-settings.json");
        var firstStore = new DesktopPreferencesStore(path);
        var secondStore = new DesktopPreferencesStore(path);
        using var start = new ManualResetEventSlim();
        var updates = Enumerable.Range(0, 40)
            .Select(index => Task.Run(async () =>
            {
                start.Wait();
                await (index % 2 == 0 ? firstStore : secondStore).UpdateAsync(preferences =>
                {
                    preferences.TaskViewSettings[$"space|view|project-{index}"] = new DesktopTaskViewPreferences
                    {
                        PriorityFilterIndex = index % 5,
                    };
                    return preferences;
                });
            }))
            .ToArray();

        start.Set();
        await Task.WhenAll(updates);

        var preferences = firstStore.Load();
        Assert.Equal(40, preferences.TaskViewSettings.Count);
        Assert.Equal(3, preferences.TaskViewSettings["space|view|project-38"].PriorityFilterIndex);
        Assert.Empty(Directory.EnumerateFiles(_directory, ".concurrent-settings.json.*.tmp"));
    }

    [Fact]
    public void Preference_update_completes_without_posting_an_async_continuation()
    {
        var path = Path.Combine(_directory, "synchronous-settings.json");
        var store = new DesktopPreferencesStore(path);
        var previousContext = SynchronizationContext.Current;
        var context = new CountingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var update = store.UpdateAsync(preferences => preferences with { Theme = "Dark" });

            Assert.True(update.IsCompletedSuccessfully);
            Assert.Equal("Dark", store.Load().Theme);
            Assert.Equal(0, context.PostCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    [Fact]
    public async Task Task_row_more_actions_change_project_labels_and_space_in_place()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "row-project",
            SpaceId = SpaceIds.Default,
            IntegrationId = IntegrationIds.Local,
            Name = "Row project",
        });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "other-space", Name = "Other space" });
        await store.UpsertTaskAsync(CreateTask("row-more", "More actions"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var row = Assert.Single(viewModel.Tasks);

        await viewModel.SetTaskProjectFromRowAsync(row, "row-project");
        await viewModel.SetTaskLabelsFromRowAsync(row, "Work, Urgent");
        Assert.Equal(new[] { "Urgent", "Work" }, (await store.GetTaskAsync("row-more"))!.Labels.Select(label => label.Name).Order());
        await viewModel.MoveTaskFromRowAsync(row, "other-space");

        var task = (await store.GetTaskAsync("row-more"))!;
        Assert.Equal("other-space", task.SpaceId);
        Assert.Null(task.ProjectId);
        Assert.Empty(task.Labels);
        Assert.Null(viewModel.SelectedTask);
    }

    [Fact]
    public async Task Inline_project_picker_can_create_and_reuse_a_project()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("project-create-first", "First task"));
        await store.UpsertTaskAsync(CreateTask("project-create-second", "Second task"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(
            viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var first = viewModel.Tasks.Single(item => item.Task.Id == "project-create-first");

        Assert.True(await viewModel.CreateProjectForTaskFromRowAsync(first, " Launch "));

        var createdProject = Assert.Single(await store.GetProjectsAsync(SpaceIds.Default, includeArchived: true));
        Assert.Equal("Launch", createdProject.Name);
        Assert.Equal(createdProject.Id, (await store.GetTaskAsync(first.Task.Id))!.ProjectId);

        var second = viewModel.Tasks.Single(item => item.Task.Id == "project-create-second");
        Assert.True(await viewModel.CreateProjectForTaskFromRowAsync(second, "launch"));

        Assert.Single(await store.GetProjectsAsync(SpaceIds.Default, includeArchived: true));
        Assert.Equal(createdProject.Id, (await store.GetTaskAsync(second.Task.Id))!.ProjectId);
    }

    [Fact]
    public async Task Row_project_choices_are_limited_to_the_task_space()
    {
        var store = await CreateStoreAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "other-space", Name = "Other space" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "default-project", SpaceId = SpaceIds.Default, Name = "Default project" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "other-project", SpaceId = "other-space", Name = "Other project" });
        await store.UpsertTaskAsync(CreateTask("project-options", "Project options"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var row = Assert.Single(viewModel.Tasks);

        var options = viewModel.GetProjectOptionsForSpace(row.Task.SpaceId);

        Assert.Contains(options, option => option.ProjectId is null);
        Assert.Contains(options, option => option.ProjectId == "default-project");
        Assert.DoesNotContain(options, option => option.ProjectId == "other-project");
    }

    [Fact]
    public async Task Task_list_shows_only_top_level_tasks_and_keeps_subtasks_in_details()
    {
        var store = await CreateStoreAsync();
        var parent = CreateTask("parent", "Parent task");
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(CreateTask("child", "Child task") with { ParentId = parent.Id });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var visibleParent = Assert.Single(viewModel.Tasks);
        await viewModel.SelectTaskAsync(visibleParent);

        Assert.Equal("parent", visibleParent.Task.Id);
        Assert.Equal("child", Assert.Single(viewModel.Subtasks).Task.Id);
    }

    [Theory]
    [InlineData(TaskListKind.Inbox, false)]
    [InlineData(TaskListKind.Completed, true)]
    public async Task Sidebar_count_matches_the_list_when_only_a_subtask_belongs_to_it(TaskListKind kind, bool completed)
    {
        var store = await CreateStoreAsync();
        var parent = CreateTask("parent", "Parent task") with { WorkflowStatus = TaskWorkflowStatus.Next };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(CreateTask("child", "Child task") with
        {
            ParentId = parent.Id,
            WorkflowStatus = TaskWorkflowStatus.Inbox,
            CompletionState = completed ? TaskCompletionState.Completed : TaskCompletionState.Open,
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == kind));

        Assert.Empty(viewModel.Tasks);
        var counts = await store.GetTaskCountsAsync();
        Assert.Equal(0, kind == TaskListKind.Inbox ? counts.Inbox : counts.Completed);
    }

    [Fact]
    public async Task Saving_changed_Todoist_date_queues_one_write_back()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("adopted", "Adopted task") with
        {
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceProviderTaskId = "todoist-task",
            PlannedOn = new DateOnly(2026, 8, 14),
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));
        viewModel.DetailCalendarDate = new DateTime(2026, 8, 15);

        Assert.Equal(new DateTime(2026, 8, 15), viewModel.DetailCalendarDate);
        Assert.Equal(new DateOnly(2026, 8, 15), DateOnly.FromDateTime(viewModel.DetailDate!.Value.LocalDateTime));

        Assert.True(await viewModel.SaveSelectedAsync());

        var update = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal("todoist-task", update.ProviderTaskId);
        Assert.Equal(new DateOnly(2026, 8, 15), update.PlannedOn);
    }

    [Fact]
    public async Task Saving_completed_status_completes_and_queues_Todoist_write_back()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("adopted-completion", "Complete in editor") with
        {
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "todoist-completion",
            SourceProviderTaskId = "todoist-completion",
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));
        viewModel.DetailStatusIndex = 4;

        Assert.True(await viewModel.SaveSelectedAsync());

        var completed = (await store.GetTaskAsync("adopted-completion"))!;
        Assert.True(completed.IsCompleted);
        Assert.Equal(TaskWorkflowStatus.Inbox, completed.WorkflowStatus);
        var pending = Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.True(pending.Completed);
        Assert.Equal("todoist-completion", pending.ProviderTaskId);
    }

    [Fact]
    public async Task Saving_unchanged_details_does_not_rewrite_the_task()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("unchanged", "Leave unchanged") with
        {
            PlannedOn = new DateOnly(2026, 8, 15),
            Notes = "Existing notes",
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));
        var before = (await store.GetTaskAsync("unchanged"))!;
        var listChanges = 0;
        viewModel.TaskEntries.CollectionChanged += (_, _) => listChanges++;

        Assert.True(await viewModel.SaveSelectedAsync());

        var after = (await store.GetTaskAsync("unchanged"))!;
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(0, listChanges);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
    }

    [Theory]
    [InlineData("{ \"foo\": 1, \"openza\": { \"keep\": true } }")]
    [InlineData("42")]
    [InlineData("not-json")]
    public async Task Saving_unchanged_details_preserves_metadata_verbatim(string metadata)
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("metadata", "Preserve metadata") with { LocalMetadataJson = metadata });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));
        var before = (await store.GetTaskAsync("metadata"))!;

        Assert.True(await viewModel.SaveSelectedAsync());

        var after = (await store.GetTaskAsync("metadata"))!;
        Assert.Equal(metadata, after.LocalMetadataJson);
        Assert.Equal(before.Revision, after.Revision);
    }

    [Fact]
    public async Task Queued_detail_saves_preserve_the_newest_edit()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("queued-save", "Original"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));
        var gate = (SemaphoreSlim)typeof(MainWindowViewModel)
            .GetField("_operationGate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(viewModel)!;
        await gate.WaitAsync();

        viewModel.DetailTitle = "First edit";
        var firstSave = viewModel.SaveSelectedAsync();
        viewModel.DetailTitle = "Newest edit";
        var newestSave = viewModel.SaveSelectedAsync();
        gate.Release();

        Assert.True(await firstSave);
        Assert.True(await newestSave);
        Assert.Equal("Newest edit", (await store.GetTaskAsync("queued-save"))!.Title);
        Assert.Equal("Newest edit", viewModel.DetailTitle);
    }

    [Fact]
    public async Task In_flight_save_does_not_refresh_over_a_new_edit_before_lost_focus()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("in-flight-save", "Original"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));
        var gate = (SemaphoreSlim)typeof(MainWindowViewModel)
            .GetField("_operationGate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(viewModel)!;
        await gate.WaitAsync();

        viewModel.DetailTitle = "First edit";
        var firstSave = viewModel.SaveSelectedAsync();
        viewModel.DetailTitle = "Typed while saving";
        gate.Release();

        Assert.True(await firstSave);
        Assert.Equal("Typed while saving", viewModel.DetailTitle);
        Assert.Equal("Typed while saving", (await store.GetTaskAsync("in-flight-save"))!.Title);
    }

    [Fact]
    public async Task Refresh_marks_programmatic_detail_changes_as_suppressed()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(CreateTask("task", "Refresh task"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        var detailEventsWereSuppressed = true;
        var detailEventCount = 0;
        viewModel.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName is nameof(MainWindowViewModel.DetailProject) or
                nameof(MainWindowViewModel.DetailStatusIndex) or
                nameof(MainWindowViewModel.DetailDate))
            {
                detailEventCount++;
                detailEventsWereSuppressed &= viewModel.IsUpdatingDetails;
            }
        };

        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await viewModel.SelectTaskAsync(Assert.Single(viewModel.Tasks));

        Assert.True(detailEventCount > 0);
        Assert.True(detailEventsWereSuppressed);
        Assert.False(viewModel.IsUpdatingDetails);
    }

    private async Task<SqliteTaskStore> CreateStoreAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        return store;
    }

    private static TaskItem CreateTask(string id, string title) => new()
    {
        Id = id,
        SpaceId = SpaceIds.Default,
        IntegrationId = IntegrationIds.Local,
        Title = title,
        Status = TaskItemStatus.Inbox,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        public int PostCount { get; private set; }

        public override void Post(SendOrPostCallback d, object? state)
        {
            PostCount++;
        }
    }

    public void Dispose() => TestDirectory.Delete(_directory);
}
